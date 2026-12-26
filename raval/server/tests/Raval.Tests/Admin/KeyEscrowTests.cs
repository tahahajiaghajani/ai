using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The master key's escrow file: it opens with its passphrase (typed on any keyboard), with nothing else, and
/// never holds the key in clear.</summary>
public class MasterKeyEscrowTests
{
    /// <summary>The format's floor: the tests derive many keys.</summary>
    private const int Fast = MasterKeyEscrow.MinIterations;

    private static string Escrow(string key, string passphrase, string source = "web") =>
        MasterKeyEscrow.ToText(MasterKeyEscrow.Create(key, passphrase, Guid.CreateVersion7(), source, null, "SRV-APP1", DateTime.UtcNow, Fast));

    [Fact]
    public void AnEscrowOpensWithItsPassphraseAndHoldsTheKeyOnlyEncrypted()
    {
        var key = SecretProtector.NewKey();
        var id = Guid.CreateVersion7();
        var at = new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);
        var file = MasterKeyEscrow.Create(key, "a long passphrase 1403", id, "cli", "vault of branch 12", "SRV-APP1", at, Fast);
        var text = MasterKeyEscrow.ToText(file);
        Assert.DoesNotContain(key, text);
        Assert.DoesNotContain(Convert.ToHexString(Convert.FromBase64String(key)), text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MasterKeyEscrow.Format, file["format"]!.GetValue<string>());
        Assert.Equal(MasterKeyEscrow.KeyIdOf(key), file["keyId"]!.GetValue<string>());

        var opened = MasterKeyEscrow.Open(text, "a long passphrase 1403");
        Assert.Equal(key, opened.MasterKey);
        Assert.Equal(MasterKeyEscrow.KeyIdOf(key), opened.KeyId);
        Assert.Equal(id, opened.Id);
        Assert.Equal("cli", opened.Source);
        Assert.Equal(at, opened.CreatedUtc);
        Assert.Equal("SRV-APP1", opened.Machine);
        Assert.Equal("vault of branch 12", opened.Note);
    }

    [Fact]
    public void AKeyIsNamedByAnIdThatDoesNotRevealIt()
    {
        var key = SecretProtector.NewKey();
        var id = MasterKeyEscrow.KeyIdOf(key)!;
        Assert.Matches("^[0-9a-f]{16}$", id);
        Assert.Equal(id, MasterKeyEscrow.KeyIdOf(" " + key + " "));
        Assert.NotEqual(id, MasterKeyEscrow.KeyIdOf(SecretProtector.NewKey()));
        Assert.DoesNotContain(id, Convert.ToHexString(Convert.FromBase64String(key)), StringComparison.OrdinalIgnoreCase);
        Assert.Null(MasterKeyEscrow.KeyIdOf(null));
        Assert.Null(MasterKeyEscrow.KeyIdOf("not base64!"));
        Assert.Null(MasterKeyEscrow.KeyIdOf(Convert.ToBase64String(new byte[16])));
    }

    [Theory]
    // Persian keheh and yeh with Persian digits, typed with Arabic kaf and yeh and ASCII digits (an Arabic keyboard layout)
    [InlineData("کلید امن بانک ۱۴۰۳", "كليد امن بانك 1403")]
    // the zero-width non-joiner of «می‌خواهم» left out
    [InlineData("می‌خواهم رمز بلند", "میخواهم رمز بلند")]
    // Arabic-Indic digits and an alef maksura for the final yeh
    [InlineData("رمزی ٠١٢٣٤٥٦٧", "رمزى 01234567")]
    // spaces around it and a right-to-left mark copied with it
    [InlineData("passphrase-1234-abcd", "  ‏passphrase-1234-abcd  ")]
    public void APassphraseTypedOnAnotherKeyboardOpensTheFile(string written, string typed)
    {
        var key = SecretProtector.NewKey();
        Assert.Equal(key, MasterKeyEscrow.Open(Escrow(key, written), typed).MasterKey);
    }

    [Fact]
    public void AWrongPassphraseOrAnAlteredFileDoesNotOpenIt()
    {
        var key = SecretProtector.NewKey();
        var text = Escrow(key, "a long passphrase 1403");
        string Code(string file, string passphrase = "a long passphrase 1403") =>
            Assert.Throws<KeyEscrowException>(() => MasterKeyEscrow.Open(file, passphrase)).Code;
        JsonObject Edit(Action<JsonObject> change)
        {
            var o = JsonNode.Parse(text)!.AsObject();
            change(o);
            return o;
        }

        Assert.Equal("bad_passphrase", Code(text, "a long passphrase 1404"));
        Assert.Equal("passphrase_required", Code(text, ""));
        Assert.Equal("not_escrow", Code("{\"hello\": 1}"));
        Assert.Equal("not_escrow", Code("this is not JSON"));
        Assert.Equal("not_escrow", Code(Edit(o => o["format"] = "something-else").ToJsonString()));
        Assert.Equal("unsupported", Code(Edit(o => o["version"] = 2).ToJsonString()));
        // the id and the key's name are bound to the ciphertext
        Assert.Equal("bad_passphrase", Code(Edit(o => o["keyId"] = "0123456789abcdef").ToJsonString()));
        Assert.Equal("bad_passphrase", Code(Edit(o => o["id"] = Guid.CreateVersion7().ToString()).ToJsonString()));
        // a file may neither weaken the derivation nor make the server derive for minutes
        Assert.Equal("damaged", Code(Edit(o => o["kdf"]!["iterations"] = 1000).ToJsonString()));
        Assert.Equal("damaged", Code(Edit(o => o["kdf"]!["iterations"] = 2_000_000_000).ToJsonString()));
        Assert.Equal("damaged", Code(Edit(o => o["cipher"]!["data"] = Convert.ToBase64String(new byte[31])).ToJsonString()));
        Assert.Equal("damaged", Code(Edit(o => o["kdf"]!["algorithm"] = "PBKDF2-HMAC-SHA1").ToJsonString()));
        Assert.Equal("damaged", Code(Edit(o => o.Remove("cipher")).ToJsonString()));
    }

    [Fact]
    public void AShortPassphraseDoesNotProtectAnEscrow()
    {
        // eleven Persian letters (and the joiners, which do not count)
        Assert.Equal("weak_passphrase", MasterKeyEscrow.PassphraseProblem("رمز‌های‌کوتاه")?.Code);
        Assert.Equal("weak_passphrase", MasterKeyEscrow.PassphraseProblem(null)?.Code);
        Assert.Equal("weak_passphrase", MasterKeyEscrow.PassphraseProblem("   short   ")?.Code);
        Assert.Null(MasterKeyEscrow.PassphraseProblem("رمز بانک ملی ۱۴۰۳"));
        Assert.Throws<KeyEscrowException>(() => MasterKeyEscrow.Create(SecretProtector.NewKey(), "short", Guid.CreateVersion7(), "web", null, "m", DateTime.UtcNow, Fast));
    }
}

