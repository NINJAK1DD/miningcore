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

    internal PgConnectionFactory(string connectionString, bool pinRecoverySocket, bool localPayout = false)
        : this(connectionString, pinRecoverySocket, localPayout, false) { }

    private PgConnectionFactory(string connectionString, bool pinRecoverySocket, bool localPayout, bool financial)
    {
        if(financial)
            payoutEndpoint = new Lazy<SocketEndpoint>(() => ResolveSocket(new NpgsqlConnectionStringBuilder(connectionString)),
                LazyThreadSafetyMode.PublicationOnly);
        else
            payout = new Lazy<PgConnectionFactory>(() => new PgConnectionFactory(connectionString, false, localPayout, true));
        this.localPayout = localPayout;
        this.pinRecoverySocket = pinRecoverySocket;
        this.connectionString = connectionString;
    }

    private readonly bool localPayout;
    private readonly bool pinRecoverySocket;
    internal static IConnectionFactory ForLocalAccounting(IConnectionFactory factory) =>
        factory is PgConnectionFactory {localPayout: true} ? ForPayout(factory) : factory;
    internal static IConnectionFactory ForBeamReservation(IConnectionFactory factory) =>
        factory is PgConnectionFactory pg && !pg.RequiresWalletBinding && pg.payoutEndpoint==null && !pg.pinRecoverySocket
            ? new PgConnectionFactory(pg.connectionString,true) : factory;
    private readonly string connectionString;
    // Lease, balance reader and payout handlers share a physical endpoint; ordinary mining does not.
    private readonly Lazy<PgConnectionFactory> payout;
    private readonly Lazy<SocketEndpoint> payoutEndpoint;
    internal static IConnectionFactory ForPayout(IConnectionFactory factory) =>
        factory is PgConnectionFactory pg ? pg.payout?.Value ?? pg : factory;
    // A real lease also opts standalone hosts into fail-closed TCP opens before
    // acquisition and after release. Never relax this when the witness is cleared.
    internal static IConnectionFactory ForPayoutLease(IConnectionFactory factory)
    {
        var selected = ForPayout(factory);
        if(selected is PgConnectionFactory pg) Volatile.Write(ref pg.leaseRequired, true);
        return selected;
    }

    private bool leaseRequired;
    private sealed record LeaseWitness(int Pid, Guid Owner, long Generation, int Namespace, int Key, Repositories.WalletLedger.Snapshot WalletLedger);
    private LeaseWitness witness;
    private Repositories.WalletLedger.Snapshot journalSnapshot;
    internal string JournalOrigin => Volatile.Read(ref journalSnapshot)?.JournalOrigin;
    internal string JournalStamp(char scope)
    {
        var snapshot=Volatile.Read(ref journalSnapshot);
        if(snapshot?.JournalOrigin == null) throw new InvalidDataException("Cannot journal work without the payout owner's verified recovery identity");
        return Mining.RecoveryJournalOrigins.Stamp(snapshot.JournalOrigin,scope,snapshot.For(Mining.RecoveryJournalOrigins.WalletScope(scope)));
    }

    public Task<IDbConnection> OpenConnectionAsync() =>
        OpenConnectionAsync(CancellationToken.None);

    // Resolve before selecting a physical connector. An open socket does not follow
    // later symlink changes, and Npgsql pools must be keyed by the resolved endpoint.
    private sealed record SocketEndpoint(string Directory, bool FollowedLink);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NpgsqlConnection, SocketEndpoint> Sockets = new();

    internal static string SocketDirectory(NpgsqlConnection con) =>
        Sockets.TryGetValue(con, out var socket) ? socket.Directory : null;

    private NpgsqlConnection CreateConnection(bool dedicated)
    {
        // Ordinary pooled traffic can use a short alias even when its resolved
        // directory is too long for sockaddr_un. Ledger recovery must never fall back.
        if(!pinRecoverySocket && !dedicated && payoutEndpoint == null)
            return new NpgsqlConnection(connectionString);
        var selected = payoutEndpoint?.Value;
        if(!dedicated && payoutEndpoint != null && selected == null)
            return new NpgsqlConnection(connectionString); // Preserve the original TCP pool key.
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        var socket = payoutEndpoint != null ? selected : ResolveSocket(settings);
        if(dedicated) settings.Pooling = false;
        if(socket != null)
        {
            settings.Host = socket.Directory;
            // A previously pinned physical directory must not itself become an alias.
            if(ResolveSocket(settings) is not { FollowedLink: false })
                throw new PinnedSocketLinkException();
        }
        var result = new NpgsqlConnection(settings.ConnectionString);
        if(socket != null) Sockets.Add(result, socket);
        return result;
    }

    private static SocketEndpoint ResolveSocket(NpgsqlConnectionStringBuilder settings)
    {
        var host = settings.Host;
        if(host == null) return null;
        if(host.Contains(',') && host.Split(',').Any(part => Path.IsPathFullyQualified(part.Trim())))
            throw new PinnedSocketLinkException();
        if(!Path.IsPathFullyQualified(host)) return null;

        // Resolve directory components before selecting an Npgsql pool.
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
        var filename = Path.Combine(directory.FullName, $".s.PGSQL.{settings.Port}");
        try { _ = new UnixDomainSocketEndPoint(filename); }
        catch(ArgumentOutOfRangeException) { throw new PinnedSocketPathTooLongException(); }
        if(new FileInfo(filename).LinkTarget != null) throw new PinnedSocketLinkException();
        return new SocketEndpoint(directory.FullName, followedLink);
    }

    internal void BindPayoutLease(IDbConnection guard, Guid owner, long generation, int ns, int key, Repositories.WalletLedger.Snapshot ledger)
    {
        if(guard is NpgsqlConnection pg)
        {
            Volatile.Write(ref journalSnapshot,ledger);
            Volatile.Write(ref witness, new LeaseWitness(pg.ProcessID, owner, generation, ns, key, ledger));
        }
    }

    internal bool RequiresWalletBinding => localPayout || Volatile.Read(ref leaseRequired);
    internal bool IsLocalPayoutProcessor => localPayout;
    internal string ApprovedRelayOrigin(string configured)
    {
        var actual=Repositories.WalletLedger.MergedApproval(Volatile.Read(ref witness)?.WalletLedger);
        if(!string.Equals(configured,actual,StringComparison.Ordinal))
            throw new Repositories.LedgerVerificationException("Merged relay approval does not match the active payout lease");
        return actual;
    }

    // Startup runs before the payout lease exists. Verify the independently supplied
    // fingerprint using a socket-aware connection; admission later requires the live lease.
    internal PgConnectionFactory MergedPreflight() => new(connectionString,true);
    internal Task PinWalletLedgerAsync(IDbConnection con, IDbTransaction tx, CancellationToken ct,
        Repositories.WalletLedger.Scope scope=Repositories.WalletLedger.Scope.Wallet) =>
        Repositories.WalletLedger.PinAsync(con,tx,Volatile.Read(ref witness)?.WalletLedger,scope,ct);

    internal void UnbindPayoutLease(Guid owner)
    {
        var bound = Volatile.Read(ref witness);
        if(bound?.Owner == owner) Interlocked.CompareExchange(ref witness, null, bound);
    }

    public Task<IDbConnection> OpenConnectionAsync(CancellationToken ct) =>
        OpenConnectionAsync(() => CreateConnection(false), ct, Volatile.Read(ref witness), payoutEndpoint != null,
            localPayout || Volatile.Read(ref leaseRequired));

    // The payout guard's backend identity is completion authority. Never return
    // it to a pool where another logical connection could inherit that authority.
    internal Task<IDbConnection> OpenDedicatedConnectionAsync(CancellationToken ct) =>
        OpenConnectionAsync(() => CreateConnection(true), ct);

    // Keep construction, opening and failed-open cleanup inside one sanitization boundary.
    // The internal seam permits deterministic fault injection, including failing disposal.
    internal static Task<IDbConnection> OpenConnectionAsync(Func<DbConnection> create, CancellationToken ct) =>
        OpenConnectionAsync(create, ct, null, false, false);

    private static async Task<IDbConnection> OpenConnectionAsync(Func<DbConnection> create, CancellationToken ct,
        LeaseWitness bound, bool financial, bool localPayout)
    {
        DbConnection con = null;
        try
        {
            con = create();
            if(financial && bound == null && (localPayout || con is NpgsqlConnection pg && SocketDirectory(pg) != null))
                throw new PayoutEndpointMismatchException();
            await con.OpenAsync(ct);
            if(bound != null)
            {
                // A physical copy can carry the durable ownership row and catalog OIDs,
                // but cannot inherit the original backend's live session advisory lock.
                using var check = ((NpgsqlConnection)con).CreateCommand();
                check.CommandText = @"SELECT EXISTS (SELECT FROM payout_manager_ownership
                    WHERE id=1 AND owner_id=@owner AND generation=@generation) AND EXISTS (
                    SELECT FROM pg_catalog.pg_locks WHERE locktype='advisory' AND granted
                    AND mode='ExclusiveLock' AND pid=@pid AND database=(SELECT oid FROM pg_catalog.pg_database
                    WHERE datname=current_database()) AND classid::bigint=@ns AND objid::bigint=@key AND objsubid=2)";
                check.Parameters.AddWithValue("owner", bound.Owner);
                check.Parameters.AddWithValue("generation", bound.Generation);
                check.Parameters.AddWithValue("pid", bound.Pid);
                check.Parameters.AddWithValue("ns", bound.Namespace);
                check.Parameters.AddWithValue("key", bound.Key);
                if(!Equals(await check.ExecuteScalarAsync(ct), true)) throw new PayoutEndpointMismatchException();
            }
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
internal sealed class PinnedSocketLinkException : Exception { }
internal sealed class PayoutEndpointMismatchException : Exception { }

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
    PinnedSocketLink,
    PayoutEndpointMismatch,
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
            : category == PostgresConnectFailure.PinnedSocketLink
                ? "Configure one Unix socket directory with a real PostgreSQL socket file, not a redirected endpoint. "
                : category == PostgresConnectFailure.PayoutEndpointMismatch
                    ? "The database does not hold this payout lease. Verify the original endpoint before resuming payments. "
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
                PinnedSocketLinkException => PostgresConnectFailure.PinnedSocketLink,
                PayoutEndpointMismatchException => PostgresConnectFailure.PayoutEndpointMismatch,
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
        PostgresConnectFailure.PinnedSocketPathTooLong or PostgresConnectFailure.PinnedSocketLink or PostgresConnectFailure.PayoutEndpointMismatch => 8,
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
