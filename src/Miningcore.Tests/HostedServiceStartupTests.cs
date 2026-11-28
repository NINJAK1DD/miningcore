using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using AutoMapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Pushover;
using Miningcore.Tests.Util;
using NSubstitute;
using Prometheus;
using Xunit;

namespace Miningcore.Tests;

public class HostedServiceStartupTests
{
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public async Task PayoutPauseVisibility_ReportsOnlyAnOtherwiseConfiguredProcessor(
        bool paused, bool relay, bool postgres, bool expected)
    {
        var config = new ClusterConfig
        {
            PaymentProcessing = new() { Enabled = true, Paused = paused },
            Pools = [new() { Enabled = true, PaymentProcessing = new() { Enabled = true } }],
            ShareRelay = relay ? new() : null,
            Persistence = postgres ? new() { Postgres = new() } : null,
        };
        var registry = Metrics.NewCustomRegistry();
        var warnings = new System.Collections.Generic.List<string>();
        using var monitor = new Miningcore.Payments.PayoutPauseMonitor(config,
            Metrics.WithCustomRegistry(registry), warnings.Add);
        monitor.ReportPause();
        monitor.ReportPause();
        Assert.Equal(expected ? 2 : 0, warnings.Count);
        await using var output = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(output);
        Assert.Contains($"miningcore_payout_processor_paused {(expected ? 1 : 0)}", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(expected, Program.IsPaymentProcessorPaused(config));
        config.Pools[0].Enabled = false;
        Assert.False(Program.IsPaymentProcessorPaused(config));
    }

    [Fact]
    public async Task MetricsPublisher_Blake2bScanVisitsAreDistinctFromFinancialSettlements()
    {
        var registry = Metrics.NewCustomRegistry();
        using var publisher = new MetricsPublisher(Substitute.For<IMessageBus>(), null,
            Metrics.WithCustomRegistry(registry), registry);
        publisher.OnBlake2bReconciliationTelemetry(new("review", 64, 192, 48160, 48161, 2, false));
        publisher.OnBlake2bReconciliationTelemetry(new("review", 5, 207, 48160, 48162, 5, false));
        publisher.OnBlake2bReconciliationTelemetry(new("review", 0, 0, 48160, 0, 0, true));
        for(var scrape = 0; scrape < 2; scrape++)
        {
            await using var output = new MemoryStream();
            await registry.CollectAndExportAsTextAsync(output);
            var text = Encoding.UTF8.GetString(output.ToArray());
            Assert.Contains("miningcore_blake2b_orphan_rows_scanned_total{pool=\"review\"} 69", text);
            Assert.Contains("miningcore_blake2b_orphan_sweeps_total{pool=\"review\"} 1", text);
            Assert.Contains("miningcore_blake2b_orphan_cursor{pool=\"review\"} 0", text);
            Assert.Contains("miningcore_blake2b_orphan_batch_near_horizon_rows{pool=\"review\"} 0", text);
        }
    }

    [Fact]
    public async Task MetricsPublisher_StratumAdmissionExportsOnlyBoundedOutcomes()
    {
        var telemetry = new Subject<TelemetryEvent>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<TelemetryEvent>().Returns(telemetry);
        var registry = Metrics.NewCustomRegistry();
        using var publisher = new MetricsPublisher(messageBus, null,
            Metrics.WithCustomRegistry(registry), registry);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await publisher.StartAsync(CancellationToken.None).WaitAsync(timeout.Token);
        // ObserveOn preserves input order. Seeing the final allowed sample proves the
        // preceding unknown outcome has been processed before we assert its absence.
        foreach(var outcome in new[] { "difficulty-refused", "difficulty-disconnect", "duplicate-subscribe-warning", "duplicate-subscribe", "publication-failure", "miner-controlled-value", "idle-timeout" })
            telemetry.OnNext(new TelemetryEvent("pool", TelemetryCategory.StratumAdmission, outcome, TimeSpan.Zero));
        var metrics = await WaitForMetricsAsync(registry, text =>
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"difficulty-refused\"} 1") &&
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"difficulty-disconnect\"} 1") &&
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"duplicate-subscribe-warning\"} 1") &&
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"duplicate-subscribe\"} 1") &&
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"publication-failure\"} 1") &&
            text.Contains("miningcore_stratum_admission_total{pool=\"pool\",outcome=\"idle-timeout\"} 1"), timeout.Token);
        Assert.DoesNotContain("miner-controlled-value", metrics);
        await publisher.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task StatsRecorder_ReceivesImmediatePoolOnlineAndDisposesSubscription()
    {
        var notifications = new Subject<PoolStatusNotification>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<PoolStatusNotification>().Returns(notifications);
        using var recorder = new StatsRecorder(
            Substitute.For<IComponentContext>(),
            new MockMasterClock { CurrentTime = DateTime.UtcNow },
            Substitute.For<IConnectionFactory>(),
            messageBus,
            Substitute.For<IMapper>(),
            new ClusterConfig(),
            Substitute.For<IShareRepository>(),
            Substitute.For<IStatsRepository>());
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(new PoolConfig { Id = "immediate-pool" });
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(30));

        // StartAsync may consume its token while completing readiness work.
        // Keep the test deadline separate so a busy runner cannot cancel
        // startup before the readiness assertions execute.
        await recorder.StartAsync(CancellationToken.None)
            .WaitAsync(timeout.Token);
        Assert.True(notifications.HasObservers);

        notifications.OnNext(new PoolStatusNotification
        {
            Pool = pool,
            Status = PoolStatus.Online,
        });

        await WaitUntilAsync(() => recorder.AttachedPoolCount == 1,
            timeout.Token);
        await recorder.StopAsync(timeout.Token);

        Assert.False(notifications.HasObservers);
    }

    [Fact]
    public async Task MetricsPublisher_AttachesAllSubscriptionsBeforeStartReturns()
    {
        var telemetry = new Subject<TelemetryEvent>();
        var hashrates = new Subject<HashrateNotification>();
        var auxiliaryRpc = new Subject<AuxiliaryTemplateRpcTelemetryEvent>();
        var auxiliaryState = new Subject<AuxiliaryTemplateStateTelemetryEvent>();
        var accounting = new Subject<ShareAccountingTelemetryEvent>();
        var attribution = new Subject<MergedMiningAttributionRejectedTelemetryEvent>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<TelemetryEvent>().Returns(telemetry);
        messageBus.Listen<HashrateNotification>().Returns(hashrates);
        messageBus.Listen<AuxiliaryTemplateRpcTelemetryEvent>().Returns(auxiliaryRpc);
        messageBus.Listen<AuxiliaryTemplateStateTelemetryEvent>().Returns(auxiliaryState);
        messageBus.Listen<ShareAccountingTelemetryEvent>().Returns(accounting);
        messageBus.Listen<MergedMiningAttributionRejectedTelemetryEvent>()
            .Returns(attribution);
        using var publisher = new MetricsPublisher(messageBus);
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(30));

        await publisher.StartAsync(CancellationToken.None)
            .WaitAsync(timeout.Token);

        Assert.True(telemetry.HasObservers);
        Assert.True(hashrates.HasObservers);
        Assert.True(auxiliaryRpc.HasObservers);
        Assert.True(auxiliaryState.HasObservers);
        Assert.True(accounting.HasObservers);
        Assert.True(attribution.HasObservers);
        telemetry.OnNext(new TelemetryEvent("pool", TelemetryCategory.Share,
            TimeSpan.Zero, true));
        hashrates.OnNext(new HashrateNotification { PoolId = "pool", Hashrate = 1 });

        await publisher.StopAsync(timeout.Token);

        Assert.False(telemetry.HasObservers);
        Assert.False(hashrates.HasObservers);
        Assert.False(auxiliaryRpc.HasObservers);
        Assert.False(auxiliaryState.HasObservers);
        Assert.False(accounting.HasObservers);
        Assert.False(attribution.HasObservers);
    }

    [Fact]
    public async Task MetricsPublisher_ExportsAuxiliaryTemplateOutcomesAndFallbackState()
    {
        var telemetry = new Subject<TelemetryEvent>();
        var hashrates = new Subject<HashrateNotification>();
        var auxiliaryRpc = new Subject<AuxiliaryTemplateRpcTelemetryEvent>();
        var auxiliaryState = new Subject<AuxiliaryTemplateStateTelemetryEvent>();
        var accounting = new Subject<ShareAccountingTelemetryEvent>();
        var attribution = new Subject<MergedMiningAttributionRejectedTelemetryEvent>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<TelemetryEvent>().Returns(telemetry);
        messageBus.Listen<HashrateNotification>().Returns(hashrates);
        messageBus.Listen<AuxiliaryTemplateRpcTelemetryEvent>().Returns(auxiliaryRpc);
        messageBus.Listen<AuxiliaryTemplateStateTelemetryEvent>().Returns(auxiliaryState);
        messageBus.Listen<ShareAccountingTelemetryEvent>().Returns(accounting);
        messageBus.Listen<MergedMiningAttributionRejectedTelemetryEvent>()
            .Returns(attribution);
        var registry = Metrics.NewCustomRegistry();
        using var publisher = new MetricsPublisher(messageBus, null,
            Metrics.WithCustomRegistry(registry), registry);
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(30));

        await publisher.StartAsync(CancellationToken.None)
            .WaitAsync(timeout.Token);

        auxiliaryRpc.OnNext(new AuxiliaryTemplateRpcTelemetryEvent("ltc-a", "doge-solo",
            AuxiliaryTemplateRpcPhase.Refresh, AuxiliaryTemplateRpcOutcome.Timeout,
            TimeSpan.FromMilliseconds(1000)));
        auxiliaryRpc.OnNext(new AuxiliaryTemplateRpcTelemetryEvent("ltc-a", "doge-solo",
            AuxiliaryTemplateRpcPhase.Startup, AuxiliaryTemplateRpcOutcome.Cancellation,
            TimeSpan.FromMilliseconds(25)));
        auxiliaryState.OnNext(new AuxiliaryTemplateStateTelemetryEvent("ltc-a", "doge-solo",
            true, true, true));
        auxiliaryState.OnNext(new AuxiliaryTemplateStateTelemetryEvent("ltc-a", "doge-solo",
            true, true, false));
        auxiliaryState.OnNext(new AuxiliaryTemplateStateTelemetryEvent("ltc-b", "doge-solo",
            true, false, false));
        auxiliaryState.OnNext(new AuxiliaryTemplateStateTelemetryEvent("ltc-c", "doge-solo",
            false, false, false));

        var degraded = await WaitForMetricsAsync(registry, text =>
            text.Contains("miningcore_auxiliary_template_available{pool=\"ltc-a\",aux_pool=\"doge-solo\"} 1") &&
            text.Contains("miningcore_auxiliary_template_available{pool=\"ltc-c\",aux_pool=\"doge-solo\"} 0") &&
            text.Contains("miningcore_auxiliary_template_degraded{pool=\"ltc-a\",aux_pool=\"doge-solo\"} 1") &&
            text.Contains("miningcore_auxiliary_template_degraded{pool=\"ltc-b\",aux_pool=\"doge-solo\"} 0") &&
            text.Contains("miningcore_auxiliary_template_rpc_duration_seconds_count{pool=\"ltc-a\",aux_pool=\"doge-solo\",phase=\"refresh\",outcome=\"timeout\"} 1") &&
            text.Contains("miningcore_auxiliary_template_rpc_duration_seconds_count{pool=\"ltc-a\",aux_pool=\"doge-solo\",phase=\"startup\",outcome=\"cancellation\"} 1"),
            timeout.Token);

        Assert.Contains(
            "miningcore_auxiliary_template_rpc_duration_seconds_sum{pool=\"ltc-a\",aux_pool=\"doge-solo\",phase=\"refresh\",outcome=\"timeout\"} 1",
            degraded);
        Assert.Contains(
            "miningcore_auxiliary_template_rpc_duration_seconds_bucket{pool=\"ltc-a\",aux_pool=\"doge-solo\",phase=\"refresh\",outcome=\"timeout\",le=\"1\"} 1",
            degraded);
        Assert.Contains(
            "miningcore_auxiliary_template_rpc_duration_seconds_bucket{pool=\"ltc-a\",aux_pool=\"doge-solo\",phase=\"refresh\",outcome=\"timeout\",le=\"0.5\"} 0",
            degraded);
        Assert.DoesNotContain("miningcore_auxiliary_template_rpc_total", degraded);
        Assert.Contains(
            "miningcore_auxiliary_template_fallback_total{pool=\"ltc-a\",aux_pool=\"doge-solo\"} 1",
            degraded);

        auxiliaryState.OnNext(new AuxiliaryTemplateStateTelemetryEvent("ltc-a", "doge-solo",
            true, false, false));
        var recovered = await WaitForMetricsAsync(registry, text =>
            text.Contains("miningcore_auxiliary_template_degraded{pool=\"ltc-a\",aux_pool=\"doge-solo\"} 0") &&
            text.Contains("miningcore_auxiliary_template_degraded{pool=\"ltc-b\",aux_pool=\"doge-solo\"} 0"),
            timeout.Token);

        Assert.Contains(
            "miningcore_auxiliary_template_fallback_total{pool=\"ltc-a\",aux_pool=\"doge-solo\"} 1",
            recovered);
        await publisher.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task MetricsPublisher_ExportsBoundedShareAccountingOutcomes()
    {
        var telemetry = new Subject<TelemetryEvent>();
        var hashrates = new Subject<HashrateNotification>();
        var auxiliaryRpc = new Subject<AuxiliaryTemplateRpcTelemetryEvent>();
        var auxiliaryState = new Subject<AuxiliaryTemplateStateTelemetryEvent>();
        var accounting = new Subject<ShareAccountingTelemetryEvent>();
        var attribution = new Subject<MergedMiningAttributionRejectedTelemetryEvent>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<TelemetryEvent>().Returns(telemetry);
        messageBus.Listen<HashrateNotification>().Returns(hashrates);
        messageBus.Listen<AuxiliaryTemplateRpcTelemetryEvent>().Returns(auxiliaryRpc);
        messageBus.Listen<AuxiliaryTemplateStateTelemetryEvent>().Returns(auxiliaryState);
        messageBus.Listen<ShareAccountingTelemetryEvent>().Returns(accounting);
        messageBus.Listen<MergedMiningAttributionRejectedTelemetryEvent>()
            .Returns(attribution);
        var registry = Metrics.NewCustomRegistry();
        using var publisher = new MetricsPublisher(messageBus, null,
            Metrics.WithCustomRegistry(registry), registry);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await publisher.StartAsync(CancellationToken.None)
            .WaitAsync(timeout.Token);

        accounting.OnNext(new ShareAccountingTelemetryEvent(Guid.NewGuid(),
            ShareAccountingInsertResult.Inserted,
            new[]
            {
                new ShareAccountingProjectionTelemetry("ltc",
                    ShareAccountingRole.Parent),
                new ShareAccountingProjectionTelemetry("doge",
                    ShareAccountingRole.Auxiliary),
            },
            new[] { new ShareAccountingPpsTelemetry("doge", 0.125m, 1) }));
        attribution.OnNext(new MergedMiningAttributionRejectedTelemetryEvent(
            "ltc", "doge", MergedMiningAttributionRejection.Missing));
        accounting.OnNext(new ShareAccountingTelemetryEvent(Guid.NewGuid(),
            ShareAccountingInsertResult.AlreadyCommitted,
            new[]
            {
                new ShareAccountingProjectionTelemetry("ltc",
                    ShareAccountingRole.Parent),
                new ShareAccountingProjectionTelemetry("doge",
                    ShareAccountingRole.Auxiliary),
            },
            new[] { new ShareAccountingPpsTelemetry("doge", 0.125m, 1) }));

        var metrics = await WaitForMetricsAsync(registry, text =>
            text.Contains("miningcore_share_accounting_batches_total{outcome=\"inserted\"} 1") &&
            text.Contains("miningcore_share_accounting_batches_total{outcome=\"replay_suppressed\"} 1") &&
            text.Contains("miningcore_share_accounting_projections_total{pool=\"ltc\",role=\"parent\",outcome=\"inserted\"} 1") &&
            text.Contains("miningcore_share_accounting_projections_total{pool=\"doge\",role=\"auxiliary\",outcome=\"inserted\"} 1") &&
            text.Contains("miningcore_pps_share_credits_total{pool=\"doge\",outcome=\"replay_suppressed\"} 1") &&
            text.Contains("miningcore_pps_liability_coin_total{pool=\"doge\"} 0.125") &&
            text.Contains("miningcore_pps_arithmetic_credits_total{pool=\"doge\",version=\"1\"} 1") &&
            text.Contains("miningcore_merged_mining_attribution_rejections_total{pool=\"ltc\",aux_pool=\"doge\",reason=\"missing\"} 1"),
            timeout.Token);

        Assert.DoesNotContain("accounting_id", metrics,
            StringComparison.OrdinalIgnoreCase);
        await publisher.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task MetricsPublisher_ExportsSharePersistenceQueueMetrics()
    {
        var provider = Substitute.For<ISharePersistenceQueueMetricsProvider>();
        provider.GetPersistenceQueueMetrics().Returns(
            new SharePersistenceQueueMetricsSnapshot(17, 41, 65_536, 3));
        provider.GetEmergencyJournalQueueMetrics().Returns(
            new SharePersistenceQueueMetricsSnapshot(2, 7, 1_024, 5));
        var registry = Metrics.NewCustomRegistry();
        _ = new MetricsPublisher(Substitute.For<IMessageBus>(), provider,
            Metrics.WithCustomRegistry(registry), registry);
        await using var stream = new MemoryStream();

        await registry.CollectAndExportAsTextAsync(stream);
        var text = Encoding.UTF8.GetString(stream.ToArray());

        Assert.Contains(
            "miningcore_share_persistence_queue_depth{queue=\"primary\"} 17",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_high_watermark{queue=\"primary\"} 41",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_capacity{queue=\"primary\"} 65536",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_depth{queue=\"emergency_journal\"} 2",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_high_watermark{queue=\"emergency_journal\"} 7",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_capacity{queue=\"emergency_journal\"} 1024",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_overflow_total{queue=\"primary\"} 3",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_overflow_total{queue=\"emergency_journal\"} 5",
            text);
    }

    [Fact]
    public async Task MetricsPublisher_MissingRecorderProviderExportsNoQueueSeries()
    {
        var registry = Metrics.NewCustomRegistry();
        _ = new MetricsPublisher(Substitute.For<IMessageBus>(), null,
            Metrics.WithCustomRegistry(registry), registry);
        await using var stream = new MemoryStream();

        await registry.CollectAndExportAsTextAsync(stream);
        var text = Encoding.UTF8.GetString(stream.ToArray());

        Assert.DoesNotContain(
            "miningcore_share_persistence_queue_depth{queue=", text);
        Assert.DoesNotContain(
            "miningcore_share_persistence_queue_high_watermark{queue=", text);
        Assert.DoesNotContain(
            "miningcore_share_persistence_queue_capacity{queue=", text);
        Assert.DoesNotContain(
            "miningcore_share_persistence_queue_overflow_total{queue=", text);
    }

    [Fact]
    public async Task MetricsPublisher_RepeatedConcurrentScrapesDoNotDoubleCountOverflow()
    {
        var provider = Substitute.For<ISharePersistenceQueueMetricsProvider>();
        provider.GetPersistenceQueueMetrics().Returns(
            new SharePersistenceQueueMetricsSnapshot(0, 8, 65_536, 9));
        provider.GetEmergencyJournalQueueMetrics().Returns(
            new SharePersistenceQueueMetricsSnapshot(0, 2, 1_024, 11));
        var registry = Metrics.NewCustomRegistry();
        _ = new MetricsPublisher(Substitute.For<IMessageBus>(), provider,
            Metrics.WithCustomRegistry(registry), registry);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
        {
            await using var concurrentStream = new MemoryStream();
            await registry.CollectAndExportAsTextAsync(concurrentStream);
        }));
        await using var stream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(stream);
        var text = Encoding.UTF8.GetString(stream.ToArray());

        Assert.Contains(
            "miningcore_share_persistence_queue_overflow_total{queue=\"primary\"} 9",
            text);
        Assert.Contains(
            "miningcore_share_persistence_queue_overflow_total{queue=\"emergency_journal\"} 11",
            text);
    }

    [Fact]
    public async Task MetricsPublisher_ScrapesRemainConsistentWhileQueueIsActive()
    {
        const int capacity = 8;
        const int producerCount = 4;
        const int itemsPerProducer = 100;
        var channel = Channel.CreateBounded<int>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        var primary = new BoundedQueueAccounting<int>(capacity);
        var emergency = new BoundedQueueAccounting<int>(1);
        var provider = new LiveQueueMetricsProvider(primary, emergency);
        var registry = Metrics.NewCustomRegistry();
        _ = new MetricsPublisher(Substitute.For<IMessageBus>(), provider,
            Metrics.WithCustomRegistry(registry), registry);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var producers = Enumerable.Range(0, producerCount).Select(producer =>
            Task.Run(async () =>
            {
                for(var i = 0; i < itemsPerProducer; i++)
                {
                    while(!primary.TryWrite(channel.Writer,
                        producer * itemsPerProducer + i))
                    {
                        await Task.Yield();
                    }
                }
            }, stop.Token)).ToArray();

        await WaitUntilAsync(() => primary.HighWatermark == capacity,
            stop.Token);
        var consumer = Task.Run(async () =>
        {
            while(await channel.Reader.WaitToReadAsync(stop.Token))
            {
                while(primary.TryRead(channel.Reader, out _))
                    await Task.Yield();
            }
        }, stop.Token);
        var scrapes = Task.Run(async () =>
        {
            while(producers.Any(x => !x.IsCompleted))
            {
                await using var stream = new MemoryStream();
                await registry.CollectAndExportAsTextAsync(stream, stop.Token);
                var snapshot = primary.GetSnapshot();
                Assert.InRange(snapshot.Depth, 0, snapshot.Capacity);
                Assert.InRange(snapshot.HighWatermark, snapshot.Depth,
                    snapshot.Capacity);
            }
        }, stop.Token);

        await Task.WhenAll(producers);
        channel.Writer.Complete();
        await Task.WhenAll(consumer, scrapes);
        await using var finalStream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(finalStream, stop.Token);
        var text = Encoding.UTF8.GetString(finalStream.ToArray());
        var finalSnapshot = primary.GetSnapshot();

        Assert.Equal(0, finalSnapshot.Depth);
        Assert.Equal(capacity, finalSnapshot.HighWatermark);
        Assert.True(finalSnapshot.OverflowCount > 0);
        Assert.Contains(
            $"miningcore_share_persistence_queue_overflow_total{{queue=\"primary\"}} {finalSnapshot.OverflowCount}",
            text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotificationService_OptionalConfigurationDoesNotPreventStartup(bool emptySection)
    {
        var config = new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = emptySection ? new NotificationsConfig() : null,
        };
        var messageBus = Substitute.For<IMessageBus>();
        var factory = Substitute.For<IHttpClientFactory>();
        using var httpClient = new HttpClient();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);
        // Exercise both actual constructors used by the hosted-service graph.
        var pushover = new PushoverClient(config, factory);
        using var service = new NotificationService(config, pushover, messageBus);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await service.StartAsync(timeout.Token).WaitAsync(timeout.Token);
        await service.SendCriticalAdminNotificationAsync(new AdminNotification("test", "disabled"), timeout.Token);
        await service.StopAsync(timeout.Token);

        messageBus.DidNotReceive().Listen<AdminNotification>();
        messageBus.DidNotReceive().Listen<BlockFoundNotification>();
        messageBus.DidNotReceive().Listen<PaymentNotification>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("admin@example.invalid")]
    public async Task NotificationService_MissingProviderFailsSequentialHostBeforeLaterServices(string recipient)
    {
        var config = new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = new NotificationsConfig
            {
                Admin = new AdminNotifications
                {
                    Enabled = true,
                    EmailAddress = recipient,
                },
            },
        };
        var messageBus = Substitute.For<IMessageBus>();

        var laterService = Substitute.For<IHostedService>();
        var factory = Substitute.For<IHttpClientFactory>();
        using var httpClient = new HttpClient();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);
        using var host = new HostBuilder()
            .UseServiceProviderFactory(new AutofacServiceProviderFactory())
            .ConfigureServices(services =>
            {
                services.AddSingleton(config);
                services.AddSingleton(messageBus);
                services.AddSingleton(factory);
                services.AddHostedService<NotificationService>();
                services.AddSingleton(laterService);
            })
            .ConfigureContainer<ContainerBuilder>(builder =>
            {
                builder.RegisterType<PushoverClient>().SingleInstance();
                builder.RegisterType<NotificationService>()
                    .AsSelf().As<ICriticalNotificationSender>().SingleInstance();
            })
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Match production's separate registrations and sequential, notification-first startup.
        // Resolve BOTH instances, not just the singleton that is never started by the host.
        var hosted = host.Services.GetServices<IHostedService>().ToArray();
        Assert.Equal(2, hosted.Length);
        var hostedNotification = Assert.IsType<NotificationService>(hosted[0]);
        Assert.Same(laterService, hosted[1]);
        var criticalSender = host.Services.GetRequiredService<ICriticalNotificationSender>();
        Assert.Same(host.Services.GetRequiredService<NotificationService>(), criticalSender);
        Assert.NotSame(hostedNotification, criticalSender);
        var error = await Assert.ThrowsAsync<PoolStartupException>(() =>
            host.StartAsync(CancellationToken.None).WaitAsync(timeout.Token));
        Assert.Contains(recipient == "admin@example.invalid"
            ? "notifications.email"
            : "notifications.admin.emailAddress", error.Message);
        await laterService.DidNotReceive().StartAsync(Arg.Any<CancellationToken>());
        messageBus.DidNotReceive().Listen<AdminNotification>();
        messageBus.DidNotReceive().Listen<BlockFoundNotification>();
        messageBus.DidNotReceive().Listen<PaymentNotification>();
    }

    [Fact]
    public async Task NotificationService_DisabledAdminWithoutEmailProviderStartsWithoutSubscriptions()
    {
        var messageBus = Substitute.For<IMessageBus>();
        using var service = new NotificationService(new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = new NotificationsConfig
            {
                Admin = new AdminNotifications { Enabled = false, EmailAddress = "admin@example.invalid" },
            },
        }, null, messageBus);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await service.StartAsync(CancellationToken.None).WaitAsync(timeout.Token);
        await service.SendCriticalAdminNotificationAsync(new AdminNotification("test", "disabled"), timeout.Token);
        await service.StopAsync(timeout.Token);

        messageBus.DidNotReceive().Listen<AdminNotification>();
        messageBus.DidNotReceive().Listen<BlockFoundNotification>();
        messageBus.DidNotReceive().Listen<PaymentNotification>();
    }

    [Fact]
    public async Task NotificationService_UnstartedCriticalSenderReportsDeliveryConfigurationError()
    {
        var config = new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = new NotificationsConfig
            {
                Admin = new AdminNotifications { Enabled = true, EmailAddress = "admin@example.invalid" },
            },
        };
        var messageBus = Substitute.For<IMessageBus>();
        var factory = Substitute.For<IHttpClientFactory>();
        using var httpClient = new HttpClient();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);
        var builder = new ContainerBuilder();
        builder.RegisterInstance(config);
        builder.RegisterInstance(messageBus).As<IMessageBus>();
        builder.RegisterInstance(factory).As<IHttpClientFactory>();
        builder.RegisterType<PushoverClient>().SingleInstance();
        builder.RegisterType<NotificationService>()
            .AsSelf().As<ICriticalNotificationSender>().SingleInstance();
        using var container = builder.Build();
        var lazy = container.Resolve<Lazy<ICriticalNotificationSender>>();
        Assert.False(lazy.IsValueCreated);
        // Recovery and normal critical-failure handling both resolve this unhosted singleton.
        var sender = lazy.Value;
        Assert.IsType<NotificationService>(sender);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() =>
            sender.SendCriticalAdminNotificationAsync(new AdminNotification("test", "recovery"), timeout.Token));
        var transport = Assert.IsType<IOException>(Assert.Single(aggregate.InnerExceptions));
        var error = Assert.IsType<InvalidOperationException>(transport.InnerException);
        Assert.Contains("notifications.email", error.Message);
        messageBus.DidNotReceive().Listen<AdminNotification>();
        messageBus.DidNotReceive().Listen<BlockFoundNotification>();
        messageBus.DidNotReceive().Listen<PaymentNotification>();
    }

    [Fact]
    public async Task NotificationService_AttachesAllSubscriptionsBeforeStartReturns()
    {
        var admin = new Subject<AdminNotification>();
        var blocks = new Subject<BlockFoundNotification>();
        var payments = new Subject<PaymentNotification>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<AdminNotification>().Returns(admin);
        messageBus.Listen<BlockFoundNotification>().Returns(blocks);
        messageBus.Listen<PaymentNotification>().Returns(payments);
        using var service = new NotificationService(new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = new NotificationsConfig
            {
                Admin = new AdminNotifications { Enabled = true },
                Pushover = new PushoverConfig
                {
                    Enabled = true, User = "test-user", Token = "test-token",
                },
            },
        }, null, messageBus);
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(30));

        await service.StartAsync(CancellationToken.None)
            .WaitAsync(timeout.Token);

        Assert.True(admin.HasObservers);
        Assert.True(blocks.HasObservers);
        Assert.True(payments.HasObservers);
        admin.OnNext(new AdminNotification("startup", "immediate"));

        await service.StopAsync(timeout.Token);

        Assert.False(admin.HasObservers);
        Assert.False(blocks.HasObservers);
        Assert.False(payments.HasObservers);
    }

    [Fact]
    public async Task CanceledStartup_DoesNotAttachNotificationSubscriptions()
    {
        var admin = new Subject<AdminNotification>();
        var messageBus = Substitute.For<IMessageBus>();
        messageBus.Listen<AdminNotification>().Returns(admin);
        var service = new NotificationService(new ClusterConfig
        {
            Pools = Array.Empty<PoolConfig>(),
            Notifications = new NotificationsConfig
            {
                Admin = new AdminNotifications { Enabled = true },
                Pushover = new PushoverConfig
                {
                    Enabled = true, User = "test-user", Token = "test-token",
                },
            },
        }, null, messageBus);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.StartAsync(canceled.Token));

        Assert.False(admin.HasObservers);
        messageBus.DidNotReceive().Listen<AdminNotification>();
    }

    [Fact]
    public async Task StartupGate_RejectsExecutionThatCompletesBeforeReadinessSignal()
    {
        var service = new CompletesBeforeReadyService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartAsync(CancellationToken.None));

        Assert.Contains(nameof(CompletesBeforeReadyService), ex.Message);
    }

    private sealed class CompletesBeforeReadyService : StartupGatedBackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class LiveQueueMetricsProvider(
        BoundedQueueAccounting<int> primary,
        BoundedQueueAccounting<int> emergency) :
        ISharePersistenceQueueMetricsProvider
    {
        public SharePersistenceQueueMetricsSnapshot GetPersistenceQueueMetrics()
        {
            return primary.GetSnapshot();
        }

        public SharePersistenceQueueMetricsSnapshot GetEmergencyJournalQueueMetrics()
        {
            return emergency.GetSnapshot();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while(!condition())
            await Task.Delay(10, ct);
    }

    private static async Task<string> WaitForMetricsAsync(CollectorRegistry registry,
        Func<string, bool> condition, CancellationToken ct)
    {
        while(true)
        {
            await using var stream = new MemoryStream();
            await registry.CollectAndExportAsTextAsync(stream, ct);
            var text = Encoding.UTF8.GetString(stream.ToArray());

            if(condition(text))
                return text;

            await Task.Delay(10, ct);
        }
    }
}
