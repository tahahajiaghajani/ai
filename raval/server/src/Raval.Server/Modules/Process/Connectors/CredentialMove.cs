using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Security;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Connectors;

/// <summary>
/// The one-time move of credentials typed into stored models (drafts and every published version) into named connections,
/// run at start-up until it has gone through every stored model once (then recorded in core.settings, <see cref="DoneKey"/>;
/// without the master key it waits for one): for each HTTP or SOAP task with a credential (<see cref="InlineSecrets"/>), a
/// connection for the task's scheme, host and port holds it (one per distinct set of credentials, found again by its
/// fingerprint), the literal becomes a <c>{{secret.name}}</c> placeholder (a URL's user name and password become the
/// connection's basic authentication; a JSON number is read back as one, <c>{{toNumber(secret.name)}}</c>) and the task
/// names the connection; the XML and the parsed model are rewritten together, so running cases call through the
/// connection from then on, sending what they sent before. A literal written inside a placeholder (<c>{{'eyJ…'}}</c>) moves
/// the same way. Models of deleted processes only lose the literals. A task whose host comes from the case's variables
/// cannot be bound to a connection, and a credential a placeholder computes from the case's values (<c>{{'Bearer ' + t}}</c>)
/// is not known before the case runs: such a task is left as it is, logged and audited
/// (<c>process.connection_move_skipped</c>), and the linter refuses it at the next save.
/// The new connections are usable only by system administrators until an integration administrator grants their use.
/// </summary>
public sealed partial class CredentialMove(Db db, Securables securables, AuditService audit, ModelCache models, ExpressionEngine expressions, IServiceProvider services, ILogger<CredentialMove> log)
{
    private AuditService Audit => audit;
    private Securables Secure => securables;
    private ExpressionEngine Expressions => expressions;
    private ILogger Log => log;

    /// <summary>A cheap filter of rows that may hold a credential (the parser decides): every name <see cref="InlineSecrets"/>
    /// reads as a credential's, a user name in a URL, and placeholders (a name may be written by one).</summary>
    private const string Candidates = @"(auth|token|secret|pass|pwd|key|credential|cookie|session|signature|pin|://[^/""@\s]*@|\{\{)";

    public sealed class Result
    {
        public int Drafts { get; set; }
        public int Versions { get; set; }
        public List<string> Connections { get; } = [];
        public List<string> Skipped { get; } = [];
    }

    /// <summary>The core.settings row (no settings section reads it) that records the move as done.</summary>
    public const string DoneKey = "bpm.credential-move";

