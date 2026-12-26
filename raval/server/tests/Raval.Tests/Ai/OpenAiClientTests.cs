using System.Diagnostics;
using Raval.Core.Ai;
using Raval.Modules.Ai.Providers;

namespace Raval.Tests.Ai;

/// <summary>The HTTP client of OpenAI-compatible providers: failures it classifies for the breaker and the fallback.</summary>
public class OpenAiClientTests
{
    /// <summary>Accepts the request and never answers (a wedged upstream behind a proxy that still takes connections).</summary>
    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    private static OpenAiClient Client() =>
        new(() => new HttpClient(new Silent(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan }, "http://llm-silent/v1", null, ProviderFlavor.OpenAi);

    private static async Task<ProviderException> Fails(Func<Task> call)
    {
        var watch = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<ProviderException>(call);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        return e;
    }

    [Fact]
    public async Task AProviderThatSendsNothingIsAProviderFaultAfterTheFirstByteTimeout()
    {
        var limit = TimeSpan.FromMilliseconds(300);
        var chat = await Fails(async () =>
        {
            await foreach (var _ in Client().ChatStream(new ChatCall("m", [ChatMessage.User("سلام")], 0, 16, null, null), new ProviderCaps(), limit, CancellationToken.None, firstByteTimeout: limit)) { }
        });
        var embed = await Fails(() => Client().Embed("e", ["متن"], CancellationToken.None, limit));
        var rerank = await Fails(() => Client().Rerank("r", "پرسش", ["سند"], new ProviderCaps(), CancellationToken.None, limit));
        Assert.All(new[] { chat, embed, rerank }, e =>
        {
            Assert.Equal(ProviderErrorKind.Timeout, e.Kind);
            Assert.True(e.IsProviderFault); // the breaker counts it and the next provider is tried
        });
    }

    private sealed class Limited(Action<HttpResponseMessage> headers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var r = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"Model is overloaded"}}""", System.Text.Encoding.UTF8, "application/json"),
            };
            headers(r);
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task RateLimitingCarriesTheProvidersRetryAfter()
    {
        static OpenAiClient With(Action<HttpResponseMessage> headers) =>
            new(() => new HttpClient(new Limited(headers), disposeHandler: true), "http://llm-busy/v1", null, ProviderFlavor.OpenAi);
        var seconds = await Assert.ThrowsAsync<ProviderException>(() => With(r => r.Headers.RetryAfter = new(TimeSpan.FromSeconds(7))).Embed("e", ["x"], CancellationToken.None));
        Assert.Equal(ProviderErrorKind.RateLimited, seconds.Kind);
        Assert.Equal(TimeSpan.FromSeconds(7), seconds.RetryAfter);
        var date = await Assert.ThrowsAsync<ProviderException>(() => With(r => r.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddSeconds(30))).Embed("e", ["x"], CancellationToken.None));
        Assert.InRange(date.RetryAfter!.Value.TotalSeconds, 20, 31);
        var none = await Assert.ThrowsAsync<ProviderException>(() => With(_ => { }).Embed("e", ["x"], CancellationToken.None));
        Assert.Null(none.RetryAfter);
    }

    [Theory]
    [InlineData("Input validation error: `inputs` tokens + `max_new_tokens` must be <= 4096. Given: 4000 `inputs` tokens and 500 `max_new_tokens`", true)]
    [InlineData("This model's maximum context length is 4096 tokens. However, you requested 5000 tokens", true)]
    [InlineData("the request exceeds the available context size, try increasing it", true)]
    [InlineData("Requested tokens (5000) exceed context window of 4096", true)]
    [InlineData("prompt is too long: 9000 tokens > 8192 maximum", true)]
    [InlineData("too many tokens in the input", true)]
    [InlineData("response_format json_schema is not supported", false)]
    [InlineData("temperature must be between 0 and 1", false)]
    public void LengthErrorsAreRecognised(string message, bool context) => Assert.Equal(context, OpenAiClient.IsContextError(message));

    [Fact]
    public async Task TheCallersCancellationStaysACancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().Embed("e", ["متن"], cts.Token, TimeSpan.FromSeconds(30)));
    }
}
