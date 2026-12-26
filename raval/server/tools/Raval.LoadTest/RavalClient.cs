using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

public sealed record ApiResult(int Status, JsonNode? Json, string? Text, double Ms, HttpResponseHeaders? Headers, string? Error = null)
{
    public bool Ok => Status is >= 200 and < 300;
    public string Label => Status > 0 ? Status.ToString() : Error ?? "ERR";
}

/// <summary>How an SSE call of the assistant went (client side).</summary>
public sealed class SseOutcome
{
    public int Status;                 // HTTP status of the response (200 = stream started)
    public string? Code;               // problem code of a refusal (ai_busy, ai_unavailable …)
    public string? Title;              // Persian message of a refusal or error event
    public int? RetryAfterHeader;      // Retry-After header (seconds) of a refusal
    public int? RetryAfterBody;        // extra.retryAfter of a refusal or retryAfter of an error event
    public string? Reason;             // extra.reason (quota, timeout …)
    public int QueueEvents;
    public int MaxPosition;
    public int FirstPosition;
    public double? FirstQueueMs;
    public double? FirstDeltaMs;       // time to first text (client view)
    public double TotalMs;
    public int Deltas;
    public bool Final;
    public bool ErrorEvent;
    public int? ErrorStatus;
    public int TokensIn, TokensOut, QueueMsServer;
    public bool CancelledByUs;
    public string? CancelledAt;        // "queued" | "streaming"
    public string? Exception;
    public bool Brownout;
}

/// <summary>Cancellation policy of one assistant call (to test that a disconnect frees the slot).</summary>
public sealed record SseCancel(string Mode, int AfterDeltas = 3, int QueuedMs = 1500);

/// <summary>
/// One person's browser: its own connections (bound to a distinct loopback source address, so the server sees one
/// client IP per person as in a bank's network), its session cookie and the CSRF header on every request. Every call
/// is timed into <see cref="Metrics"/> under an endpoint group and the HTTP status (or ERR_TIMEOUT / ERR_CONN).
/// </summary>
public sealed class RavalClient : IDisposable
{
    public static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly SocketsHttpHandler _handler;
    /// <summary>The same connections and cookie for a WebSocket (the live hub).</summary>
    public HttpMessageInvoker Invoker => new(_handler, disposeHandler: false);
    private readonly Metrics _m;
    public string Name { get; }
    public IPAddress? Source { get; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    public RavalClient(Uri baseUri, string name, IPAddress? source, Metrics metrics)
    {
        Name = name;
        Source = source;
        _m = metrics;
        var handler = new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            UseProxy = false,
            MaxConnectionsPerServer = 6, // like a browser
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
        };
        if (source is not null)
            handler.ConnectCallback = async (ctx, ct) =>
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    s.Bind(new IPEndPoint(source, 0));
                    await s.ConnectAsync(ctx.DnsEndPoint, ct);
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            };
        _handler = handler;
        _http = new HttpClient(handler, disposeHandler: false) { BaseAddress = baseUri, Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("raval-loadtest/1.0");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("fa-IR");
    }

    /// <summary>A distinct loopback address per virtual user: 127.0.(1 + n / 250).(1 + n % 250).</summary>
    public static IPAddress LoopbackFor(int n) => new([127, 0, (byte)(1 + n / 250), (byte)(1 + n % 250)]);

    public Task<ApiResult> Get(string group, string path, CancellationToken ct) => Send(group, HttpMethod.Get, path, null, ct);
    public Task<ApiResult> Post(string group, string path, object? body, CancellationToken ct) => Send(group, HttpMethod.Post, path, body ?? new { }, ct);
    public Task<ApiResult> Put(string group, string path, object? body, CancellationToken ct) => Send(group, HttpMethod.Put, path, body, ct);

    public async Task<ApiResult> Send(string group, HttpMethod method, string path, object? body, CancellationToken ct, bool record = true)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = new StringContent(body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");
        return await Exchange(group, req, ct, record);
    }

    public async Task<ApiResult> Upload(string group, string path, string fileName, byte[] content, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        form.Add(file, "file", fileName);
        req.Content = form;
        return await Exchange(group, req, ct, true);
    }

