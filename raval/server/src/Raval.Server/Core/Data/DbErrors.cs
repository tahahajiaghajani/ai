using System.Net.Sockets;
using Npgsql;

namespace Raval.Core.Data;

/// <summary>What a database error says about trying again.</summary>
public static class DbErrors
{
    /// <summary>What a write is answered while the database takes none (SQLSTATE 25006: a standby, or Supabase's once its disk is
    /// nearly full).</summary>
    public const string ReadOnly = "پایگاه داده فقط‌خواندنی شده است و چیزی ذخیره نمی‌شود؛ معمولاً یعنی دیسک آن پر شده است. به مدیر سامانه خبر دهید.";

    /// <summary>
    /// The database is busy or out of reach for now, so the same request may succeed shortly: no pooled connection free
    /// in time, a broken or refused connection, the server starting or shutting down, too many connections or too little
    /// memory or disk, a statement or lock timeout, a serialization failure or deadlock. Everything else the server
    /// answers (an input it cannot take, a rule of the data, an error in a statement) comes again on every try.
    /// </summary>
    public static bool Transient(Exception e) => e switch
    {
        PostgresException p => p.SqlState is "40001" or "40P01" or "57014" or "55P03" or "55006" or "57P01" or "57P02" or "57P03" or "57P05" or "58000" or "58030"
            || p.SqlState.StartsWith("08", StringComparison.Ordinal)   // connection exception
            || p.SqlState.StartsWith("53", StringComparison.Ordinal),  // insufficient resources
        // two commands at once on one connection: a fault of the code, not of the database
        NpgsqlOperationInProgressException => false,
        NpgsqlException n => n.IsTransient || n.InnerException is TimeoutException or IOException or SocketException,
        TimeoutException => true,
        _ => false,
    };

    /// <summary>
    /// What opening a connection threw says that the database refused it, as it would refuse the server's pool: any
    /// error PostgreSQL answers a starting connection with (the account's login — a changed password, pg_hba —, the
    /// CONNECT right, a database gone or not taking connections, a connection limit reached, a database starting or
    /// stopping), or a connection the network refused or broke before it started. A connection that only took longer
    /// than its time (busy starting backends for others) or was given up is not refused. Only for what
    /// <c>OpenAsync</c> threw: a statement's errors say nothing of new connections.
    /// </summary>
    public static bool ConnectionRefused(Exception e) => e switch
    {
        PostgresException => true,
        NpgsqlException n => !TimedOut(n),
        _ => false,
    };

    private static bool TimedOut(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is TimeoutException or OperationCanceledException) return true;
        return false;
    }
}
