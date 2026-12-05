using System.Text.Json.Nodes;
using Raval.Modules.Bpm.Model;

namespace Raval.Tests.Bpm;

/// <summary>What counts as a credential typed into a connector, how the move takes it out, and where a connection's calls may go.</summary>
public class InlineSecretsTests
{
    private static JsonObject Http(string url, Dictionary<string, string>? headers = null, string? body = null, string type = "http", string? envelope = null)
    {
        var c = new JsonObject { ["type"] = type, ["url"] = url };
        if (headers is not null) c["headers"] = new JsonObject(headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)h.Value)));
        if (body is not null) c["body"] = body;
        if (envelope is not null) c["envelope"] = envelope;
        return c;
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("Password", true)]
    [InlineData("user_pwd", true)]
    [InlineData("access-token", true)]
    [InlineData("apiKey", true)]
    [InlineData("api_key", true)]
    [InlineData("ClientSecret", true)]
    [InlineData("cardPin", true)]
    [InlineData("privateKey", true)]
    [InlineData("key", false)]
    [InlineData("bypass", false)]
    [InlineData("spinner", false)]
    [InlineData("tokenType", false)]
    [InlineData("nationalCode", false)]
    public void ValueNamesThatHoldCredentials(string name, bool credential) => Assert.Equal(credential, InlineSecrets.IsCredentialValueName(name));

    [Fact]
    public void FindsCredentialsTypedIntoEveryPartOfARequest()
    {
        var found = InlineSecrets.Find(Http("https://svc:p%40ss@esb.bank.local/api?apikey=QW5k&x={{a}}&token={{t}}",
            new() { ["Authorization"] = "Bearer eyJhbGciOi", ["X-Api-Key"] = "k-1", ["X-Channel"] = "raval", ["Cookie"] = "JSESSIONID=A1B2C3" },
            body: """{"user":"u1","password":"p\"w","pin":{{pin}}}"""));
        Assert.Equal(
            [("header", "Authorization", "eyJhbGciOi"), ("header", "X-Api-Key", "k-1"), ("header", "Cookie", "JSESSIONID=A1B2C3"), ("userinfo", "userinfo", "svc:p@ss"),
             ("query", "apikey", "QW5k"), ("body", "password", "p\"w")],
            found.Select(f => (f.Where, f.Name, f.Literal)).ToArray());

        // base64 padding is not the «name=» of a value that comes from the case
        Assert.Equal("ZXNidXNlcjpTM2NyM3Q=", Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/x", new() { ["Authorization"] = "Basic ZXNidXNlcjpTM2NyM3Q=" }))).Literal);
        Assert.Equal("c2Vj=", Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/x", new() { ["X-Api-Key"] = "c2Vj=" }))).Literal);

        var soap = InlineSecrets.Find(Http("https://esb.bank.local/ws", type: "soap",
            envelope: """<s:Envelope><s:Header><wsse:UsernameToken><wsse:Username>svc</wsse:Username><wsse:Password Type="PasswordText">a&amp;b</wsse:Password></wsse:UsernameToken></s:Header></s:Envelope>"""));
        Assert.Equal(("envelope", "Password", "a&b"), Assert.Single(soap.Select(f => (f.Where, f.Name, f.Literal))));
    }

    [Fact]
    public void ValuesThatComeFromTheCaseOrTheConnectionAreNotCredentialsInTheModel()
    {
        Assert.Empty(InlineSecrets.Find(Http("https://esb.bank.local/api?token={{token}}&pin={{secret.pin}}",
            new() { ["Authorization"] = "Bearer {{loginToken}}", ["X-Api-Key"] = "{{secret.apiKey}}", ["Cookie"] = "sid={{sid}}; lang={{lang}}", ["Accept"] = "application/json" },
            body: """{"password":{{secret.password}},"code":"{{code}}"}""")));
        // connectors that do not call out are not looked at
        Assert.Empty(InlineSecrets.Find(new JsonObject { ["type"] = "email", ["headers"] = new JsonObject { ["Authorization"] = "Basic abc" } }));
    }

    [Fact]
    public void TheMoveLeavesPlaceholdersAndTakesTheUserOutOfTheUrl()
    {
        var c = Http("https://svc:p%40ss@esb.bank.local/api/x?apikey=QW5k&page={{page}}",
            new() { ["Authorization"] = "Basic ZXNi", ["X-Channel"] = "raval" }, body: """{"password":"p\"w","code":{{code}}}""");
        var seen = new List<string>();
        var moved = InlineSecrets.Move(c, f =>
        {
            seen.Add(f.Where + ":" + f.Literal);
            return InlineSecrets.Placeholder(InlineSecrets.SecretName(f.Name));
        });
        Assert.Equal(4, moved.Count);
        Assert.Contains("userinfo:svc:p@ss", seen); // the mover sees the URL's user too (it becomes basic authentication)
        Assert.Equal("https://esb.bank.local/api/x?apikey={{secret.apikey}}&page={{page}}", c["url"]!.GetValue<string>());
        Assert.Equal("Basic {{secret.authorization}}", c["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("raval", c["headers"]!["X-Channel"]!.GetValue<string>());
        Assert.Equal("""{"password":{{secret.password}},"code":{{code}}}""", c["body"]!.GetValue<string>());
        Assert.Empty(InlineSecrets.Find(c));
        Assert.Equal(["apikey", "authorization", "password"], InlineSecrets.SecretNames(c).ToArray());
    }

    [Theory]
    [InlineData("customers/12", "https://esb.bank.local/api/customers/12")]
    [InlineData("/customers/12?x=1", "https://esb.bank.local/api/customers/12?x=1")]
    [InlineData("", "https://esb.bank.local/api")]
    [InlineData("?q=1", "https://esb.bank.local/api?q=1")]
    [InlineData("https://esb.bank.local/api/customers", "https://esb.bank.local/api/customers")]
    [InlineData("https://ESB.bank.local:443/api", "https://esb.bank.local/api")]
    [InlineData("https://esb.bank.local/apiv2/x", null)]
    [InlineData("https://esb.bank.local/api/../admin", null)]
    [InlineData("../admin", null)]
    [InlineData("http://esb.bank.local/api/x", null)]
    [InlineData("https://esb.bank.local:8443/api/x", null)]
    [InlineData("https://u:p@esb.bank.local/api/x", null)]
    [InlineData("https://collector.example.net/api/x", null)]
    [InlineData("ftp://esb.bank.local/api/x", null)]
    public void CallsThroughAConnectionStayUnderItsBaseUrl(string url, string? expected) =>
        Assert.Equal(expected, ConnectionUrls.Within(new Uri("https://esb.bank.local/api"), url)?.AbsoluteUri);
}
