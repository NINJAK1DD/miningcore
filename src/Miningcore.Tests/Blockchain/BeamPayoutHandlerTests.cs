using System;
using System.Collections.Generic;
using System.Data;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Beam;
using Miningcore.Blockchain.Beam.DaemonRequests;
using Miningcore.Blockchain.Beam.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Notifications.Messages;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Time;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain;

public class BeamPayoutHandlerTests
{
    [Fact]
    public async Task FractionalGroth_RetainsDustAcrossNextBatch()
    {
        var fixture=CreateFixture();
        const decimal owed=1.000000019999m, paid=1.00000001m;
        var remaining=owed;
        fixture.BalanceRepo.AddAmountAsync(fixture.Connection,fixture.Transaction,fixture.Pool.Id,"finder",
            Arg.Any<decimal>(),"Balance reset after payment").Returns(call=>{remaining+=call.Arg<decimal>();return 1;});
        fixture.PaymentRepo.TryBeginPaymentBatchAsync(fixture.Connection,fixture.Transaction,fixture.Pool.Id,"groth",fixture.Now).Returns(true);
        fixture.Handler.EnqueueSubmission((request,_)=>{
            Assert.Equal(100000001UL,request.Value);
            return Task.FromResult(new RpcResponse<SendTransactionResponse>(new SendTransactionResponse {TxId="groth"}));
        });
        await fixture.Handler.RunBalancesAsync(default,Balance(fixture.Pool.Id,"finder",remaining));
        Assert.Equal(owed-paid,remaining);
        await fixture.Handler.RunBalancesAsync(default,Balance(fixture.Pool.Id,"finder",remaining));
        Assert.Equal(1,fixture.Handler.SubmissionCalls);
        await fixture.PaymentRepo.Received(1).InsertAsync(fixture.Connection,fixture.Transaction,
            Arg.Is<Payment>(p=>p.Address=="finder" && p.Amount==paid));
        fixture.MessageBus.Received(1).SendMessage(Arg.Is<PaymentNotification>(p=>p.Amount==paid && p.Outcome==PaymentNotificationOutcome.Success),Arg.Any<string>());
    }

    [Theory]
    [InlineData(true,"OFFLINE",2,true,true)]
    [InlineData(true,"offline",0,false,false)]
    [InlineData(false,"offline",2,false,false)]
    [InlineData(true,"regular",0,true,false)]
    [InlineData(true,"rpc-error",3,false,false)]
    [InlineData(null,null,0,false,false)]
    public async Task ValidatesWalletResponseBeforeSubmission(bool? valid,string type,int tokens,bool sends,bool offline)
    {
        var fixture = CreateFixture();
        fixture.Handler.Validation = new(valid.HasValue ? new ValidateAddressResponse { IsValid=valid.Value, Type=type, Payments=tokens } : null,
            type=="rpc-error" ? new Miningcore.JsonRpc.JsonRpcError(-500,"unavailable",null) : null);
        SendTransactionRequest sent=null;
        fixture.Handler.EnqueueSubmission((request,_)=>{
            sent=request;
            return Task.FromResult(new RpcResponse<SendTransactionResponse>(new SendTransactionResponse { TxId="fixture-tx" }));
        });
        await fixture.Handler.RunBalancesAsync(default,Balance(fixture.Pool.Id,"recipient",1m));
        Assert.Equal(sends?1:0,fixture.Handler.SubmissionCalls);
        if(sends) Assert.Equal(offline,sent.Offline);
        else Assert.Empty(fixture.PaymentRepo.ReceivedCalls());
    }

    [Fact]
    public async Task PayoutBalance_AlreadyCancelledDoesNotInvokeWalletSubmission()
    {
        var fixture = CreateFixture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Handler.RunBalancesAsync(cts.Token,
                Balance(fixture.Pool.Id, "cancelled", 1)));

