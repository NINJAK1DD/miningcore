using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using AutoMapper;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Zano;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Notifications;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests;

[Collection(IntegrationDeadlineCollection.Name)]
public partial class ProgramPoolTemplateTests
{
    // Frozen SHA-256 digests of the pre-Zano ordinary-v2 encoding on dev.
    [Theory]
    [InlineData("BTC", "79F574C423B1CD367DF0E737112209120E62116F2A12C7A7D05ACEC2E343A7E7")]
    [InlineData("BCH", "0D568C9F50B28CA9A8C140CE08F3805E9B4975A09564DFA97CA409467C368608")]
    [InlineData("LTC", "A10101836DD3BC6C1378D0DCCB096102C45B03527E9FB0831F8281CA37FC7403")]
    [InlineData("DOGE", "41B2D5317BA316555DD145933DC475486D0BF98290D3764A74F3254ED0DC8E64")]
    public void ZanoPolicyExtension_PreservesExistingCustodialDigests(string symbol, string digest)
    {
        var pool = new PoolConfig { Id = "policy", Template = new BitcoinTemplate { Symbol = symbol },
            PaymentProcessing = new() { Enabled = true, PayoutScheme = PayoutScheme.SOLO } };
        Assert.Equal("ordinary-v2:SOLO:" + digest, OrdinaryRewardPolicy.Capture(pool));
    }

    [Fact]
    public void ZanoWalletFee_SplitsIndivisibleAtomsWithoutOvercharging()
    {
        const ulong fee = 10000000000;
        Assert.Equal(3333333334UL, ZanoPayoutHandler.FeeShare(fee, 3, 0));
        Assert.Equal(3333333333UL, ZanoPayoutHandler.FeeShare(fee, 3, 1));
        Assert.Equal(3333333333UL, ZanoPayoutHandler.FeeShare(fee, 3, 2));
        Assert.Equal(0UL, ZanoPayoutHandler.FeeShare(1, 3, 1));
    }

    [Fact]
    public void ZanoMixedFeeEligibilityPaysValidRecipients()
    {
        const decimal unit = 1000000000000m;
        const ulong fee = 10000000000;
        static Miningcore.Persistence.Model.Balance Row(decimal amount) => new() { Amount = amount };
        var large = Row(1);
        Assert.Same(large, Assert.Single(ZanoPayoutHandler.EligibleBalances([large, Row(.0045m), Row(.003m)], unit, fee)));
        Assert.Empty(ZanoPayoutHandler.EligibleBalances([Row(.005m), Row(.005m)], unit, fee));
        Assert.Empty(ZanoPayoutHandler.EligibleBalances([Row(.01m)], unit, fee));
        Assert.Equal(2, ZanoPayoutHandler.EligibleBalances([large, Row(.006m)], unit, fee).Length);
        Assert.Single(ZanoPayoutHandler.EligibleBalances([Row(.001m), Row(decimal.MaxValue), Row(.0000000000001m)], unit, 0));
    }

