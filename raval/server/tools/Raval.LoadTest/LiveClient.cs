using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>
/// The live connection every open browser keeps (SignalR hub /hubs/live, JSON protocol over a WebSocket), written by
/// hand: negotiate, handshake, pings every 15 s, count the pushed events. It shares the person's connection handler
/// (cookie and source address).
/// </summary>
public sealed class LiveClient : IAsyncDisposable
{
    private const char Rs = '\u001e';
    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _reader, _pinger;
    private readonly Metrics _m;
    /// <summary>Called with the type of every pushed event (the browser's reaction, e.g. refetching the kartable).</summary>
    public Action<string>? OnEvent { get; set; }

    private LiveClient(Metrics m) => _m = m;

    public static async Task<LiveClient?> Connect(Uri baseUri, RavalClient owner, Metrics m, CancellationToken ct)
    {
        var live = new LiveClient(m);
        try
        {
            var neg = await owner.Post("live.negotiate", "/hubs/live/negotiate?negotiateVersion=1", new { }, ct);
            var token = neg.Json?["connectionToken"]?.ToString();
            if (token is null) { m.Count("live.negotiate_failed." + neg.Label); return null; }
            var ws = new UriBuilder(baseUri) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws", Path = "/hubs/live", Query = "id=" + Uri.EscapeDataString(token) }.Uri;
            await live._ws.ConnectAsync(ws, owner.Invoker, ct);
            await live.Send("{\"protocol\":\"json\",\"version\":1}" + Rs, ct);
            live._reader = live.Read();
            live._pinger = live.Ping();
            m.Count("live.connected");
            return live;
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or OperationCanceledException)
        {
            m.Count("live.connect_error");
            await live.DisposeAsync();
            return null;
        }
    }

    private async Task Send(string text, CancellationToken ct) =>
        await _ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    private async Task Ping()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(15000, _stop.Token);
                await Send("{\"type\":6}" + Rs, _stop.Token);
            }
        }
        catch (Exception) { }
    }

    private async Task Read()
    {
        var buffer = new byte[16 * 1024];
        var sb = new StringBuilder();
        try
        {
            while (!_stop.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                var r = await _ws.ReceiveAsync(buffer, _stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) { _m.Count("live.closed_by_server"); break; }
                sb.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                if (!r.EndOfMessage) continue;
                foreach (var frame in sb.ToString().Split(Rs, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (frame == "{}") continue;
                    try
                    {
                        var j = JsonNode.Parse(frame);
                        if (j?["type"]?.GetValue<int>() == 1)
                        {
                            var type = j["arguments"]?[0]?["type"]?.ToString() ?? "?";
                            _m.Count("live.event." + type);
                            OnEvent?.Invoke(type);
                        }
                        else if (j?["type"]?.GetValue<int>() == 7) _m.Count("live.server_close");
                    }
                    catch (Exception) { }
                }
                sb.Clear();
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception) { _m.Count("live.read_error"); }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, new CancellationTokenSource(2000).Token);
        }
        catch (Exception) { }
        if (_reader is not null) try { await _reader; } catch { }
        if (_pinger is not null) try { await _pinger; } catch { }
        _ws.Dispose();
    }
}
