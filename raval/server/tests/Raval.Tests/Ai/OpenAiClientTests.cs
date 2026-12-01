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

    [Fact]
    public async Task TheCallersCancellationStaysACancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().Embed("e", ["متن"], cts.Token, TimeSpan.FromSeconds(30)));
    }
}