    [Fact]
    public void ZanoDeployment_BindsUnitsAndRejectsMissingAddressPrefixes()
    {
        var coin = new ZanoCoinTemplate { AddressPrefix = 197, AddressPrefixTestnet = 42, AddressPrefixIntegrated = 17,
            SmallestUnit = 1000000000000m, BlockrewardMultiplier = 1 };
        var pool = new PoolConfig { Id = "zano", Template = coin, PaymentProcessing = new() { PayoutScheme = PayoutScheme.SOLO } };
        var policy = OrdinaryRewardPolicy.Capture(pool);
        pool.Extra = new Dictionary<string, object> { ["zanoNetwork"] = "testnet" };
        Assert.NotEqual(policy, OrdinaryRewardPolicy.Capture(pool));
        pool.Extra["zanoNetwork"] = "unknown";
        Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Capture(pool));
        pool.Extra["zanoNetwork"] = "mainnet";
        Assert.Equal(policy, OrdinaryRewardPolicy.Capture(pool));
        coin.BlockrewardMultiplier = 0.5m;
        Assert.NotEqual(policy, OrdinaryRewardPolicy.Capture(pool));
        coin.BlockrewardMultiplier = 1.00m;
        Assert.Equal(policy, OrdinaryRewardPolicy.Capture(pool));
        foreach(var value in new[] { -1m, 0m, 1.1m, .0000000000001m, decimal.MaxValue })
        {
            coin.BlockrewardMultiplier = value;
            Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Capture(pool));
        }
        coin.BlockrewardMultiplier = 1;
        pool.PaymentProcessing.Extra = new Dictionary<string, object> { ["keepTransactionFees"] = false,
            ["maxFee"] = 10000000000UL, ["maximumDestinationPerTransfer"] = 31 };
        Assert.Equal(policy, OrdinaryRewardPolicy.Capture(pool));
        foreach(var fee in new[] { 0UL, 1UL, 9999999999UL })
        {
            pool.PaymentProcessing.Extra["maxFee"] = fee;
            Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Capture(pool));
        }
        pool.PaymentProcessing.Extra["maxFee"] = 10000000001UL;
        Assert.NotEqual(policy, OrdinaryRewardPolicy.Capture(pool));
        foreach(var raw in new[] { "{}", "{minimum_fee:0}", "{minimum_fee:'1'}", "{minimum_fee:10000000002}" })
            Assert.Throws<PoolStartupException>(() => ZanoDeployment.VerifyNetworkFee(pool,
                Newtonsoft.Json.Linq.JObject.Parse(raw), 10000000001UL));
        foreach(var count in new[] { -1, 0, 32, 256, int.MaxValue })
        {
            pool.PaymentProcessing.Extra["maximumDestinationPerTransfer"] = count;
            Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Capture(pool));
        }
        pool.PaymentProcessing.Extra["maximumDestinationPerTransfer"] = 1;
        Assert.Equal(1, ZanoDeployment.WalletTerms(pool).MaximumDestinationPerTransfer);
        pool.PaymentProcessing.Extra = null;
        Assert.True(ZanoPayoutHandler.TryReward(1, coin, out var atom));
        Assert.Equal(0.000000000001m, atom);
        coin.BlockrewardMultiplier = 0.9999999999999999999999999999m;
        Assert.False(ZanoPayoutHandler.TryReward(ulong.MaxValue, coin, out _));
        coin.BlockrewardMultiplier = 1;
        foreach(var value in new[] { -1m, 0m, 1.1m, 999999999999m, 10000000000000m, decimal.MaxValue })
        {
            coin.SmallestUnit = value;
            Assert.Throws<PoolStartupException>(() => OrdinaryRewardPolicy.Capture(pool));
        }
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Classify(coin, ZanoNetworkType.Main, 0, 0));
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Classify(coin, ZanoNetworkType.Test, 197, 0));
        Assert.Equal(ZanoAddressKind.Invalid, ZanoAddress.Classify(coin, null, 197, 17));
        Assert.Equal(ZanoAddressKind.Standard, ZanoAddress.Classify(coin, ZanoNetworkType.Test, 42, 0));
        Assert.Equal(ZanoAddressKind.Integrated, ZanoAddress.Classify(coin, ZanoNetworkType.Main, 0, 17));
    }

    [Fact]
    public void ZanoDeployment_UsesResolvedFamilyNotWalletSwitchesOrCoinName()
    {
        var pool = new PoolConfig { Id = "custom-z", Coin = "alias", Enabled = true, EnableInternalStratum = true };
        var cluster = new ClusterConfig { Pools = [pool], Persistence = new() { Postgres = new() } };
        Program.AssignPoolTemplates(cluster.Pools, new Dictionary<string, CoinTemplate> { ["alias"] = new ZanoCoinTemplate
            { SmallestUnit = 1_000_000_000_000m, BlockrewardMultiplier = 1m } });
        void Refused()
        {
            var ex = Assert.Throws<PoolStartupException>(() => ZanoDeployment.Validate(cluster));
            Assert.Contains("#334", ex.Message);
            Assert.Contains(pool.Id, ex.Message);
        }
        Refused();
        foreach(var scheme in Enum.GetValues<PayoutScheme>().Append((PayoutScheme) 0).Append((PayoutScheme) 999))
        foreach(var local in new[] { false, true })
        foreach(var global in new[] { false, true })
        foreach(var paused in new[] { false, true })
        {
            pool.PaymentProcessing = new() { Enabled = local, PayoutScheme = scheme };
            cluster.PaymentProcessing = new() { Enabled = global, Paused = paused };
            if(scheme == PayoutScheme.SOLO)
                ZanoDeployment.Validate(cluster);
            else
                Refused();
            Assert.Equal(scheme, pool.PaymentProcessing.PayoutScheme);
        }
        pool.PaymentProcessing.PayoutScheme = PayoutScheme.SOLO;
        foreach(var separator in new[] { ".", "#" })
        {
            pool.RewardRecipients = [new() { Address = "standard" + separator + new string('a', 64), Percentage = 1 }];
            pool.PaymentProcessing.Enabled = false;
            Refused();
        }
        pool.RewardRecipients = [];
        pool.EnableInternalStratum = false;
        Refused();
        pool.EnableInternalStratum = true;
        cluster.ShareRelay = new();
        Refused();
        cluster.ShareRelay = null;
        cluster.ShareRelays = [new()];
        Refused();
        cluster.ShareRelays = null;
        pool.Extra = new Dictionary<string, object> { ["btStream"] = new Newtonsoft.Json.Linq.JObject() };
        Refused();
        pool.Extra = null;
        cluster.Persistence = null;
        Refused();
        pool.Enabled = false;
        pool.PaymentProcessing.PayoutScheme = PayoutScheme.PPLNS;
        cluster.Pools = [pool, new PoolConfig { Enabled = true, Coin = "zano", Template = new BitcoinTemplate(),
            PaymentProcessing = new() { PayoutScheme = PayoutScheme.PROP } }];
        ZanoDeployment.Validate(cluster);
    }

    [Fact]
    public async Task RecoveryMode_StopsHostAndSkipsNormalBackgroundServices()
    {
        var recovered = false;
        var stopped = false;

        await Program.RunRecoveryModeAsync(() =>
        {
            recovered = true;
            return Task.CompletedTask;
        }, () => stopped = true);

        Assert.True(recovered);
        Assert.True(stopped);
        Assert.False(Program.ShouldConfigureBackgroundServices(true));
        Assert.True(Program.ShouldConfigureBackgroundServices(false));
        Assert.False(Program.ShouldConfigureApi(true, null));
        Assert.False(Program.ShouldConfigureApi(true, new ApiConfig { Enabled = true }));
        Assert.True(Program.ShouldConfigureApi(false, null));
        Assert.True(Program.ShouldConfigureApi(false, new ApiConfig { Enabled = true }));
        Assert.False(Program.ShouldConfigureApi(false, new ApiConfig { Enabled = false }));
    }

    [Fact]
    public async Task RecoveryMode_StopsHostWhenImportFails()
    {
        var stopped = false;
        var exitCode = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.RunRecoveryModeAsync(
                () => throw new InvalidOperationException("import failed"),
                () => stopped = true,
                code => exitCode = code));

        Assert.True(stopped);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task RecoveryMode_MissingCoinTemplateStillImportsAndStopsSuccessfully()
    {
        var recovered = false;
        var stopped = false;
        Exception templateWarning = null;
        var pool = new PoolConfig { Id = "bitcoin-recovery" };
        var share = new Share
        {
            PoolId = pool.Id,
            Miner = "recovery-miner",
            AccountingId = ShareAccounting.CreateId(),
            AccountingRole = ShareAccountingRole.Single,
            Difficulty = 1,
            NetworkDifficulty = 1,
            RewardBasisSatoshis = 100_000_000,
            PpsCalculatedAmount = 1,
            Created = DateTime.UtcNow,
        };
        Miningcore.Persistence.Model.PpsShareCredit recoveredCredit = null;

        var exitCode = await Program.RunStartupBoundaryAsync(
            () => Program.RunRecoveryModeAsync(
                () => Program.RecoverSharesWithBestEffortTemplatesAsync(
                    () => throw new FileNotFoundException("optional coin template is missing"),
                    () =>
                    {
                        recoveredCredit = ShareAccounting.CreatePpsCredit(pool, share,
                            allowMissingPpsConfiguration: true);
                        recovered = true;
                        return Task.CompletedTask;
                    },
                    ex => templateWarning = ex),
                () => stopped = true),
            _ => Task.CompletedTask,
            () => 0);

        Assert.True(recovered);
        Assert.True(stopped);
        Assert.Equal(0, exitCode);
        Assert.IsType<FileNotFoundException>(templateWarning);
        Assert.NotNull(recoveredCredit);
        Assert.Equal(1m, recoveredCredit.CalculatedAmount);
    }

    [Fact]
    public async Task RecoveryEntryPoint_UnreachablePostgresReturnsFailureAndPreservesJournal()
    {
        var config = MergedMiningCluster();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var blockRepository = Substitute.For<IBlockRepository>();
        connectionFactory.OpenConnectionAsync().Returns<Task<IDbConnection>>(_ =>
            throw new NpgsqlException("PostgreSQL is unavailable"));

        await AssertRecoveryPreflightFailurePreservesJournal(() =>
            Program.EnsureMergedMiningSchemaAsync(config, connectionFactory,
                blockRepository, CancellationToken.None));
    }

    [Fact]
    public async Task RecoveryEntryPoint_MissingMergedMiningIndexesReturnsFailureAndPreservesJournal()
    {
        var config = MergedMiningCluster();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var blockRepository = Substitute.For<IBlockRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        blockRepository.HasMergedMiningBlockIndexesAsync(connection,
            Arg.Any<CancellationToken>()).Returns(false);

        await AssertRecoveryPreflightFailurePreservesJournal(() =>
            Program.EnsureMergedMiningSchemaAsync(config, connectionFactory,
                blockRepository, CancellationToken.None));
    }

    [Fact]
    public async Task RecoveryEntryPoint_MissingRecoveryManifestSchemaReturnsFailureAndPreservesJournal()
    {
        var config = MergedMiningCluster();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var shareRepository = Substitute.For<IShareRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        shareRepository.HasRecoveryImportSchemaAsync(connection,
            Arg.Any<CancellationToken>()).Returns(false);

        await AssertRecoveryPreflightFailurePreservesJournal(() =>
            Program.EnsureShareRecoverySchemaAsync(true, config, connectionFactory,
                shareRepository, CancellationToken.None));

        await shareRepository.Received(1).HasRecoveryImportSchemaAsync(connection,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NormalStartup_DoesNotRequireRecoveryManifestPreflight()
    {
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var shareRepository = Substitute.For<IShareRepository>();

        await Program.EnsureShareRecoverySchemaAsync(false, MergedMiningCluster(),
            connectionFactory, shareRepository, CancellationToken.None);

        await connectionFactory.DidNotReceive().OpenConnectionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecorderNode_MissingEnabledPoolSharePartitionFailsStartup(
        bool relayReceiver)
    {
        var config = MergedMiningCluster(relayReceiver: relayReceiver);
        config.Pools = config.Pools.Concat(new[]
        {
            new PoolConfig { Id = "disabled-pool", Enabled = false },
        }).ToArray();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var shareRepository = Substitute.For<IShareRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        shareRepository.GetMissingSharePartitionsAsync(connection,
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { "ltc-solo" });

        var ex = await Assert.ThrowsAsync<PoolStartupException>(() =>
            Program.EnsureSharePartitionsAsync(false, config, connectionFactory,
                shareRepository, CancellationToken.None));

        Assert.Contains("ltc-solo", ex.Message);
        Assert.Contains("docs/database.md", ex.Message);
        await shareRepository.Received(1).GetMissingSharePartitionsAsync(connection,
            Arg.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "ltc-solo", "doge-solo" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnpartitionedOrCompleteShareTablePassesStartup()
    {
        var config = MergedMiningCluster();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var shareRepository = Substitute.For<IShareRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        shareRepository.GetMissingSharePartitionsAsync(connection,
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());

        await Program.EnsureSharePartitionsAsync(false, config, connectionFactory,
            shareRepository, CancellationToken.None);

        await connectionFactory.Received(1).OpenConnectionAsync();
    }

    [Fact]
    public async Task RelaySender_DoesNotRequireLocalSharePartitions()
    {
        var config = MergedMiningCluster(shareRelaySender: true);
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var shareRepository = Substitute.For<IShareRepository>();

        await Program.EnsureSharePartitionsAsync(false, config, connectionFactory,
            shareRepository, CancellationToken.None);

        await connectionFactory.DidNotReceive().OpenConnectionAsync();
        await shareRepository.DidNotReceive().GetMissingSharePartitionsAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IEnumerable<string>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoveryEntryPoint_MissingSharePartitionReturnsFailureAndPreservesJournal()
    {
        var config = MergedMiningCluster(shareRelaySender: true);
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var shareRepository = Substitute.For<IShareRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        shareRepository.GetMissingSharePartitionsAsync(connection,
                Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { "ltc-solo" });

        await AssertRecoveryPreflightFailurePreservesJournal(() =>
            Program.EnsureSharePartitionsAsync(true, config, connectionFactory,
                shareRepository, CancellationToken.None));
    }

    [Fact]
    public async Task RecoveryEntryPoint_MalformedDatabaseConfigurationReturnsFailureAndPreservesJournal()
    {
        await AssertRecoveryPreflightFailurePreservesJournal(() =>
            throw new FormatException("malformed PostgreSQL configuration"));
    }

    [Fact]
    public async Task EntryPoint_EscapedCancellationReturnsFailure()
    {
        var reported = false;

        var exitCode = await Program.RunStartupBoundaryAsync(
            () => throw new OperationCanceledException(),
            _ =>
            {
                reported = true;
                return Task.CompletedTask;
            },
            () => 0);

        Assert.Equal(1, exitCode);
        Assert.True(reported);
    }

    [Fact]
    public async Task EntryPoint_ReturnsRecoveryFailureCodeAfterHostStopsCleanly()
    {
        var exitCode = await Program.RunStartupBoundaryAsync(
            () => Task.CompletedTask,
            _ => Task.CompletedTask,
            () => 1);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task PoolStartupFailure_StopsRealHostWithFailureExitCode()
    {
        var processStatus = new ProcessStatus();
        Exception reported = null;

        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IProcessStatus>(processStatus);
                services.AddSingleton(sp => new Program(
                    Substitute.For<IComponentContext>(),
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    processStatus,
                    _ =>
                    {
                        Program.StopApplicationAsFailure(processStatus,
                            sp.GetRequiredService<IHostApplicationLifetime>()
                                .StopApplication);
                        return Task.CompletedTask;
                    }));
                services.AddHostedService(sp => sp.GetRequiredService<Program>());
            })
            .Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        var exitCode = await Program.RunStartupBoundaryAsync(
            () => host.RunAsync(),
            ex =>
            {
                reported = ex;
                return Task.CompletedTask;
            },
            () => processStatus.ExitCode);

        Assert.Equal(1, exitCode);
        Assert.Equal(1, processStatus.ExitCode);
        Assert.Null(reported);
        Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PoolSupervisor_FaultOrUnexpectedReturnStopsRealHostAndSibling(
        bool throws)
    {
        var processStatus = new ProcessStatus();
        var siblingStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IProcessStatus>(processStatus);
                services.AddSingleton(sp => new Program(
                    Substitute.For<IComponentContext>(),
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    processStatus,
                    ct => Program.SupervisePoolLifetimesAsync(new[]
                    {
                        new KeyValuePair<string, Func<CancellationToken, Task>>(
                            "ltc-solo", async _ =>
                            {
                                await siblingStarted.Task;

                                if(throws)
                                    throw new PoolStartupException(
                                        "simulated parent pool failure", "ltc-solo");
                            }),
                        new KeyValuePair<string, Func<CancellationToken, Task>>(
                            "doge-solo", async siblingToken =>
                            {
                                siblingStarted.TrySetResult(true);

                                try
                                {
                                    await Task.Delay(Timeout.InfiniteTimeSpan,
                                        siblingToken);
                                }
                                catch(OperationCanceledException) when(
                                    siblingToken.IsCancellationRequested)
                                {
                                    siblingCancelled.TrySetResult(true);
                                    throw;
                                }
                            }),
                    }, ct, processStatus,
                    sp.GetRequiredService<IHostApplicationLifetime>()
                        .StopApplication)));
                services.AddHostedService(sp => sp.GetRequiredService<Program>());
            })
            .Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        var exitCode = await Program.RunStartupBoundaryAsync(
                () => host.RunAsync(),
                _ => Task.CompletedTask,
                () => processStatus.ExitCode)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, exitCode);
        Assert.Equal(1, processStatus.ExitCode);
        Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.True(siblingCancelled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task PoolSupervisor_DeliberateHostStopDrainsHealthyPoolsSuccessfully()
    {
        var processStatus = new ProcessStatus();
        var poolsStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount = 0;

        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IProcessStatus>(processStatus);
                services.AddSingleton(sp => new Program(
                    Substitute.For<IComponentContext>(),
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    processStatus,
                    ct => Program.SupervisePoolLifetimesAsync(
                        new[] { "ltc-solo", "doge-solo" }.Select(poolId =>
                            new KeyValuePair<string, Func<CancellationToken, Task>>(
                                poolId, async poolToken =>
                                {
                                    if(Interlocked.Increment(ref startedCount) == 2)
                                        poolsStarted.TrySetResult(true);

                                    await Task.Delay(Timeout.InfiniteTimeSpan,
                                        poolToken);
                                })),
                        ct, processStatus,
                        sp.GetRequiredService<IHostApplicationLifetime>()
                            .StopApplication)));
                services.AddHostedService(sp => sp.GetRequiredService<Program>());
            })
            .Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var run = Program.RunStartupBoundaryAsync(
            () => host.RunAsync(),
            _ => Task.CompletedTask,
            () => processStatus.ExitCode);

        await poolsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifetime.StopApplication();
        var exitCode = await run.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, exitCode);
        Assert.Equal(0, processStatus.ExitCode);
    }

    [Fact]
    public async Task CandidatePersistenceFailure_StopsRealHostAndDrainsSiblingPool()
    {
        // This is a deadlock watchdog, not a production timing assertion. The test performs a
        // write-through recovery-journal flush while the complete test assembly (including native
        // hashing and PostgreSQL integration tests) runs in parallel on shared CI hardware.
        var hostTestTimeout = TimeSpan.FromSeconds(10);
        var recoveryFilename = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var processStatus = new ProcessStatus();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var shareRepository = Substitute.For<IShareRepository>();
        var blockRepository = Substitute.For<IBlockRepository>();
        var messageBus = Substitute.For<IMessageBus>();
        var mapper = AutoMapperFactory.CreateMapper();
        var databaseAttempt = new TaskCompletionSource<IDbConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateAvailable = new TaskCompletionSource<Task>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateDrained = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception reportedFailure = null;
        connectionFactory.OpenConnectionAsync().Returns(databaseAttempt.Task);

        async Task RunSiblingPoolAsync(CancellationToken ct)
        {
            siblingStarted.TrySetResult(true);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                siblingCancelled.TrySetResult(true);
            }

            var candidateOperation = await candidateAvailable.Task;

            try
            {
                await candidateOperation;
            }
            catch(InvalidOperationException)
            {
                // The manager drain observes the original candidate-persistence failure after
                // the fatal handler has requested host shutdown.
            }

            candidateDrained.TrySetResult(true);
        }

        try
        {
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IProcessStatus>(processStatus);
                    Program.ConfigureHostShutdown(services);
                    services.AddSingleton(sp => new Program(
                        Substitute.For<IComponentContext>(),
                        sp.GetRequiredService<IHostApplicationLifetime>(),
                        processStatus, RunSiblingPoolAsync));
                    Program.ConfigureMiningShutdownCoordinator(services);
                })
                .Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var applicationStopping = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var stoppingRegistration = lifetime.ApplicationStopping.Register(() =>
                applicationStopping.TrySetResult(true));
            var failureHandler = new CandidatePersistenceFailureHandler(
                new MiningFailStopCoordinator(processStatus, lifetime),
                new Lazy<ICriticalNotificationSender>(() =>
                    Substitute.For<ICriticalNotificationSender>()),
                Substitute.For<IShareRecoveryFatalState>());
            var recorder = new ShareRecorder(connectionFactory, mapper,
                new JsonSerializerSettings(), shareRepository, blockRepository,
                new ClusterConfig
                {
                    Pools = Array.Empty<PoolConfig>(),
                    ShareRecoveryFile = recoveryFilename,
                }, messageBus, failureHandler);
            var candidate = new Miningcore.Blockchain.Share
            {
                PoolId = "doge-solo",
                Miner = "DFullHostBeneficiary",
                BlockHeight = 456,
                BlockHash = "full-host-doge-block",
                BlockType = "auxpow",
                IsBlockCandidate = true,
                BlockOnly = true,
                TransactionConfirmationData =
                    "auxpow-block:full-host-doge-block",
            };
            var hostRun = Program.RunStartupBoundaryAsync(
                () => host.RunAsync(),
                ex =>
                {
                    reportedFailure = ex;
                    return Task.CompletedTask;
                },
                () => processStatus.ExitCode);

            await siblingStarted.Task.WaitAsync(hostTestTimeout);
            var candidatePersistence = recorder.PersistBlockCandidateAsync(candidate);
            candidateAvailable.TrySetResult(candidatePersistence);
            databaseAttempt.TrySetException(new InvalidOperationException(
                "simulated full-host candidate database failure"));

            var persistenceError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                candidatePersistence).WaitAsync(hostTestTimeout);
            var exitCode = await hostRun.WaitAsync(hostTestTimeout);

            Assert.Contains("full-host candidate", persistenceError.Message);
            Assert.Equal(1, exitCode);
            Assert.Equal(1, processStatus.ExitCode);
            Assert.Null(reportedFailure);
            Assert.True(applicationStopping.Task.IsCompletedSuccessfully);
            Assert.True(siblingCancelled.Task.IsCompletedSuccessfully);
            Assert.True(candidateDrained.Task.IsCompletedSuccessfully);
            var recovered = (await File.ReadAllLinesAsync(recoveryFilename))
                .Where(line => !string.IsNullOrWhiteSpace(line) &&
                    !line.StartsWith('#'))
                .Select(JsonConvert.DeserializeObject<Miningcore.Blockchain.Share>)
                .Single();
            Assert.Equal(candidate.PoolId, recovered.PoolId);
            Assert.Equal(candidate.Miner, recovered.Miner);
            Assert.Equal(candidate.BlockHash, recovered.BlockHash);
            Assert.Equal(candidate.BlockType, recovered.BlockType);
            Assert.Equal(candidate.TransactionConfirmationData,
                recovered.TransactionConfirmationData);
        }
        finally
        {
            databaseAttempt.TrySetCanceled();
            File.Delete(recoveryFilename);
        }
    }

    [Fact]
    public async Task NormalStopApplication_RealHostReturnsSuccess()
    {
        var processStatus = new ProcessStatus();

        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IProcessStatus>(processStatus);
                services.AddSingleton(sp => new Program(
                    Substitute.For<IComponentContext>(),
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    processStatus,
                    _ =>
                    {
                        sp.GetRequiredService<IHostApplicationLifetime>()
                            .StopApplication();
                        return Task.CompletedTask;
                    }));
                services.AddHostedService(sp => sp.GetRequiredService<Program>());
            })
            .Build();

        var exitCode = await Program.RunStartupBoundaryAsync(
            () => host.RunAsync(),
            _ => Task.CompletedTask,
            () => processStatus.ExitCode);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, processStatus.ExitCode);
    }

    [Fact]
    public async Task ShutdownTimeout_RealHostReturnsFailure()
    {
        var processStatus = new ProcessStatus();
        var blockingService = new BlockingStopService();
        Exception reported = null;

        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options =>
                    options.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
                services.AddSingleton<IProcessStatus>(processStatus);
                services.AddSingleton(blockingService);
                services.AddSingleton<IHostedService>(blockingService);
            })
            .Build();

        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var run = Program.RunStartupBoundaryAsync(
            () => host.RunAsync(),
            ex =>
            {
                reported = ex;
                return Task.CompletedTask;
            },
            () => processStatus.ExitCode);

        await blockingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifetime.StopApplication();

        var exitCode = await run.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, exitCode);
        Assert.NotNull(reported);
        Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.True(blockingService.StopCancellationObserved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AssignPoolTemplates_IsIndependentOfParentAuxiliaryOrder(bool parentFirst)
    {
        var litecoin = new BitcoinTemplate { Symbol = "LTC", Family = CoinFamily.Bitcoin };
        var dogecoin = new BitcoinTemplate { Symbol = "DOGE", Family = CoinFamily.Bitcoin };
        var parent = new PoolConfig { Id = "ltc-solo", Coin = "litecoin", Enabled = true };
        var auxiliary = new PoolConfig { Id = "doge-solo", Coin = "dogecoin", Enabled = true };
        var pools = parentFirst
            ? new[] { parent, auxiliary }
            : new[] { auxiliary, parent };
        var templates = new Dictionary<string, CoinTemplate>
        {
            ["litecoin"] = litecoin,
            ["dogecoin"] = dogecoin,
        };

        Program.AssignPoolTemplates(pools, templates);

        Assert.Same(litecoin, parent.Template);
        Assert.Same(dogecoin, auxiliary.Template);
    }

    [Fact]
    public void AssignPoolTemplates_RejectsUndefinedCoinBeforePoolStartup()
    {
        var pool = new PoolConfig { Id = "missing", Coin = "undefined", Enabled = true };

        var ex = Assert.Throws<PoolStartupException>(() =>
            Program.AssignPoolTemplates(new[] { pool },
                new Dictionary<string, CoinTemplate>()));

        Assert.Equal(pool.Id, ex.PoolId);
    }

    [Fact]
    public void SharedAuxiliaryAllowsOnlyPureSoloPairs()
    {
        var config=MergedMiningCluster();
        var other=MergedMiningCluster().Pools[0];
        other.Id="ltc-other"; config.Pools=[..config.Pools,other];
        Program.ValidateMergedMiningDeployment(config);
        Assert.Empty(new ShareRelay.MergedRoutes(config).Contracts);
        foreach(var scheme in Enum.GetValues<PayoutScheme>().Where(s=>s!=PayoutScheme.SOLO))
            foreach(var side in config.Pools)
            {
                side.PaymentProcessing.PayoutScheme=scheme;
                var error=Assert.Throws<PoolStartupException>(()=>Program.ValidateMergedMiningDeployment(config));
                Assert.Equal("doge-solo",error.PoolId);
                foreach(var id in config.Pools.Select(p=>p.Id)) Assert.Contains(id,error.Message);
                Assert.Contains("distinct auxiliary pool ID",error.Message);
                Assert.Throws<PoolStartupException>(()=>new ShareRelay.MergedRoutes(config));
                side.PaymentProcessing.PayoutScheme=PayoutScheme.SOLO;
            }
        var secondAux=MergedMiningCluster().Pools[1]; secondAux.Id="doge-other";
        config.Pools=[..config.Pools,secondAux];
        other.Extra["mergedMining"]=new {enabled=true,auxPoolId=secondAux.Id};
        other.PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        config.Pools[0].PaymentProcessing.PayoutScheme=PayoutScheme.PPLNS;
        var routes=new ShareRelay.MergedRoutes(config);
        Assert.Equal("doge-other",routes.ForParent(other.Id).Auxiliary);
        Assert.Equal("doge-solo",routes.ForParent(config.Pools[0].Id).Auxiliary);
    }

    [Fact]
    public void MergedMining_ShareRelaySender_RequiresPostgresForSynchronousBlocks()
    {
        var config = MergedMiningCluster(shareRelaySender: true,
            globalPaymentProcessing: true, postgres: false);

        var ex = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateMergedMiningDeployment(config));

        Assert.Contains("synchronously", ex.Message);
        Assert.False(Program.ShouldRunPaymentProcessor(config));
    }

    [Fact]
    public async Task MergedMining_ShareRelaySender_WithPostgresCanRunPayoutManager()
    {
        var config = MergedMiningCluster(shareRelaySender: true);
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var blockRepository = Substitute.For<IBlockRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        blockRepository.HasMergedMiningBlockIndexesAsync(connection,
            Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(Program.ShouldRunPaymentProcessor(config));
        Assert.True(Program.RequiresMergedMiningPersistence(config));
        Program.ValidateMergedMiningDeployment(config);
        blockRepository.HasMergedSoloEntitlementColumnAsync(connection,default).Returns(false,true);
        var missing=await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureMergedMiningSchemaAsync(config,connectionFactory,blockRepository,default));
        Assert.Contains("add_merged_solo_entitlement.sql",missing.Message);
        await Program.EnsureMergedMiningSchemaAsync(config, connectionFactory,
            blockRepository, CancellationToken.None);
        await connectionFactory.Received(5).OpenConnectionAsync();
        blockRepository.HasUnentitledSoloRoundsAsync(connection,Arg.Any<string[]>(),default).Returns(true);
        Assert.Contains("Drain or reconcile", (await Assert.ThrowsAsync<PoolStartupException>(()=>
            Program.EnsureMergedMiningSchemaAsync(config,connectionFactory,blockRepository,default))).Message);
        blockRepository.ClearReceivedCalls();
        config.Pools[0].PaymentProcessing.PayoutScheme=PayoutScheme.PPS;
        await Program.EnsureMergedMiningSchemaAsync(config,connectionFactory,blockRepository,default);
        await blockRepository.DidNotReceiveWithAnyArgs().HasUnentitledSoloRoundsAsync(default,default,default);
    }

    [Fact]
    public void MergedMining_ShareRelaySender_WithPostgresDoesNotRequireLocalPayoutManager()
    {
        var config = MergedMiningCluster(shareRelaySender: true,
            globalPaymentProcessing: false);

        Program.ValidateMergedMiningDeployment(config);

        Assert.True(Program.RequiresMergedMiningPersistence(config));
        Assert.False(Program.ShouldRunPaymentProcessor(config));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PaymentProcessor_DirectAndRelayReceiverNodesRemainEnabled(bool relayReceiver)
    {
        var config = MergedMiningCluster(relayReceiver: relayReceiver);

        Assert.True(Program.ShouldRunPaymentProcessor(config));
    }

    [Fact]
    public void PaymentProcessor_NonMergedRelaySenderWithPostgresRetainsOriginalBehaviour()
    {
        var config = MergedMiningCluster(shareRelaySender: true);
        config.Pools[0].Extra = null;

        Assert.True(Program.ShouldRunPaymentProcessor(config));
        Assert.False(Program.RequiresMergedMiningPersistence(config));
    }

    [Fact]
    public void MergedMining_DirectNode_RequiresGlobalPaymentProcessing()
    {
        var config = MergedMiningCluster(globalPaymentProcessing: false);

        var ex = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateMergedMiningDeployment(config));

        Assert.Contains("cluster-level payment processing", ex.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MergedMining_PauseRetainsAccountingAcrossTopologies(bool sender, bool receiver)
    {
        var config = MergedMiningCluster(shareRelaySender: sender, relayReceiver: receiver);
        config.PaymentProcessing.Paused = true;
        Program.ValidateMergedMiningDeployment(config);
        Assert.False(Program.ShouldRunPaymentProcessor(config));
        var pausedServices = new ServiceCollection();
        Program.ConfigurePaymentProcessingHostedService(pausedServices, config);
        Assert.Empty(pausedServices);
        Assert.True(Program.RequiresSynchronousBlockCandidatePersistence(config));
        Assert.All(config.Pools, pool => Assert.True(pool.PaymentProcessing.Enabled));
        config.PaymentProcessing.Paused = false;
        Assert.True(Program.ShouldRunPaymentProcessor(config));
        var resumedServices = new ServiceCollection();
        Program.ConfigurePaymentProcessingHostedService(resumedServices, config);
        Assert.Equal(typeof(PayoutManager), Assert.Single(resumedServices).ImplementationType);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MergedMining_DisabledPoolPaymentsAreRejectedBeforeStartup(int index)
    {
        var config = MergedMiningCluster();
        config.Pools[index].PaymentProcessing.Enabled = false;
        var error = Assert.Throws<PoolStartupException>(() =>
            Program.ValidateMergedMiningDeployment(config));
        Assert.Contains("paymentProcessing.paused=true", error.Message);
    }

    [Fact]
    public void PaymentProcessor_PauseOverridesUnrelatedEnabledPools()
    {
        var config = MergedMiningCluster();
        config.Pools = config.Pools.Concat(new[]
        {
            new PoolConfig { Id = "unrelated", Enabled = true,
                PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = true } },
        }).ToArray();
        config.PaymentProcessing.Paused = true;
        Program.ValidateMergedMiningDeployment(config);
        Assert.False(Program.ShouldRunPaymentProcessor(config));
    }

    [Fact]
    public void PaymentProcessor_DisabledPoolsNeverActivateProcessor()
    {
        var config = MergedMiningCluster();
        foreach(var pool in config.Pools)
            pool.Enabled = false;
        Assert.False(Program.ShouldRunPaymentProcessor(config));
    }

    [Fact]
    public async Task HostShutdown_WaitsBeyondLegacyTimeoutUntilCandidateJournalIsDurable()
    {
        var recoveryFilename = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var shareRepository = Substitute.For<IShareRepository>();
        var blockRepository = Substitute.For<IBlockRepository>();
        var messageBus = Substitute.For<IMessageBus>();
        var mapper = AutoMapperFactory.CreateMapper();
        var databaseAttempt = new TaskCompletionSource<IDbConnection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var databaseAttemptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connectionFactory.OpenConnectionAsync().Returns(_ =>
        {
            databaseAttemptStarted.TrySetResult(true);
            return databaseAttempt.Task;
        });
        var recorder = new ShareRecorder(connectionFactory, mapper,
            new JsonSerializerSettings(), shareRepository, blockRepository,
            new ClusterConfig
            {
                Pools = Array.Empty<PoolConfig>(),
                ShareRecoveryFile = recoveryFilename,
            }, messageBus)
        {
            ShutdownDatabaseAttemptTimeout = TimeSpan.FromMilliseconds(100),
        };
        var candidate = new Miningcore.Blockchain.Share
        {
            PoolId = "doge-solo",
            Miner = "DHostShutdownBeneficiary",
            BlockHeight = 789,
            BlockHash = "host-shutdown-doge-block-hash",
            BlockType = "auxpow",
            IsBlockCandidate = true,
            BlockOnly = true,
            TransactionConfirmationData =
                "auxpow-block:host-shutdown-doge-block-hash",
        };
        var running = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stopObserved = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCandidate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var durable = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var slowServer = new SlowServer();

        async Task RunProgramAsync(CancellationToken stoppingToken)
        {
            running.TrySetResult(true);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested)
            {
                stopObserved.TrySetResult(true);
            }

            // This models a manager-owned daemon operation that remains legitimately active
            // beyond .NET 6's former five-second host default.
            await releaseCandidate.Task;
            var persistence = recorder.PersistBlockCandidateAsync(candidate);
            await databaseAttemptStarted.Task;
            recorder.BeginShutdown();
            await persistence;
            durable.TrySetResult(true);
        }

        try
        {
            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    Program.ConfigureHostShutdown(services);
                })
                .ConfigureWebHost(builder => builder
                    .UseServer(slowServer)
                    .Configure(_ => { }))
                .ConfigureServices(services =>
                {
                    services.AddSingleton(sp => new Program(
                        Substitute.For<IComponentContext>(),
                        sp.GetRequiredService<IHostApplicationLifetime>(),
                        sp.GetRequiredService<IProcessStatus>(),
                        RunProgramAsync));
                    Program.ConfigureMiningShutdownCoordinator(services);
                })
                .Build();

            await host.StartAsync();
            await running.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(Program.HostShutdownTimeout,
                host.Services.GetRequiredService<IOptions<HostOptions>>()
                    .Value.ShutdownTimeout);

            var stopping = host.StopAsync();
            await stopObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(TimeSpan.FromMilliseconds(5100));

            Assert.False(stopping.IsCompleted);
            Assert.False(durable.Task.IsCompleted);
            Assert.False(slowServer.Stopping.Task.IsCompleted);

            releaseCandidate.TrySetResult(true);
            await slowServer.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(durable.Task.IsCompletedSuccessfully);
            Assert.False(stopping.IsCompleted);

            slowServer.ReleaseStop();
            await stopping.WaitAsync(TimeSpan.FromSeconds(3));

            var persisted = (await File.ReadAllLinesAsync(recoveryFilename))
                .Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith('#'))
                .Select(JsonConvert.DeserializeObject<Miningcore.Blockchain.Share>)
                .Single();
            Assert.Equal(candidate.BlockHash, persisted.BlockHash);
            Assert.Equal(candidate.Miner, persisted.Miner);
        }
        finally
        {
            releaseCandidate.TrySetResult(true);
            slowServer.ReleaseStop();
            databaseAttempt.TrySetException(new TimeoutException(
                "simulated late PostgreSQL failure"));
            await Task.Delay(25);
            File.Delete(recoveryFilename);
        }
    }

    [Fact]
    public void ProductionContainer_ShareRecorderServicesResolveSameSingleton()
    {
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var shareRepository = Substitute.For<IShareRepository>();
        var blockRepository = Substitute.For<IBlockRepository>();
        var mapper = AutoMapperFactory.CreateMapper();
        var config = new ClusterConfig { Pools = Array.Empty<PoolConfig>() };

        using var host = new HostBuilder()
            .UseServiceProviderFactory(new AutofacServiceProviderFactory())
            .ConfigureContainer<ContainerBuilder>(builder =>
            {
                builder.RegisterModule<AutofacModule>();
                builder.RegisterInstance(config);
                builder.RegisterInstance(mapper).As<IMapper>();
                builder.RegisterInstance(connectionFactory).As<IConnectionFactory>();
                builder.RegisterInstance(shareRepository).As<IShareRepository>();
                builder.RegisterInstance(blockRepository).As<IBlockRepository>();
            })
            .ConfigureServices((_, services) =>
                Program.ConfigureHostShutdown(services))
            .ConfigureServices(Program.ConfigureShareRecorderHostedService)
            .Build();

        var self = host.Services.GetRequiredService<ShareRecorder>();
        var candidateRecorder = host.Services.GetRequiredService<IBlockCandidateRecorder>();
        var metricsProvider = host.Services
            .GetRequiredService<ISharePersistenceQueueMetricsProvider>();
        var hostedRecorder = host.Services.GetServices<IHostedService>()
            .OfType<ShareRecorder>()
            .Single();

        Assert.Same(self, candidateRecorder);
        Assert.Same(self, metricsProvider);
        Assert.Same(self, hostedRecorder);
    }

    [Fact]
    public async Task PpsRelaySender_RegistersRecorderAndRequiresSharePartitionsEvenWhilePaused()
    {
        var config = MergedMiningCluster(shareRelaySender: true);
        config.PaymentProcessing.Paused = true;
        config.Pools[1].PaymentProcessing.PayoutScheme = PayoutScheme.PPS;
        var services = new ServiceCollection();
        Program.ConfigureShareProcessingHostedServices(services, config);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ISharePersistenceQueueMetricsProvider));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationFactory != null);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IShareRelayQueueMetricsProvider));
        Assert.DoesNotContain(services, descriptor => descriptor.ImplementationType == typeof(ShareReceiver));
        var cf = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        cf.OpenConnectionAsync().Returns(connection);
        var repository = Substitute.For<IShareRepository>();
        repository.GetMissingSharePartitionsAsync(connection, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { config.Pools[1].Id });
        await Assert.ThrowsAsync<PoolStartupException>(() =>
            Program.EnsureSharePartitionsAsync(false, config, cf, repository, CancellationToken.None));

        config.Pools[1].PaymentProcessing.Enabled = false;
        Assert.False(Program.RequiresLocalPpsRecorder(config));
        var disabledServices = new ServiceCollection();
        Program.ConfigureShareProcessingHostedServices(disabledServices, config);
        Assert.DoesNotContain(disabledServices, descriptor => descriptor.ServiceType == typeof(ISharePersistenceQueueMetricsProvider));
    }

    [Fact]
    public void RelayShareProcessing_DoesNotRegisterLocalQueueMetricsProvider()
    {
        var services = new ServiceCollection();

        Program.ConfigureShareProcessingHostedServices(services,
            new ClusterConfig { ShareRelay = new ShareRelayConfig() });

        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType ==
            typeof(ISharePersistenceQueueMetricsProvider));
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(ShareRecorder));
    }

    [Fact]
    public void ProductionContainer_AutoMapperResolvesSameSingleton()
    {
        using var host = new HostBuilder()
            .UseServiceProviderFactory(new AutofacServiceProviderFactory())
            .ConfigureServices(services => services.AddLogging())
            .ConfigureContainer<ContainerBuilder>(builder =>
                Program.ConfigureAutoMapper(builder))
            .Build();

        var first = host.Services.GetRequiredService<IMapper>();
        var second = host.Services.GetRequiredService<IMapper>();

        Assert.Same(first, second);
        first.ConfigurationProvider.AssertConfigurationIsValid();

        var stats = first.Map<global::Miningcore.Api.Responses.AggregatedPoolStats>(
            new global::Miningcore.Persistence.Model.PoolStats
            {
                SharesPerSecond = 12.5
            });

        Assert.Equal(12.5, stats.ValidSharesPerSecond);
    }

    [Fact]
    public void MergedMining_LegacyNonDurableAcknowledgementIsNoLongerRequired()
    {
        var config = MergedMiningCluster();
        ((Dictionary<string, object>) config.Pools[0].Extra["mergedMining"])
            ["acceptNonDurableBlockDelivery"] = false;

        Program.ValidateMergedMiningDeployment(config);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergedMining_RecorderNode_RejectsMissingIndexes(bool relayReceiver)
    {
        var config = MergedMiningCluster(relayReceiver: relayReceiver);
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var blockRepository = Substitute.For<IBlockRepository>();
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        blockRepository.HasMergedMiningBlockIndexesAsync(connection,
            Arg.Any<CancellationToken>()).Returns(false);

        var ex = await Assert.ThrowsAsync<PoolStartupException>(() =>
            Program.EnsureMergedMiningSchemaAsync(config, connectionFactory,
                blockRepository, CancellationToken.None));

        Assert.Contains("add_auxpow_block_idempotency.sql", ex.Message);
        Assert.True(Program.ShouldRunPaymentProcessor(config));
        await connectionFactory.Received(1).OpenConnectionAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MergedCutover_RefusesUnboundRoundsOnlyOnConfiguredSharedSide(int shared)
    {
        var config=MergedMiningCluster();
        config.Pools[shared].PaymentProcessing.PayoutScheme=PayoutScheme.PROP;
        var factory=Substitute.For<IConnectionFactory>();
        var con=Substitute.For<IDbConnection>();
        var blocks=Substitute.For<IBlockRepository>();
        factory.OpenConnectionAsync().Returns(Task.FromResult(con));
        blocks.HasMergedMiningBlockIndexesAsync(con,default).Returns(true);
        blocks.HasWinningShareColumnAsync(con,default).Returns(true);
        blocks.HasMergedSoloEntitlementColumnAsync(con,default).Returns(true);
        blocks.HasUnboundMergedRoundsAsync(con,Arg.Is<string[]>(ids=>ids.Length==1 && ids[0]==config.Pools[shared].Id),default)
            .Returns(true,false);
        var ex=await Assert.ThrowsAsync<PoolStartupException>(()=>Program.EnsureMergedMiningSchemaAsync(config,factory,blocks,default));
        Assert.Contains("Unbound pending or quarantined",ex.Message);
        await Program.EnsureMergedMiningSchemaAsync(config,factory,blocks,default);
    }

    private static ClusterConfig MergedMiningCluster(bool shareRelaySender = false,
        bool relayReceiver = false, bool globalPaymentProcessing = true,
        bool postgres = true)
    {
        return new ClusterConfig
        {
            Pools = new[]
            {
                new PoolConfig
                {
                    Id = "ltc-solo",
                    Enabled = true,
                    PaymentProcessing = new PoolPaymentProcessingConfig
                    {
                        Enabled = true,
                        PayoutScheme = PayoutScheme.SOLO,
                    },
                    Extra = new Dictionary<string, object>
                    {
                        ["mergedMining"] = new Dictionary<string, object>
                        {
                            ["enabled"] = true,
                            ["auxPoolId"] = "doge-solo",
                        },
                    },
                },
                new PoolConfig
                {
                    Id = "doge-solo",
                    Enabled = true,
                    Address = "test-auxiliary-wallet",
                    Daemons = new[] { new DaemonEndpointConfig { Host = "127.0.0.1", Port = 44555 } },
                    PaymentProcessing = new PoolPaymentProcessingConfig
                    {
                        Enabled = true,
                        PayoutScheme = PayoutScheme.SOLO,
                    },
                },
            },
            ShareRelay = shareRelaySender ? new ShareRelayConfig() : null,
            ShareRelays = relayReceiver ? new[] { new ShareRelayEndpointConfig() } : null,
            PaymentProcessing = new ClusterPaymentProcessingConfig
            {
                Enabled = globalPaymentProcessing,
            },
            Persistence = postgres
                ? new PersistenceConfig { Postgres = new PostgresConfig() }
                : null,
        };
    }

    [Fact]
    public async Task RelayMergedMining_FatalLatchStartupReturnsNonRestartStatus()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            $"miningcore-relay-latch-{Guid.NewGuid():N}");
        var processStatus = new ProcessStatus();
        var config = MergedMiningCluster(shareRelaySender: true);
        config.ShareRecoveryFile = Path.Combine(directory, "journal",
            "recovered-shares.txt");
        config.ShareRecoveryStateDirectory = Path.Combine(directory, "state");
        var state = new ShareRecoveryFatalState(config, processStatus,
            config.ShareRecoveryStateDirectory);

        try
        {
            state.MarkFatal(1, new[] { "doge-solo" },
                new IOException("postgres failed"),
                new IOException("journal failed"));
            Assert.True(Program.ShouldValidateShareRecoveryState(false, config));

            var exitCode = await Program.RunStartupBoundaryAsync(
                () => Task.Run(state.EnsureStartupAllowed),
                _ => Task.CompletedTask,
                () => processStatus.ExitCode);

            Assert.Equal(ProcessExitCodes.UnreconciledShareDurabilityLoss,
                exitCode);
            Assert.Equal(ProcessExitCodes.UnreconciledShareDurabilityLoss,
                processStatus.ExitCode);
        }
        finally
        {
            if(Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void LocalRecoveryOwnership_AppliesToRecorderImportAndMergedRelaySender()
    {
        Assert.True(Program.UsesLocalShareRecoveryPath(false,
            new ClusterConfig()));
        Assert.True(Program.UsesLocalShareRecoveryPath(true,
            new ClusterConfig { ShareRelay = new ShareRelayConfig() }));
        Assert.True(Program.UsesLocalShareRecoveryPath(false,
            MergedMiningCluster(shareRelaySender: true)));

        var ordinaryRelay = MergedMiningCluster(shareRelaySender: true);
        ordinaryRelay.Pools[0].Extra = null;
        Assert.False(Program.UsesLocalShareRecoveryPath(false,
            ordinaryRelay));
    }

    private static async Task AssertRecoveryPreflightFailurePreservesJournal(
        Func<Task> preflight)
    {
        var filename = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var content = "{\"poolId\":\"ltc-solo\",\"miner\":\"recovery-beneficiary\"}";
        Exception reported = null;

        try
        {
            await File.WriteAllTextAsync(filename, content);

            var exitCode = await Program.RunStartupBoundaryAsync(preflight,
                ex =>
                {
                    reported = ex;
                    return Task.CompletedTask;
                },
                () => 0);

            Assert.Equal(1, exitCode);
            Assert.NotNull(reported);
            Assert.True(File.Exists(filename));
            Assert.Equal(content, await File.ReadAllTextAsync(filename));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    private sealed class SlowServer : IServer
    {
        private readonly TaskCompletionSource<bool> releaseStop = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public IFeatureCollection Features { get; } = new FeatureCollection();
        public TaskCompletionSource<bool> Stopping { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync<TContext>(IHttpApplication<TContext> application,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Stopping.TrySetResult(true);
            await releaseStop.Task.WaitAsync(cancellationToken);
        }

        public void ReleaseStop() => releaseStop.TrySetResult(true);

        public void Dispose()
        {
            ReleaseStop();
        }
    }

    private sealed class BlockingStopService : IHostedService
    {
        public TaskCompletionSource<bool> Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public bool StopCancellationObserved { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch(OperationCanceledException)
            {
                StopCancellationObserved = true;
                throw;
            }
        }
    }
}
