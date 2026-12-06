using System.Net.Sockets;
using Npgsql;

namespace Raval.Core.Data;

/// <summary>What a database error says about trying again.</summary>
public static class DbErrors
{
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
}