    private async Task<ApiResult> Exchange(string group, HttpRequestMessage req, CancellationToken ct, bool record)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        var sw = Stopwatch.StartNew();
        ApiResult result;
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, limit.Token);
            var text = await resp.Content.ReadAsStringAsync(limit.Token);
            JsonNode? json = null;
            if (text.Length > 0 && (text[0] == '{' || text[0] == '['))
                try { json = JsonNode.Parse(text); } catch (JsonException) { }
            result = new ApiResult((int)resp.StatusCode, json, text.Length > 2000 ? null : text, sw.Elapsed.TotalMilliseconds, resp.Headers);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ApiResult(0, null, null, sw.Elapsed.TotalMilliseconds, null, "CANCELLED"); // our own shutdown: not recorded
        }
        catch (OperationCanceledException)
        {
            result = new ApiResult(0, null, null, sw.Elapsed.TotalMilliseconds, null, "ERR_TIMEOUT");
        }
        catch (HttpRequestException e)
        {
            result = new ApiResult(0, null, e.Message, sw.Elapsed.TotalMilliseconds, null, "ERR_CONN");
        }
        if (record) _m.Request(group, result.Label, result.Ms);
        if (!result.Ok && result.Status >= 500) _m.Note($"{DateTime.UtcNow:HH:mm:ss} {group} {result.Status} {Trim(result.Text)}");
        return result;
    }

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    public async Task<ApiResult> Login(string username, string password, CancellationToken ct) =>
        await Post("auth.login", "/api/auth/login", new { username, password }, ct);

    // ------------------------------------------------------------------------------------------------ SSE

    /// <summary>POSTs to an SSE endpoint and reads the stream (queue / delta / final / error events).</summary>
    public async Task<SseOutcome> Sse(string group, string path, object body, SseCancel? cancel, TimeSpan timeout, CancellationToken ct)
    {
        var o = new SseOutcome();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var sw = Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.ParseAdd("text/event-stream");
        HttpResponseMessage? resp = null;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, mine.Token);
            o.Status = (int)resp.StatusCode;
            if (resp.StatusCode != HttpStatusCode.OK || resp.Content.Headers.ContentType?.MediaType != "text/event-stream")
            {
                var text = await resp.Content.ReadAsStringAsync(mine.Token);
                try
                {
                    var j = JsonNode.Parse(text);
                    o.Code = j?["code"]?.GetValue<string>();
                    o.Title = j?["title"]?.GetValue<string>();
                    o.RetryAfterBody = Int(j?["extra"]?["retryAfter"]);
                    o.Reason = j?["extra"]?["reason"]?.GetValue<string>();
                }
                catch (Exception) { o.Title = text.Length > 200 ? text[..200] : text; }
                if (resp.Headers.RetryAfter?.Delta is { } d) o.RetryAfterHeader = (int)d.TotalSeconds;
                o.TotalMs = sw.Elapsed.TotalMilliseconds;
                _m.Request(group, o.Status.ToString(), o.TotalMs);
                return o;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(mine.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var queuedSince = (double?)null;
            while (true)
            {
                if (cancel is { Mode: "queued" } && queuedSince is { } qs && o.Deltas == 0 && sw.Elapsed.TotalMilliseconds - qs >= cancel.QueuedMs)
                {
                    o.CancelledByUs = true;
                    o.CancelledAt = "queued";
                    break;
                }
                var readTask = reader.ReadLineAsync(mine.Token).AsTask();
                string? line;
                if (cancel is { Mode: "queued" } && queuedSince is not null && o.Deltas == 0)
                {
                    var wait = Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, cancel.QueuedMs - (sw.Elapsed.TotalMilliseconds - queuedSince.Value))), mine.Token);
                    if (await Task.WhenAny(readTask, wait) != readTask)
                    {
                        o.CancelledByUs = true;
                        o.CancelledAt = "queued";
                        mine.Cancel();
                        try { await readTask; } catch { }
                        break;
                    }
                }
                line = await readTask;
                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                JsonNode? ev;
                try { ev = JsonNode.Parse(line[5..].Trim()); } catch (JsonException) { continue; }
                var type = ev?["type"]?.GetValue<string>();
                switch (type)
                {
                    case "queue":
                        o.QueueEvents++;
                        var pos = Int(ev!["position"]) ?? 0;
                        var state = ev["state"]?.GetValue<string>();
                        if (o.FirstQueueMs is null)
                        {
                            o.FirstQueueMs = sw.Elapsed.TotalMilliseconds;
                            o.FirstPosition = pos;
                        }
                        if (state is "queued" or "paused" or "loading") queuedSince ??= sw.Elapsed.TotalMilliseconds;
                        o.MaxPosition = Math.Max(o.MaxPosition, pos);
                        break;
                    case "delta":
                        o.Deltas++;
                        o.FirstDeltaMs ??= sw.Elapsed.TotalMilliseconds;
                        if (cancel is { Mode: "streaming" } && o.Deltas >= cancel.AfterDeltas)
                        {
                            o.CancelledByUs = true;
                            o.CancelledAt = "streaming";
                        }
                        break;
                    case "final":
                        o.Final = true;
                        o.TokensIn = Int(ev!["tokensIn"]) ?? 0;
                        o.TokensOut = Int(ev["tokensOut"]) ?? 0;
                        o.QueueMsServer = Int(ev["queueMs"]) ?? 0;
                        break;
                    case "error":
                        o.ErrorEvent = true;
                        o.ErrorStatus = Int(ev!["status"]);
                        o.Code = ev["code"]?.GetValue<string>();
                        o.Title = ev["title"]?.GetValue<string>();
                        o.RetryAfterBody = Int(ev["retryAfter"]);
                        break;
                }
                if (o.CancelledByUs || o.Final || o.ErrorEvent) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            o.Exception = "CANCELLED";
        }
        catch (OperationCanceledException) when (o.CancelledByUs)
        {
        }
        catch (OperationCanceledException)
        {
            o.Exception = "ERR_TIMEOUT";
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            o.Exception = "ERR_CONN";
            _m.Note($"{DateTime.UtcNow:HH:mm:ss} {group} {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            // disposing the response mid-stream closes the connection: the server sees the person leave
            resp?.Dispose();
        }
        o.TotalMs = sw.Elapsed.TotalMilliseconds;
        if (o.Exception == "CANCELLED") return o;
        var label = o.Exception ?? (o.CancelledByUs ? "cancelled" : o.Final ? "200" : o.ErrorEvent ? $"sse-error-{o.ErrorStatus}" : "200-incomplete");
        _m.Request(group, label, o.TotalMs);
        return o;
    }

    public static int? Int(JsonNode? n)
    {
        if (n is null) return null;
        try
        {
            return n.GetValueKind() switch
            {
                JsonValueKind.Number => (int)Math.Round(n.GetValue<double>()),
                JsonValueKind.String when int.TryParse(n.GetValue<string>(), out var i) => i,
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }
}
