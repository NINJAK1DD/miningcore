using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IO;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Conceal;
using Miningcore.Blockchain.Cryptonote;
using Miningcore.Blockchain.Zano;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Native;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Mining;

public class CryptonoteDifficultyCreditTests : TestBase
{
    private sealed class LinuxNativeTheoryAttribute : TheoryAttribute
    {
        public LinuxNativeTheoryAttribute()
        {
            if(!OperatingSystem.IsLinux()) Skip = "Actual CryptoNight proof requires the Linux native lab";
        }
    }

    [LinuxNativeTheory]
    [InlineData("Conceal", 0.5)]
    [InlineData("Conceal", 0.1)]
    [InlineData("Conceal", 0.00390625)]
    [InlineData("Cryptonote", 0.5)]
    [InlineData("Cryptonote", 0.1)]
    [InlineData("Cryptonote", 0.00390625)]
    public Task NativeProof_AfterRejectedSubUnitAssignmentRetainsRepresentableCredit(string family, double invalid) =>
        VerifyNativeProof(family, invalid);

    [LinuxNativeTheory]
    [InlineData("Conceal", 1.5)]
    [InlineData("Conceal", 1.99)]
    [InlineData("Conceal", 2.5)]
    [InlineData("Cryptonote", 1.5)]
    [InlineData("Cryptonote", 1.99)]
    [InlineData("Cryptonote", 2.5)]
    public Task NativeProof_FractionalAssignmentUsesRoundedCredit(string family, double hint) =>
        VerifyNativeProof(family, 0.5, hint);

    [LinuxNativeTheory]
    [InlineData("Conceal", false)]
    [InlineData("Conceal", true)]
    [InlineData("Cryptonote", false)]
    [InlineData("Cryptonote", true)]
    public Task NativeProof_FixedIncreaseAfterDynamicAssignmentKeepsOriginalCredit(string family, bool nicehash) =>
        VerifyNativeProof(family, 0.5, 2, true, nicehash);

    private async Task VerifyNativeProof(string family, double invalid, double requested = 1,
        bool fixedIncrease = false, bool nicehash = false)
    {
        var expected = Math.Floor(requested);
        WorkerContextBase worker = family == "Conceal" ? new ConcealWorkerContext() : new CryptonoteWorkerContext();
        worker.Init(requested, null, new MockMasterClock());
        if(fixedIncrease)
        {
            worker.Init(1, new VarDiffConfig { MinDiff = 1, TargetTime = 10, RetargetTime = 5, VariancePercent = 1 }, new MockMasterClock());
            worker.SetDifficulty(requested);
            worker.VarDiff.LastUpdate = DateTime.UtcNow;
            if(nicehash) worker.UserAgent = "NiceHash";
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => worker.SetDifficulty(invalid));
        var connection = new StratumConnection(new NullLogger(LogManager.LogFactory), new RecyclableMemoryStreamManager(),
            new MockMasterClock(), "proof-credit", false);
        connection.SetContext(worker);
        var blob = NativeBlob.HexToByteArray();
        blob.AsSpan(ConcealConstants.BlobNonceOffset, 4).Clear();
        var offset = NativeBlob.IndexOf("020800000000012e7f76", StringComparison.Ordinal) / 2 + 2;
        Share accepted;
        string target, miningBlob;
        var hash = new byte[32];
        string FindProofNonce(Cryptonight.Algorithm algorithm)
        {
            var candidate = miningBlob.HexToByteArray();
            for(uint nonce = 0; nonce < 1000; nonce++)
            {
                var bytes = BitConverter.GetBytes(nonce);
                bytes.CopyTo(candidate, ConcealConstants.BlobNonceOffset);
                Cryptonight.CryptonightHash(candidate, hash, algorithm, 101);
                if(BitConverter.ToUInt64(hash, 24) < ulong.MaxValue / expected)
                    return bytes.ToHexString();
            }
            throw new InvalidOperationException("No native fixture proof found");
        }
        if(family == "Conceal")
        {
            var job = new ConcealJob(new Miningcore.Blockchain.Conceal.DaemonResponses.GetBlockTemplateResponse
                { Blob = blob.ToHexString(), Height = 101, Difficulty = 1_000_000_000, ReservedOffset = offset },
                new byte[3], "job", new ConcealCoinTemplate { Hash = CryptonightHashType.CryptonightCCX },
                new PoolConfig(), new ClusterConfig(), "previous");
            var assignment = new ConcealWorkerJob("job", worker.Difficulty);
            job.PrepareWorkerJob(assignment, out miningBlob, out target);
            var nonce = FindProofNonce(Cryptonight.Algorithm.CN_CCX);
            if(fixedIncrease)
            {
                ((ConcealWorkerContext) worker).AddJob(assignment, 4);
                worker.VarDiff = null;
                worker.SetDifficulty(1_000_000);
            }
            accepted = job.ProcessShare(nonce, assignment.ExtraNonce, hash.ToHexString(), connection).Share;
            Assert.Equal(expected, assignment.Difficulty);
        }
        else
        {
            var job = new CryptonoteJob(new Miningcore.Blockchain.Cryptonote.DaemonResponses.GetBlockTemplateResponse
                { Blob = blob.ToHexString(), Height = 101, Difficulty = 1_000_000_000, ReservedOffset = offset },
                new byte[3], "job", new CryptonoteCoinTemplate { Hash = CryptonightHashType.Cryptonight0 },
                new PoolConfig(), new ClusterConfig(), "previous", "credit-fixture");
            var assignment = new CryptonoteWorkerJob("job", worker.Difficulty);
            job.PrepareWorkerJob(assignment, out miningBlob, out target);
            var nonce = FindProofNonce(Cryptonight.Algorithm.CN_0);
            if(fixedIncrease)
            {
                ((CryptonoteWorkerContext) worker).AddJob(assignment, 4);
                worker.VarDiff = null;
                worker.SetDifficulty(1_000_000);
            }
            accepted = job.ProcessShare(nonce, assignment.ExtraNonce, hash.ToHexString(), connection).Share;
            Assert.Equal(expected, assignment.Difficulty);
        }
        Assert.Equal(expected == 1 ? "ffffffff" : "ffffff7f", target);
        Assert.NotEmpty(miningBlob);
        Assert.Equal(fixedIncrease ? 1_000_000 : expected, worker.Difficulty);
        Assert.Equal(expected, accepted.Difficulty);
        await AssertRewardWeights(accepted, expected);
    }

