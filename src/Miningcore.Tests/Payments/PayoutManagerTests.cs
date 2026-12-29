using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.BitcoinBlake2b;
using Miningcore.Blockchain.Warthog;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;
using Miningcore.Tests.Blockchain.Bitcoin;

namespace Miningcore.Tests.Payments;

public class PayoutManagerTests
{
    private static readonly TimeSpan HostTestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PausedManager_RejectsAccidentalStartupWithoutTouchingOwnershipOrWallets()
    {
        var lease = Substitute.For<IPayoutManagerLease>();
        var context = Substitute.For<ILifetimeScope>();
        var connections = Substitute.For<IConnectionFactory>();
        var status = new ProcessStatus();
        using var manager = new PayoutManager(context, connections,
            Substitute.For<IBlockRepository>(), Substitute.For<IShareRepository>(),
            Substitute.For<IBalanceRepository>(),
            new ClusterConfig { PaymentProcessing = new ClusterPaymentProcessingConfig { Enabled = true, Paused = true } },
            Substitute.For<IMessageBus>(), lease, status);

        await Assert.ThrowsAsync<TrustedPoolStartupException>(() => manager.StartAsync(CancellationToken.None));
        Assert.Equal(ProcessExitCodes.ConfigurationRequiresOperator, status.ExitCode);
        Assert.Empty(lease.ReceivedCalls());
        Assert.Empty(connections.ReceivedCalls());
        Assert.Empty(context.ReceivedCalls());
    }

    [Fact]
    public async Task PayoutCycles_ResolveDisposableHandlersInChildScopes()
    {
        var probe = new PayoutScopeProbe();
        var builder = new ContainerBuilder();
        builder.RegisterInstance(probe);
        builder.RegisterType<PayoutScopeHandler>()
            .As<IPayoutHandler>()
            .WithMetadata(nameof(CoinFamilyAttribute.SupportedFamilies),
                new[] { CoinFamily.Warthog });
        await using var container = builder.Build();
        probe.Root = container;

        var poolConfig = new PoolConfig
        {
            Id = "warthog-scope",
            Enabled = true,
            Template = new WarthogCoinTemplate { Family = CoinFamily.Warthog },
            PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = true },
        };
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(poolConfig);
        var manager = new PayoutManager(container, Substitute.For<IConnectionFactory>(),
            Substitute.For<IBlockRepository>(), Substitute.For<IShareRepository>(),
            Substitute.For<IBalanceRepository>(),
            new ClusterConfig { PaymentProcessing = new ClusterPaymentProcessingConfig() },
            Substitute.For<IMessageBus>(), Substitute.For<IPayoutManagerLease>(),
            new ProcessStatus());
        manager.AttachPool(pool);

