using System.Security.Cryptography;
using System.Text;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// Expression indexes for fields marked "indexed" (enqueued on publish): one partial index per field
/// (<c>create index concurrently if not exists … on forms.records ((expr)) where form_id = '…'</c>) on the same
/// expression the list filters compare with, so equality filters and lookups on big lists use it. Indexes of fields
/// that are no longer indexed are dropped. Runs outside a transaction (CONCURRENTLY), lane system.
/// </summary>
public sealed class IndexJob(Db db, FormStore forms, ILogger<IndexJob> log) : IJobHandler
{
    public const string KindName = "forms.index";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    /// <summary>The expression filters compare with (see RecordQuery index hints); dates/booleans: the raw text.</summary>
    public static string IndexExpr(FieldDef f, string col = "data")
    {
        var k = RecordSecurity.Lit(f.Key);
        return FieldTypes.Kind(f.Type) switch
        {
            Core.Conditions.FieldKind.Number => $"core.try_numeric({col}->>{k})",
            Core.Conditions.FieldKind.Text when f.Type is "user" or "group" or "orgUnit" => $"core.fa_normalize({col}->{k}->>'id')",
            Core.Conditions.FieldKind.Text when f.Type is "lookup" => $"core.fa_normalize({col}->{k}->>'value')",
            Core.Conditions.FieldKind.Text => $"core.fa_normalize({col}->>{k})",
            _ => $"({col}->>{k})",
        };
    }

    public static string IndexName(Guid formId, string key) =>
        "rx_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(formId + ":" + key)))[..20].ToLowerInvariant();

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var formId = job.Get<Guid>("formId");
        var form = await forms.Get(formId, ct);
        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
        if (form?.CurrentVersion is { } v && await forms.Version(form.Id, v, ct) is { } schema)
            foreach (var f in schema.Parsed.Fields.Where(f => f.Indexed && FieldTypes.Scalar.Contains(f.Type)))
                wanted[f.Key] = IndexExpr(f);
        var existing = (await db.Query<(string FieldKey, string IndexName, string Expression, string Status)>(
            "select field_key, index_name, expression, status from forms.field_indexes where form_id = @formId", new { formId }, ct)).ToList();

        // a concurrent index build takes as long as the form's records need, and waits for the transactions open on them
        using var unlimited = DbLimits.For(DbPath.Maintenance);
        await using var c = await db.OpenAsync(ct);
        foreach (var e in existing.Where(e => !wanted.TryGetValue(e.FieldKey, out var expr) || expr != e.Expression))
        {
            await c.ExecuteAsync(new CommandDefinition($"drop index concurrently if exists forms.{e.IndexName}", commandTimeout: 0, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("delete from forms.field_indexes where form_id = @formId and field_key = @key", new { formId, key = e.FieldKey }, cancellationToken: ct));
            log.LogInformation("dropped index {Index} of form {Form} field {Field}", e.IndexName, formId, e.FieldKey);
        }
        var failed = 0;
        foreach (var (key, expr) in wanted)
        {
            if (existing.Any(e => e.FieldKey == key && e.Expression == expr && e.Status == "ready")) continue;
            var name = IndexName(formId, key);
            await c.ExecuteAsync(new CommandDefinition("""
                insert into forms.field_indexes (form_id, field_key, index_name, expression, status) values (@formId, @key, @name, @expr, 'pending')
                on conflict (form_id, field_key) do update set index_name = excluded.index_name, expression = excluded.expression, status = 'pending', error = null, updated_at = now()
                """, new { formId, key, name, expr }, cancellationToken: ct));
            try
            {
                // an earlier failed concurrent build leaves an invalid index behind: remove it first
                await c.ExecuteAsync(new CommandDefinition($"""
                    do $$ begin
                      if exists (select 1 from pg_index i join pg_class x on x.oid = i.indexrelid join pg_namespace n on n.oid = x.relnamespace
                                 where n.nspname = 'forms' and x.relname = '{name}' and not i.indisvalid) then
                        execute 'drop index forms.{name}';
                      end if;
                    end $$
                    """, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition(
                    $"create index concurrently if not exists {name} on forms.records (({expr})) where form_id = '{formId}'::uuid",
                    commandTimeout: 0, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition("update forms.field_indexes set status = 'ready', updated_at = now() where form_id = @formId and field_key = @key",
                    new { formId, key }, cancellationToken: ct));
                log.LogInformation("index {Index} ready for form {Form} field {Field}", name, formId, key);
            }
            catch (Exception e) when (e is Npgsql.PostgresException or Npgsql.NpgsqlException)
            {
                failed++;
                log.LogWarning(e, "index {Index} for form {Form} field {Field} failed", name, formId, key);
                await c.ExecuteAsync(new CommandDefinition("update forms.field_indexes set status = 'failed', error = @error, updated_at = now() where form_id = @formId and field_key = @key",
                    new { formId, key, error = e.Message }, cancellationToken: ct));
            }
        }
        return failed > 0 && job.Attempt < job.MaxAttempts ? JobOutcome.Retry($"{failed} index(es) failed", TimeSpan.FromMinutes(5)) : JobOutcome.Done();
    }
}
