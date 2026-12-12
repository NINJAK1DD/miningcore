using Miningcore.Rpc;
using System.Data;
using Dapper;
using Miningcore.Persistence;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using NLog;
using Npgsql;

namespace Miningcore.Payments;

/// <summary>
/// Holds both a PostgreSQL session advisory lock and a durable ownership record for the
/// complete payout-manager lifetime. The durable record is cleared only after a clean stop.
/// If the guard session or process is lost, replacement startup remains blocked until an
/// operator has confirmed that the previous process is dead and clears the stale record.
/// This deliberately favours financial safety over automatic failover.
/// </summary>
public sealed class PostgresPayoutManagerLease : IPayoutManagerLease
{
    public PostgresPayoutManagerLease(IConnectionFactory cf)
    {
        this.cf = PgConnectionFactory.ForPayoutLease(cf);
    }

    // "MC" and "PAY" expressed as stable signed 32-bit advisory-lock keys.
    internal const int LockNamespace = 0x4D43;
    internal const int LockKey = 0x504159;

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IConnectionFactory cf;
    internal IConnectionFactory FinancialFactory => cf;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object financialStateGate = new();
    private readonly Guid ownerId = Guid.NewGuid();
    private IDbConnection connection;
    private long generation;
    private bool acquired;
    private int disposed;
    private int activeFinancialOperations;
    private bool financialOutcomeUncertain;
    private Guid? walletBatch;
    private bool? observedPaused;

    public Task ValidateWalletControlAsync(CancellationToken ct) => WalletPayoutControlState.PreflightAsync(cf, ct, dedicated: true);

