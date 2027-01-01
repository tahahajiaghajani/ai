using System.Diagnostics;
using System.Text;
using Raval.Core.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;

namespace Raval.Modules.Ai;

/// <summary>One question of a connection test and how it went.</summary>
/// <param name="Name">what was asked: models, chat, chatLarge, embed or rerank (the bundled runtime: its role)</param>
public sealed record ConnectionCheck(string Name, string? Model, bool Ok, int Ms, string? Detail);

/// <summary>Asks a provider directly (not through the queue): a two-word chat, an embedding and a rerank with the models it is
/// configured with.</summary>
internal static class ConnectionTest
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(45);

    /// <summary>What there is to ask of a provider: each model of its chain of chat models, then the others.</summary>
    public static IEnumerable<(string Name, string Model)> Of(ProviderConfig p) =>
        ModelRoles.All.SelectMany(role => ProviderRouter.ModelsOf(p, role).Select(model => (role, model)));

    public static async Task<ConnectionCheck> Run(string name, string? model, Func<Task<string?>> ask, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var detail = await ask();
            return new(name, model, true, (int)sw.ElapsedMilliseconds, detail);
        }
        catch (ProviderException e) { return new(name, model, false, (int)sw.ElapsedMilliseconds, e.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(name, model, false, (int)sw.ElapsedMilliseconds, "پاسخ در ۴۵ ثانیه نرسید."); }
    }

    public static async Task<string?> Ask(OpenAiClient client, string name, string model, ProviderCaps caps, CancellationToken ct) => name switch
    {
        ModelRoles.Embed => $"بردار {(await client.Embed(model, ["آزمون اتصال"], ct)).Vectors[0].Length} بعدی",
        ModelRoles.Rerank => string.Join("، ", (await client.Rerank(model, "وام مسکن", ["شرایط وام مسکن", "ساعت کاری شعبه"], caps, ct)).Select(s => s.ToString("0.###"))),
        _ => await Chat(client, model, caps, ct),
    };

    private static async Task<string?> Chat(OpenAiClient client, string model, ProviderCaps caps, CancellationToken ct)
    {
        var text = new StringBuilder();
        await foreach (var e in client.ChatStream(new ChatCall(model, [ChatMessage.User("فقط بنویس: سلام")], 0, 16, null, null), caps, TimeSpan.FromSeconds(30), ct))
            if (e is TextEvent { Reasoning: false } t) text.Append(t.Text);
        var s = ThinkFilter.Strip(text.ToString()).Trim();
        return s.Length > 60 ? s[..60] + "…" : s;
    }
}