/// <summary>The «کلید اصلی» tab's API: a system administrator in the browser takes and tests escrows, everything is
/// audited, security officers are told, and the health check warns until the key in use has an escrow.</summary>
public class KeyEscrowApiTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Passphrase = "a long passphrase 1403";

    [DbFact]
    public async Task ASystemAdministratorTakesAndTestsAnEscrowAndTheHealthCheckStopsWarning()
    {
        await app.CreateUser("ke_admin", admin: true, displayName: "مدیر کلید");
        var officer = await app.CreateUser("ke_officer", admin: true);
        var admin = await app.Login("ke_admin");
        var key = app.Options.Security.MasterKey!;
        var keyId = MasterKeyEscrow.KeyIdOf(key)!;
        async Task<JsonNode> Check() =>
            (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().Single(c => c!["key"]!.GetValue<string>() == "key_escrow")!;

        var before = await Check();
        Assert.Equal("warning", before["status"]!.GetValue<string>());
        Assert.Contains("raval key export", before["message"]!.GetValue<string>());
        Assert.Equal(keyId, (await admin.GetJson("/api/admin/key-escrow"))["keyId"]!.GetValue<string>());

        var weak = await admin.PostAsJsonAsync("/api/admin/key-escrow/export", new { passphrase = "too short" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
        Assert.Contains("passphrase", (await weak.Content.ReadAsStringAsync()));

        var exported = await admin.PostAsJsonAsync("/api/admin/key-escrow/export", new { passphrase = Passphrase, note = "vault 2" });
        Assert.Equal("no-store", exported.Headers.CacheControl?.ToString());
        var r = await exported.Json();
        Assert.Equal($"raval-master-key-{keyId}.json", r["fileName"]!.GetValue<string>());
        var file = r["file"]!.ToJsonString();
        Assert.DoesNotContain(key, file);
        var opened = MasterKeyEscrow.Open(file, Passphrase);
        Assert.Equal(key, opened.MasterKey);
        Assert.Equal("web", opened.Source);

        var after = await Check();
        Assert.Equal("ok", after["status"]!.GetValue<string>());
        Assert.Contains("هنوز آزموده نشده", after["message"]!.GetValue<string>());
        var status = await admin.GetJson("/api/admin/key-escrow");
        Assert.True(status["mayHold"]!.GetValue<bool>());
        var item = status["items"]!.AsArray().Single()!;
        Assert.Equal(opened.Id.ToString(), item["id"]!.GetValue<string>());
        Assert.Equal("web", item["source"]!.GetValue<string>());
        Assert.Equal("vault 2", item["note"]!.GetValue<string>());
        Assert.Equal("مدیر کلید", item["createdByName"]!.GetValue<string>());
        Assert.True(item["current"]!.GetValue<bool>());
        Assert.Null(item["verifiedAt"]);

        // testing: a wrong passphrase, a file of another installation's key, then the file itself
        var wrong = await admin.PostAsJsonAsync("/api/admin/key-escrow/verify", new { file, passphrase = "a long passphrase 1404" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Contains("گذرواژه درست نیست", await wrong.Content.ReadAsStringAsync());
        var otherKey = SecretProtector.NewKey();
        var other = MasterKeyEscrow.ToText(MasterKeyEscrow.Create(otherKey, Passphrase, Guid.CreateVersion7(), "cli", null, "OLD-SRV", DateTime.UtcNow, MasterKeyEscrow.MinIterations));
        var foreign = await admin.PostJson("/api/admin/key-escrow/verify", new { file = other, passphrase = Passphrase });
        Assert.False(foreign["current"]!.GetValue<bool>());
        Assert.Equal(MasterKeyEscrow.KeyIdOf(otherKey), foreign["keyId"]!.GetValue<string>());
        var tested = await admin.PostJson("/api/admin/key-escrow/verify", new { file, passphrase = Passphrase });
        Assert.True(tested["current"]!.GetValue<bool>());
        Assert.Equal(opened.Id.ToString(), tested["escrowId"]!.GetValue<string>());
        Assert.Contains("آزموده در", (await Check())["message"]!.GetValue<string>());

        // a file `raval key export` wrote while the database could not be reached is recorded when it is tested
        var offline = MasterKeyEscrow.ToText(MasterKeyEscrow.Create(key, Passphrase, Guid.CreateVersion7(), "cli", "offline", "SRV-APP2", DateTime.UtcNow,
            MasterKeyEscrow.MinIterations));
        await admin.PostJson("/api/admin/key-escrow/verify", new { file = offline, passphrase = Passphrase });
        var items = (await admin.GetJson("/api/admin/key-escrow"))["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        var cli = items.Single(i => i!["source"]!.GetValue<string>() == "cli")!;
        Assert.Equal("SRV-APP2", cli["machine"]!.GetValue<string>());
        Assert.Equal("مدیر کلید", cli["verifiedByName"]!.GetValue<string>());
        Assert.NotNull(items.Single(i => i!["source"]!.GetValue<string>() == "web")!["verifiedAt"]);

        await using var c = await app.Database.Db.OpenAsync();
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'system.key_exported' and object_id = @keyId", new { keyId }));
        Assert.Equal(3, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'system.key_escrow_verified'"));
        Assert.Equal(1, await c.ExecuteScalarAsync<long>(
            "select count(*) from core.audit_log where action = 'system.key_escrow_verified' and object_id = @id and details->>'current' = 'false'",
            new { id = MasterKeyEscrow.KeyIdOf(otherKey) }));
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from core.notifications where user_id = @officer and kind = 'system.key_exported'", new { officer }));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from core.key_escrows where key_id <> @keyId", new { keyId }));
    }

    [DbFact]
    public async Task OnlyASystemAdministratorInTheBrowserTakesOrTestsAnEscrowAndRefusalsAreAudited()
    {
        await app.CreateUser("ke_plain");
        var plain = await app.Login("ke_plain");
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync("/api/admin/key-escrow")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync("/api/admin/key-escrow/export", new { passphrase = Passphrase })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync("/api/admin/key-escrow/verify", new { file = "{}", passphrase = Passphrase })).StatusCode);

        // a system administrator's API token (a service account's: no one else holds a token) may read the status but not
        // carry the key away
        var tokenAdmin = await app.CreateUser("ke_token_admin", admin: true);
        var token = "rv_" + Tokens.New();
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update iam.users set is_service = true where id = @tokenAdmin", new { tokenAdmin });
            await c.ExecuteAsync("""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at)
                values (gen_random_uuid(), @tokenAdmin, 'integration', @hash, '{admin}', now() + interval '30 days')
                """, new { tokenAdmin, hash = Tokens.Sha256(token) });
        }
        var api = app.Client();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var status = await api.GetJson("/api/admin/key-escrow");
        Assert.False(status["mayHold"]!.GetValue<bool>());
        var refused = await api.PostAsJsonAsync("/api/admin/key-escrow/export", new { passphrase = Passphrase });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("فقط مدیر سامانه", await refused.Content.ReadAsStringAsync());

        await using var db = await app.Database.Db.OpenAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'system.key_exported'"));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from core.audit_log where action = 'system.key_escrow_refused' and actor_id = @tokenAdmin and details->>'action' = 'export'", new { tokenAdmin }));
        Assert.Equal(2, await db.ExecuteScalarAsync<long>(
            "select count(*) from core.audit_log a join iam.users u on u.id = a.actor_id where a.action = 'system.key_escrow_refused' and u.username = 'ke_plain'"));
    }
}
