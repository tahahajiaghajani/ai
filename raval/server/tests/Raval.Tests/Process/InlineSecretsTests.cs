using System.Text.Json.Nodes;
using Raval.Core.Expressions;
using Raval.Modules.Bpm.Connectors;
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
    [InlineData("subscriptionKey", true)]
    [InlineData("client_key", true)]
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
    [InlineData("Authorization", true)]
    [InlineData("X-Api-Key", true)]
    [InlineData("Ocp-Apim-Subscription-Key", true)]
    [InlineData("x-functions-key", true)]
    [InlineData("X-Client-Key", true)]
    [InlineData("Key", true)]
    [InlineData("Idempotency-Key", false)]
    [InlineData("X-Partition-Key", false)]
    [InlineData("Sec-WebSocket-Key", false)]
    [InlineData("X-Channel", false)]
    [InlineData("Accept", false)]
    public void HeadersThatCarryCredentials(string name, bool credential) => Assert.Equal(credential, InlineSecrets.IsCredentialHeader(name));

    [Fact]
    public void GatewayKeysNumericPinsAndCdataAreCredentialsToo()
    {
        foreach (var header in new[] { "Ocp-Apim-Subscription-Key", "x-functions-key", "X-Client-Key" })
            Assert.Equal(("header", header, "4f1c2b9e8d7a6b5c"),
                Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/api", new() { [header] = "4f1c2b9e8d7a6b5c" })).Select(f => (f.Where, f.Name, f.Literal!))));
        // an idempotency key names the request, not a client
        Assert.Empty(InlineSecrets.Find(Http("https://esb.bank.local/api", new() { ["Idempotency-Key"] = "order-{{caseId}}" })));

        // a PIN written as a JSON number; true, false and null are no credential
        var pin = Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/api", body: """{"cardNumber":{{card}},"pin":4321}""")));
        Assert.Equal(("body", "pin", "4321", true), (pin.Where, pin.Name, pin.Literal!, pin.Number));
        Assert.Empty(InlineSecrets.Find(Http("https://esb.bank.local/api", body: """{"pin":null,"token":true,"secret":false}""")));
        // a number the move could not send back exactly is found, but its literal is not taken (the move leaves the task)
        Assert.Null(Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/api", body: """{"pin":12345678901234567890}"""))).Literal);

        // the text of a SOAP element written in CDATA, around a comment, or with character references
        (string, string, string)[] Envelope(string env) =>
            InlineSecrets.Find(Http("https://esb.bank.local/ws", type: "soap", envelope: env)).Select(f => (f.Where, f.Name, f.Literal!)).ToArray();
        Assert.Equal([("envelope", "Password", "S0ap&Pw")], Envelope("<s:Envelope><wsse:Password><![CDATA[S0ap&Pw]]></wsse:Password></s:Envelope>"));
        Assert.Equal([("envelope", "Password", "S0ap-Pw")], Envelope("<wsse:Password><!-- the ESB's -->S0ap-Pw</wsse:Password>"));
        Assert.Equal([("envelope", "Password", "S0ap")], Envelope("<wsse:Password>&#83;0ap</wsse:Password>"));
        Assert.Empty(Envelope("<wsse:Password><![CDATA[{{secret.wsPassword}}]]></wsse:Password><wsse:Password><![CDATA[]]></wsse:Password>"));

        // the move writes the text as the placeholder: CDATA and comments go, the value sent stays the same
        var soap = Http("https://esb.bank.local/ws", type: "soap", envelope: "<s:Envelope><wsse:Password><![CDATA[S0ap&Pw]]><!-- x --></wsse:Password></s:Envelope>");
        var cdata = Assert.Single(InlineSecrets.Move(soap, f => InlineSecrets.Placeholder(InlineSecrets.SecretName(f.Name))));
        Assert.Equal(("envelope", "S0ap&Pw"), (cdata.Where, cdata.Literal!));
        Assert.Equal("<s:Envelope><wsse:Password>{{secret.password}}</wsse:Password></s:Envelope>", soap["envelope"]!.GetValue<string>());
        Assert.Equal("<s:Envelope><wsse:Password>S0ap&amp;Pw</wsse:Password></s:Envelope>",
            Templates.Render(soap["envelope"]!.GetValue<string>(), new Dictionary<string, JsonNode?> { ["secret"] = new JsonObject { ["password"] = "S0ap&Pw" } }, new ExpressionEngine(), TemplateMode.Xml));
    }

    [Fact]
    public void ALiteralWrittenInsideAPlaceholderIsTypedIntoTheModel()
    {
        // what the call sends: the literal itself (a placeholder that is not a variable path is evaluated as JavaScript)
        Assert.Equal("Bearer eyJhbGciOi.s3cr3t", Templates.Render("Bearer {{'eyJhbGciOi.s3cr3t'}}", new Dictionary<string, JsonNode?>(), new ExpressionEngine()));

        (string Where, string Name)[] Found(JsonObject c) => InlineSecrets.Find(c).Select(f => (f.Where, f.Name)).ToArray();
        Assert.Equal([("header", "Authorization")], Found(Http("https://esb.bank.local/api", new() { ["Authorization"] = "Bearer {{'eyJhbGciOi.s3cr3t'}}" })));
        Assert.Equal([("header", "X-Api-Key")], Found(Http("https://esb.bank.local/api", new() { ["X-Api-Key"] = "{{\"k-9f8e7d6c\"}}" })));
        Assert.Equal([("query", "apikey")], Found(Http("https://sms.bank.local/send?to={{mobile}}&apikey={{'QW5kU2VjcmV0'}}")));
        Assert.Equal([("body", "password")], Found(Http("https://esb.bank.local/api/login", body: """{"user":"esbuser","password":{{'Pa55word'}}}""")));
        Assert.Equal([("envelope", "Password")], Found(Http("https://esb.bank.local/ws", type: "soap", envelope: "<s:Envelope><s:Header><wsse:Password>{{'S0ap-Pw'}}</wsse:Password></s:Header></s:Envelope>")));
        Assert.Equal([("userinfo", "userinfo")], Found(Http("https://{{'esbuser:Pa55word'}}@esb.bank.local/api")));
        // text computed with the case's values is text written into the model all the same
        Assert.Equal([("header", "Authorization")], Found(Http("https://esb.bank.local/api", new() { ["Authorization"] = "{{'Bearer ' + coalesce(token, 'eyJhbGciOi')}}" })));
        Assert.Null(Assert.Single(InlineSecrets.Find(Http("https://esb.bank.local/api", new() { ["Authorization"] = "{{'Bearer ' + token}}" }))).Literal);
        // characters a placeholder holds are not the request's structure (<, /, &, ") …
        Assert.Equal([("envelope", "Password")], Found(Http("https://esb.bank.local/ws", type: "soap", envelope: "<wsse:Password>{{'S0ap<Pw'}}</wsse:Password>")));
        Assert.Equal([("userinfo", "userinfo")], Found(Http("https://{{user}}:{{\"p/w\"}}@esb.bank.local/api")));
        Assert.Equal([("query", "apikey")], Found(Http("https://sms.bank.local/send?apikey={{'a&b=c'}}")));
        Assert.Equal([("body", "password")], Found(Http("https://esb.bank.local/api/login", body: """{"password":"{{"Pa55word"}}"}""")));
        // … and a name a placeholder writes is no name the model can be trusted with: its value must come from the case
        Assert.Equal([("query", "{{'apikey'}}")], Found(Http("https://sms.bank.local/send?{{'apikey'}}=QW5kU2VjcmV0")));
        Assert.Equal([("body", "{{'password'}}")], Found(Http("https://esb.bank.local/api/login", body: """{"user":"esbuser",{{'password'}}:"Pa55word"}""")));
        Assert.Equal([("envelope", "{{'Password'}}")], Found(Http("https://esb.bank.local/ws", type: "soap", envelope: "<wsse:{{'Password'}}>S0ap-Pw</wsse:{{ 'Password' }}>")));

        // what reads a value from the case or the connection stays allowed
        Assert.Empty(InlineSecrets.Find(Http("https://esb.bank.local/api?token={{ response.body.token }}&pin={{toNumber(secret.pin)}}&{{name}}={{value}}",
            new() { ["Authorization"] = "Bearer {{ loginToken }}", ["X-Api-Key"] = "{{secret.apiKey}}" },
            body: """{"password":{{secret.password}},"pin":{{toNumber(secret.pin)}},"amount":{{amount * 10}},"note":"{{'شعبه ' + branch}}"}""")));
        Assert.Equal(["apiKey", "password", "pin"], InlineSecrets.SecretNames(Http("https://esb.bank.local/api?pin={{toNumber(secret.pin)}}",
            new() { ["X-Api-Key"] = "{{secret.apiKey}}" }, body: """{"password":{{secret.password}}}""")).ToArray());
    }

    [Fact]
    public void TheMoveTakesLiteralsOutOfPlaceholdersAndKeepsNumbersNumbers()
    {
        var engine = new ExpressionEngine();
        var c = Http("https://esb.bank.local/api/x?apikey={{'QW5k' + 'U2Vj'}}",
            new() { ["Authorization"] = "Bearer {{'eyJhbGciOi'}}" }, body: """{"password":{{'Pa55word'}},"pin":4321,"cvv2":{{'12'}}}""");
        var seen = new List<string>();
        var moved = InlineSecrets.Move(c, f =>
        {
            seen.Add($"{f.Where}:{f.Literal}:{f.Number}");
            return InlineSecrets.Placeholder(InlineSecrets.SecretName(f.Name), f.Number);
        }, engine);
        Assert.Equal(["header:eyJhbGciOi:False", "query:QW5kU2Vj:False", "body:Pa55word:False", "body:4321:True"], seen);
        Assert.Equal(4, moved.Count);
        Assert.Equal("Bearer {{secret.authorization}}", c["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("https://esb.bank.local/api/x?apikey={{secret.apikey}}", c["url"]!.GetValue<string>());
        Assert.Equal("""{"password":{{secret.password}},"pin":{{toNumber(secret.pin)}},"cvv2":{{'12'}}}""", c["body"]!.GetValue<string>());
        Assert.Empty(InlineSecrets.Find(c));
        // the body sends what it sent before: a number stays a number
        var vars = new Dictionary<string, JsonNode?> { ["secret"] = new JsonObject { ["password"] = "Pa55word", ["pin"] = "4321" } };
        Assert.Equal("""{"password":"Pa55word","pin":4321,"cvv2":"12"}""", Templates.Render(c["body"]!.GetValue<string>(), vars, engine, TemplateMode.Json));

        // a credential computed from the case's values is not known before the case runs: the move cannot take it out
        var computed = Http("https://esb.bank.local/api", new() { ["Authorization"] = "{{'Bearer ' + token}}" });
        Assert.Null(Assert.Single(InlineSecrets.Find(computed, engine)).Literal);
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
    // encoded separators and dots that a server or gateway may decode before it routes (or decode twice)
    [InlineData("..%2fadmin", null)]
    [InlineData("customers/..%2F..%2Fadmin", null)]
    [InlineData("%2e%2e/admin", null)]
    [InlineData("customers/%2E%2E/%2E%2E/admin", null)]
    [InlineData("..%5cadmin", null)]
    [InlineData("customers%252f..%252fadmin", null)]
    [InlineData("https://esb.bank.local/api/..%2fadmin", null)]
    [InlineData("customers\\..\\..\\admin", null)]
    // a percent sign in the query is the query's own
    [InlineData("customers?q=50%25", "https://esb.bank.local/api/customers?q=50%25")]
    public void CallsThroughAConnectionStayUnderItsBaseUrl(string url, string? expected) =>
        Assert.Equal(expected, ConnectionUrls.Within(new Uri("https://esb.bank.local/api"), url)?.AbsoluteUri);
}
