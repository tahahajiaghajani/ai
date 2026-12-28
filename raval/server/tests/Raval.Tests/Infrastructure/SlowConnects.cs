using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// A proxy on the loopback in front of the test PostgreSQL that holds each new connection back for <see cref="Delay"/>
/// before it connects it through, as a database busy starting backends for a burst of new connections does: the
/// connections it has passed through go on at full speed. <see cref="ConnectionString"/> reaches the database through it.
/// </summary>
public sealed class SlowConnects : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _sync = new();
    private readonly List<TcpClient> _open = [];
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;
    private int _accepted;

    public SlowConnects(string connectionString)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        _host = target.Host!;
        _port = target.Port;
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
        }.ConnectionString;
        _accepting = Accept();
    }

    /// <summary>The test database's connection string through the proxy.</summary>
    public string ConnectionString { get; }

    /// <summary>How long a connection made from now on waits before it reaches the database.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>How many connections were made through the proxy so far (held back or passed through).</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    private async Task Accept()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                Track(client);
                _ = Pass(client, Delay);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task Pass(TcpClient client, TimeSpan delay)
    {
        var upstream = new TcpClient();
        Track(upstream);
        try
        {
            await Task.Delay(delay, _stop.Token);
            await upstream.ConnectAsync(_host, _port, _stop.Token);
            var a = client.GetStream();
            var b = upstream.GetStream();
            // one side closed (or the proxy stops): both are closed, which ends the other direction
            await Task.WhenAny(a.CopyToAsync(b, _stop.Token), b.CopyToAsync(a, _stop.Token));
        }
        catch { }
        finally
        {
            Close(client);
            Close(upstream);
        }
    }

    private void Track(TcpClient c)
    {
        lock (_sync) _open.Add(c);
    }

    private void Close(TcpClient c)
    {
        lock (_sync) _open.Remove(c);
        c.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        List<TcpClient> open;
        lock (_sync) open = [.. _open];
        foreach (var c in open) Close(c);
        _stop.Dispose();
    }
}
