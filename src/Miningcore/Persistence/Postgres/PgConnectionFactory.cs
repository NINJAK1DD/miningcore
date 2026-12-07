using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Npgsql;

namespace Miningcore.Persistence.Postgres;

public class PgConnectionFactory : IConnectionFactory, ICancellableConnectionFactory
{
    public PgConnectionFactory(string connectionString) : this(connectionString, false) { }

    internal PgConnectionFactory(string connectionString, bool pinRecoverySocket)
    {
        this.pinRecoverySocket = pinRecoverySocket;
        this.connectionString = connectionString;
        configuredHost = new Lazy<string>(() => new NpgsqlConnectionStringBuilder(connectionString).Host);
    }

    private readonly bool pinRecoverySocket;
    private readonly string connectionString;
    private readonly Lazy<string> configuredHost;

    public Task<IDbConnection> OpenConnectionAsync() =>
        OpenConnectionAsync(CancellationToken.None);

    // Resolve before selecting a physical connector. An open socket does not follow
    // later symlink changes, and Npgsql pools must be keyed by the resolved endpoint.
    private sealed record SocketEndpoint(string Directory, string LegacyDataSource, bool FollowedLink);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NpgsqlConnection, SocketEndpoint> Sockets = new();

    internal static string SocketDirectory(NpgsqlConnection con) =>
        Sockets.TryGetValue(con, out var socket) ? socket.Directory : null;

    internal static string LegacyDataSource(NpgsqlConnection con)
    {
        if(!Sockets.TryGetValue(con, out var socket))
            return con.Host != null && Path.IsPathFullyQualified(con.Host)
                ? throw new InvalidDataException("Recovery requires a pinned Unix socket endpoint") : con.DataSource;
        // A v3 digest only recorded the spelling. It cannot prove which target
        // a symbolic link named at marker creation, even with matching catalog OIDs.
        if(socket.FollowedLink)
            throw new InvalidDataException("A legacy recovery marker cannot prove an aliased socket destination; preserve source and marker");
        return socket.LegacyDataSource;
    }

