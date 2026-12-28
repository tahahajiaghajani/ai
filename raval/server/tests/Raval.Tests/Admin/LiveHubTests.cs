using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Raval.App;
using Raval.Core.Realtime;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The live hub pushes what the API would show, for as long as the credential that opened a connection would still get
/// in: signing out, a revoked session or token, a disabled person, a revocation another server wrote and what ends with
/// time end the connection. An API token reaches the hub only with the "live" scope.
/// </summary>
public class LiveHubTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>A live connection over WebSockets, the SignalR handshake done; <see cref="Ended"/> completes when the server
    /// ends it.</summary>
    private sealed class Live(WebSocket socket) : IAsyncDisposable
    {
        public Task Ended { get; } = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            try
            {
                while (socket.State == WebSocketState.Open)
                    if ((await socket.ReceiveAsync(buffer, CancellationToken.None)).MessageType == WebSocketMessageType.Close) return;
            }
            catch (Exception) { /* the connection was cut */ }
        });

        public async Task<bool> EndsWithin(TimeSpan time) => await Task.WhenAny(Ended, Task.Delay(time)) == Ended;

        public ValueTask DisposeAsync()
        {
            socket.Abort();
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<string> SignIn(string username)
    {
        var r = await app.Client().PostAsJsonAsync("/api/auth/login", new { username, password = "Test-Pass-12345" });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var set = r.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(AppInfo.SessionCookie + "=", StringComparison.Ordinal));
        return set[..set.IndexOf(';')];
    }

    private HttpClient WithCookie(string cookie)
    {
        var c = app.Client();
        c.DefaultRequestHeaders.Add("Cookie", cookie);
        return c;
    }

    private static async Task<(int Status, string Code, string? Token)> Negotiate(HttpClient c)
    {
        using var r = await c.PostAsync("/hubs/live/negotiate?negotiateVersion=1", null);
        var text = await r.Content.ReadAsStringAsync();
        var body = text.Length == 0 ? null : JsonNode.Parse(text);
        return ((int)r.StatusCode, r.IsSuccessStatusCode ? "" : body?["code"]?.GetValue<string>() ?? "", body?["connectionToken"]?.GetValue<string>());
    }

    /// <summary>Opens a connection as <paramref name="http"/> does (its cookie or token sent with the WebSocket too) and
    /// waits until the hub knows it.</summary>
    private async Task<Live> Connect(HttpClient http, string? cookie = null, string? token = null)
    {
        var (status, code, connectionToken) = await Negotiate(http);
        Assert.True(status == 200, $"negotiate {status} {code}");
        var hub = app.Get<LiveConnections>();
        var before = hub.Count;
        var client = app.App.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = r =>
        {
            if (cookie is not null) r.Headers.Cookie = cookie;
            if (token is not null) r.Headers.Authorization = "Bearer " + token;
        };
        var socket = await client.ConnectAsync(new Uri($"ws://localhost/hubs/live?id={Uri.EscapeDataString(connectionToken!)}"), default);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, default);
        var buffer = new byte[1024];
        var handshake = await socket.ReceiveAsync(buffer, default);
        Assert.Equal("{}\u001e", Encoding.UTF8.GetString(buffer, 0, handshake.Count));
        var live = new Live(socket);
        for (var waited = 0; hub.Count <= before && waited < 5000; waited += 20) await Task.Delay(20);
        Assert.True(hub.Count > before, "the hub never knew the connection");
        Assert.False(live.Ended.IsCompleted);
        return live;
    }

    [DbFact]
    public async Task ASessionsConnectionEndsWithTheSession()
    {
        await app.User("lh_admin", admin: true);
        var admin = await app.Login("lh_admin");
        var amir = await app.User("lh_amir");
        var bita = await app.User("lh_bita");
        var first = await SignIn("lh_amir");
        var second = await SignIn("lh_amir");
        var other = await SignIn("lh_bita");
        await using var amirFirst = await Connect(WithCookie(first), cookie: first);
        await using var amirSecond = await Connect(WithCookie(second), cookie: second);
        await using var bitaLive = await Connect(WithCookie(other), cookie: other);

        // signing out ends that session's connection, not the person's other session nor anyone else's
        Assert.Equal(200, await WithCookie(first).Status(HttpMethod.Post, "/api/auth/logout"));
        Assert.True(await amirFirst.EndsWithin(Soon));
        Assert.False(amirSecond.Ended.IsCompleted);
        // a new connection with the ended session is refused like any request
        Assert.Equal(401, (await Negotiate(WithCookie(first))).Status);

        // the administrator ends the person's sessions
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/users/{amir}/revoke-sessions"));
        Assert.True(await amirSecond.EndsWithin(Soon));
        Assert.False(bitaLive.Ended.IsCompleted);

        // another server disables the person (a statement on the shared database, announced to this one)
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @bita", new { bita });
        Assert.True(await bitaLive.EndsWithin(Soon));
        await app.Db.Exec("update iam.users set status = 'active' where id = @bita", new { bita });

        // … or revokes a session
        var again = await SignIn("lh_bita");
        await using var bitaAgain = await Connect(WithCookie(again), cookie: again);
        await app.Db.Exec("update iam.sessions set revoked_at = now() where user_id = @bita and revoked_at is null", new { bita });
        Assert.True(await bitaAgain.EndsWithin(Soon));
        Assert.Equal(0, app.Get<LiveConnections>().Count);
    }

    [DbFact]
    public async Task WhatEndsWithTimeEndsTheConnectionAtTheNextCheck()
    {
        var cyrus = await app.User("lh_cyrus");
        var dara = await app.User("lh_dara");
        var c = await SignIn("lh_cyrus");
        var d = await SignIn("lh_dara");
        await using var cyrusLive = await Connect(WithCookie(c), cookie: c);
        await using var daraLive = await Connect(WithCookie(d), cookie: d);
        // the session's end comes (nothing announces it), and the other one is left idle past the policy
        await app.Db.Exec("update iam.sessions set expires_at = now() - interval '1 second' where user_id = @cyrus", new { cyrus });
        await app.Db.Exec("update iam.sessions set last_seen_at = now() - interval '1 day' where user_id = @dara", new { dara });
        Assert.False(await cyrusLive.EndsWithin(TimeSpan.FromMilliseconds(300)));
        await app.Get<LiveConnections>().CheckAll();
        Assert.True(await cyrusLive.EndsWithin(Soon));
        Assert.True(await daraLive.EndsWithin(Soon));
    }

    /// <summary>Changes made together — many people in one transaction (an import, a directory sync), many sessions revoked
    /// by another server — are checked together once they commit, not one check each, and a change rolled back is not
    /// checked at all.</summary>
    [DbFact]
    public async Task ChangesMadeTogetherAreCheckedTogetherOnceCommitted()
    {
        var hub = app.Get<LiveConnections>();
        var sessions = app.Get<Raval.Core.Auth.SessionStore>();
        var db = app.Get<Raval.Core.Data.Db>();
        var people = new List<(Guid Id, Live Live)>();
        try
        {
            for (var i = 0; i < 30; i++)
            {
                var id = await app.User($"lh_many{i}");
                var cookie = AppInfo.SessionCookie + "=" + await sessions.Create(id, mfaPassed: true, "127.0.0.1", "tests");
                people.Add((id, await Connect(WithCookie(cookie), cookie: cookie)));
            }
            var ids = people.Select(p => p.Id).ToArray();
            async Task<int> Settled()
            {
                // what was announced so far is checked
                await Task.Delay(LiveConnections.Gather * 4);
                return hub.GatheredChecks;
            }

            // thirty people changed in one long transaction: nothing is checked before it commits, then one check
            var before = await Settled();
            await db.Tx(async (c, tx) =>
            {
                foreach (var id in ids) sessions.Forget(id);
                await Task.Delay(LiveConnections.Gather * 3);
                Assert.Equal(before, hub.GatheredChecks);
                return 0;
            });
            Assert.Equal(before + 1, await Settled());
            Assert.All(people, p => Assert.False(p.Live.Ended.IsCompleted));

            // … rolled back: nothing to check
            before = hub.GatheredChecks;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.Tx<int>((c, tx) =>
            {
                foreach (var id in ids) sessions.Forget(id);
                throw new InvalidOperationException("rolled back");
            }));
            Assert.Equal(before, await Settled());

            // another server revokes their sessions (thirty notices): every connection ends, in a check or two
            before = hub.GatheredChecks;
            await app.Db.Exec("update iam.sessions set revoked_at = now() where user_id = any(@ids) and revoked_at is null", new { ids });
            foreach (var p in people) Assert.True(await p.Live.EndsWithin(Soon));
            Assert.InRange(await Settled() - before, 1, 3);
        }
        finally
        {
            foreach (var p in people) await p.Live.DisposeAsync();
        }
    }

    [DbFact]
    public async Task ATokenReachesTheHubOnlyWithTheLiveScopeAndUntilItIsRevoked()
    {
        await app.User("lh_sys", admin: true);
        var sys = await app.Login("lh_sys");
        var svc = await app.User("lh_svc");
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @svc", new { svc });
        async Task<(string Id, string Token)> Token(params string[] scopes)
        {
            var r = await sys.PostJson("/api/admin/api-tokens", new { name = "lh-" + string.Join("-", scopes), userId = svc, scopes });
            return (r.Str("id"), r.Str("token"));
        }

        async Task<(int Status, string Code)> Answer(string token)
        {
            var (status, code, _) = await Negotiate(app.TokenClient(token));
            return (status, code);
        }

        // the reported way: a token for processes heard the hub as well
        Assert.Equal((403, "token_scope"), await Answer((await Token("processes")).Token));
        Assert.Equal((403, "token_scope"), await Answer((await Token("read", "forms")).Token));
        // read-only everything hears it (the hub only pushes; its negotiation is a POST)
        Assert.Equal((200, ""), await Answer((await Token("read")).Token));

        var live = await Token("live", "processes");
        await using var tokenLive = await Connect(app.TokenClient(live.Token), token: live.Token);
        var rotated = await Token("live");
        await using var rotatedLive = await Connect(app.TokenClient(rotated.Token), token: rotated.Token);

        Assert.Equal(200, await sys.Status(HttpMethod.Delete, $"/api/admin/api-tokens/{live.Id}"));
        Assert.True(await tokenLive.EndsWithin(Soon));
        Assert.False(rotatedLive.Ended.IsCompleted);
        // a new secret replaces the old one at once
        var fresh = (await sys.PostJson($"/api/admin/api-tokens/{rotated.Id}/rotate", new { })).Str("token");
        Assert.True(await rotatedLive.EndsWithin(Soon));
        await using var freshLive = await Connect(app.TokenClient(fresh), token: fresh);
        Assert.False(freshLive.Ended.IsCompleted);
    }
}
