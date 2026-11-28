using Miningcore.Rpc;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using NLog;
using Prometheus;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Notifications;

public class MetricsPublisher : StartupGatedBackgroundService
{
    public MetricsPublisher(IMessageBus messageBus,
        ISharePersistenceQueueMetricsProvider sharePersistenceMetrics = null,
        IShareRelayQueueMetricsProvider relayMetrics = null) :
        this(messageBus, sharePersistenceMetrics, Metrics.DefaultFactory,
            Metrics.DefaultRegistry, relayMetrics)
    {
    }

    internal MetricsPublisher(IMessageBus messageBus,
        ISharePersistenceQueueMetricsProvider sharePersistenceMetrics,
        IMetricFactory metricFactory, CollectorRegistry registry,
        IShareRelayQueueMetricsProvider relayMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(messageBus);
        ArgumentNullException.ThrowIfNull(metricFactory);
        ArgumentNullException.ThrowIfNull(registry);

        CreateMetrics(metricFactory);

        this.messageBus = messageBus;
        this.sharePersistenceMetrics = sharePersistenceMetrics;

        if(sharePersistenceMetrics != null)
            registry.AddBeforeCollectCallback(PublishSharePersistenceMetrics);
        if(relayMetrics != null)
        {
            var depth = metricFactory.CreateGauge("miningcore_share_relay_queue_depth", "Queued relay messages");
            var high = metricFactory.CreateGauge("miningcore_share_relay_queue_high_watermark", "Maximum observed queued relay messages");
            var capacity = metricFactory.CreateGauge("miningcore_share_relay_queue_capacity", "Relay message capacity");
            var bytes = metricFactory.CreateGauge("miningcore_share_relay_queue_bytes", "Queued relay payload bytes");
            var byteCapacity = metricFactory.CreateGauge("miningcore_share_relay_queue_byte_capacity", "Relay payload byte capacity");
            var rejected = metricFactory.CreateCounter("miningcore_share_relay_queue_rejected_total", "Rejected relay publications; admission stops on rejection");
            var accepted = metricFactory.CreateCounter("miningcore_share_relay_accepted_total", "Shares admitted to the local relay queue; not remote acknowledgements");
            var nativeSends = metricFactory.CreateCounter("miningcore_share_relay_native_send_total", "Successful native PUB sends; not proof of remote receipt or persistence");
            var publishGate = new object();
            long published = 0;
            long publishedAccepted = 0, publishedSends = 0;
            registry.AddBeforeCollectCallback(() =>
            {
                lock(publishGate)
                {
                    var snapshot = relayMetrics.GetRelayQueueMetrics();
                    depth.Set(snapshot.Depth); high.Set(snapshot.HighWatermark); capacity.Set(snapshot.Capacity);
                    bytes.Set(relayMetrics.QueuedBytes); byteCapacity.Set(relayMetrics.ByteCapacity);
                    if(snapshot.OverflowCount > published) rejected.Inc(snapshot.OverflowCount - published);
                    published = Math.Max(published, snapshot.OverflowCount);
                    var acceptedCount = relayMetrics.AcceptedCount;
                    var sentCount = relayMetrics.NativeSendCount;
                    if(acceptedCount > publishedAccepted) accepted.Inc(acceptedCount - publishedAccepted);
                    if(sentCount > publishedSends) nativeSends.Inc(sentCount - publishedSends);
                    publishedAccepted = Math.Max(publishedAccepted, acceptedCount);
                    publishedSends = Math.Max(publishedSends, sentCount);
                }
            });
        }
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    private readonly IMessageBus messageBus;
    private readonly ISharePersistenceQueueMetricsProvider sharePersistenceMetrics;

    private Summary btStreamLatencySummary;
    private Counter shareCounter;
    private Summary rpcRequestDurationSummary;
    private Summary stratumRequestDurationSummary;
    private Counter stratumAdmissionCounter;
    private Counter difficultyAssignmentCounter;
    private Summary apiRequestDurationSummary;
    private Counter validShareCounter;
    private Counter invalidShareCounter;
    private Summary hashComputationSummary;
    private Gauge poolConnectionsGauge;
    private Gauge poolHashrateGauge;
    private Gauge sharePersistenceQueueDepthGauge;
    private Gauge sharePersistenceQueueHighWatermarkGauge;
    private Gauge sharePersistenceQueueCapacityGauge;
    private Counter sharePersistenceQueueOverflowCounter;
    private Histogram auxiliaryTemplateRpcDurationHistogram;
    private Counter auxiliaryTemplateFallbackCounter;
    private Gauge auxiliaryTemplateAvailableGauge;
    private Gauge auxiliaryTemplateDegradedGauge;
    private Counter shareAccountingBatchCounter;
    private Counter shareAccountingProjectionCounter;
    private Counter ppsCreditCounter;
    private Counter ppsArithmeticCreditCounter;
    private Counter ppsLiabilityCounter;
    private Counter mergedMiningAttributionRejectionCounter;
    private Counter unsupportedShareRelayWireFormatCounter;
    private Counter blake2bOrphanScannedCounter;
    private Counter blake2bOrphanSweepCounter;
    private Gauge blake2bOrphanCursorGauge;
    private Gauge blake2bOrphanOldestBatchHeightGauge;
    private Gauge blake2bOrphanNearHorizonBatchGauge;
    private readonly object sharePersistenceOverflowPublishGate = new();
    private long publishedPrimaryOverflowCount;
    private long publishedEmergencyOverflowCount;

    private void CreateMetrics(IMetricFactory metricFactory)
    {
        var reconciliationLabels = new[] { "pool" };
        blake2bOrphanScannedCounter = metricFactory.CreateCounter("miningcore_blake2b_orphan_rows_scanned_total",
            "Orphan row visits in bounded reconciliation batches, not successful settlements", new CounterConfiguration { LabelNames = reconciliationLabels });
        blake2bOrphanSweepCounter = metricFactory.CreateCounter("miningcore_blake2b_orphan_sweeps_total",
            "Completed keyset sweeps, including successful scans of an empty eligible orphan window", new CounterConfiguration { LabelNames = reconciliationLabels });
        blake2bOrphanCursorGauge = metricFactory.CreateGauge("miningcore_blake2b_orphan_cursor",
            "Last visited orphan ID in the current keyset sweep", new GaugeConfiguration { LabelNames = reconciliationLabels });
        blake2bOrphanOldestBatchHeightGauge = metricFactory.CreateGauge("miningcore_blake2b_orphan_batch_oldest_height",
            "Oldest height in the last scan batch, zero for an empty batch; not the global backlog minimum", new GaugeConfiguration { LabelNames = reconciliationLabels });
        blake2bOrphanNearHorizonBatchGauge = metricFactory.CreateGauge("miningcore_blake2b_orphan_batch_near_horizon_rows",
            $"Rows in the last batch within {Miningcore.Blockchain.BitcoinBlake2b.BitcoinBlake2bReconciliationPolicy.HorizonWarningDepth} blocks of the recovery horizon", new GaugeConfiguration { LabelNames = reconciliationLabels });
        difficultyAssignmentCounter = metricFactory.CreateCounter("miningcore_difficulty_assignment_total",
            "Candidate assignment compatibility events",
            new CounterConfiguration { LabelNames = new[] { "pool", "outcome" } });
        stratumAdmissionCounter = metricFactory.CreateCounter("miningcore_stratum_admission_total",
            "Stratum admission refusals and terminal disconnects",
            new CounterConfiguration { LabelNames = new[] { "pool", "outcome" } });
        poolConnectionsGauge = metricFactory.CreateGauge("miningcore_pool_connections", "Number of connections per pool", new GaugeConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        poolHashrateGauge = metricFactory.CreateGauge("miningcore_pool_hashrate", "Hashrate per pool", new GaugeConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        btStreamLatencySummary = metricFactory.CreateSummary("miningcore_btstream_latency", "Latency of streaming block-templates in ms", new SummaryConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        shareCounter = metricFactory.CreateCounter("miningcore_shares_total", "Received shares per pool", new CounterConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        validShareCounter = metricFactory.CreateCounter("miningcore_valid_shares_total", "Valid received shares per pool", new CounterConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        invalidShareCounter = metricFactory.CreateCounter("miningcore_invalid_shares_total", "Invalid received shares per pool", new CounterConfiguration
        {
            LabelNames = new[] { "pool" }
        });

        rpcRequestDurationSummary = metricFactory.CreateSummary("miningcore_rpcrequest_execution_time", "RPC request execution time ms", new SummaryConfiguration
        {
            LabelNames = new[] { "pool", "method" }
        });

        stratumRequestDurationSummary = metricFactory.CreateSummary("miningcore_stratum_request_execution_time", "Stratum request execution time ms", new SummaryConfiguration
        {
            LabelNames = new[] { "pool", "method" }
        });

        apiRequestDurationSummary = metricFactory.CreateSummary("miningcore_api_request_execution_time", "API request execution time ms", new SummaryConfiguration
        {
            LabelNames = new[] { "request" }
        });

        hashComputationSummary = metricFactory.CreateSummary("miningcore_hash_computation_time", "Hash computation time ms", new SummaryConfiguration
        {
            LabelNames = new[] { "algo" }
        });

        sharePersistenceQueueDepthGauge = metricFactory.CreateGauge(
            "miningcore_share_persistence_queue_depth",
            "Current number of shares waiting in a bounded persistence queue",
            new GaugeConfiguration { LabelNames = new[] { "queue" } });
        sharePersistenceQueueHighWatermarkGauge = metricFactory.CreateGauge(
            "miningcore_share_persistence_queue_high_watermark",
            "Largest observed number of shares waiting in a bounded persistence queue",
            new GaugeConfiguration { LabelNames = new[] { "queue" } });
        sharePersistenceQueueCapacityGauge = metricFactory.CreateGauge(
            "miningcore_share_persistence_queue_capacity",
            "Configured capacity of a bounded share persistence queue",
            new GaugeConfiguration { LabelNames = new[] { "queue" } });
        sharePersistenceQueueOverflowCounter = metricFactory.CreateCounter(
            "miningcore_share_persistence_queue_overflow_total",
            "Number of writes rejected by a bounded share persistence queue",
            new CounterConfiguration { LabelNames = new[] { "queue" } });

        auxiliaryTemplateRpcDurationHistogram = metricFactory.CreateHistogram(
            "miningcore_auxiliary_template_rpc_duration_seconds",
            "Duration of auxiliary createauxblock RPC attempts in seconds",
            new HistogramConfiguration
            {
                LabelNames = new[] { "pool", "aux_pool", "phase", "outcome" },
                Buckets = new[]
                {
                    0.05, 0.1, 0.2, 0.35, 0.5, 0.75, 1, 2, 5, 10, 15,
                },
            });
        auxiliaryTemplateFallbackCounter = metricFactory.CreateCounter(
            "miningcore_auxiliary_template_fallback_total",
            "Number of auxiliary template fallback episodes",
            new CounterConfiguration { LabelNames = new[] { "pool", "aux_pool" } });
        auxiliaryTemplateAvailableGauge = metricFactory.CreateGauge(
            "miningcore_auxiliary_template_available",
            "Whether a usable auxiliary template is currently available",
            new GaugeConfiguration { LabelNames = new[] { "pool", "aux_pool" } });
        auxiliaryTemplateDegradedGauge = metricFactory.CreateGauge(
            "miningcore_auxiliary_template_degraded",
            "Whether parent mining is currently using a cached auxiliary template",
            new GaugeConfiguration { LabelNames = new[] { "pool", "aux_pool" } });
        shareAccountingBatchCounter = metricFactory.CreateCounter(
            "miningcore_share_accounting_batches_total",
            "Durable correlated share-accounting groups by commit outcome",
            new CounterConfiguration { LabelNames = new[] { "outcome" } });
        shareAccountingProjectionCounter = metricFactory.CreateCounter(
            "miningcore_share_accounting_projections_total",
            "Durably committed share projections by pool, role, and commit outcome",
            new CounterConfiguration
            {
                LabelNames = new[] { "pool", "role", "outcome" },
            });
        ppsCreditCounter = metricFactory.CreateCounter(
            "miningcore_pps_share_credits_total",
            "Durably committed PPS share liabilities by pool and commit outcome",
            new CounterConfiguration { LabelNames = new[] { "pool", "outcome" } });
        ppsArithmeticCreditCounter = metricFactory.CreateCounter(
            "miningcore_pps_arithmetic_credits_total",
            "New durable PPS liabilities by arithmetic version",
            new CounterConfiguration { LabelNames = new[] { "pool", "version" } });
        ppsLiabilityCounter = metricFactory.CreateCounter(
            "miningcore_pps_liability_coin_total",
            "Exact calculated PPS liability in whole coin units before database balance rounding",
            new CounterConfiguration { LabelNames = new[] { "pool" } });
        mergedMiningAttributionRejectionCounter = metricFactory.CreateCounter(
            "miningcore_merged_mining_attribution_rejections_total",
            "Merged-mining logins rejected before accepting unattributed auxiliary work",
            new CounterConfiguration
            {
                LabelNames = new[] { "pool", "aux_pool", "reason" },
            });
        unsupportedShareRelayWireFormatCounter = metricFactory.CreateCounter(
            "miningcore_share_relay_unsupported_wire_format_total",
            "Rejected share-relay messages using an unsupported financial wire format",
            new CounterConfiguration
            {
                LabelNames = new[] { "relay", "format" },
            });
    }

    private void PublishSharePersistenceMetrics()
    {
        var primary = sharePersistenceMetrics.GetPersistenceQueueMetrics();
        var emergency = sharePersistenceMetrics
            .GetEmergencyJournalQueueMetrics();
        SetSharePersistenceQueueMetrics("primary", primary);
        SetSharePersistenceQueueMetrics("emergency_journal", emergency);

        lock(sharePersistenceOverflowPublishGate)
        {
            PublishSharePersistenceOverflow("primary",
                primary.OverflowCount,
                ref publishedPrimaryOverflowCount);
            PublishSharePersistenceOverflow("emergency_journal",
                emergency.OverflowCount,
                ref publishedEmergencyOverflowCount);
        }
    }

    private void SetSharePersistenceQueueMetrics(string queue,
        SharePersistenceQueueMetricsSnapshot snapshot)
    {
        sharePersistenceQueueDepthGauge.WithLabels(queue).Set(snapshot.Depth);
        sharePersistenceQueueHighWatermarkGauge.WithLabels(queue)
            .Set(snapshot.HighWatermark);
        sharePersistenceQueueCapacityGauge.WithLabels(queue)
            .Set(snapshot.Capacity);
    }

    private void PublishSharePersistenceOverflow(string queue, long current,
        ref long published)
    {
        var counter = sharePersistenceQueueOverflowCounter.WithLabels(queue);

        if(current <= published)
            return;

        counter.Inc(current - published);
        published = current;
    }

    private void OnTelemetryEvent(TelemetryEvent msg)
    {
        switch(msg.Category)
        {
            case TelemetryCategory.DifficultyAssignment:
                if(msg.Info is "assignment-above-network" or "vardiff-floor-above-network" or "vardiff-floor-incompatible")
                    difficultyAssignmentCounter.WithLabels(msg.GroupId, msg.Info).Inc();
                break;
            case TelemetryCategory.StratumAdmission:
                // Never let miner-supplied strings create metric label cardinality.
                if(msg.Info is "difficulty-refused" or "difficulty-disconnect" or "duplicate-subscribe-warning" or "duplicate-subscribe" or "publication-failure" or "idle-timeout")
                    stratumAdmissionCounter.WithLabels(msg.GroupId, msg.Info).Inc();
                break;
            case TelemetryCategory.Share:
                shareCounter.WithLabels(msg.GroupId).Inc();

                if(msg.Success.HasValue)
                {
                    if(msg.Success.Value)
                        validShareCounter.WithLabels(msg.GroupId).Inc();
                    else
                        invalidShareCounter.WithLabels(msg.GroupId).Inc();
                }
                break;

            case TelemetryCategory.BtStream:
                btStreamLatencySummary.WithLabels(msg.GroupId).Observe(msg.Elapsed.TotalMilliseconds);
                break;

            case TelemetryCategory.RpcRequest:
                rpcRequestDurationSummary.WithLabels(msg.GroupId, msg.Info).Observe(msg.Elapsed.TotalMilliseconds);
                break;

            case TelemetryCategory.StratumRequest:
                stratumRequestDurationSummary.WithLabels(msg.GroupId, msg.Info).Observe(msg.Elapsed.TotalMilliseconds);
                break;

            case TelemetryCategory.Connections:
                poolConnectionsGauge.WithLabels(msg.GroupId).Set(msg.Total);
                break;

            case TelemetryCategory.Hash:
                hashComputationSummary.WithLabels(msg.GroupId).Observe(msg.Elapsed.TotalMilliseconds);
                break;
        }
    }

    private void OnHashrateNotification(HashrateNotification msg)
    {
        poolHashrateGauge.WithLabels(msg.PoolId).Set(msg.Hashrate);
    }

    private void OnAuxiliaryTemplateRpcTelemetry(
        AuxiliaryTemplateRpcTelemetryEvent msg)
    {
        var outcome = GetAuxiliaryTemplateRpcOutcomeLabel(msg.Outcome);
        var phase = GetAuxiliaryTemplateRpcPhaseLabel(msg.Phase);
        auxiliaryTemplateRpcDurationHistogram.WithLabels(msg.ParentPoolId,
                msg.AuxiliaryPoolId, phase, outcome)
            .Observe(msg.Elapsed.TotalSeconds);
    }

    private void OnAuxiliaryTemplateStateTelemetry(
        AuxiliaryTemplateStateTelemetryEvent msg)
    {
        auxiliaryTemplateAvailableGauge.WithLabels(msg.ParentPoolId,
                msg.AuxiliaryPoolId)
            .Set(msg.Available ? 1 : 0);
        auxiliaryTemplateDegradedGauge.WithLabels(msg.ParentPoolId,
                msg.AuxiliaryPoolId)
            .Set(msg.Degraded ? 1 : 0);

        if(msg.FallbackStarted)
            auxiliaryTemplateFallbackCounter.WithLabels(msg.ParentPoolId,
                msg.AuxiliaryPoolId).Inc();
    }

    internal void OnBlake2bReconciliationTelemetry(BitcoinBlake2bReconciliationTelemetry msg)
    {
        blake2bOrphanScannedCounter.WithLabels(msg.PoolId).Inc(msg.Rows);
        if(msg.SweepCompleted) blake2bOrphanSweepCounter.WithLabels(msg.PoolId).Inc();
        blake2bOrphanCursorGauge.WithLabels(msg.PoolId).Set(msg.Cursor);
        blake2bOrphanOldestBatchHeightGauge.WithLabels(msg.PoolId).Set(msg.OldestBatchHeight);
        blake2bOrphanNearHorizonBatchGauge.WithLabels(msg.PoolId).Set(msg.NearHorizonRows);
    }

    private void OnShareAccountingTelemetry(ShareAccountingTelemetryEvent msg)
    {
        var outcome = msg.Outcome switch
        {
            Persistence.Model.ShareAccountingInsertResult.Inserted => "inserted",
            Persistence.Model.ShareAccountingInsertResult.AlreadyCommitted =>
                "replay_suppressed",
            _ => throw new ArgumentOutOfRangeException(nameof(msg.Outcome)),
        };
        shareAccountingBatchCounter.WithLabels(outcome).Inc();

        foreach(var projection in msg.Projections)
        {
            var role = projection.Role switch
            {
                ShareAccountingRole.Single => "single",
                ShareAccountingRole.Parent => "parent",
                ShareAccountingRole.Auxiliary => "auxiliary",
                _ => "invalid",
            };
            shareAccountingProjectionCounter.WithLabels(projection.PoolId,
                role, outcome).Inc();
        }

        foreach(var credit in msg.PpsCredits)
        {
            ppsCreditCounter.WithLabels(credit.PoolId, outcome).Inc();
            if(msg.Outcome == Persistence.Model.ShareAccountingInsertResult.Inserted)
            {
                ppsLiabilityCounter.WithLabels(credit.PoolId)
                    .Inc(decimal.ToDouble(credit.Amount));
                ppsArithmeticCreditCounter.WithLabels(credit.PoolId,
                    credit.ArithmeticVersion switch { 0 => "0", 1 => "1", _ => "invalid" }).Inc();
            }
        }
    }

    private void OnMergedMiningAttributionRejected(
        MergedMiningAttributionRejectedTelemetryEvent msg)
    {
        var reason = msg.Reason switch
        {
            MergedMiningAttributionRejection.Missing => "missing",
            MergedMiningAttributionRejection.Invalid => "invalid",
            MergedMiningAttributionRejection.ValidationUnavailable =>
                "validation_unavailable",
            _ => throw new ArgumentOutOfRangeException(nameof(msg.Reason)),
        };
        mergedMiningAttributionRejectionCounter.WithLabels(msg.ParentPoolId,
            msg.AuxiliaryPoolId, reason).Inc();
    }

    private void OnUnsupportedShareRelayWireFormat(
        UnsupportedShareRelayWireFormatTelemetryEvent msg)
    {
        unsupportedShareRelayWireFormatCounter.WithLabels(msg.RelayUrl,
            msg.WireFormat.ToString(CultureInfo.InvariantCulture)).Inc();
    }

    internal static string GetAuxiliaryTemplateRpcOutcomeLabel(
        AuxiliaryTemplateRpcOutcome outcome) => outcome switch
    {
        AuxiliaryTemplateRpcOutcome.Success => "success",
        AuxiliaryTemplateRpcOutcome.RpcError => "rpc_error",
        AuxiliaryTemplateRpcOutcome.Timeout => "timeout",
        AuxiliaryTemplateRpcOutcome.Cancellation => "cancellation",
        AuxiliaryTemplateRpcOutcome.TransportFailure => "transport_failure",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome,
            "Unknown auxiliary-template RPC outcome"),
    };

    internal static string GetAuxiliaryTemplateRpcPhaseLabel(
        AuxiliaryTemplateRpcPhase phase) => phase switch
    {
        AuxiliaryTemplateRpcPhase.Startup => "startup",
        AuxiliaryTemplateRpcPhase.Refresh => "refresh",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase,
            "Unknown auxiliary-template RPC phase"),
    };

    protected override Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var telemetryEvents = messageBus.Listen<TelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x=> Guard(()=> OnTelemetryEvent(x), ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnTelemetryEvent", failure: ex)))
                .Select(_=> Unit.Default);

            var hashrateNotifications = messageBus.Listen<HashrateNotification>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x=> Guard(()=> OnHashrateNotification(x), ex=> RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnHashrateNotification", failure: ex)))
                .Select(_=> Unit.Default);

            var auxiliaryTemplateRpcTelemetry = messageBus
                .Listen<AuxiliaryTemplateRpcTelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnAuxiliaryTemplateRpcTelemetry(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnAuxiliaryTemplateRpcTelemetry", failure: ex)))
                .Select(_ => Unit.Default);

            var auxiliaryTemplateStateTelemetry = messageBus
                .Listen<AuxiliaryTemplateStateTelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnAuxiliaryTemplateStateTelemetry(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnAuxiliaryTemplateStateTelemetry", failure: ex)))
                .Select(_ => Unit.Default);

            var shareAccountingTelemetry = messageBus
                .Listen<ShareAccountingTelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnShareAccountingTelemetry(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnShareAccountingTelemetry", failure: ex)))
                .Select(_ => Unit.Default);

            var mergedMiningAttributionRejected = messageBus
                .Listen<MergedMiningAttributionRejectedTelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnMergedMiningAttributionRejected(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnMergedMiningAttributionRejected", failure: ex)))
                .Select(_ => Unit.Default);

            var unsupportedShareRelayWireFormat = messageBus
                .Listen<UnsupportedShareRelayWireFormatTelemetryEvent>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnUnsupportedShareRelayWireFormat(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnUnsupportedShareRelayWireFormat", failure: ex)))
                .Select(_ => Unit.Default);

            var blake2bReconciliation = messageBus.Listen<BitcoinBlake2bReconciliationTelemetry>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Do(x => Guard(() => OnBlake2bReconciliationTelemetry(x),
                    ex => RpcConsumerDiagnostics.Write(logger, NLog.LogLevel.Error, "MetricsPublisher.OnBlake2bReconciliationTelemetry", failure: ex)))
                .Select(_ => Unit.Default);

            var processing = Observable.Merge(telemetryEvents, hashrateNotifications,
                    auxiliaryTemplateRpcTelemetry, auxiliaryTemplateStateTelemetry,
                    shareAccountingTelemetry, mergedMiningAttributionRejected,
                    unsupportedShareRelayWireFormat, blake2bReconciliation)
                .ToTask(ct);
            SignalStartupReady();
            return processing;
        }

        catch(Exception ex)
        {
            SignalStartupFailure(ex);
            return Task.FromException(ex);
        }
    }
}
