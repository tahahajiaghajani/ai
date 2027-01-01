using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// "503 db_unavailable" with Retry-After tells a client the database is busy and the same request may work shortly. A
/// request the database refuses for what it carries fails again on every try: it is a 4xx (the input) or a 500 (a fault
/// of the server), never 503.
/// </summary>
public class DbErrorMappingTests(TestApp app) : IClassFixture<TestApp>
{
    private static int Status(Exception e) => ErrorHandling.Map(e).Item1;
    private static string Code(Exception e) => ErrorHandling.Map(e).Item2;

    [DbFact]
    public async Task AnInputTheDatabaseRejectsIsNotAnswered503WithRetryAfter()
    {
        await app.CreateUser("ra_admin", admin: true);
        var admin = await app.Login("ra_admin");
        var r = await admin.PostAsJsonAsync("/api/workspaces", new { key = "rawsnul", name = "فضای\u0000نام" });
        var body = await r.Content.ReadAsStringAsync();
        // the forms API: a record whose text field holds the same character
        var ws = await FormsKit.Workspace(admin, "rawsrec");
        var form = await FormsKit.Form(admin, ws, "ranul", """{"components":[{"type":"text","key":"customer","label":"مشتری"}]}""");
        var rec = await FormsKit.TryCreate(admin, form, new { customer = "مشتری\u0000" });
        var recBody = await rec.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.BadRequest && r.Headers.RetryAfter is null
                    && rec.StatusCode == HttpStatusCode.BadRequest && rec.Headers.RetryAfter is null,
            $"workspace: {(int)r.StatusCode} Retry-After: {r.Headers.RetryAfter} {body}\nrecord: {(int)rec.StatusCode} Retry-After: {rec.Headers.RetryAfter} {recBody}");
        Assert.Equal("bad_value", JsonNode.Parse(body)!["code"]!.GetValue<string>());
        // nothing was stored, and the server still answers
        Assert.Equal(0L, await app.Database.Db.Scalar<long>("select count(*) from core.workspaces where key = 'rawsnul'"));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/auth/me")).StatusCode);
    }

    [DbFact]
    public async Task DeterministicDatabaseErrorsAreInputErrorsOrServerFaults()
    {
        var db = app.Database.Db;
        // what the database says about such values: data exceptions (class 22)
        var nul = await Assert.ThrowsAsync<PostgresException>(() => db.Scalar<string>("select @v::text", new { v = "a\u0000b" }));
        var json = await Assert.ThrowsAsync<PostgresException>(() => db.Scalar<string>("select @v::jsonb::text", new { v = new Jsonb(new JsonObject { ["customer"] = "a\u0000b" }) }));
        var cast = await Assert.ThrowsAsync<PostgresException>(() => db.Scalar<Guid>("select 'not-a-uuid'::uuid"));
        var zero = await Assert.ThrowsAsync<PostgresException>(() => db.Scalar<int>("select 1 / 0"));
        foreach (var e in new[] { nul, json, cast, zero })
        {
            Assert.Equal(400, Status(e));
            Assert.Equal("bad_value", Code(e));
            Assert.False(DbErrors.Transient(e), e.SqlState);
        }
        // a rule of the data (an org unit moved under its own subtree is refused by a trigger with 23514)
        var check = await Assert.ThrowsAsync<PostgresException>(() => db.Exec("""
            do $$ begin raise exception 'org unit cannot move under its own subtree' using errcode = '23514'; end $$
            """));
        Assert.Equal((409, "constraint"), (Status(check), Code(check)));
        var notNull = await Assert.ThrowsAsync<PostgresException>(() => db.Exec("insert into core.settings (key, value) values (null, '{}'::jsonb)"));
        Assert.Equal("23502", notNull.SqlState);
        Assert.Equal(409, Status(notNull));
        // a fault of a statement (a table that does not exist): 500, logged with its stack
        var missing = await Assert.ThrowsAsync<PostgresException>(() => db.Scalar<int>("select count(*) from core.no_such_table"));
        Assert.Equal((500, "server_error"), (Status(missing), Code(missing)));
        // the earlier answers stay as they were
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => db.Exec("""
            do $$ begin raise exception 'duplicate' using errcode = '23505'; end $$
            """));
        Assert.Equal((409, "duplicate"), (Status(duplicate), Code(duplicate)));
        // a database that takes no writes (its disk is nearly full): it says so, and trying again soon helps nobody
        var readOnly = await Assert.ThrowsAsync<PostgresException>(() => db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("set transaction read only"));
            await c.ExecuteAsync(tx.Cmd("insert into core.settings (key, value) values ('test.readonly', '{}'::jsonb)"));
        }));
        Assert.Equal((503, "db_readonly"), (Status(readOnly), Code(readOnly)));
        Assert.False(DbErrors.Transient(readOnly));
        var timeout = await Assert.ThrowsAsync<PostgresException>(() => db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("set local statement_timeout = 50"));
            await c.ExecuteAsync(tx.Cmd("select pg_sleep(1)"));
        }));
        Assert.Equal((503, "db_timeout"), (Status(timeout), Code(timeout)));
    }

    [DbFact]
    public async Task ABusyOrUnreachableDatabaseIsAnswered503()
    {
        // no pooled connection free in time: a pool of one whose wait is a second (its connection opened beforehand,
        // however long that takes: only the wait for a second connection must fail), its one connection held here
        await using var tiny = await SmallPool.Of(app.Database.ConnectionString, 1, 1);
        await using var held = await tiny.OpenAsync();
        var exhausted = await Assert.ThrowsAnyAsync<NpgsqlException>(() => tiny.Scalar<int>("select 1"));
        Assert.Equal((503, "db_unavailable"), (Status(exhausted), Code(exhausted)));
        // nobody listens where the database should be
        await using var nowhere = new Db(new NpgsqlConnectionStringBuilder(app.Database.ConnectionString) { Host = "127.0.0.1", Port = 1, Timeout = 2 }.ConnectionString);
        var refused = await Assert.ThrowsAnyAsync<NpgsqlException>(() => nowhere.Scalar<int>("select 1"));
        Assert.Equal((503, "db_unavailable"), (Status(refused), Code(refused)));
        // the server is shutting down, or has no connection slot left
        foreach (var state in new[] { "57P01", "57P03", "53300", "08006" })
            Assert.Equal((503, "db_unavailable"), (Status(new PostgresException("busy", "FATAL", "FATAL", state)), Code(new PostgresException("busy", "FATAL", "FATAL", state))));
    }
}