    public async Task<Result> Run(CancellationToken ct)
    {
        var result = new Result();
        if (await db.Scalar<bool>("select exists(select 1 from core.settings where key = @DoneKey)", new { DoneKey }, ct)) return result;
        var processes = (await db.Query<(Guid Id, string Key, Guid WorkspaceId, bool Deleted)>("""
            select p.id, p.key, p.workspace_id, p.deleted_at is not null from bpm.processes p
            where p.draft_xml ~* @re or exists(select 1 from bpm.process_versions v where v.process_id = p.id and v.bpmn_xml ~* @re)
            order by p.created_at
            """, new { re = Candidates }, ct)).ToList();
        var protector = services.GetService<SecretProtector>();
        if (processes.Count > 0 && protector is null)
        {
            log.LogWarning("connector credentials in process models are not moved: security.masterKey is not set");
            return result;
        }
        foreach (var p in processes)
        {
            var forgotten = new List<Guid>();
            await db.Tx(async (c, tx) =>
            {
                // one start-up at a time (several servers on one database)
                await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtext('raval:bpm:credential-move'))", null, ct));
                await c.ExecuteAsync(tx.Cmd("select 1 from bpm.processes where id = @id for update", new { id = p.Id }, ct));
                var mover = new Mover(this, c, tx, p.Id, p.Key, p.WorkspaceId, p.Deleted, protector!, result, ct);
                var draft = await c.ExecuteScalarAsync<string?>(tx.Cmd("select draft_xml from bpm.processes where id = @id", new { id = p.Id }, ct));
                if (draft is not null && await mover.Rewrite(draft, "draft") is { } newDraft)
                {
                    await c.ExecuteAsync(tx.Cmd("update bpm.processes set draft_xml = @newDraft where id = @id", new { id = p.Id, newDraft }, ct));
                    result.Drafts++;
                }
                foreach (var v in await c.QueryAsync<(Guid Id, int Version, string Xml)>(tx.Cmd("select id, version, bpmn_xml from bpm.process_versions where process_id = @id order by version", new { id = p.Id }, ct)))
                {
                    if (await mover.Rewrite(v.Xml, $"v{v.Version}") is not { } xml) continue;
                    var model = BpmnParser.Parse(xml).Model ?? throw new InvalidOperationException($"version {v.Version} of {p.Key} does not parse after the move");
                    await c.ExecuteAsync(tx.Cmd("update bpm.process_versions set bpmn_xml = @xml, model = @model where id = @vid",
                        new { vid = v.Id, xml, model = new Jsonb(model.ToJson()) }, ct));
                    forgotten.Add(v.Id);
                    result.Versions++;
                }
            }, ct);
            foreach (var id in forgotten) models.Forget(id);
        }
        if (result.Drafts + result.Versions > 0)
            log.LogInformation("moved connector credentials of {Drafts} drafts and {Versions} published versions into connections {Connections}",
                result.Drafts, result.Versions, string.Join(", ", result.Connections.Distinct()));
        // every stored model went through it once: later starts skip it (models are never stored with a credential again)
        await db.Exec("""
            insert into core.settings (key, value) values (@DoneKey, jsonb_build_object('at', now(), 'drafts', @drafts, 'versions', @versions, 'connections', @connections, 'skipped', @skipped))
            on conflict (key) do nothing
            """, new { DoneKey, drafts = result.Drafts, versions = result.Versions, connections = result.Connections.Distinct().Count(), skipped = result.Skipped.Count }, ct);
        return result;
    }

    [GeneratedRegex(@"^(?<scheme>https?)://(?:[^/?#@]*@)?(?<authority>[^/?#]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Origin();

    /// <summary>Moves the credentials of one process's models (in its transaction).</summary>
    private sealed class Mover(CredentialMove owner, NpgsqlConnection c, NpgsqlTransaction tx, Guid processId, string processKey, Guid workspaceId, bool deleted,
        SecretProtector protector, Result result, CancellationToken ct)
    {
        /// <summary>The XML with its credentials moved; null when nothing changed.</summary>
        public async Task<string?> Rewrite(string xml, string where)
        {
            XDocument doc;
            try { doc = BpmnParser.Load(xml); }
            catch (XmlException) { return null; }
            var changed = false;
            foreach (var el in doc.Descendants(BpmnParser.Raval + "config").ToList())
            {
                JsonObject? cfg;
                try { cfg = JsonNode.Parse(el.Value) as JsonObject; }
                catch (System.Text.Json.JsonException) { continue; }
                if (cfg?["connector"] is not JsonObject con || InlineSecrets.Find(con, owner.Expressions) is not { Count: > 0 } found) continue;
                var nodeId = (string?)el.Parent?.Parent?.Attribute("id") ?? "?";
                if (!await Move(con, found, nodeId, where)) continue;
                el.Value = cfg.ToJsonString(ProcessModel.JsonOptions);
                changed = true;
            }
            if (!changed) return null;
            return (doc.Declaration is { } d ? d + "\n" : "") + doc.Root!.ToString();
        }

        private async Task<bool> Move(JsonObject con, List<InlineSecrets.Finding> found, string nodeId, string where)
        {
            var url = con["url"].S() ?? "";
            var prefix = InlineSecrets.StaticPrefix(url);
            var origin = Origin().Match(prefix);
            // the host is fixed when the authority ends before the first placeholder (or there is none)
            var hostFixed = origin.Success && origin.Groups["authority"].Length > 0 && (prefix.Length > origin.Length || prefix.Length == url.Length)
                && Uri.TryCreate($"{origin.Groups["scheme"].Value}://{origin.Groups["authority"].Value}", UriKind.Absolute, out _);
            // a credential computed from the case's values is not known now: the task cannot call through a connection as it did
            var computed = found.Any(f => f.Literal is null);
            if (!deleted && (!hostFixed || computed || con["connection"] is not null))
            {
                var reason = !hostFixed ? "host_from_variables" : computed ? "computed_credential" : "has_connection";
                result.Skipped.Add($"{processKey}/{where}/{nodeId}");
                owner.Log.LogWarning("credentials of task {Node} in {Process} ({Where}) were not moved: {Reason}", nodeId, processKey, where, reason);
                // reported once, however often the move runs (again on a database restored from before it, say)
                var reported = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                    select exists(select 1 from core.audit_log where object_type = 'process' and object_id = @oid and action = 'process.connection_move_skipped'
                                  and details->>'node' = @nodeId and details->>'model' = @where)
                    """, new { oid = processId.ToString(), nodeId, where }, ct));
                if (!reported)
                    await owner.Audit.Write(UserContext.System(), "process.connection_move_skipped", "process", processId.ToString(),
                        new { key = processKey, node = nodeId, model = where, reason }, workspaceId, tx, ct);
                return false;
            }
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            string? user = null, password = null;
            InlineSecrets.Move(con, f =>
            {
                var literal = f.Literal!; // a computed one is left (only in a deleted process's model, which keeps it)
                if (f.Where == "userinfo")
                {
                    var i = literal.IndexOf(':');
                    (user, password) = i < 0 ? (literal, "") : (literal[..i], literal[(i + 1)..]);
                    return "";
                }
                var name = InlineSecrets.SecretName(f.Name);
                for (var n = 2; values.TryGetValue(name, out var existing) && existing != literal; n++) name = $"{InlineSecrets.SecretName(f.Name)}_{n}";
                values[name] = literal;
                return InlineSecrets.Placeholder(name, f.Number);
            }, owner.Expressions);
            if (deleted) return true; // a deleted process's models only lose the literals
            var baseUrl = new Uri($"{origin.Groups["scheme"].Value.ToLowerInvariant()}://{origin.Groups["authority"].Value}").GetLeftPart(UriPartial.Authority);
            con["connection"] = await Connection(baseUrl, user, password, values);
            return true;
        }

        /// <summary>The connection that holds these credentials for this destination: found by its fingerprint or made now.</summary>
        private async Task<string> Connection(string baseUrl, string? user, string? password, SortedDictionary<string, string> values)
        {
            var material = new StringBuilder(baseUrl).Append('\n').Append(user).Append(':').Append(password);
            foreach (var (k, v) in values) material.Append('\n').Append(k).Append('=').Append(v);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString())));
            var existing = await c.ExecuteScalarAsync<string?>(tx.Cmd("select name from bpm.connections where fingerprint = @fingerprint and deleted_at is null", new { fingerprint }, ct));
            if (existing is not null) return existing;
            var host = new Uri(baseUrl).Host;
            var stem = Regex.Replace(host.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (stem.Length == 0 || !char.IsAsciiLetterLower(stem[0])) stem = "h-" + stem;
            stem = stem.Length > 50 ? stem[..50].TrimEnd('-') : stem;
            var name = stem;
            for (var n = 2; await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from bpm.connections where name = @name and deleted_at is null)", new { name }, ct)); n++)
                name = $"{stem}-{n}";
            var secrets = new JsonObject();
            if (user is not null) secrets["password"] = protector.Protect(password ?? "");
            if (values.Count > 0) secrets["values"] = new JsonObject(values.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)protector.Protect(kv.Value))));
            var id = Guid.CreateVersion7();
            var title = $"{host} (منتقل‌شده از مدل‌ها)";
            var sid = await owner.Secure.Create(tx, "connection", WellKnown.SystemSecurable, title, null, null, ct: ct);
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = @sid where id = @sid", new { sid }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.connections (id, securable_id, name, title, description, base_url, auth_type, username, secrets, fingerprint)
                values (@id, @sid, @name, @title, @description, @baseUrl, @authType, @user, @secrets, @fingerprint)
                """, new
            {
                id, sid, name, title, baseUrl, user, fingerprint, secrets = new Jsonb(secrets), authType = user is null ? "none" : "basic",
                description = "اعتبارنامه‌هایی که پیش‌تر در مدل فرایندها نوشته شده بود به این اتصال منتقل شد؛ استفاده از آن را به طراحان بسپارید.",
            }, ct));
            await owner.Audit.Write(UserContext.System(), "process.connection_moved", "connection", id.ToString(),
                new { name, baseUrl, basic = user is not null, values = values.Keys.ToArray(), process = processKey }, workspaceId, tx, ct);
            result.Connections.Add(name);
            return name;
        }
    }
}

/// <summary>Runs <see cref="CredentialMove"/> once the database is migrated (a failure is logged; it runs again at the next start).</summary>
public sealed class CredentialMoveAtStart(CredentialMove move, ILogger<CredentialMoveAtStart> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        try { await move.Run(ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "moving connector credentials of process models into connections failed; it is tried again at the next start");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