    public async Task<bool> TryBeginWalletPayoutAsync(CancellationToken ct, WalletPayoutBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        await EnsureHeldAsync(ct);
        await gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            BeginFinancialOperation();
            var token = Guid.NewGuid();
            var admissionSent = false;
            try
            {
                // The lock, fresh READ COMMITTED snapshot and durable batch admission
                // share one transaction. Never hold an intake lock across a wallet RPC.
                var checkRounds=batch.CheckMergedOutcomes || batch.OrdinaryRewardPolicy!=null;
                var bindWallet=batch.CheckBeamOutcomes || checkRounds || batch.CheckWalletTables;
                using var tx = bindWallet ? connection.BeginTransaction(IsolationLevel.ReadCommitted) : null;
                if(checkRounds)
                {
                    // Bound recorder contention through admission COMMIT. set_config(...,true)
                    // is transaction-local; never relax a shorter operator timeout.
                    await connection.ExecuteAsync(new CommandDefinition(@"SELECT pg_catalog.set_config(name,
                        least(nullif(setting::int,0),CASE name WHEN 'lock_timeout' THEN 1500 ELSE 3000 END)::text || 'ms',true)
                        FROM pg_catalog.pg_settings WHERE name IN ('lock_timeout','statement_timeout')",
                        transaction:tx,cancellationToken:ct));
                }
                if(batch.CheckBeamOutcomes && cf is PgConnectionFactory beamFactory)
                {
                    // Pin the original lease's entire conflict-query route, before examining
                    // any rows. PinAsync validates the caller's path before narrowing it.
                    try { await beamFactory.PinWalletLedgerAsync(connection,tx,ct,WalletLedger.Scope.BeamWallet); }
                    catch(LedgerVerificationException)
                    {
                        tx.Rollback();
                        CompleteFinancialOperation();
                        logger.Warn("Beam wallet batch not admitted: settlement tables differ from the original payout ledger");
                        return false;
                    }
                }
                if(batch.CheckBeamOutcomes && (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    @"SELECT pg_try_advisory_xact_lock_shared(@ns,hashtext(@PoolId))
                        AND pg_try_advisory_xact_lock_shared(@gate,hashtext(@PoolId))",
                    new { ns=BlockRepository.BeamWalletFence,batch.PoolId,gate=BlockRepository.BeamIntakeGate },tx,cancellationToken:ct)) ||
                    await connection.ExecuteScalarAsync<bool>(new CommandDefinition(BlockRepository.BeamConflictSql+
                        BlockRepository.BeamRoundWalletHold +
                        " OR CAST(@ledger AS text) IS NULL OR CAST(@ledger AS text) IS DISTINCT FROM "+BalanceRepository.BeamBalanceLedger,
                        new { batch.PoolId,ledger=batch.BeamBalanceLedger },tx,cancellationToken:ct))))
                {
                    tx.Rollback();
                    CompleteFinancialOperation();
                    logger.Warn("Beam wallet batch not admitted: a Beam outcome conflict is being recorded or requires reconciliation");
                    return false;
                }
                if(bindWallet && !batch.CheckBeamOutcomes && cf is PgConnectionFactory pg)
                    await pg.PinWalletLedgerAsync(connection,tx,ct,batch.WalletScope);
                // Separate READ COMMITTED statements: if a conflict was recorded
                // after balance selection we must see it. Seal the decision through
                // begin_batch COMMIT, never across the wallet RPC itself.
                if(checkRounds &&
                    (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                        "SELECT pg_catalog.pg_try_advisory_xact_lock("+BlockRepository.RoundGate+") "+
                        "AND pg_catalog.pg_try_advisory_xact_lock("+BlockRepository.MergedWalletGate+")",
                        new {poolid=batch.PoolId},tx,cancellationToken:ct)) ||
                     batch.OrdinaryRewardPolicy!=null && await OrdinaryRewardPolicy.HasMismatchAsync(connection,tx,batch.PoolId,batch.OrdinaryRewardPolicy,ct,batch.MergedRewardPolicies) ||
                     await BlockRepository.HasMergedWalletHoldAsync(connection,tx,batch.PoolId,ct,batch.CheckMergedOutcomes)))
                {
                    tx.Rollback();
                    CompleteFinancialOperation();
                    logger.Warn("Custodial wallet batch not admitted: concurrent intake, unknown payout terms or a reward conflict requires rechecking");
                    return false;
                }
                ct.ThrowIfCancellationRequested();
                admissionSent = true;
                bool admitted;
                try
                {
                    admitted = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                        "SELECT miningcore_payout_control.begin_batch(@token, @ownerId, @generation, @PoolId, @Digest)",
                        new { token, ownerId, generation, batch.PoolId, batch.Digest }, tx, commandTimeout: 5, cancellationToken: ct));
                    if(bindWallet)
                        await LedgerNamespaceGuard.VerifyAsync(connection,tx,ct);
                }
                catch when(bindWallet && tx != null)
                {
                    // COMMIT has not been attempted. An acknowledged rollback
                    // proves no durable admission; a failed rollback proves nothing.
                    try { tx.Rollback(); }
                    catch(Exception rollback) { throw new IOException("Wallet admission rollback was not confirmed",rollback); }
                    admissionSent = false;
                    throw;
                }
                tx?.Commit();
                if(!admitted)
                {
                    CompleteFinancialOperation();
                    if(observedPaused != true)
                        logger.Warn("Database wallet payout control is paused; new wallet batches are blocked. Mining-side accounting remains enabled.");
                    observedPaused = true;
                    return false;
                }

                walletBatch = token;
                observedPaused = false;
                logger.Info("Admitted database-controlled wallet payout batch {0}", token);
                return true;
            }
            catch(PostgresException ex) when(ex.InvariantSeverity == "ERROR" &&
                !ex.SqlState.StartsWith("08", StringComparison.Ordinal))
            {
                // An explicit server rejection rolls back this single autocommit
                // statement. Client cancellation/timeout remains conservative.
                CompleteFinancialOperation();
                if(ex.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
                {
                    logger.Warn("Wallet admission was rejected by a server-side lock or statement timeout/cancellation; retry next cycle");
                    return false;
                }
                throw new InvalidOperationException("Wallet payout admission was rejected by PostgreSQL; no wallet request was started", ex);
            }
            catch(Exception) when(!admissionSent && connection.State == ConnectionState.Open)
            {
                // Preflight failed before dispatch, or the guard acknowledged rollback.
                CompleteFinancialOperation();
                throw;
            }
            catch(Exception ex)
            {
                // The database may have committed admission before losing its response.
                // No wallet is called, but neither marker may be released automatically.
                MarkFinancialOutcomeUncertain();
                throw new PayoutOutcomeUncertainException(
                    "Wallet payout admission could not be established. No new wallet batch was started; retain ownership and inspect database control state.", ex);
            }
        }
        finally { gate.Release(); }
    }

    public async Task CompleteWalletPayoutAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if(walletBatch == null)
                throw new InvalidOperationException("No admitted wallet payout batch is active");
            try
            {
                for(var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await connection.ExecuteAsync(new CommandDefinition(
                            "SELECT miningcore_payout_control.finish_batch(@token, @ownerId, @generation)",
                            new { token = walletBatch.Value, ownerId, generation }, commandTimeout: 5, cancellationToken: ct));
                        break;
                    }
                    catch(Exception ex) when(attempt < 2 && !ct.IsCancellationRequested &&
                        connection.State == ConnectionState.Open &&
                        (ex is NpgsqlException { IsTransient: true } || ex is TimeoutException))
                    {
                        // Idempotent completion may be retried only on the original
                        // guard session. Never reconnect or retry a wallet request.
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct);
                    }
                }
                walletBatch = null;
                CompleteFinancialOperation();
            }
            catch(Exception ex)
            {
                MarkFinancialOutcomeUncertain();
                throw new PayoutOutcomeUncertainException(
                    "Wallet batch completion could not be established. Retain ownership and reconcile wallet and accounting evidence before resuming.", ex);
            }
        }
        finally { gate.Release(); }
    }

    public string AcquisitionFailure { get; private set; }
    public bool RequiresRecovery { get; private set; }

    internal bool CanReleaseOwnership
    {
        get
        {
            lock(financialStateGate)
                return activeFinancialOperations == 0 && !financialOutcomeUncertain;
        }
    }

    public void BeginFinancialOperation()
    {
        lock(financialStateGate)
        {
            if(disposed != 0)
                throw new ObjectDisposedException(nameof(PostgresPayoutManagerLease));

            if(financialOutcomeUncertain)
                throw new InvalidOperationException(
                    "A previous wallet submission has an unknown outcome and requires reconciliation");

            activeFinancialOperations++;
        }
    }

    public void CompleteFinancialOperation()
    {
        lock(financialStateGate)
        {
            if(activeFinancialOperations <= 0)
                throw new InvalidOperationException("No payout financial operation is active");

            activeFinancialOperations--;
        }
    }

    public void MarkFinancialOutcomeUncertain()
    {
        lock(financialStateGate)
        {
            if(activeFinancialOperations > 0)
                activeFinancialOperations--;

            financialOutcomeUncertain = true;
        }
    }

    public async Task<bool> TryAcquireAsync(CancellationToken ct)
    {
        if(Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(PostgresPayoutManagerLease));
        await gate.WaitAsync(ct);

        try
        {
            if(acquired)
                return true;

            AcquisitionFailure = null;
            RequiresRecovery = false;

            var candidate = cf is PgConnectionFactory postgres
                ? await postgres.OpenDedicatedConnectionAsync(ct)
                : await cf.OpenConnectionAsync();
            var advisoryLockHeld = false;
            var retainCandidate = false;

            try
            {
                var command = new CommandDefinition(
                    "SELECT pg_try_advisory_lock(@lockNamespace, @lockKey)",
                    new { lockNamespace = LockNamespace, lockKey = LockKey },
                    cancellationToken: ct);
                var locked = await candidate.ExecuteScalarAsync<bool>(command);
                advisoryLockHeld = locked;

                if(!locked)
                {
                    var currentOwner = await TryReadOwnershipAsync(candidate, null, ct);
                    AcquisitionFailure = DescribeOwnershipConflict(currentOwner, true);
                    logger.Warn(() => AcquisitionFailure);
                    return false;
                }

                WalletLedger.Snapshot walletLedger=null;
                using(var tx = candidate.BeginTransaction())
                {
                    PayoutManagerOwnership currentOwner = null;
                    const string verifyPaymentBatchSchema = @"SELECT EXISTS(
                        SELECT 1
                        FROM pg_constraint con
                        JOIN pg_class rel ON rel.oid = con.conrelid
                        JOIN pg_namespace ns ON ns.oid = rel.relnamespace
                        JOIN pg_index idx ON idx.indexrelid = con.conindid
                        WHERE ns.nspname = current_schema()
                          AND rel.relname = 'payment_batches'
                          AND con.contype = 'p'
                          AND NOT con.condeferrable
                          AND idx.indisunique
                          AND idx.indisvalid
                          AND idx.indisready
                          AND idx.indimmediate
                          AND pg_get_constraintdef(con.oid) ILIKE
                              'PRIMARY KEY (poolid, transactionconfirmationdata)%')";
                    var paymentBatchSchemaValid = await candidate.ExecuteScalarAsync<bool>(
                        new CommandDefinition(verifyPaymentBatchSchema,
                            transaction: tx, cancellationToken: ct));

                    if(!paymentBatchSchemaValid)
                        throw new InvalidOperationException(
                            "The payment-batch idempotency schema is missing or malformed. Apply " +
                            "src/Miningcore/Persistence/Postgres/Scripts/add_payout_manager_ownership.sql before enabling payment processing.");

                    const string ensureRow = @"INSERT INTO payout_manager_ownership(
                            id, generation, owner_id, owner_host, owner_process_id, acquired, released)
                        VALUES(1, 0, NULL, NULL, NULL, NULL, NULL)
                        ON CONFLICT(id) DO NOTHING";
                    await candidate.ExecuteAsync(new CommandDefinition(ensureRow,
                        transaction: tx, cancellationToken: ct));

                    const string acquireOwnership = @"UPDATE payout_manager_ownership
                        SET generation = generation + 1,
                            owner_id = @ownerId,
                            owner_host = @ownerHost,
                            owner_process_id = @ownerProcessId,
                            acquired = now(),
                            released = NULL
                        WHERE id = 1 AND owner_id IS NULL
                        RETURNING generation";
                    generation = await candidate.QuerySingleOrDefaultAsync<long>(
                        new CommandDefinition(acquireOwnership, new
                        {
                            ownerId,
                            ownerHost = Environment.MachineName,
                            ownerProcessId = Environment.ProcessId,
                        }, tx, cancellationToken: ct));

                    if(generation == 0)
                    {
                        RequiresRecovery = true;
                        currentOwner = await ReadOwnershipAsync(candidate, tx, ct);
                        tx.Rollback();
                        AcquisitionFailure = DescribeOwnershipConflict(currentOwner, false);
                        logger.Warn(() => AcquisitionFailure);
                    }
                    else
                    {
                        if(cf is PgConnectionFactory factory)
                        {
                            walletLedger=await WalletLedger.CaptureAsync(candidate,tx,ct);
                            if(factory.IsLocalPayoutProcessor && (walletLedger.JournalOrigin == null || walletLedger.Intake == null))
                                throw new InvalidDataException("Cannot acquire payout ownership: verify shares, blocks and the share_recovery_imports manifest. A TCP proxy with a Unix-socket backend cannot identify the server; connect directly to its Unix socket or use a TCP backend.");
                            if(factory.IsLocalPayoutProcessor && walletLedger.Wallet == null)
                                throw new InvalidDataException("Cannot acquire payout ownership: verify the accounting tables and restart the payout owner after schema changes");
                        }
                        tx.Commit();
                    }
                }

                if(generation == 0)
                    return false;

                if(cf is PgConnectionFactory financial)
                    financial.BindPayoutLease(candidate, ownerId, generation, LockNamespace, LockKey,walletLedger);
                connection = candidate;
                acquired = true;
                retainCandidate = true;
                AcquisitionFailure = null;
                logger.Info(() => $"Acquired durable PostgreSQL payout-manager ownership generation {generation} [{ownerId}]");
                return true;
            }

            catch(PostgresException ex) when(ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                throw new InvalidOperationException(
                    "The payout-manager ownership schema is missing. Apply " +
                    "src/Miningcore/Persistence/Postgres/Scripts/add_payout_manager_ownership.sql before enabling payment processing.", ex);
            }

            catch(PostgresException ex) when(ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new InvalidOperationException(
                    "The configured PostgreSQL role cannot use the payout-manager ownership schema. " +
                    "The database owner should match persistence.postgres.user; rerun " +
                    "src/Miningcore/Persistence/Postgres/Scripts/add_payout_manager_ownership.sql " +
                    "as a PostgreSQL administrator after correcting ownership, or grant that role " +
                    "SELECT, INSERT and UPDATE on payout_manager_ownership plus SELECT and INSERT " +
                    "on payment_batches and share_recovery_imports.", ex);
            }

            finally
            {
                if(!retainCandidate)
                {
                    if(advisoryLockHeld)
                        await ReleaseAdvisoryLockAsync(candidate);

                    candidate.Dispose();
                }
            }
        }

        finally
        {
            gate.Release();
        }
    }

    private static async Task ReleaseAdvisoryLockAsync(IDbConnection candidate)
    {
        if(candidate.State != ConnectionState.Open)
            return;

        try
        {
            const string release =
                "SELECT pg_advisory_unlock(@lockNamespace, @lockKey)";
            var released = await candidate.ExecuteScalarAsync<bool>(new CommandDefinition(
                release, new { lockNamespace = LockNamespace, lockKey = LockKey },
                commandTimeout: 5));

            if(!released)
                logger.Warn(() => "The PostgreSQL payout-manager guard session no longer held its advisory lock during cleanup");
        }

        catch(Exception ex)
        {
            // A pooled session must never be returned while it may still own the lock.
            // Clearing its pool forces this connector closed when it is disposed below.
            if(candidate is NpgsqlConnection npgsqlConnection)
                NpgsqlConnection.ClearPool(npgsqlConnection);

            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PostgresPayoutManagerLease.ReleaseAdvisoryLockAsync", failure: ex);
        }
    }

    private static async Task<PayoutManagerOwnership> TryReadOwnershipAsync(
        IDbConnection candidate, IDbTransaction tx, CancellationToken ct)
    {
        try
        {
            return await ReadOwnershipAsync(candidate, tx, ct);
        }

        catch(Exception ex) when(ex is not OperationCanceledException)
        {
            RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Debug, "PostgresPayoutManagerLease.TryReadOwnershipAsync", failure: ex);
            return null;
        }
    }

    private static Task<PayoutManagerOwnership> ReadOwnershipAsync(IDbConnection candidate,
        IDbTransaction tx, CancellationToken ct)
    {
        const string query = @"SELECT generation AS Generation,
                owner_id AS OwnerId,
                owner_host AS OwnerHost,
                owner_process_id AS OwnerProcessId,
                acquired AS Acquired
            FROM payout_manager_ownership
            WHERE id = 1";

        return candidate.QuerySingleOrDefaultAsync<PayoutManagerOwnership>(
            new CommandDefinition(query, transaction: tx, cancellationToken: ct));
    }

    private static string DescribeOwnershipConflict(PayoutManagerOwnership owner,
        bool advisoryLockHeld)
    {
        var conflict = advisoryLockHeld
            ? "Another payout manager currently holds the PostgreSQL advisory lock."
            : "A durable payout-manager ownership marker remains without the advisory lock.";
        var recovery = "Run exactly one payout/reconciliation processor per database. " +
            "Clear a durable marker only after confirming the recorded process is dead and reconciling any wallet submission with an uncertain outcome. " +
            PayoutOwnershipRecoveryAssistant.RecoveryHint;

        if(owner?.OwnerId == null)
            return $"{conflict} {recovery}";

        var host = string.IsNullOrWhiteSpace(owner.OwnerHost) ? "unknown" : owner.OwnerHost;
        var process = owner.OwnerProcessId?.ToString() ?? "unknown";
        var acquired = owner.Acquired?.ToString("O") ?? "unknown";

        return $"{conflict} Recorded owner: generation {owner.Generation}, host {host}, " +
            $"process {process}, acquired {acquired}, token {owner.OwnerId}. {recovery}";
    }

    private sealed class PayoutManagerOwnership
    {
        public long Generation { get; set; }
        public Guid? OwnerId { get; set; }
        public string OwnerHost { get; set; }
        public int? OwnerProcessId { get; set; }
        public DateTime? Acquired { get; set; }
    }

    public async Task EnsureHeldAsync(CancellationToken ct)
    {
        if(Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(PostgresPayoutManagerLease));
        await gate.WaitAsync(ct);

        try
        {
            if(!acquired || connection == null || connection.State != ConnectionState.Open)
                throw new InvalidOperationException(
                    "The PostgreSQL payout-manager guard session is no longer available");

            const string query = @"SELECT EXISTS(
                    SELECT 1 FROM payout_manager_ownership
                    WHERE id = 1 AND owner_id = @ownerId AND generation = @generation)";
            var held = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(query,
                new { ownerId, generation }, cancellationToken: ct));

            if(!held)
                throw new InvalidOperationException(
                    "The durable PostgreSQL payout-manager ownership token no longer matches this process");
        }

        catch(Exception ex) when(ex is not OperationCanceledException)
        {
            acquired = false;
            throw new InvalidOperationException(
                "Lost the PostgreSQL payout-manager guard session; payment processing is stopping before the next cycle",
                ex);
        }

        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool retainOwnership;

        lock(financialStateGate)
        {
            if(disposed != 0)
                return;

            disposed = 1;
            retainOwnership = activeFinancialOperations > 0 || financialOutcomeUncertain;
        }

        await gate.WaitAsync();

        try
        {
            if(connection != null)
            {
                if(acquired && connection.State == ConnectionState.Open && !retainOwnership)
                {
                    try
                    {
                        const string release = @"UPDATE payout_manager_ownership
                            SET owner_id = NULL,
                                owner_host = NULL,
                                owner_process_id = NULL,
                                released = now()
                            WHERE id = 1 AND owner_id = @ownerId AND generation = @generation";
                        var released = await connection.ExecuteAsync(new CommandDefinition(release,
                            new { ownerId, generation }, commandTimeout: 5));

                        if(released == 0)
                            logger.Error(() => "Unable to clear durable payout-manager ownership because the stored token changed");
                    }

                    catch(Exception ex)
                    {
                        // Fail closed. Leaving the durable row owned prevents an unsafe
                        // replacement process from starting after an uncertain shutdown.
                        RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "PostgresPayoutManagerLease.DisposeAsync", failure: ex);
                    }
                }

                else if(retainOwnership)
                {
                    logger.Error(() => "Retaining durable payout-manager ownership because a wallet submission is still active or has an unknown outcome. Reconcile wallet history before manual release");
                }

                await ReleaseAdvisoryLockAsync(connection);
                connection.Dispose();
                if(cf is PgConnectionFactory financial) financial.UnbindPayoutLease(ownerId);
                connection = null;
            }

            acquired = false;
        }

        finally
        {
            gate.Release();
            gate.Dispose();
        }
    }
}