    [Theory]
    [InlineData(0.5, 1)]
    [InlineData(0.1, 2)]
    [InlineData(0.00390625, 2)]
    public async Task Zano_AssignedTargetUnitRemainsDistinctFromPersistedMultiplierCredit(double invalid, double multiplier)
    {
        var worker = new ZanoWorkerContext();
        worker.Init(1, null, new MockMasterClock());
        Assert.Throws<ArgumentOutOfRangeException>(() => worker.SetDifficulty(invalid));
        var credit = CryptonoteDifficulty.NormalizeShareCredit(worker.Difficulty, multiplier);
        Assert.Equal(1 / multiplier, credit);
        Assert.Throws<ArgumentOutOfRangeException>(() => CryptonoteDifficulty.NormalizeShareCredit(invalid, multiplier));
        await AssertRewardWeights(new Share { Difficulty = credit }, 1 / multiplier);
    }

    private static async Task AssertRewardWeights(Share accepted, double expectedCredit)
    {
        accepted.Miner = "accepted";
        accepted.PoolId = "credit-pool";
        accepted.NetworkDifficulty = 1000;
        accepted.Created = DateTime.UnixEpoch.AddSeconds(10);
        var peer = new Share { Miner = "peer", PoolId = accepted.PoolId, Difficulty = expectedCredit,
            NetworkDifficulty = 1000, Created = DateTime.UnixEpoch.AddSeconds(9) };
        foreach(var type in new[] { typeof(PROPPaymentScheme), typeof(PPLNSPaymentScheme) })
        {
            var factory = Substitute.For<IConnectionFactory>();
            factory.OpenConnectionAsync().Returns(Substitute.For<IDbConnection>());
            var repo = Substitute.For<IShareRepository>();
            var mapper = AutoMapperFactory.CreateMapper();
            var persisted = new[] { mapper.Map<Miningcore.Persistence.Model.Share>(accepted), mapper.Map<Miningcore.Persistence.Model.Share>(peer) };
            repo.ReadSharesBeforeAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(persisted);
            var blocks = Substitute.For<IBlockRepository>();
            var balances = Substitute.For<IBalanceRepository>();
            var pool = Substitute.For<IMiningPool>();
            pool.Config.Returns(new PoolConfig { Id = accepted.PoolId });
            var handler = Substitute.For<IPayoutHandler>();
            handler.AdjustShareDifficulty(Arg.Any<double>()).Returns(c => c.Arg<double>());
            var shares = new Dictionary<string, double>();
            var rewards = new Dictionary<string, decimal>();
            var block = new Miningcore.Persistence.Model.Block { Created = DateTime.UnixEpoch.AddSeconds(20) };
            // These families use an independent reader, not the Beam settlement transaction.
            var calculation = type == typeof(PROPPaymentScheme)
                ? new PROPPaymentScheme(factory, repo, blocks, balances).CalculateRewardsAsync(null, null,
                    pool, handler, block, 10m, shares, rewards, CancellationToken.None)
                : new PPLNSPaymentScheme(factory, repo, blocks, balances).CalculateRewardsAsync(null, null,
                    pool, handler, (decimal) (2 * expectedCredit / 1000), block, 10m, shares, rewards, CancellationToken.None);
            await calculation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(expectedCredit, shares["accepted"]);
            Assert.Equal(5m, rewards["accepted"]);
            Assert.Equal(5m, rewards["peer"]);
        }
    }

    // Same reviewed native-conversion KAT as PoolFamilyAssignmentTests.
    private const string NativeBlob = "0106e5b3afd505583cf50bcc743d04d831d2b119dc94ad88679e359076ee3f18d258ee138b3b421c0300a401d90101ff9d0106d6d6a88702023c62e43372a58cb588147e20be53a27083f5c522f33c722b082ab7518c48cda280b4c4c32102609ec96e2499ee267d70efefc49f26e330526d3ef455314b7b5ba268a6045f8c80c0fc82aa0202fe5cc0fa56c4277d1a47827edce4725571529d57f33c73ada481ef84c323f30a8090cad2c60e02d88bf5e72a611c8b8464ce29e3b1adbfe1ae163886d9150fe511171cada98fcb80e08d84ddcb0102441915aaf9fbaf70ff454c701a6ae2bd59bb94dc0b888bf7e5d06274ee9238ca80c0caf384a302024078526e2132def44bde2806242652f5944e632f7d94290dd6ee5dda1929f5ee2b016e29f25f07ec2a8df59f0e118a6c9a4b769b745dc0c729071f6e0399d2585745020800000000012e7f7600";
}