    private NpgsqlConnection CreateConnection(bool dedicated)
    {
        // Ordinary pooled traffic can use a short alias even when its resolved
        // directory is too long for sockaddr_un. Ledger recovery must never fall back.
        if(!pinRecoverySocket && !dedicated)
            return new NpgsqlConnection(connectionString);
        var host = configuredHost.Value;
        // A multi-host connector still works normally, but cannot supply a pinned
        // directory for socket recovery. Use an explicit single host for that case.
        var singleSocket = host != null && !host.Contains(',') && Path.IsPathFullyQualified(host);
        if(!singleSocket && !dedicated)
            return new NpgsqlConnection(connectionString);
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if(dedicated) settings.Pooling = false;
        if(!singleSocket)
            return new NpgsqlConnection(settings.ConnectionString);

        using var historical = new NpgsqlConnection(settings.ConnectionString);
        var root = Path.GetPathRoot(host);
        var directory = new DirectoryInfo(root);
        var followedLink = false;
        foreach(var part in host[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if(part == ".") continue;
            if(part == "..")
                directory = directory.Parent ?? directory;
            else
            {
                directory = new DirectoryInfo(Path.Combine(directory.FullName, part));
                if(directory.ResolveLinkTarget(true) is DirectoryInfo resolved)
                {
                    followedLink = true;
                    directory = resolved;
                }
            }
        }
        // Ask the platform about the full socket filename (including encoded byte length).
        try { _ = new UnixDomainSocketEndPoint(Path.Combine(directory.FullName, $".s.PGSQL.{settings.Port}")); }
        catch(ArgumentOutOfRangeException) { throw new PinnedSocketPathTooLongException(); }
        settings.Host = directory.FullName;
        var result = new NpgsqlConnection(settings.ConnectionString);
        Sockets.Add(result, new SocketEndpoint(settings.Host, historical.DataSource, followedLink));
        return result;
    }

    public Task<IDbConnection> OpenConnectionAsync(CancellationToken ct) =>
        OpenConnectionAsync(() => CreateConnection(false), ct);

    // The payout guard's backend identity is completion authority. Never return
    // it to a pool where another logical connection could inherit that authority.
    internal Task<IDbConnection> OpenDedicatedConnectionAsync(CancellationToken ct) =>
        OpenConnectionAsync(() => CreateConnection(true), ct);

    // Keep construction, opening and failed-open cleanup inside one sanitization boundary.
    // The internal seam permits deterministic fault injection, including failing disposal.
    internal static async Task<IDbConnection> OpenConnectionAsync(Func<DbConnection> create, CancellationToken ct)
    {
        DbConnection con = null;
        try
        {
            con = create();
            await con.OpenAsync(ct);
            return con;
        }
        catch(OperationCanceledException)
        {
            await DisposeAfterFailedOpen(con);
            throw;
        }
        catch(Exception error)
        {
            await DisposeAfterFailedOpen(con);
            // Opening can disclose passwords, server-supplied identity strings, or local
            // certificate/key paths through nested exceptions. Callers routinely log these.
            // Keep retry classification, but do not retain the untrusted exception graph.
            throw new PostgresConnectionException(PostgresConnectionException.Classify(error),
                error is NpgsqlException { IsTransient: true });
        }
    }

    private static async ValueTask DisposeAfterFailedOpen(DbConnection connection)
    {
        if(connection == null)
            return;
        try { await connection.DisposeAsync(); }
        catch(Exception)
        {
            // Intentionally ignored: cleanup must never replace cancellation or leak
            // a second provider exception. The original open outcome remains authoritative.
        }
    }
}

internal sealed class PinnedSocketPathTooLongException : Exception { }

internal enum PostgresConnectFailure
{
    Other,
    Configuration,
    Network,
    Timeout,
    Authentication,
    TlsHandshake,
    LocalFileAccess,
    PinnedSocketPathTooLong,
    SecurityMaterial,
    DatabaseNotFound,
    ConnectionLimit,
    ServerUnavailable,
}

internal sealed class PostgresConnectionException(PostgresConnectFailure category, bool isTransient) : NpgsqlException(
    $"PostgreSQL connection failed ({category}). " +
    (category == PostgresConnectFailure.Other
        ? "If the SSL mode requires TLS, check that the server supports TLS; other connection or authentication failures can also cause this result. "
        : category == PostgresConnectFailure.PinnedSocketPathTooLong
            ? "The resolved PostgreSQL Unix socket path is too long. Use a shorter real socket directory; shortening only the alias does not help. "
            : string.Empty) +
    "Check the PostgreSQL connection troubleshooting guide; connection details omitted.")
{
    public PostgresConnectFailure Category { get; } = category;
    public override bool IsTransient => isTransient;

    internal static PostgresConnectFailure Classify(Exception error)
    {
        // Inspect only structured types/codes, never exception messages, paths or type names.
        // Npgsql does not expose typed hostname/expiry/chain distinctions; do not guess them.
        var pending = new Stack<Exception>();
        pending.Push(error);
        var result = PostgresConnectFailure.Other;
        for(var count = 0; pending.Count > 0 && count < 64; count++)
        {
            var current = pending.Pop();
            var category = current switch
            {
                PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or
                    PostgresErrorCodes.InvalidAuthorizationSpecification } => PostgresConnectFailure.Authentication,
                PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName } => PostgresConnectFailure.DatabaseNotFound,
                PostgresException { SqlState: PostgresErrorCodes.TooManyConnections } => PostgresConnectFailure.ConnectionLimit,
                PostgresException { SqlState: PostgresErrorCodes.CannotConnectNow } => PostgresConnectFailure.ServerUnavailable,
                AuthenticationException => PostgresConnectFailure.TlsHandshake,
                FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => PostgresConnectFailure.LocalFileAccess,
                CryptographicException => PostgresConnectFailure.SecurityMaterial,
                TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } => PostgresConnectFailure.Timeout,
                SocketException => PostgresConnectFailure.Network,
                // An IOException alone can originate from a passfile, TLS material or a
                // transport stream. Only a structured inner cause establishes provenance.
                PinnedSocketPathTooLongException => PostgresConnectFailure.PinnedSocketPathTooLong,
                ArgumentException => PostgresConnectFailure.Configuration,
                _ => PostgresConnectFailure.Other,
            };
            // Prefer definite file-access failures even inside handshake wrappers. Generic
            // cryptographic causes remain below TLS handshake errors because they also
            // occur during certificate verification, not just material loading.
            if(Priority(category) > Priority(result))
                result = category;
            if(current is AggregateException aggregate)
            {
                foreach(var inner in aggregate.InnerExceptions.Take(64 - count))
                    pending.Push(inner);
            }
            else if(current.InnerException != null)
                pending.Push(current.InnerException);
        }
        return result;
    }

    private static int Priority(PostgresConnectFailure category) => category switch
    {
        PostgresConnectFailure.PinnedSocketPathTooLong => 8,
        PostgresConnectFailure.LocalFileAccess => 7,
        PostgresConnectFailure.TlsHandshake => 6,
        PostgresConnectFailure.Authentication or PostgresConnectFailure.DatabaseNotFound or
            PostgresConnectFailure.ConnectionLimit or PostgresConnectFailure.ServerUnavailable => 5,
        PostgresConnectFailure.SecurityMaterial => 4,
        PostgresConnectFailure.Timeout => 3,
        PostgresConnectFailure.Network => 2,
        PostgresConnectFailure.Configuration => 1,
        _ => 0,
    };
}