        for(var cycle = 1; cycle <= 3; cycle++)
        {
            await manager.ProcessPoolsAsync(CancellationToken.None);
            Assert.Equal(cycle, probe.ResolvedInChild);
            Assert.Equal(cycle, probe.Disposed);
        }
    }

    private sealed class PayoutScopeProbe
    {
        public ILifetimeScope Root { get; set; }
        public int ResolvedInChild { get; set; }
        public int Disposed { get; set; }
    }

    private sealed class PayoutScopeHandler : IPayoutHandler, IDisposable
    {
        private readonly ILifetimeScope scope;
        private readonly PayoutScopeProbe probe;

        public PayoutScopeHandler(ILifetimeScope scope, PayoutScopeProbe probe)
        {
            this.scope = scope;
            this.probe = probe;
        }

        public Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
        {
            if(!ReferenceEquals(scope, probe.Root))
                probe.ResolvedInChild++;
            throw new InvalidOperationException("End the test cycle after handler activation");
        }

        public Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct) =>
            Task.FromResult(blocks);
        public Task<decimal> UpdateBlockRewardBalancesAsync(IDbConnection con, IDbTransaction tx,
            IMiningPool pool, Block block, CancellationToken ct) => Task.FromResult(0m);
        public Task PayoutAsync(IMiningPool pool, Balance[] balances, CancellationToken ct) => Task.CompletedTask;
        public double AdjustShareDifficulty(double difficulty) => difficulty;
        public double AdjustBlockEffort(double effort) => effort;
        public string FormatAmount(decimal amount) => amount.ToString();
        public void Dispose() => probe.Disposed++;
    }

    [Fact]
    public void DirectSubmissionClassification_CannotDowngradeObservedState()
    {
        var persisted = new Block
        {
            Hash = new string('a', 64),
            TransactionConfirmationData = new string('b', 64),
            DirectSubmissionBlock = "00",
            DirectSubmissionState = BitcoinDirectSubmission.ObservedActive,
            DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0,
        };
        var classified = new Block
        {
            Hash = persisted.Hash,
            TransactionConfirmationData =
                persisted.TransactionConfirmationData,
            DirectSubmissionBlock = persisted.DirectSubmissionBlock,
            DirectSubmissionState =
                BitcoinDirectSubmission.SubmittedUncertain,
            DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0,
        };

        Assert.False(PayoutManager.CanApplyDirectSubmissionClassification(
            persisted, classified));
        classified.DirectSubmissionState =
            BitcoinDirectSubmission.ObservedActive;
        Assert.True(PayoutManager.CanApplyDirectSubmissionClassification(
            persisted, classified));
    }

    [Fact]
    public void DirectClassification_RejectsEveryChangedImmutableField()
    {
        Block Evidence() => new()
        {
            Id = 17,
            PoolId = "cash-lab",
            BlockHeight = 42,
            Type = BitcoinDirectCoinbaseSettlement.BlockType,
            SettlementMode = BitcoinDirectCoinbaseSettlement.Mode,
            Miner = "bchreg:qexample",
            Hash = new string('a', 64),
            TransactionConfirmationData = new string('b', 64),
            GrossRewardSatoshis = 100,
            DirectMinerRewardSatoshis = 90,
            DirectMinerScriptPubKey = "76a914",
            DirectRecipientOutputs = "[]",
            DirectSubmissionBlock = "00",
        };
        var classified = Evidence();
        foreach(var mutate in new Action<Block>[]
        {
            row => row.Id++,
            row => row.PoolId = "other",
            row => row.BlockHeight++,
            row => row.Type = "other",
            row => row.SettlementMode = "other",
            row => row.Miner = "other",
            row => row.Hash = new string('c', 64),
            row => row.TransactionConfirmationData = new string('c', 64),
            row => row.GrossRewardSatoshis++,
            row => row.DirectMinerRewardSatoshis++,
            row => row.DirectMinerScriptPubKey = "other",
            row => row.DirectRecipientOutputs = "[1]",
            row => row.DirectSubmissionBlock = "01",
        })
        {
            var stored = Evidence();
            mutate(stored);
            Assert.False(PayoutManager.SameDirectEvidence(stored, classified));
        }
        Assert.True(PayoutManager.SameDirectEvidence(Evidence(), classified));
    }

    [Theory]
    [InlineData(BitcoinDirectSubmission.Prepared, BlockStatus.Pending, 0, 0)]
    [InlineData(BitcoinDirectSubmission.SubmittedUncertain,
        BlockStatus.Pending, 1, 0)]
    [InlineData(BitcoinDirectSubmission.ObservedActive,
        BlockStatus.Pending, 1, 0)]
    [InlineData(BitcoinDirectSubmission.Rejected,
        BlockStatus.Orphaned, 3, 3)]
    public async Task DirectSubmissionClassification_PersistsQuarantineUnderRowLock(
        string sourceState, BlockStatus sourceStatus, int attempts,
        int definitiveMisses)
    {
        var fixture = CreateFixture();
        var submission = BitcoinDirectSubmissionTestData.Create();
        var persisted = new Block
        {
            Id = fixture.Block.Id,
            PoolId = fixture.Block.PoolId,
            BlockHeight = fixture.Block.BlockHeight,
            Miner = fixture.Block.Miner,
            Status = sourceStatus,
            DirectSubmissionState = sourceState,
            DirectSubmissionAttempts = attempts,
            DirectSubmissionDefinitiveMisses = definitiveMisses,
            DirectSubmissionLastAttempt = attempts == 0
                ? null
                : DateTime.UtcNow.AddMinutes(-1),
            DirectSubmissionBlock = submission.BlockHex,
        };
        SetDirectSettlementEvidence(persisted);
        persisted.Hash = submission.BlockHash;
        persisted.TransactionConfirmationData = submission.CoinbaseTxId;
        fixture.Block.Status = BlockStatus.Quarantined;
        fixture.Block.DirectSubmissionState =
            BitcoinDirectSubmission.Quarantined;
        fixture.Block.DirectSubmissionAttempts = attempts;
        fixture.Block.DirectSubmissionDefinitiveMisses = definitiveMisses;
        fixture.Block.DirectSubmissionLastAttempt =
            persisted.DirectSubmissionLastAttempt;
        fixture.Block.DirectSubmissionBlock = submission.BlockHex;
        SetDirectSettlementEvidence(fixture.Block);
        fixture.Block.Hash = submission.BlockHash;
        fixture.Block.TransactionConfirmationData = submission.CoinbaseTxId;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(
                fixture.Connection, fixture.Transaction, fixture.Block.Id)
            .Returns(persisted);
        var actionCalls = 0;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool,
            fixture.Block, (_, _) =>
            {
                actionCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(1, actionCalls);
    }

    [Fact]
    public void DirectSubmissionClassification_CannotLeaveQuarantineAutomatically()
    {
        var persisted = new Block
        {
            Hash = new string('a', 64),
            TransactionConfirmationData = new string('b', 64),
            DirectSubmissionState = BitcoinDirectSubmission.Quarantined,
            DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0,
        };
        var classified = new Block
        {
            Hash = persisted.Hash,
            TransactionConfirmationData =
                persisted.TransactionConfirmationData,
            DirectSubmissionState = BitcoinDirectSubmission.ObservedActive,
            DirectSubmissionAttempts = 1,
            DirectSubmissionDefinitiveMisses = 0,
        };

        Assert.False(PayoutManager.CanApplyDirectSubmissionClassification(
            persisted, classified));
    }

    [Fact]
    public async Task RecoveredBlockNotification_IsEmittedAfterTransactionCommit()
    {
        var fixture = CreateFixture();

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
            (_, _) => Task.FromResult(true));

        Received.InOrder(() =>
        {
            fixture.Transaction.Commit();
            fixture.MessageBus.SendMessage(Arg.Any<BlockFoundNotification>(),
                Arg.Any<string>());
        });
    }

    [Fact]
    public async Task RecoveredBlockNotification_IsNotEmittedWhenCommitFails()
    {
        var fixture = CreateFixture();
        fixture.Transaction.When(x => x.Commit())
            .Do(_ => throw new InvalidOperationException("commit failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
                (_, _) => Task.FromResult(true)));

        fixture.Transaction.Received(1).Rollback();
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<BlockFoundNotification>(), Arg.Any<string>());
    }

    [Fact]
    public async Task UnlockedBlockNotification_IsEmittedAfterTransactionCommit()
    {
        var fixture = CreateFixture();
        fixture.Block.NotifyBlockFoundOnUpdate = false;
        fixture.Block.NotifyBlockUnlockedOnUpdate = true;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
            (_, _) => Task.FromResult(true));

        Received.InOrder(() =>
        {
            fixture.Transaction.Commit();
            fixture.MessageBus.SendMessage(Arg.Any<BlockUnlockedNotification>(),
                Arg.Any<string>());
        });
    }

    [Fact]
    public async Task UnlockedBlockNotification_IsNotEmittedWhenCommitFails()
    {
        var fixture = CreateFixture();
        fixture.Block.NotifyBlockFoundOnUpdate = false;
        fixture.Block.NotifyBlockUnlockedOnUpdate = true;
        fixture.Transaction.When(x => x.Commit())
            .Do(_ => throw new InvalidOperationException("commit failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
                (_, _) => Task.FromResult(true)));

        fixture.Transaction.Received(1).Rollback();
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<BlockUnlockedNotification>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PostCommitNotificationFailure_DoesNotPropagate()
    {
        var fixture = CreateFixture();
        fixture.Block.NotifyBlockFoundOnUpdate = false;
        fixture.Block.NotifyBlockUnlockedOnUpdate = true;
        fixture.MessageBus.When(x => x.SendMessage(
                Arg.Any<BlockUnlockedNotification>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("subscriber failed"));

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
            (_, _) => Task.FromResult(true));

        fixture.Transaction.Received(1).Commit();
    }

    [Fact]
    public async Task ConfirmationProgressNotification_IsEmittedAfterTransactionCommit()
    {
        var fixture = CreateFixture();
        fixture.Block.NotifyBlockFoundOnUpdate = false;
        fixture.Block.NotifyBlockConfirmationProgressOnUpdate = true;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
            (_, _) => Task.FromResult(true));

        Received.InOrder(() =>
        {
            fixture.Transaction.Commit();
            fixture.MessageBus.SendMessage(Arg.Any<BlockConfirmationProgressNotification>(),
                Arg.Any<string>());
        });
    }

    [Fact]
    public async Task ConfirmedBlock_GuardedTransitionPrecedesRewardCredits()
    {
        var fixture = CreateFixture();
        fixture.Block.Reward = 12.5m;
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection,
                fixture.Transaction, fixture.Block)
            .Returns(true);
        handler.UpdateBlockRewardBalancesAsync(fixture.Connection, fixture.Transaction,
                fixture.MiningPool, fixture.Block, Arg.Any<CancellationToken>())
            .Returns(12.5m);

        var updated = await fixture.Manager.ApplyConfirmedBlockAsync(fixture.Connection,
            fixture.Transaction, fixture.MiningPool, fixture.Block, handler, scheme,
            CancellationToken.None);

        Assert.True(updated);
        Received.InOrder(() =>
        {
            fixture.BlockRepository.UpdateBlockAsync(fixture.Connection,
                fixture.Transaction, fixture.Block);
            handler.UpdateBlockRewardBalancesAsync(fixture.Connection,
                fixture.Transaction, fixture.MiningPool, fixture.Block,
                Arg.Any<CancellationToken>());
            scheme.UpdateBalancesAsync(fixture.Connection, fixture.Transaction,
                fixture.MiningPool, handler, fixture.Block, 12.5m,
                Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RejectedClaimPromotion_DoesNotCreditAnyReward()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection,
                fixture.Transaction, fixture.Block)
            .Returns(false);

        var updated = await fixture.Manager.ApplyConfirmedBlockAsync(fixture.Connection,
            fixture.Transaction, fixture.MiningPool, fixture.Block, handler, scheme,
            CancellationToken.None);

        Assert.False(updated);
        await handler.DidNotReceive().UpdateBlockRewardBalancesAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), Arg.Any<IMiningPool>(),
            Arg.Any<Block>(), Arg.Any<CancellationToken>());
        await scheme.DidNotReceive().UpdateBalancesAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), Arg.Any<IMiningPool>(),
            Arg.Any<IPayoutHandler>(), Arg.Any<Block>(), Arg.Any<decimal>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TerminalBlockRow_PreventsDuplicateCreditAndNotification()
    {
        var fixture = CreateFixture(BlockStatus.Confirmed);
        var actionCalls = 0;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, fixture.Block,
            (_, _) =>
            {
                actionCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(0, actionCalls);
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<BlockFoundNotification>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ConfirmedDirectBlock_AllowsReorgReconciliationOnly()
    {
        var fixture = CreateFixture(BlockStatus.Confirmed,
            persistedDirect: true);
        fixture.Block.Status = BlockStatus.Orphaned;
        fixture.Block.NotifyBlockFoundOnUpdate = false;
        fixture.Block.NotifyBlockUnlockedOnUpdate = true;
        var actionCalls = 0;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool,
            fixture.Block, (_, _) =>
            {
                actionCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(1, actionCalls);
        Received.InOrder(() =>
        {
            fixture.Transaction.Commit();
            fixture.MessageBus.SendMessage(Arg.Any<BlockUnlockedNotification>(),
                Arg.Any<string>());
        });
    }

    [Fact]
    public async Task ConfirmedDirectBlock_RejectsChangedSettlementEvidence()
    {
        var fixture = CreateFixture(BlockStatus.Confirmed,
            persistedDirect: true);
        fixture.Block.Status = BlockStatus.Orphaned;
        fixture.Block.DirectMinerRewardSatoshis--;
        fixture.Block.DirectSettlementLastChecked = DateTime.UtcNow;
        var actionCalls = 0;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool,
            fixture.Block, (_, _) =>
            {
                actionCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(0, actionCalls);
        await fixture.BlockRepository.DidNotReceive()
            .TouchBitcoinDirectReconciliationAsync(Arg.Any<IDbConnection>(),
                Arg.Any<IDbTransaction>(), Arg.Any<long>(),
                Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        fixture.Transaction.Received(1).Commit();
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<BlockUnlockedNotification>(), Arg.Any<string>());
    }

    [Fact]
    public async Task OrphanedDirectBlock_AllowsReactivation()
    {
        var fixture = CreateFixture(BlockStatus.Orphaned,
            persistedDirect: true);
        fixture.Block.Status = BlockStatus.Pending;
        fixture.Block.DirectSettlementLastChecked = DateTime.UtcNow;
        var actionCalls = 0;

        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool,
            fixture.Block, (_, _) =>
            {
                actionCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(1, actionCalls);
    }

    [Fact]
    public async Task ClassificationLoad_IncludesDueConfirmedDirectBlocks()
    {
        var fixture = CreateFixture();
        var pending = new Block { Id = 1, PoolId = fixture.Pool.Id };
        var confirmedDirect = new Block
        {
            Id = 2,
            PoolId = fixture.Pool.Id,
            Status = BlockStatus.Confirmed,
        };
        SetDirectSettlementEvidence(confirmedDirect);
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection,
                fixture.Pool.Id)
            .Returns(new[] { pending });
        fixture.BlockRepository.HasBitcoinDirectSoloSchemaAsync(
                fixture.Connection, Arg.Any<CancellationToken>())
            .Returns(true);
        fixture.MiningPool.NetworkStats.Returns(new BlockchainStats
        {
            BlockHeight = 10_000,
        });
        var minimumBlockHeight = 10_000L -
            (long) PayoutManager.DirectSettlementReconciliationDepth;
        fixture.BlockRepository
            .GetBitcoinDirectBlocksForReconciliationAsync(
                fixture.Connection, fixture.Pool.Id, minimumBlockHeight,
                Arg.Any<DateTime>(),
                PayoutManager.DirectSettlementReconciliationBatchSize,
                Arg.Any<CancellationToken>())
            .Returns(new[] { confirmedDirect });
        var before = DateTime.UtcNow -
            PayoutManager.DirectSettlementReconciliationInterval;

        var loaded = await fixture.Manager.LoadBlocksForClassificationAsync(
            fixture.MiningPool, CancellationToken.None);
        var loadedAgain = await fixture.Manager.LoadBlocksForClassificationAsync(
            fixture.MiningPool, CancellationToken.None);

        var after = DateTime.UtcNow -
            PayoutManager.DirectSettlementReconciliationInterval;
        Assert.Equal(new[] { pending, confirmedDirect }, loaded);
        Assert.Equal(new[] { pending, confirmedDirect }, loadedAgain);
        await fixture.BlockRepository.Received(1)
            .HasBitcoinDirectSoloSchemaAsync(fixture.Connection,
                Arg.Any<CancellationToken>());
        await fixture.BlockRepository.Received(2)
            .GetBitcoinDirectBlocksForReconciliationAsync(
                fixture.Connection, fixture.Pool.Id,
                minimumBlockHeight,
                Arg.Is<DateTime>(value => value >= before && value <= after),
                PayoutManager.DirectSettlementReconciliationBatchSize,
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public void MergedParentBlock_DefersEffortAndStatusUntilShareSettlement()
    {
        var now = DateTime.UtcNow;
        var block = new Block
        {
            Type = "merged-parent",
            Created = now,
        };

        Assert.True(PayoutManager.ShouldDeferMergedParentShareSettlement(block,
            now.AddSeconds(30)));
        Assert.False(PayoutManager.ShouldDeferMergedParentShareSettlement(block,
            now.Add(PayoutManager.MergedParentShareSettlementDelay)));
    }

    [Fact]
    public void ShareSettlementDelay_AppliesDirectlyButNotToAuxiliaryBlocks()
    {
        var now = DateTime.UtcNow;
        var parent = new Block { Type = "merged-parent", Created = now };
        var auxiliary = new Block { Type = "auxpow", Created = now };

        Assert.True(PayoutManager.ShouldDeferMergedParentShareSettlement(parent, now));
        Assert.False(PayoutManager.ShouldDeferMergedParentShareSettlement(auxiliary, now));
    }

    [Fact]
    public async Task StartAsync_RejectsSecondPayoutManagerOwner()
    {
        var fixture = CreateFixture();
        fixture.PayoutLease.TryAcquireAsync(Arg.Any<CancellationToken>()).Returns(false);

        var ex = await Assert.ThrowsAsync<PoolStartupException>(() =>
            fixture.Manager.StartAsync(CancellationToken.None));

        Assert.Contains("Another payout manager", ex.Message);
        Assert.Equal(ProcessExitCodes.GeneralFailure, fixture.ProcessStatus.ExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_ReportsLeaseAcquisitionFailure(bool earlierServiceFailed)
    {
        var fixture = CreateFixture();
        if(earlierServiceFailed)
            fixture.ProcessStatus.MarkFailed();
        const string reason = "A durable payout-manager ownership marker remains for host pool-1 process 42";
        fixture.PayoutLease.TryAcquireAsync(Arg.Any<CancellationToken>()).Returns(false);
        fixture.PayoutLease.AcquisitionFailure.Returns(reason);
        fixture.PayoutLease.RequiresRecovery.Returns(true);

        var ex = await Assert.ThrowsAsync<PoolStartupException>(() =>
            fixture.Manager.StartAsync(CancellationToken.None));

        Assert.Equal(reason, ex.Message);
        Assert.Equal(ProcessExitCodes.PayoutOwnershipBlocked, fixture.ProcessStatus.ExitCode);
    }

    [Fact]
    public async Task StartAndStop_HoldLeaseForServiceLifetime()
    {
        var fixture = CreateFixture();
        fixture.PayoutLease.TryAcquireAsync(Arg.Any<CancellationToken>()).Returns(true);

        await fixture.Manager.StartAsync(CancellationToken.None);
        await fixture.Manager.StopAsync(CancellationToken.None);

        await fixture.PayoutLease.Received(1).TryAcquireAsync(Arg.Any<CancellationToken>());
        await fixture.PayoutLease.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_ReceivesImmediatePoolOnlineAndDisposesSubscription()
    {
        var notifications = new Subject<PoolStatusNotification>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<PoolStatusNotification>().Returns(notifications);
        var fixture = CreateFixture(messageBusOverride: messageBus);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await fixture.Manager.StartAsync(stop.Token);
        Assert.True(notifications.HasObservers);

        notifications.OnNext(new PoolStatusNotification
        {
            Pool = fixture.MiningPool,
            Status = PoolStatus.Online,
        });

        await WaitUntilAsync(() => fixture.Manager.AttachedPoolCount == 1,
            stop.Token);
        await fixture.Manager.StopAsync(stop.Token);

        Assert.False(notifications.HasObservers);
    }

    [Fact]
    public async Task StartAsync_CancellationAfterLeaseAcquisitionDisposesLease()
    {
        var notifications = new Subject<PoolStatusNotification>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<PoolStatusNotification>().Returns(notifications);
        var fixture = CreateFixture(messageBusOverride: messageBus);
        using var canceled = new CancellationTokenSource();
        fixture.PayoutLease.TryAcquireAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                canceled.Cancel();
                return true;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Manager.StartAsync(canceled.Token));

        Assert.False(notifications.HasObservers);
        await fixture.PayoutLease.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task SuccessfulPayout_CompletesFinancialOperation()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });

        await fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool,
            handler, CancellationToken.None);

        await fixture.PayoutLease.Received(1).TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>());
        await fixture.PayoutLease.Received(1).CompleteWalletPayoutAsync(CancellationToken.None);
        fixture.PayoutLease.DidNotReceive().MarkFinancialOutcomeUncertain();
    }

    [Fact]
    public async Task StartupPreflightFailure_DoesNotAcquireOwnershipOrSubscribe()
    {
        var fixture = CreateFixture();
        fixture.PayoutLease.ValidateWalletControlAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("control missing")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.StartAsync(CancellationToken.None));
        await fixture.PayoutLease.DidNotReceive().TryAcquireAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancelled")]
    public async Task CompletionFailure_PreservesHandlerOutcomeAndDoesNotInventRecipientUncertainty(string outcome)
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { Address = "miner", Amount = 1m } });
        using var cancellation = new CancellationTokenSource();
        Exception original = outcome == "failure" ? new InvalidOperationException("original rejection") :
            outcome == "cancelled" ? new OperationCanceledException(cancellation.Token) : null;
        if(original != null)
            handler.PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(), Arg.Any<CancellationToken>())
                .Returns<Task>(_ => { if(outcome == "cancelled") cancellation.Cancel(); throw original; });
        var completion = new PayoutOutcomeUncertainException("completion unavailable");
        fixture.PayoutLease.CompleteWalletPayoutAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(completion));
        var error = await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() => fixture.Manager.PayoutPoolBalancesAsync(
            fixture.MiningPool, fixture.Pool, handler, cancellation.Token));
        Assert.Contains("completion is unrecorded", error.Message);
        if(original != null) Assert.Contains(original, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions);
        else Assert.Same(completion, error.InnerException);
        fixture.PayoutLease.Received(1).MarkFinancialOutcomeUncertain();
        fixture.MessageBus.DidNotReceive().SendMessage(Arg.Is<PaymentNotification>(x => x.Outcome == PaymentNotificationOutcome.Uncertain), Arg.Any<string>());
        fixture.MessageBus.Received(1).SendMessage(Arg.Is<PaymentNotification>(x => x.Outcome == PaymentNotificationOutcome.CompletionUnrecorded && x.Error.Contains("completion is unrecorded") && x.RecipientsCount == 0 && x.Amount == 0), Arg.Any<string>());
        if(outcome == "failure")
            fixture.MessageBus.Received(1).SendMessage(Arg.Is<PaymentNotification>(x => x.Error == original.Message), Arg.Any<string>());
    }

    [Fact]
    public async Task DatabasePause_SkipsWalletAndPreservesBalances()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        fixture.PayoutLease.TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>()).Returns(false);

        await fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool, handler, CancellationToken.None);

        Assert.Empty(handler.ReceivedCalls());
        await fixture.PayoutLease.DidNotReceive().CompleteWalletPayoutAsync(Arg.Any<CancellationToken>());
        fixture.PayoutLease.DidNotReceive().MarkFinancialOutcomeUncertain();
        Assert.Single(fixture.BalanceRepository.ReceivedCalls()); // read only, no debits
    }

    [Fact]
    public async Task UnestablishedAdmission_NeverCallsWalletOrCompletesBatch()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        fixture.PayoutLease.TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>())
            .Returns(Task.FromException<bool>(new PayoutOutcomeUncertainException("admission unavailable")));

        await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool, handler, CancellationToken.None));

        Assert.Empty(handler.ReceivedCalls());
        await fixture.PayoutLease.DidNotReceive().CompleteWalletPayoutAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IsolatedFault_RejectsNewPayoutsWithoutTouchingBalancesOrWallet()
    {
        var fixture = CreateFixture();
        var pool = Substitute.For<IMiningPool, IIsolatedMiningPool>();
        ((IIsolatedMiningPool) pool).TryAcquireOperation().Returns((IDisposable) null);
        var handler = Substitute.For<IPayoutHandler>();
        await fixture.Manager.PayoutPoolBalancesAsync(pool, fixture.Pool, handler, CancellationToken.None);
        Assert.Empty(fixture.BalanceRepository.ReceivedCalls());
        Assert.Empty(handler.ReceivedCalls());
        await fixture.PayoutLease.DidNotReceive().TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>());
    }

    [Theory]
    [InlineData(BlockStatus.Confirmed)]
    [InlineData(BlockStatus.Orphaned)]
    public async Task IsolatedFault_DuringClassificationDiscardsAllObservations(BlockStatus result)
    {
        var fixture = CreateFixture();
        var gate = new PoolOperationGate();
        using var outerCycle = gate.TryAcquire();
        var pool = Substitute.For<IMiningPool, IIsolatedMiningPool>();
        pool.Config.Returns(fixture.Pool);
        ((IIsolatedMiningPool) pool).TryAcquireOperation().Returns(_ => gate.TryAcquire());
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id)
            .Returns(new[] { fixture.Block });
        handler.ClassifyBlocksAsync(pool, Arg.Any<Block[]>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                entered.TrySetResult();
                await release.Task;
                fixture.Block.Status = result;
                return new[] { fixture.Block, new Block
                {
                    Id = fixture.Block.Id + 1,
                    PoolId = fixture.Pool.Id,
                    Status = result == BlockStatus.Confirmed ? BlockStatus.Orphaned : BlockStatus.Confirmed,
                    NotifyBlockUnlockedOnUpdate = true,
                } };
            });
        var cycle = fixture.Manager.UpdatePoolBalancesAsync(pool, fixture.Pool, handler, scheme, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(HostTestTimeout);
            gate.Close();
        }
        finally { release.TrySetResult(); await cycle.WaitAsync(HostTestTimeout); }

        await fixture.Manager.PayoutPoolBalancesAsync(pool, fixture.Pool, handler, CancellationToken.None);
        fixture.Connection.DidNotReceive().BeginTransaction(Arg.Any<IsolationLevel>());
        Assert.Empty(fixture.BalanceRepository.ReceivedCalls());
        Assert.Empty(scheme.ReceivedCalls());
        await handler.DidNotReceive().UpdateBlockRewardBalancesAsync(Arg.Any<IDbConnection>(),
            Arg.Any<IDbTransaction>(), Arg.Any<IMiningPool>(), Arg.Any<Block>(), Arg.Any<CancellationToken>());
        await handler.DidNotReceive().PayoutAsync(Arg.Any<IMiningPool>(), Arg.Any<Balance[]>(), Arg.Any<CancellationToken>());
        await fixture.BlockRepository.DidNotReceive().UpdateBlockAsync(Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), Arg.Any<Block>());
        Assert.DoesNotContain(fixture.MessageBus.ReceivedCalls(), call => call.GetMethodInfo().Name == "SendMessage");
        Assert.True(gate.IsClosed);

        // The exact same manager still processes a healthy sibling's classifications.
        fixture.Block.Effort = 1;
        fixture.Block.MinerEffort = 1;
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection, fixture.Transaction, fixture.Block).Returns(true);
        handler.ClassifyBlocksAsync(fixture.MiningPool, Arg.Any<Block[]>(), Arg.Any<CancellationToken>())
            .Returns(new[] { fixture.Block });
        await fixture.Manager.UpdatePoolBalancesAsync(fixture.MiningPool, fixture.Pool, handler, scheme, CancellationToken.None);
        fixture.Transaction.Received(1).Commit();
        await fixture.BlockRepository.Received(1).UpdateBlockAsync(fixture.Connection, fixture.Transaction, fixture.Block);
    }

    [Fact]
    public async Task IsolatedFault_DuringDatabaseLoadDoesNotStartClassification()
    {
        var fixture = CreateFixture();
        var gate = new PoolOperationGate();
        using var outerCycle = gate.TryAcquire();
        var pool = Substitute.For<IMiningPool, IIsolatedMiningPool>();
        pool.Config.Returns(fixture.Pool);
        ((IIsolatedMiningPool) pool).TryAcquireOperation().Returns(_ => gate.TryAcquire());
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id)
            .Returns(_ => { gate.Close(); return new[] { fixture.Block }; });

        await fixture.Manager.UpdatePoolBalancesAsync(pool, fixture.Pool, handler, scheme, CancellationToken.None);

        Assert.Empty(handler.ReceivedCalls());
        Assert.Empty(scheme.ReceivedCalls());
        fixture.Connection.DidNotReceive().BeginTransaction(Arg.Any<IsolationLevel>());
    }

    [Theory]
    [InlineData(BlockStatus.Confirmed)]
    [InlineData(BlockStatus.Orphaned)]
    public async Task IsolatedFault_AfterCommitAdmissionRetainsOwnedDatabaseTransition(BlockStatus result)
    {
        var fixture = CreateFixture();
        var gate = new PoolOperationGate();
        var pool = Substitute.For<IMiningPool, IIsolatedMiningPool>();
        pool.Config.Returns(fixture.Pool);
        ((IIsolatedMiningPool) pool).TryAcquireOperation().Returns(_ => gate.TryAcquire());
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Block.Status = result;
        fixture.Block.Effort = 1;
        fixture.Block.MinerEffort = 1;
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id).Returns(new[] { fixture.Block });
        handler.ClassifyBlocksAsync(pool, Arg.Any<Block[]>(), Arg.Any<CancellationToken>()).Returns(new[] { fixture.Block });
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection, fixture.Transaction, fixture.Block)
            .Returns(async _ => { entered.TrySetResult(); await release.Task; return true; });
        var cycle = fixture.Manager.UpdatePoolBalancesAsync(pool, fixture.Pool, handler, scheme, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(HostTestTimeout);
            Assert.Equal(1, gate.ActiveCount); // fresh commit lease, not classification ownership
            gate.Close();
            Assert.False(gate.Drained.IsCompleted);
            fixture.Transaction.DidNotReceive().Commit();
        }
        finally { release.TrySetResult(); await cycle.WaitAsync(HostTestTimeout); }
        await gate.Drained.WaitAsync(HostTestTimeout);
        fixture.Transaction.Received(1).Commit();
        await handler.Received(result == BlockStatus.Confirmed ? 1 : 0).UpdateBlockRewardBalancesAsync(
            fixture.Connection, fixture.Transaction, pool, fixture.Block, Arg.Any<CancellationToken>());
        await scheme.Received(result == BlockStatus.Confirmed ? 1 : 0).UpdateBalancesAsync(
            fixture.Connection, fixture.Transaction, pool, handler, fixture.Block, Arg.Any<decimal>(), Arg.Any<CancellationToken>());
        fixture.MessageBus.Received(1).SendMessage(Arg.Any<BlockFoundNotification>(), Arg.Any<string>());
        // Committing an owned result does not authorize a later wallet operation.
        await fixture.Manager.PayoutPoolBalancesAsync(pool, fixture.Pool, handler, CancellationToken.None);
        await handler.DidNotReceive().PayoutAsync(Arg.Any<IMiningPool>(), Arg.Any<Balance[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IsolatedFault_PreservesAnAlreadyOwnedWalletOutcomeAndHealthyPoolPayouts()
    {
        var fixture = CreateFixture();
        var gate = new PoolOperationGate();
        var pool = Substitute.For<IMiningPool, IIsolatedMiningPool>();
        ((IIsolatedMiningPool) pool).TryAcquireOperation().Returns(_ => gate.TryAcquire());
        var handler = Substitute.For<IPayoutHandler>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        handler.PayoutAsync(pool, Arg.Any<Balance[]>(), Arg.Any<CancellationToken>())
            .Returns(async _ => { entered.TrySetResult(); await complete.Task; });
        var payment = fixture.Manager.PayoutPoolBalancesAsync(pool, fixture.Pool, handler, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(HostTestTimeout);
            gate.Close();
            Assert.False(gate.Drained.IsCompleted);
            // A separate, ordinary pool still reaches its wallet handler.
            await fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool, handler, CancellationToken.None);
            await handler.Received(1).PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(), Arg.Any<CancellationToken>());
            await fixture.Manager.PayoutPoolBalancesAsync(pool, fixture.Pool, handler, CancellationToken.None);
            await handler.Received(1).PayoutAsync(pool, Arg.Any<Balance[]>(), Arg.Any<CancellationToken>());
        }
        finally { complete.TrySetResult(); await payment.WaitAsync(HostTestTimeout); }
        await gate.Drained.WaitAsync(HostTestTimeout);
        await fixture.PayoutLease.Received(2).CompleteWalletPayoutAsync(CancellationToken.None);
        fixture.PayoutLease.DidNotReceive().MarkFinancialOutcomeUncertain();
    }

    [Fact]
    public async Task UnknownPayout_NotifiesOnceWithoutMaskingFinancialOutcome()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        handler.PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(),
                Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new PayoutOutcomeUncertainException("wallet response lost"));
        fixture.MessageBus.When(x => x.SendMessage(
                Arg.Any<PaymentNotification>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("notification subscriber failed"));

        var exception = await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool,
                handler, CancellationToken.None));

        Assert.Equal("wallet response lost", exception.Message);
        await fixture.PayoutLease.Received(1).TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>());
        fixture.PayoutLease.Received(1).MarkFinancialOutcomeUncertain();
        await fixture.PayoutLease.DidNotReceive().CompleteWalletPayoutAsync(Arg.Any<CancellationToken>());
        fixture.MessageBus.Received(1).SendMessage(
            Arg.Is<PaymentNotification>(notification =>
                notification.PoolId == fixture.Pool.Id &&
                notification.Error == "wallet response lost" &&
                notification.Amount == 1 &&
                notification.Symbol == fixture.Pool.Template.Symbol &&
                notification.RecipientsCount == 1 &&
                notification.Outcome == PaymentNotificationOutcome.Uncertain &&
                notification.Reconciliation.Uncertain.Single().Address == "miner"),
            Arg.Any<string>());
    }

    [Theory]
    [InlineData("cryptonote")]
    [InlineData("zano")]
    public async Task MalformedSuccessfulSplitPayout_RetainsDurableOwnership(string family)
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });

        var error = family == "cryptonote"
            ? Assert.Throws<PayoutOutcomeUncertainException>(() =>
                global::Miningcore.Blockchain.Cryptonote.CryptonotePayoutHandler
                    .ParseTransferSplitSuccess(null))
            : Assert.Throws<PayoutOutcomeUncertainException>(() =>
                global::Miningcore.Blockchain.Zano.ZanoPayoutHandler
                    .RequireTransferId(null));

        handler.PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(error));

        await Assert.ThrowsAsync<PayoutOutcomeUncertainException>(() =>
            fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool,
                handler, CancellationToken.None));

        fixture.PayoutLease.Received(1).MarkFinancialOutcomeUncertain();
        await fixture.PayoutLease.DidNotReceive().CompleteWalletPayoutAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConclusivePayoutFailure_CompletesFinancialOperation()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        handler.PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(),
                Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("invalid wallet configuration"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool,
                handler, CancellationToken.None));

        await fixture.PayoutLease.Received(1).TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>());
        await fixture.PayoutLease.Received(1).CompleteWalletPayoutAsync(CancellationToken.None);
        fixture.PayoutLease.DidNotReceive().MarkFinancialOutcomeUncertain();
    }

    [Fact]
    public async Task PreSubmissionCancellation_CompletesFinancialOperation()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        fixture.BalanceRepository.GetPoolBalancesOverThresholdAsync(
                fixture.Connection, fixture.Pool.Id, Arg.Any<decimal>())
            .Returns(new[] { new Balance { PoolId = fixture.Pool.Id, Address = "miner", Amount = 1 } });
        handler.PayoutAsync(fixture.MiningPool, Arg.Any<Balance[]>(), canceled.Token)
            .Returns(Task.FromCanceled(canceled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Manager.PayoutPoolBalancesAsync(fixture.MiningPool, fixture.Pool,
                handler, canceled.Token));

        await fixture.PayoutLease.Received(1).TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>());
        await fixture.PayoutLease.Received(1).CompleteWalletPayoutAsync(CancellationToken.None);
        fixture.PayoutLease.DidNotReceive().MarkFinancialOutcomeUncertain();
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<PaymentNotification>(), Arg.Any<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FatalPayoutBackgroundFailure_StopsRealHostWithFailureExitCode(
        bool uncertainWalletOutcome)
    {
        var executionStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception failure = uncertainWalletOutcome
            ? new PayoutOutcomeUncertainException("wallet response lost")
            : new InvalidOperationException("payout-manager ownership was lost");
        var fixture = CreateFixture(executeOverride: async _ =>
        {
            executionStarted.TrySetResult(true);
            await releaseFailure.Task;
            throw failure;
        });

        using var host = new HostBuilder()
            .ConfigureServices(services =>
                services.AddSingleton<IHostedService>(fixture.Manager))
            .Build();

        var run = Program.RunStartupBoundaryAsync(
            () => host.RunAsync(),
            _ => Task.CompletedTask,
            () => fixture.ProcessStatus.ExitCode);

        await executionStarted.Task.WaitAsync(HostTestTimeout);
        releaseFailure.TrySetResult(true);

        var exitCode = await run.WaitAsync(HostTestTimeout);

        Assert.Equal(1, exitCode);
        Assert.Equal(1, fixture.ProcessStatus.ExitCode);
        await fixture.PayoutLease.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task ConfirmedDirectCoinbaseBlock_PersistsStatusWithoutBalances()
    {
        var fixture = CreateFixture();
        var handler = Substitute.For<IPayoutHandler>();
        var scheme = Substitute.For<IPayoutScheme>();
        fixture.Block.SettlementMode =
            BitcoinDirectCoinbaseSettlement.Mode;
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection,
                fixture.Transaction, fixture.Block)
            .Returns(true);

        var updated = await fixture.Manager.ApplyConfirmedBlockAsync(
            fixture.Connection, fixture.Transaction, fixture.MiningPool,
            fixture.Block, handler, scheme, CancellationToken.None);

        Assert.True(updated);
        await handler.DidNotReceive().UpdateBlockRewardBalancesAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<IMiningPool>(), Arg.Any<Block>(),
            Arg.Any<CancellationToken>());
        await scheme.DidNotReceive().UpdateBalancesAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<IMiningPool>(), Arg.Any<IPayoutHandler>(),
            Arg.Any<Block>(), Arg.Any<decimal>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PpsRetention_IsIndependentOfBlockDiscovery()
    {
        var context = Substitute.For<ILifetimeScope>();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var transaction = Substitute.For<IDbTransaction>();
        var shareRepository = Substitute.For<IShareRepository>();
        var config = new ClusterConfig
        {
            PaymentProcessing = new ClusterPaymentProcessingConfig
            {
                Enabled = true,
                ShareAccountingRetentionDays = 30,
                ShareAccountingPruneBatchSize = 25_000,
            },
            Pools = new[]
            {
                new PoolConfig
                {
                    Id = "pps",
                    Enabled = true,
                    Template = new BitcoinTemplate
                    {
                        Family = CoinFamily.Bitcoin,
                    },
                    PaymentProcessing = new PoolPaymentProcessingConfig
                    {
                        Enabled = true,
                        PayoutScheme = PayoutScheme.PPS,
                        PpsShareRetentionDays = 7,
                    },
                },
            },
        };
        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        connection.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(transaction);
        var manager = new PayoutManager(context, connectionFactory,
            Substitute.For<IBlockRepository>(), shareRepository,
            Substitute.For<IBalanceRepository>(), config,
            Substitute.For<IMessageBus>(), Substitute.For<IPayoutManagerLease>(),
            new ProcessStatus());
        var before = DateTime.UtcNow;
        shareRepository.PruneShareAccountingEvidenceBeforeAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ShareAccountingPruneResult(0, false));
        shareRepository.PruneSharesBeforeInclusiveAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(new ShareAccountingPruneResult(0, false));

        await manager.MaintainShareAccountingRetentionAsync(
            CancellationToken.None);

        var after = DateTime.UtcNow;
        await shareRepository.Received(1).PruneSharesBeforeInclusiveAsync(
            connection, transaction, "pps",
            Arg.Is<DateTime>(value => value >= before.AddDays(-7) &&
                value <= after.AddDays(-7)),
            25_000,
            Arg.Any<CancellationToken>());
        await shareRepository.Received(1).PruneShareAccountingEvidenceBeforeAsync(
            connection, transaction,
            Arg.Is<DateTime>(value => value >= before.AddDays(-31) &&
                value <= after.AddDays(-31)),
            25_000,
            Arg.Any<CancellationToken>());
        transaction.Received(1).Commit();
    }

    private static Fixture CreateFixture(BlockStatus persistedStatus = BlockStatus.Pending,
        Func<CancellationToken, Task> executeOverride = null,
        IMessageBus messageBusOverride = null, bool persistedDirect = false)
    {
        var context = Substitute.For<ILifetimeScope>();
        var connectionFactory = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var transaction = Substitute.For<IDbTransaction>();
        var blockRepository = Substitute.For<IBlockRepository>();
        var shareRepository = Substitute.For<IShareRepository>();
        var balanceRepository = Substitute.For<IBalanceRepository>();
        var messageBus = messageBusOverride ?? Substitute.For<IMessageBus>();
        var payoutLease = Substitute.For<IPayoutManagerLease>();
        var processStatus = new ProcessStatus();
        payoutLease.TryAcquireAsync(Arg.Any<CancellationToken>()).Returns(true);
        payoutLease.TryBeginWalletPayoutAsync(Arg.Any<CancellationToken>(), Arg.Any<WalletPayoutBatch>()).Returns(true);
        var clusterConfig = new ClusterConfig
        {
            PaymentProcessing = new ClusterPaymentProcessingConfig(),
        };
        var pool = new PoolConfig
        {
            Id = "doge-solo",
            Template = new BitcoinTemplate
            {
                Symbol = "DOGE",
                Name = "Dogecoin",
                ExplorerBlockLinks = new Dictionary<string, string>(),
            },
            PaymentProcessing = new PoolPaymentProcessingConfig(),
        };
        var miningPool = Substitute.For<IMiningPool>();
        miningPool.Config.Returns(pool);
        var block = new Block
        {
            Id = 42,
            PoolId = pool.Id,
            BlockHeight = 100,
            Miner = "DExampleMiner",
            NotifyBlockFoundOnUpdate = true,
        };
        if(persistedDirect)
            SetDirectSettlementEvidence(block);

        connectionFactory.OpenConnectionAsync().Returns(Task.FromResult(connection));
        connection.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(transaction);
        var persistedBlock = new Block
        {
            Id = block.Id,
            PoolId = block.PoolId,
            BlockHeight = block.BlockHeight,
            Miner = block.Miner,
            Status = persistedStatus,
        };
        if(persistedDirect)
            SetDirectSettlementEvidence(persistedBlock);
        blockRepository.GetBlockByIdForUpdateAsync(connection, transaction,
                block.Id)
            .Returns(persistedBlock);

        var manager = executeOverride == null
            ? new PayoutManager(context, connectionFactory, blockRepository,
                shareRepository, balanceRepository, clusterConfig, messageBus, payoutLease,
                processStatus)
            : new PayoutManager(context, connectionFactory, blockRepository,
                shareRepository, balanceRepository, clusterConfig, messageBus, payoutLease,
                processStatus, executeOverride, subscribeToPoolStatus: false);

        return new Fixture(manager, miningPool, pool, block, connection, transaction,
            blockRepository, balanceRepository, messageBus, payoutLease, processStatus);
    }

    [Theory]
    [InlineData(BlockStatus.Pending)]
    [InlineData(BlockStatus.Confirmed)]
    public async Task OrphanedBlake2bCustodialBlock_AllowsVerifiedReactivationUnderRowLock(BlockStatus target)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate { Family = CoinFamily.BitcoinBlake2b,
            ExplorerBlockLinks = new Dictionary<string, string>() };
        var persisted = Blake2bBlock(fixture, BlockStatus.Orphaned);
        var classified = Blake2bBlock(fixture, target);
        classified.BitcoinBlake2bCustodialEvidenceVerified = true;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        var actions = 0;
        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
        { actions++; return Task.FromResult(true); });
        Assert.Equal(1, actions);
    }

    [Theory]
    [InlineData("pool")]
    [InlineData("height")]
    [InlineData("hash")]
    [InlineData("txid")]
    [InlineData("miner")]
    [InlineData("created")]
    [InlineData("type")]
    [InlineData("source")]
    [InlineData("difficulty")]
    [InlineData("mode")]
    [InlineData("confirmed")]
    [InlineData("quarantined")]
    [InlineData("evidence")]
    [InlineData("reward")]
    [InlineData("family")]
    public async Task Blake2bCustodialRowLock_RejectsChangedEvidenceAndPreviouslyCreditedRows(string mismatch)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate { Family = CoinFamily.BitcoinBlake2b };
        var persisted = Blake2bBlock(fixture, BlockStatus.Orphaned);
        var classified = Blake2bBlock(fixture, BlockStatus.Confirmed);
        classified.BitcoinBlake2bCustodialEvidenceVerified = true;
        switch(mismatch)
        {
            case "pool": persisted.PoolId = "other"; break;
            case "height": persisted.BlockHeight++; break;
            case "hash": persisted.Hash = new string('c', 64); break;
            case "txid": persisted.TransactionConfirmationData = new string('c', 64); break;
            case "miner": persisted.Miner = "other"; break;
            case "created": persisted.Created = persisted.Created.AddSeconds(1); break;
            case "type": persisted.Type = "auxpow"; break;
            case "source": persisted.Source = "other"; break;
            case "difficulty": persisted.NetworkDifficulty++; break;
            case "mode": persisted.SettlementMode = BitcoinDirectCoinbaseSettlement.Mode; break;
            case "confirmed": persisted.Status = BlockStatus.Confirmed; break;
            case "quarantined": persisted.Status = BlockStatus.Quarantined; break;
            case "evidence": classified.BitcoinBlake2bCustodialEvidenceVerified = false; break;
            case "reward": classified.Reward = 0; break;
            case "family": fixture.Pool.Template = new BitcoinTemplate(); break;
        }
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        var actions = 0;
        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
        { actions++; return Task.FromResult(true); });
        Assert.Equal(0, actions);
        Assert.Empty(fixture.MessageBus.ReceivedCalls());
    }

    [Theory]
    [InlineData(20000UL, 0L)]
    [InlineData(51840UL, 0L)]
    [InlineData(100000UL, 48160L)]
    public async Task Blake2bClassificationLoad_RotatesBoundedOrphanBatchesWithoutDirectSchemaDependency(ulong tip, long minimumHeight)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate { Family = CoinFamily.BitcoinBlake2b };
        Assert.Equal(2UL * 25920, PayoutManager.Blake2bOrphanReconciliationDepth);
        fixture.MiningPool.NetworkStats.Returns(new BlockchainStats { BlockHeight = tip });
        var rows = Enumerable.Range(1, 130).Select(id => new Block { Id = id, Status = BlockStatus.Orphaned }).ToArray();
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id).Returns(Array.Empty<Block>());
        fixture.BlockRepository.GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(fixture.Connection,
            fixture.Pool.Id, Arg.Is<long>(height => height == minimumHeight), Arg.Any<long>(), 64, Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(x => x.Id > call.ArgAt<long>(3)).Take(64).ToArray());
        var first = await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None);
        var second = await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None);
        var third = await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None);
        var wrapped = await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None);
        Assert.Equal(64, first.Length);
        Assert.Equal(65, second[0].Id);
        Assert.Equal(new long[] { 129, 130 }, third.Select(x => x.Id));
        Assert.Equal(first.Select(x => x.Id), wrapped.Select(x => x.Id));
        await fixture.BlockRepository.DidNotReceive().HasBitcoinDirectSoloSchemaAsync(Arg.Any<IDbConnection>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Blake2bEmptyRecoveryWindow_CompletesEverySuccessfulSweepWithoutScanningRows()
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate();
        fixture.MiningPool.NetworkStats.Returns(new BlockchainStats { BlockHeight = 100000 });
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id).Returns(Array.Empty<Block>());
        fixture.BlockRepository.GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(fixture.Connection,
            fixture.Pool.Id, 48160, 0, 64, Arg.Any<CancellationToken>()).Returns(Array.Empty<Block>());
        for(var cycle = 0; cycle < 2; cycle++)
            Assert.Empty(await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None));
        var observations = fixture.MessageBus.ReceivedCalls().Select(x => x.GetArguments()[0])
            .OfType<BitcoinBlake2bReconciliationTelemetry>().ToArray();
        Assert.Equal(2, observations.Length);
        Assert.All(observations, x =>
        {
            Assert.True(x.SweepCompleted);
            Assert.Equal(0, x.Rows);
            Assert.Equal(0, x.Cursor);
            Assert.Equal(0, x.NearHorizonRows);
        });
    }

    [Fact]
    public async Task Blake2bDenseBacklog_VisitsEveryRowAndWrapsWithoutStarvation()
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate { Family = CoinFamily.BitcoinBlake2b };
        fixture.MiningPool.NetworkStats.Returns(new BlockchainStats { BlockHeight = 100000 });
        var rows = Enumerable.Range(1, 4099).Select(id => new Block
            { Id = id * 3L, BlockHeight = (ulong) (48160 + id % 3000), Status = BlockStatus.Orphaned }).ToArray();
        fixture.BlockRepository.GetPendingBlocksForPoolAsync(fixture.Connection, fixture.Pool.Id).Returns(Array.Empty<Block>());
        fixture.BlockRepository.GetBitcoinBlake2bOrphanedBlocksForReconciliationAsync(fixture.Connection,
            fixture.Pool.Id, Arg.Is<long>(x => x == 48160), Arg.Any<long>(), 64, Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(x => x.Id > call.ArgAt<long>(3)).Take(64).ToArray());
        var visited = new HashSet<long>();
        var wrapped = false;
        for(var cycle = 0; cycle < 70; cycle++)
        {
            var batch = await fixture.Manager.LoadBlocksForClassificationAsync(fixture.MiningPool, CancellationToken.None);
            Assert.InRange(batch.Length, 1, 64);
            if(cycle > 0 && batch[0].Id == rows[0].Id) { wrapped = true; break; }
            foreach(var row in batch) Assert.True(visited.Add(row.Id));
        }
        Assert.True(wrapped);
        Assert.Equal(rows.Select(x => x.Id).OrderBy(x => x), visited.OrderBy(x => x));
        var observations = fixture.MessageBus.ReceivedCalls().Select(x => x.GetArguments()[0])
            .OfType<BitcoinBlake2bReconciliationTelemetry>().ToArray();
        Assert.Equal(66, observations.Length);
        Assert.True(observations[^1].SweepCompleted);
        Assert.Equal(4099 + 64, observations.Sum(x => x.Rows));
        Assert.All(observations, x => Assert.InRange(x.NearHorizonRows, 0, x.Rows));
    }

    private static Block Blake2bBlock(Fixture fixture, BlockStatus status) => new()
    {
        Id = fixture.Block.Id, PoolId = fixture.Pool.Id, BlockHeight = 100,
        Miner = "miner", Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Hash = new string('a', 64), TransactionConfirmationData = new string('b', 64),
        Status = status, Reward = 50,
    };

    [Theory]
    [InlineData(PayoutScheme.PROP, BlockStatus.Orphaned, true, false)]
    [InlineData(PayoutScheme.PPLNS, BlockStatus.Orphaned, true, false)]
    [InlineData(PayoutScheme.PROP, BlockStatus.Pending, true, false)]
    [InlineData(PayoutScheme.PPLNS, BlockStatus.Pending, true, false)]
    [InlineData(PayoutScheme.PROP, BlockStatus.Orphaned, false, true)]
    [InlineData(PayoutScheme.PPLNS, BlockStatus.Orphaned, false, true)]
    [InlineData(PayoutScheme.SOLO, BlockStatus.Orphaned, true, true)]
    [InlineData(PayoutScheme.PPS, BlockStatus.Orphaned, true, true)]
    public async Task Blake2bConfirmation_HoldsConsumedShareHistoryBeforeAnyFinancialAction(PayoutScheme scheme,
        BlockStatus persistedStatus, bool laterConfirmed, bool allowed)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate();
        fixture.Pool.PaymentProcessing.PayoutScheme = scheme;
        var persisted = Blake2bBlock(fixture, persistedStatus);
        var classified = Blake2bBlock(fixture, BlockStatus.Confirmed);
        classified.BitcoinBlake2bCustodialEvidenceVerified = true;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        fixture.BlockRepository.HasLaterConfirmedCustodialBlockAsync(fixture.Connection, fixture.Transaction,
            classified.PoolId, classified.Created, classified.Id).Returns(laterConfirmed);
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection, fixture.Transaction, classified).Returns(true);
        classified.ConfirmationProgress = 1;
        classified.Reward = 49;
        classified.NotifyBlockUnlockedOnUpdate = true;
        var actions = 0;
        var alerts = 0;
        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
        { actions++; return Task.FromResult(true); }, _ => alerts++);
        Assert.Equal(allowed ? 1 : 0, actions);
        Assert.Equal(allowed ? 0 : 1, alerts);
        Assert.Equal(persistedStatus, persisted.Status);
        if(!allowed)
        {
            Assert.Equal(BlockStatus.Quarantined, classified.Status);
            Assert.Equal(persisted.Reward, classified.Reward);
            Assert.Equal(1, classified.ConfirmationProgress);
            Assert.False(classified.NotifyBlockUnlockedOnUpdate);
            await fixture.BlockRepository.Received(1).UpdateBlockAsync(fixture.Connection, fixture.Transaction, classified);
            Assert.Empty(fixture.MessageBus.ReceivedCalls());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blake2bQuarantine_DoesNotNotifyFailedPersistenceOrReplayedTerminalRow(bool alreadyQuarantined)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate();
        fixture.Pool.PaymentProcessing.PayoutScheme = PayoutScheme.PROP;
        var persisted = Blake2bBlock(fixture, alreadyQuarantined ? BlockStatus.Quarantined : BlockStatus.Pending);
        var classified = Blake2bBlock(fixture, BlockStatus.Confirmed);
        classified.BitcoinBlake2bCustodialEvidenceVerified = true;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        fixture.BlockRepository.HasLaterConfirmedCustodialBlockAsync(fixture.Connection, fixture.Transaction,
            classified.PoolId, classified.Created, classified.Id).Returns(true);
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection, fixture.Transaction, classified).Returns(false);
        var actions = 0;
        var alerts = 0;
        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
        { actions++; return Task.FromResult(true); }, _ => alerts++);
        Assert.Equal(0, actions);
        Assert.Equal(0, alerts);
        Assert.Empty(fixture.MessageBus.ReceivedCalls());
        if(alreadyQuarantined)
            await fixture.BlockRepository.DidNotReceive().UpdateBlockAsync(Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(), Arg.Any<Block>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Blake2bQuarantine_AlertsOnlyAfterCommitAndSurvivesNotificationFailure(bool failCommit)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate();
        fixture.Pool.PaymentProcessing.PayoutScheme = PayoutScheme.PROP;
        var persisted = Blake2bBlock(fixture, BlockStatus.Pending);
        var classified = Blake2bBlock(fixture, BlockStatus.Confirmed);
        classified.BitcoinBlake2bCustodialEvidenceVerified = true;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        fixture.BlockRepository.HasLaterConfirmedCustodialBlockAsync(fixture.Connection, fixture.Transaction,
            classified.PoolId, classified.Created, classified.Id).Returns(true);
        fixture.BlockRepository.UpdateBlockAsync(fixture.Connection, fixture.Transaction, classified).Returns(true);
        if(failCommit)
            fixture.Transaction.When(x => x.Commit()).Do(_ => throw new InvalidOperationException("commit failed"));
        var actions = 0;
        var alerts = 0;
        Task Run() => fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
            { actions++; return Task.FromResult(true); }, _ =>
            {
                fixture.Transaction.Received(1).Commit();
                alerts++;
                throw new InvalidOperationException("notification failed");
            });
        if(failCommit) await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else await Run();
        Assert.Equal(0, actions);
        Assert.Equal(failCommit ? 0 : 1, alerts);
        Assert.Empty(fixture.MessageBus.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blake2bOrphanReconciliation_SkipsUnchangedRowsButPersistsChangedReward(bool changed)
    {
        var fixture = CreateFixture();
        fixture.Pool.Template = new BitcoinBlake2bTemplate();
        var persisted = Blake2bBlock(fixture, BlockStatus.Orphaned);
        var classified = Blake2bBlock(fixture, BlockStatus.Orphaned);
        persisted.Reward = 0;
        classified.Reward = changed ? 50 : 0;
        fixture.BlockRepository.GetBlockByIdForUpdateAsync(fixture.Connection, fixture.Transaction, classified.Id).Returns(persisted);
        var actions = 0;
        await fixture.Manager.RunBlockUpdateTransactionAsync(fixture.Pool, classified, (_, _) =>
        { actions++; return Task.FromResult(true); });
        Assert.Equal(changed ? 1 : 0, actions);
        Assert.Empty(fixture.MessageBus.ReceivedCalls());
    }

    private static void SetDirectSettlementEvidence(Block block)
    {
        block.Type = BitcoinDirectCoinbaseSettlement.BlockType;
        block.Hash = new string('a', 64);
        block.TransactionConfirmationData = new string('b', 64);
        block.SettlementMode = BitcoinDirectCoinbaseSettlement.Mode;
        block.GrossRewardSatoshis = 5_000_000_000;
        block.DirectMinerRewardSatoshis = 4_900_000_000;
        block.DirectMinerScriptPubKey = "0014" + new string('1', 40);
        block.DirectRecipientOutputs = "[]";
    }

    private sealed record Fixture(PayoutManager Manager, IMiningPool MiningPool,
        PoolConfig Pool, Block Block, IDbConnection Connection,
        IDbTransaction Transaction, IBlockRepository BlockRepository,
        IBalanceRepository BalanceRepository,
        IMessageBus MessageBus, IPayoutManagerLease PayoutLease,
        ProcessStatus ProcessStatus);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while(!condition())
            await Task.Delay(10, ct);
    }
}