        Assert.IsNotType<PayoutOutcomeUncertainException>(exception);
        Assert.Equal(0, fixture.Handler.SubmissionCalls);
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Any<PaymentNotification>(), Arg.Any<string>());
    }

    [Fact]
    public async Task PayoutBalances_CancellationBetweenRecipientsRemainsConclusive()
    {
        var fixture = CreateFixture();
        var first = Balance(fixture.Pool.Id, "accepted", 1);
        var second = Balance(fixture.Pool.Id, "cancelled", 2);
        using var cts = new CancellationTokenSource();
        fixture.PaymentRepo.TryBeginPaymentBatchAsync(fixture.Connection,
                fixture.Transaction, fixture.Pool.Id, "tx-accepted", fixture.Now)
            .Returns(true);
        fixture.Handler.EnqueueSubmission((_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(new RpcResponse<SendTransactionResponse>(
                new SendTransactionResponse { TxId = "tx-accepted" }));
        });

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Handler.RunBalancesAsync(cts.Token, first, second));

        Assert.IsNotType<PayoutOutcomeUncertainException>(exception);
        Assert.Equal(1, fixture.Handler.SubmissionCalls);
        await fixture.PaymentRepo.Received(1).TryBeginPaymentBatchAsync(
            fixture.Connection, fixture.Transaction, fixture.Pool.Id,
            "tx-accepted", fixture.Now);
        fixture.MessageBus.Received(1).SendMessage(
            Arg.Is<PaymentNotification>(x =>
                x.Outcome == PaymentNotificationOutcome.Success &&
                x.Amount == first.Amount && x.RecipientsCount == 1),
            Arg.Any<string>());
        fixture.MessageBus.DidNotReceive().SendMessage(
            Arg.Is<PaymentNotification>(x =>
                x.Outcome == PaymentNotificationOutcome.Uncertain),
            Arg.Any<string>());
    }

    private static Balance Balance(string poolId, string address, decimal amount) =>
        new()
        {
            PoolId = poolId,
            BeamLedger = "fixture",
            Address = address,
            Amount = amount,
        };

    private static Fixture CreateFixture()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var connection = Substitute.For<IDbConnection>();
        var transaction = Substitute.For<IDbTransaction>();
        connection.BeginTransaction(Arg.Any<IsolationLevel>()).Returns(transaction);
        cf.OpenConnectionAsync().Returns(connection);
        var paymentRepo = Substitute.For<IPaymentRepository>();
        var clock = Substitute.For<IMasterClock>();
        var now = DateTime.UtcNow;
        clock.Now.Returns(now);
        var messageBus = Substitute.For<IMessageBus>();
        var balanceRepo = Substitute.For<IBalanceRepository>();
        var handler = new TestBeamPayoutHandler(Substitute.For<IComponentContext>(),
            cf, Substitute.For<IMapper>(), Substitute.For<IShareRepository>(),
            Substitute.For<IBlockRepository>(), balanceRepo,
            paymentRepo, clock, Substitute.For<IHttpClientFactory>(), messageBus);
        var pool = new PoolConfig
        {
            Id = "beam-test",
            Template = new BeamCoinTemplate { Symbol = "BEAM" },
            RewardRecipients = Array.Empty<RewardRecipient>(),
        };
        handler.Configure(pool);

        return new Fixture(handler, pool, connection, transaction, paymentRepo,
            messageBus, now,balanceRepo);
    }

    internal sealed class TestBeamPayoutHandler : BeamPayoutHandler
    {
        private readonly Queue<Func<SendTransactionRequest, CancellationToken,
            Task<RpcResponse<SendTransactionResponse>>>> submissions = new();

        public TestBeamPayoutHandler(IComponentContext ctx, IConnectionFactory cf,
            IMapper mapper, IShareRepository shareRepo, IBlockRepository blockRepo,
            IBalanceRepository balanceRepo, IPaymentRepository paymentRepo,
            IMasterClock clock, IHttpClientFactory httpClientFactory,
            IMessageBus messageBus) :
            base(ctx, cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo,
                clock, httpClientFactory, messageBus)
        {
        }

        public int SubmissionCalls { get; private set; }

        public void Configure(PoolConfig pool)
        {
            poolConfig = pool;
            clusterConfig = new ClusterConfig();
            logger = LogManager.GetCurrentClassLogger();
        }

        public void EnqueueSubmission(Func<SendTransactionRequest, CancellationToken,
            Task<RpcResponse<SendTransactionResponse>>> submission) =>
            submissions.Enqueue(submission);

        public Task RunBalancesAsync(CancellationToken ct, params Balance[] balances)
        {
            var payable=WalletBalances(balances);
            return TrackPayoutAsync(payable, () => PayoutTrackedAsync(payable, ct));
        }

        public RpcResponse<ValidateAddressResponse> Validation { get; set; } = new(new ValidateAddressResponse { IsValid=true });
        protected override Task<RpcResponse<ValidateAddressResponse>> ReadWalletAddressAsync(
            string address, CancellationToken ct) => Task.FromResult(Validation);

        protected override Task<RpcResponse<SendTransactionResponse>>
            SubmitTransactionAsync(SendTransactionRequest request,
                CancellationToken ct)
        {
            SubmissionCalls++;
            return submissions.Dequeue()(request, ct);
        }
    }

    private sealed record Fixture(TestBeamPayoutHandler Handler, PoolConfig Pool,
        IDbConnection Connection, IDbTransaction Transaction,
        IPaymentRepository PaymentRepo, IMessageBus MessageBus, DateTime Now, IBalanceRepository BalanceRepo);
}
