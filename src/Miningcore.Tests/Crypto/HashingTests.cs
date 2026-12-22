using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Crypto.Hashing.Equihash;
using Miningcore.Extensions;
using Miningcore.Native;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Xunit;

namespace Miningcore.Tests.Crypto;

internal sealed class LinuxNativeFactAttribute : FactAttribute
{
    public LinuxNativeFactAttribute()
    {
        if(!OperatingSystem.IsLinux())
            Skip = "Requires Linux native libraries built from the current source tree";
    }
}

public class HashingTests : TestBase
{
    // xelis-project/xelis-hash f48262b931438fdbf2932711613e020c02f1ea04,
    // src/v2.rs test_zero_hash and test_verify_output.
    [LinuxNativeFact]
    public void XelisV2MatchesUpstreamVectorsAndPreservesCallerWork()
    {
        var hasher = new XelisHashV2();
        byte[] nonzero = {
            172,236,108,212,181,31,109,45,44,242,54,225,143,133,89,44,179,108,39,191,32,116,229,33,
            63,130,33,120,185,89,146,141,10,79,183,107,238,122,92,222,25,134,90,107,116,110,236,53,
            255,5,214,126,24,216,97,199,148,239,253,102,199,184,232,253,158,145,86,187,112,81,78,
            70,80,110,33,37,159,233,198,1,178,108,210,100,109,155,106,124,124,83,89,50,197,115,
            231,32,74,2,92,47,25,220,135,249,122,172,220,137,143,234,68,188 };
        foreach(var (input, expected) in new[] {
            (new byte[112], "7edb70f0748573902728a4691e9e2d7e4043ee34c823a11390d3d6e15fbe921b"),
            (nonzero, "c7729a1c04a4c4b2751194cb7de43391a2de6acacd37f4b25e1df8f262dd9eb3") })
        {
            var original = (byte[]) input.Clone();
            for(var repeat = 0; repeat < 2; repeat++)
            {
                var output = new byte[32];
                hasher.Digest(input, output);
                Assert.Equal(expected, Convert.ToHexString(output).ToLowerInvariant());
                Assert.Equal(original, input);
            }
        }
    }

    // xelis-project/xelis-hash f48262b931438fdbf2932711613e020c02f1ea04, src/v1.rs.
    [LinuxNativeFact]
    public void XelisV1PadsPrivateStateAndPreservesCallerWork()
    {
        var hasher = new XelisHash();
        var output = new byte[32];
        foreach(var length in new[] { 0, 112, 200 })
        {
            var input = new byte[length];
            hasher.Digest(input, output);
            Assert.Equal("0ebbbd8a31edadfe098f2d770d84b719588675ab88a0a17067d00a8f36182265", Convert.ToHexString(output).ToLowerInvariant());
            Assert.Equal(new byte[length], input);
        }
        var work = new byte[112];
        Encoding.ASCII.GetBytes("xelis-hashing-algorithm").CopyTo(work, 0);
        var original = (byte[]) work.Clone();
        for(var repeat = 0; repeat < 2; repeat++)
        {
            hasher.Digest(work, output);
            Assert.Equal("6a6aad08cf3b766cb0c4097cfac3033d1e92eeb6585373518b38031cb0564415", Convert.ToHexString(output).ToLowerInvariant());
            Assert.Equal(original, work);
        }
        Assert.Throws<ArgumentException>(() => hasher.Digest(new byte[201], output));
    }

    private static readonly byte[] testValue = Enumerable.Repeat((byte) 0x80, 32).ToArray();

    // some algos need 80 byte input buffers
    private static readonly byte[] testValue2 = Enumerable.Repeat((byte) 0x80, 80).ToArray();

    [Fact]
    public void Blake_Hash()
    {
        var hasher = new Blake();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("a5adc5e82053fec28c92c31e3f17c3cfe761ddcb9435ba377671ea86a4a9e83e", result);
    }

    [Fact]
    public void Blake2s_Hash()
    {
        var hasher = new Blake2s();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("c3ee938582d70ccd9a323b6097357449365d1fdfbbe2ecd7ee44e4bdbbb24392", result);
    }

    [Fact]
    public void Blake2s_Hash_Empty()
    {
        var hasher = new Blake2s();
        var hash = new byte[32];
        hasher.Digest(Array.Empty<byte>(), hash);
        var result = hash.ToHexString();

        Assert.Equal("69217a3079908094e11121d042354a7c1f55b6482ca1a51e1b250dfd1ed0eef9", result);
    }

    [Fact]
    public void Blake2b_Hash()
    {
        var hasher = new Blake2b();
        var hash = new byte[64];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("9cf604870022c048c8e05e701fd6718bfffdcf55d2c78264394cfced51964bc7cd9086133324d2c0ef637b8195ecee025889896b66f7418a83a910d853a00253", result);
    }

    [Fact]
    public void Blake2b_Hash_Empty()
    {
        var hasher = new Blake2b();
        var hash = new byte[64];
        hasher.Digest(Array.Empty<byte>(), hash);
        var result = hash.ToHexString();

        Assert.Equal("786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce", result);
    }

    [Fact]
    public void Groestl_Hash()
    {
        var hasher = new Groestl();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("e14c0b9b145f2df8ebf37c81a4982a87e174a8b46c7e5ca9326d10997e02e133", result);
    }

    [Fact]
    public void Kezzak_Hash()
    {
        var hasher = new Kezzak();
        var hash = new byte[32];
        hasher.Digest(testValue, hash, 0ul);
        var result = hash.ToHexString();

        Assert.Equal("00b11e72b948db16a181437150237fa247f9b5932758b7d3f648832ed88e7919", result);
    }

    [Fact]
    public void Scrypt_Hash()
    {
        var hasher = new Scrypt(1024, 1);
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("b546d334422ff5fff98e8ba847a55bbc06271c64bb5e21107b1b225f6579d40a", result);
    }

    [Fact]
    public void NeoScrypt_Hash()
    {
        var hasher = new NeoScrypt(0);
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("7915d56de262bf23b1fb9104cf5d2a13fcbed2f6b4b9b657309c222b09f54bc0", result);
    }

    [Fact]
    public void ScryptN_Hash()
    {
        var clock = new MockMasterClock { CurrentTime = new DateTime(2017, 10, 16) };
        var hasher = new ScryptN(new[] { Tuple.Create(2048L, 1389306217L) });
        hasher.Clock = clock;

        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("75d08b4c639645f3f1e15c7c412160867821441d365a7bbe3edf2c6b852ccb59", result);
    }

    [LinuxNativeFact]
    public void Yescrypt_Hash()
    {
        var hasher = new Yescrypt();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);

        Assert.Equal("bac679e3dddaee9bb52f433fd4aff04cbfd3325c91188ec819b0ba1066e5a764",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void YescryptR8_Hash()
    {
        var hasher = new YescryptR8();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);

        Assert.Equal("bac679e3dddaee9bb52f433fd4aff04cbfd3325c91188ec819b0ba1066e5a764",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void YescryptR16_Hash()
    {
        var hasher = new YescryptR16();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);

        Assert.Equal("33a2ac510a4df3ad40388f9ab2795941378637c7044e5375bab4e6f5cd51742f",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void YescryptR32_Hash()
    {
        var hasher = new YescryptR32();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);

        Assert.Equal("fd6c95c8f0213ded55762c62fe80bf88ab21014577e0fbfa1de029b2808b0831",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void Flex_Hash_MatchesKnownVector()
    {
        var hasher = new Flex();
        var first = new byte[32];
        var second = new byte[32];

        hasher.Digest(testValue2, first);
        hasher.Digest(testValue2, second);

        Assert.Equal(first, second);
        Assert.Equal("06c6d3f15e7ca2cd11a528fec7c3aefd6511c88051f7ce2ec8a83ca3898d1c3d",
            first.ToHexString());
    }

    [LinuxNativeFact]
    public void Argon2d250_Hash_MatchesKnownVector()
    {
        var hasher = new Argon2d250();
        var hash = new byte[32];

        hasher.Digest(testValue2, hash);

        Assert.Equal("5b75d9a75f843872e975ae322e6011d3b2598b6eadb6c0c0df150b4e0604ff0a",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void Allium_Hash_MatchesExternalGarlicoinVector()
    {
        var hasher = new Allium();
        var hash = new byte[32];

        hasher.Digest(testValue2, hash);

        // Independently cross-checked with garlicoin-project/allium-hash-python 1.0.3.
        // PyPI source SHA-256: 50f23cfecf1dfe656c9dc30b82f5547ca5eff001cdf3c824b3c0d86fac5db4e8.
        Assert.Equal("41db9975e0fed3d25f33d5a689f97544349cd3e26f657be483073935964e9d65",
            hash.ToHexString());
    }

    [LinuxNativeFact]
    public void Zanonote_LoadsReviewedNativeEntryPoints()
    {
        var handle = NativeLibrary.Load("libzanonote.so", typeof(HashingTests).Assembly,
            DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories);

        try
        {
            foreach(var export in new[]
                    {
                        "convert_blob_export",
                        "convert_block_export",
                        "get_blob_id_export",
                        "verify_template_export",
                        "decode_zano_address_export",
                        "get_block_id_export",
                    })
            {
                Assert.True(NativeLibrary.TryGetExport(handle, export, out _),
                    $"libzanonote.so does not export required entry point: {export}");
            }
        }

        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [Fact]
    public void Lyra2Rev2_Hash()
    {
        var hasher = new Lyra2Rev2();
        var hash = new byte[32];
        hasher.Digest(Enumerable.Repeat((byte) 5, 80).ToArray(), hash);
        var result = hash.ToHexString();

        Assert.Equal("5cb1eea767131ab0ea446121854dffbfec1bf1f55938e9f877f9bae735a1c481", result);
    }

    [Fact]
    public void Lyra2Rev2_Hash_Should_Throw_On_Short_Input()
    {
        var hasher = new Lyra2Rev2();
        Assert.Throws<ArgumentException>(() => hasher.Digest(new byte[20], null));
    }

    [Fact]
    public void Lyra2Rev3_Hash()
    {
        if(System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Linux))
        {
            return;
        }

        var hasher = new Lyra2Rev3();
        var hash = new byte[32];
        hasher.Digest(Enumerable.Repeat((byte) 5, 80).ToArray(), hash);
        var result = hash.ToHexString();

        Assert.Equal("c56ec425ada2c8ddcb8d5a79a3a0c9d79f66318193049fb81f875c537a4f963d", result);
    }

    [Fact]
    public void Lyra2Rev3_Hash_Should_Throw_On_Short_Input()
    {
        var hasher = new Lyra2Rev3();
        Assert.Throws<ArgumentException>(() => hasher.Digest(new byte[20], null));
    }

    [Fact]
    public void Sha256D_Hash()
    {
        var hasher = new Sha256D();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("4f4eb6dbba8198745a278997e154e8309b571259e33fce4d3a31adea39dc9173", result);
    }

    [Fact]
    public void Sha256DT_Hash()
    {
        var hasher = new Sha256DT();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();
        Assert.Equal("bf4735b3a0feebe83727a7a2327f8223eec7484190e8dd52611ce75b045a2e75", result);
    }

    [Fact]
    public void Sha256S_Hash()
    {
        var hasher = new Sha256S();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("bd75a82b9957d6d043076dea52262635042693f1fe23bcadadaecc908e1e5cc6", result);
    }

    [Fact]
    public void RinHash_Uses_Managed_Sha3_Fallback()
    {
        var hash = new byte[32];

        RinHash.HashSha3(Encoding.ASCII.GetBytes("abc"), hash, false);

        Assert.Equal("3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532",
            hash.ToHexString());
    }

    [Fact]
    public void RinHash_Sha3_Implementations_Agree()
    {
        if(!SHA3_256.IsSupported)
            return;

        var data = Enumerable.Range(0, 256).Select(x => (byte) x).ToArray();
        var managed = new byte[32];
        var platform = new byte[32];

        RinHash.HashSha3(data, managed, false);
        RinHash.HashSha3(data, platform, true);

        Assert.Equal(managed.ToHexString(), platform.ToHexString());
    }

    [Fact]
    public void Sha512256D_Hash()
    {
        var hasher = new Sha512256D();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("6b86ce4bf945d8e935d51db4e32589acf6dbcda58ca1cef7568d52f704c46d7f", result);
    }

    [Fact]
    public void X11_Hash()
    {
        var hasher = new X11();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("a5c7a5b1f019fab056867b53b2ca349555847082da8ec26c85066e7cb1f76559", result);
    }

    [Fact]
    public void X13_Hash()
    {
        var hasher = new X13();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("55b2b7f940ffb87bdb138ebdb04b8f823aa55736852c06ea9de46124f85d70e9", result);
    }

    [Fact]
    public void X13_BCD_Hash()
    {
        var hasher = new X13BCD();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("28c4e1abe8a009251c30031c566a652c84cff10056385496c21eb46cf88aeb7b", result);
    }

    [Fact]
    public void X17_Hash()
    {
        var hasher = new X17();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("6a9a4f558168e60241e46fe44365021c4d7e7344144ab1739d6fb0125ac4c592", result);
    }

    [Fact]
    public void X16R_Hash()
    {
        var hasher = new X16R();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("4f048b3d333cb55227ed1f596cacc614459b7820d5007c5de721994d0313fa41", result);
    }

    [Fact]
    public void X16RV2_Hash()
    {
        var hasher = new X16RV2();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("5f14e22e34c685d4b3c4486cdbcda7a5bd9f55adbe0070f7e5bd8c272e598eff", result);
    }

    [Fact]
    public void X16S_Hash()
    {
        var hasher = new X16S();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("c1b0a424e65b3e01e89de43c4007803be68164320aed1a8ab9a34924cfcc5055", result);
    }

    [Fact]
    public void X21S_Hash()
    {
        var hasher = new X21S();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("0bfd2e20a3656b5f92079ea5c6485223b00344f9f1005ab9ecedff3c42ccf76f", result);
    }

    [Fact]
    public void X22I_Hash()
    {
        var hasher = new X22I();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("616c341e79417e6623dacff834c5c480d8d7d43ba6ae60fcee99f69343fd7c99", result);
    }

    [Fact]
    public void Skein_Hash()
    {
        var hasher = new Skein();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("460ed04dc407e0fd5ca4fcb1e2e93a766f5fc5991b23899d8da43f571722df27", result);
    }

    [Fact]
    public void Sha256Csm_Hash()
    {
        var hasher = new Sha256Csm();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("e537f42caaeadfc2f022eff26f6e4b16c78ce86f5eda63b347d4466806e07821", result);
    }

    [Fact]
    public void Sha3_256_Hash()
    {
        var hasher = new Sha3_256();
        var hash = new byte[32];

        hasher.Digest(Encoding.UTF8.GetBytes("tests"), hash);
        var result = hash.ToHexString();

        Assert.Equal("a44f0ac069e85531cdeee61fe8eb6090b649c6a685d682d3ce0e9d096911a217", result);
    }

    [Fact]
    public void Sha3_512_Hash()
    {
        var hasher = new Sha3_512();
        var hash = new byte[64];

        hasher.Digest(Encoding.UTF8.GetBytes("tests"), hash);
        var result = hash.ToHexString();

        Assert.Equal("7bd9b04be8de4f7cd3364e37b23bc8bcf1c16c0e10efb0b16fb4b4d59d0d1456f0412ee83c6f626b2bf4d1f409e6a80e5c2386226b0d82585d9717c7a914ce9b", result);
    }

    [Fact]
    public void Sha3_256d_Hash()
    {
        var hasher = new Sha3_256d();
        var hash = new byte[32];

        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("2881d07e59a0b90d782e350584c56af32ad430aba35acdddcfa9d5e612f4e503", result);
    }

    [Fact]
    public void Sha3_512d_Hash()
    {
        var hasher = new Sha3_512d();
        var hash = new byte[64];

        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("c83f31ebd447e3c098031f24e2ff10ec36642632cca0a19249d207253466683041ca49e2f54a827f84e857af8bc82645c67191da99917d492df11c4f06670695", result);
    }

    [Fact]
    public void Hmq17_Hash()
    {
        var hasher = new HMMQ17();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("cd0fbcb2aaef0473be539f2d79ea2bc2c4e116b9fdba19893ae68fd03d7a5075", result);
    }

    [Fact]
    public void Phi_Hash()
    {
        var hasher = new Phi();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("5ba2b8af7b58e359e98087ff8860ded5cdb72adcb46fee05151db1d235c81918", result);
    }

    [Fact]
    public void Ghostrider_Hash()
    {
        var hasher = new Ghostrider();
        var hash = new byte[32];
        var value = "000000208c246d0b90c3b389c4086e8b672ee040d64db5b9648527133e217fbfa48da64c0f3c0a0b0e8350800568b40fbb323ac3ccdf2965de51b9aaeb939b4f11ff81c49b74a16156ff251c00000000".HexToByteArray();
        hasher.Digest(value, hash);
        var result = hash.ToHexString();

        Assert.Equal("84402e62b6bedafcd65f6ba13b59ff19ad7f273900c59fa49bfbb5f67e10030f", result);
    }

    [Fact]
    public void Qubit_Hash()
    {
        var hasher = new Qubit();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("93c1471bb55081ae14ffb78d18f1e1d77844013efb5b32e95269c1a9afe88a71", result);
    }

    [Fact]
    public void Heavy_Hash()
    {
        var hasher = new HeavyHash();
        var hash = new byte[32];
        hasher.Digest(testValue2, hash);
        var result = hash.ToHexString();

        Assert.Equal("08f58ffa540660c84bcc8388d2252fdd33ea8d332c0001d08e22c4eb6cb4ec42", result);
    }

    [Fact]
    public void Heavy_Hash_Should_Throw_On_Short_Input()
    {
        var hasher = new HeavyHash();
        var hash = new byte[32];

        Assert.Throws<ArgumentException>(() =>
            hasher.Digest(new byte[35], hash));
    }

    [Fact]
    public void GroestlMyriad_Hash()
    {
        var hasher = new GroestlMyriad();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("79fd64cd7f4b9e59ea469c6dbfdfb6388c912240ab0b6065d65d21fcda3618ce", result);
    }

    [Fact]
    public void OdoCrypt_ScheduleKeyUsesConsensusIntervalBoundary()
    {
        const uint interval = 864000;

        Assert.Equal(0u, OdoCrypt.DeriveKey(interval - 1, interval));
        Assert.Equal(interval, OdoCrypt.DeriveKey(interval, interval));
        Assert.Equal(interval, OdoCrypt.DeriveKey(interval * 2 - 1, interval));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OdoCrypt.DeriveKey(1, 0));
    }

    [Fact]
    public void OdoCrypt_HashMatchesPinnedDigiByteImplementation()
    {
        // DigiByte mainnet activation block 9,112,320. The expected PoW hash
        // was independently reproduced by dgbminer 91297fd's cipher and
        // Keccak implementation with the reviewed ten-day network schedule.
        var hasher = new OdoCrypt();
        var hash = new byte[32];
        var header = "020e0020ca8f5c98bc0e0c77cd4dddc76a1a6ac0b9b015a6d5e7cfd40500000000000000d6feb064acf05aaf278fd135479d0028b0aecfbac4a722c5c9fecaa260e7a673a60a355dffff001cc8acfc25".HexToByteArray();
        var network = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 9112320,
            OdoCryptShapeChangeInterval = 864000,
        };

        const uint nTime = 1563757222;
        var blockTemplate = new BlockTemplate
        {
            Height = 9112320,
            CurTime = nTime,
            OdoKey = OdoCrypt.DeriveKey(nTime, 864000),
        };
        OdoCrypt.ValidateJobContract(blockTemplate, network);
        hasher.Digest(header, hash, (ulong) nTime, blockTemplate, null, network);

        Assert.Equal(
            "8fe8946b1339262591dc2a437c29d42edb02c8c902caea06729dcd0000000000",
            hash.ToHexString());
    }

    [Fact]
    public void OdoCrypt_RegtestJobContractRejectsHeight600AndAccepts601()
    {
        var network = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 601,
            OdoCryptShapeChangeInterval = 864000,
        };

        var ex = Assert.Throws<InvalidDataException>(() =>
            OdoCrypt.ValidateJobContract(new BlockTemplate
            {
                Height = 600,
                CurTime = 0,
                OdoKey = 0,
            }, network));

        Assert.Contains("not active", ex.Message,
            StringComparison.OrdinalIgnoreCase);

        OdoCrypt.ValidateJobContract(new BlockTemplate
        {
            Height = 601,
            CurTime = 0,
            OdoKey = 0,
        }, network);
    }

    [Fact]
    public void OdoCrypt_JobContractRejectsMissingOrInvalidConsensusMetadata()
    {
        var blockTemplate = new BlockTemplate
        {
            Height = 601,
            CurTime = 0,
            OdoKey = 0,
        };

        var missingActivation = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptShapeChangeInterval = 864000,
        };
        Assert.Throws<InvalidDataException>(() =>
            OdoCrypt.ValidateJobContract(blockTemplate, missingActivation));

        var missingSchedule = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 601,
        };
        Assert.Throws<InvalidDataException>(() =>
            OdoCrypt.ValidateJobContract(blockTemplate, missingSchedule));

        var validNetwork = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 601,
            OdoCryptShapeChangeInterval = 864000,
        };
        var missingDaemonKey = new BlockTemplate { Height = 601, CurTime = 0 };
        var missingKeyError = Assert.Throws<InvalidDataException>(() =>
            OdoCrypt.ValidateJobContract(missingDaemonKey, validNetwork));
        Assert.Contains("algo=odo", missingKeyError.Message,
            StringComparison.Ordinal);

        var mismatchedDaemonKey = new BlockTemplate
        {
            Height = 601,
            CurTime = 864000,
            OdoKey = 1,
        };
        Assert.Throws<InvalidDataException>(() =>
            OdoCrypt.ValidateJobContract(mismatchedDaemonKey, validNetwork));
    }

    [Fact]
    public void OdoCrypt_ShareTimeCanCrossTemplateScheduleBoundary()
    {
        var hasher = new OdoCrypt();
        var hash = new byte[32];
        const uint interval = 864000;
        var network = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 601,
            OdoCryptShapeChangeInterval = interval,
        };
        var blockTemplate = new BlockTemplate
        {
            Height = 601,
            CurTime = interval - 1,
            OdoKey = 0,
        };

        OdoCrypt.ValidateJobContract(blockTemplate, network);
        hasher.Digest(testValue2, hash, (ulong) interval, blockTemplate, null,
            network);

        Assert.Contains(hash, value => value != 0);
    }

    [Fact]
    public void OdoCrypt_PerShareContractFailuresUseStratumErrors()
    {
        var hasher = new OdoCrypt();
        var network = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 601,
            OdoCryptShapeChangeInterval = 864000,
        };

        var ex = Assert.Throws<StratumException>(() => hasher.Digest(testValue2,
            new byte[32], (ulong) uint.MaxValue + 1, null, null, network));

        Assert.Equal(StratumError.Other, ex.Code);

        network.OdoCryptShapeChangeInterval = null;
        ex = Assert.Throws<StratumException>(() => hasher.Digest(testValue2,
            new byte[32], 0UL, null, null, network));

        Assert.Equal(StratumError.Other, ex.Code);
    }

    [Fact]
    public void OdoCrypt_CachedSchedulesAreThreadSafeAcrossKeys()
    {
        var hasher = new OdoCrypt();
        var network = new BitcoinTemplate.BitcoinNetworkParams
        {
            OdoCryptActivationHeight = 1,
            OdoCryptShapeChangeInterval = 864000,
        };
        // Exercise more keys than the bounded native cache can retain so replacement
        // remains safe as well as concurrent lookup.
        var keys = Enumerable.Range(0, 12)
            .Select(x => (uint) x * 864000)
            .ToArray();
        var expected = keys.ToDictionary(key => key, key =>
        {
            var result = new byte[32];
            hasher.Digest(testValue2, result, (ulong) key, null, null, network);
            return result.ToHexString();
        });

        Parallel.For(0, 64, iteration =>
        {
            var key = keys[iteration % keys.Length];
            var result = new byte[32];
            hasher.Digest(testValue2, result, (ulong) key, null, null, network);
            Assert.Equal(expected[key], result.ToHexString());
        });
    }

    [Fact]
    public void OdoCrypt_NativeBoundaryRejectsMalformedBuffers()
    {
        var input = Marshal.AllocHGlobal(80);
        var output = Marshal.AllocHGlobal(32);

        try
        {
            Assert.Equal(0, OdoCryptNative.Hash(IntPtr.Zero, output, 80, 0));
            Assert.Equal(0, OdoCryptNative.Hash(input, IntPtr.Zero, 80, 0));
            Assert.Equal(0, OdoCryptNative.Hash(input, output, 79, 0));
            Assert.Equal(0, OdoCryptNative.Hash(input, output, 81, 0));
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    [Fact]
    public void DigestReverser_Hash()
    {
        var hasher = new DigestReverser(new Sha256S());
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("c65c1e8e90ccaeadadbc23fef193260435262652ea6d0743d0d657992ba875bd", result);
    }

    [Fact]
    public void DummyHasher_Should_Always_Throw()
    {
        var hasher = new Null();
        Assert.Throws<InvalidOperationException>(() => hasher.Digest(new byte[23], null));
        Assert.Throws<InvalidOperationException>(() => hasher.Digest(null, null));
    }

    [Fact]
    public void EquihashVerifier_Should_Verify_Success()
    {
        var hasher = new EquihashSolver_200_9("ZcashPoW");
        var header = "0400000008e9694cc2120ec1b5733cc12687b609058eec4f7046a521ad1d1e3049b400003e7420ed6f40659de0305ef9b7ec037f4380ed9848bc1c015691c90aa16ff3930000000000000000000000000000000000000000000000000000000000000000c9310d5874e0001f000000000000000000000000000000010b000000000000000000000000000040".HexToByteArray();
        var solution = "00b43863a213bfe79f00337f5a729f09710abcc07035ef8ac34372abddecf2f82715f7223f075af96f0604fc124d6151fc8fb516d24a137faec123a89aa9a433f8a25a6bcfc554c28be556f6c878f96539186fab191505f278df48bf1ad2240e5bb39f372a143de1dd1b672312e00d52a3dd83f471b0239a7e8b30d4b9153027df87c8cd0b64de76749539fea376b4f39d08cf3d5e821495e52fdfa6f8085e59fc670656121c9d7c01388c8b4b4585aa7b9ac3f7ae796f9eb1fadba1730a1860eed797feabb18832b5e8f003c0adaf0788d1016e7a8969144018ecc86140aa4553962aa739a4850b509b505e158c5f9e2d5376374652e9e6d81b19fa0351be229af136efbce681463cc53d7880c1eeca3411154474ff8a7b2bac034a2026646776a517bf63921c31fbbd6be7c3ff42aab28230bfe81d33800b892b262f3579b7a41925a59f5cc1d4f523577c19ff9f92023146fa26486595bd89a1ba459eb0b5cec0578c3a071dbec73eca054c723ab30ce8e69de32e779cd2f1030e39878ac6ea3cdca743b43aedefe1a9b4f2da861038e2759defef0b8cad11d4179f2f08881b53ccc203e558c0571e049d998a257b3279016aad0d7999b609f6331a0d0f88e286a70432ca7f50a5bb8fafbbe9230b4ccb1fa57361c163d6b9f84579d61f41585a022d07dc8e55a8de4d8f87641dae777819458a2bf1bb02c438480ff11621ca8442ec2946875cce247c8877051359e9c822670d37bb00fa806e60e8e890ce62540fda2d5b1c790ca1e005030ac6d8e63db577bb98be111ee146828f9c48ee6257d7627b93ea3dd11aac3412e63dfc7ca132a73c4f51e7650f3f8ecf57bfc18716990b492d50e0a3e5fbf6136e771b91f7283ec3326209265b9531d157f8a07a4117fc8fb29ba1363afc6f9f0608251ea595256727a5bbe28f42a42edfbfa9017680e32980d4ad381612612b2bc7ad91e82eca693ea4fc27049a99636b50a576f1e55c72202d582b150ef194c1419f53177ecf315ea6b0e2f1aa8cd8f59b165aa0d89561c537fb6141f5813b7a4968fe16afc703326113f68508d88ff8d0aee1e88a84c0ae56c72f27511290ced48e93e8c95419d14aed1a5b2e9b2c9c1070c593e5eb50bb9a80e14e9f9fe501f56b1b3140159e8213b75d48d14af472a604484cd8e7e7abb6820245ed3ab29f9947463a033c586194be45eadec8392c8614d83a1e9ca0fe5655fa14f7a9c1d1f8f2185a06193ff4a3c3e9a96b02310033ceaa25894e7c56a6147e691597098054e285d39656d3d459ec5d13243c062b6eb44e19a13bdfc0b3c96bd3d1aeb75bb6b080322aea23555993cb529243958bb1a0e5d5027e6c78155437242d1d13c1d6e442a0e3783147a08bbfc0c2529fb705ad27713df40486fd58f001977f25dfd3c202451c07010a3880bca63959ca61f10ed3871f1152166fce2b52135718a8ceb239a0664a31c62defaad70be4b920dce70549c10d9138fbbad7f291c5b73fa21c3889929b143bc1576b72f70667ac11052b686891085290d871db528b5cfdc10a6d563925227609f10d1768a0e02dc7471ad424f94f737d4e7eb0fb167f1434fc4ae2d49e152f06f0845b6db0a44f0d6f5e7410420e6bd1f430b1af956005bf72b51405a04d9a5d9906ceca52c22c855785c3c3ac4c3e9bf532d31bab321e1db66f6a9f7dc9c017f2b7d8dfeb933cf5bbae71311ae318f6d187ebc5c843be342b08a9a0ff7c4b9c4b0f4fa74b13296afe84b6481440d58332e07b3d051ed55219d28e77af6612134da4431b797c63ef55bc53831e2f421db620fee51ba0967e4ed7009ef90af2204259bbfbb54537fd35c2132fa8e7f9c84bf9938d248862c6ca1cca9f48b0b33aa1589185c4eabc1c32".HexToByteArray();
        var result = hasher.Verify(header, solution);

        Assert.True(result);
    }

    [Fact]
    public void EquihashVerifier_Should_Not_Verify_Invalid_Solution()
    {
        var hasher = new EquihashSolver_200_9("ZcashPoW");
        var header = "0400000008e9694cc2120ec1b5733cc12687b609058eec4f7046a521ad1d1e3049b400003e7420ed6f40659de0305ef9b7ec037f4380ed9848bc1c015691c90aa16ff3930000000000000000000000000000000000000000000000000000000000000000c9310d5874e0001f000000000000000000000000000000010b000000000000000000000000000040".HexToByteArray();
        var solution = "90b43863a213bfe79f00337f5a729f09710abcc07035ef8ac34372abddecf2f82715f7223f075af96f0604fc124d6151fc8fb516d24a137faec123a89aa9a433f8a25a6bcfc554c28be556f6c878f96539186fab191505f278df48bf1ad2240e5bb39f372a143de1dd1b672312e00d52a3dd83f471b0239a7e8b30d4b9153027df87c8cd0b64de76749539fea376b4f39d08cf3d5e821495e52fdfa6f8085e59fc670656121c9d7c01388c8b4b4585aa7b9ac3f7ae796f9eb1fadba1730a1860eed797feabb18832b5e8f003c0adaf0788d1016e7a8969144018ecc86140aa4553962aa739a4850b509b505e158c5f9e2d5376374652e9e6d81b19fa0351be229af136efbce681463cc53d7880c1eeca3411154474ff8a7b2bac034a2026646776a517bf63921c31fbbd6be7c3ff42aab28230bfe81d33800b892b262f3579b7a41925a59f5cc1d4f523577c19ff9f92023146fa26486595bd89a1ba459eb0b5cec0578c3a071dbec73eca054c723ab30ce8e69de32e779cd2f1030e39878ac6ea3cdca743b43aedefe1a9b4f2da861038e2759defef0b8cad11d4179f2f08881b53ccc203e558c0571e049d998a257b3279016aad0d7999b609f6331a0d0f88e286a70432ca7f50a5bb8fafbbe9230b4ccb1fa57361c163d6b9f84579d61f41585a022d07dc8e55a8de4d8f87641dae777819458a2bf1bb02c438480ff11621ca8442ec2946875cce247c8877051359e9c822670d37bb00fa806e60e8e890ce62540fda2d5b1c790ca1e005030ac6d8e63db577bb98be111ee146828f9c48ee6257d7627b93ea3dd11aac3412e63dfc7ca132a73c4f51e7650f3f8ecf57bfc18716990b492d50e0a3e5fbf6136e771b91f7283ec3326209265b9531d157f8a07a4117fc8fb29ba1363afc6f9f0608251ea595256727a5bbe28f42a42edfbfa9017680e32980d4ad381612612b2bc7ad91e82eca693ea4fc27049a99636b50a576f1e55c72202d582b150ef194c1419f53177ecf315ea6b0e2f1aa8cd8f59b165aa0d89561c537fb6141f5813b7a4968fe16afc703326113f68508d88ff8d0aee1e88a84c0ae56c72f27511290ced48e93e8c95419d14aed1a5b2e9b2c9c1070c593e5eb50bb9a80e14e9f9fe501f56b1b3140159e8213b75d48d14af472a604484cd8e7e7abb6820245ed3ab29f9947463a033c586194be45eadec8392c8614d83a1e9ca0fe5655fa14f7a9c1d1f8f2185a06193ff4a3c3e9a96b02310033ceaa25894e7c56a6147e691597098054e285d39656d3d459ec5d13243c062b6eb44e19a13bdfc0b3c96bd3d1aeb75bb6b080322aea23555993cb529243958bb1a0e5d5027e6c78155437242d1d13c1d6e442a0e3783147a08bbfc0c2529fb705ad27713df40486fd58f001977f25dfd3c202451c07010a3880bca63959ca61f10ed3871f1152166fce2b52135718a8ceb239a0664a31c62defaad70be4b920dce70549c10d9138fbbad7f291c5b73fa21c3889929b143bc1576b72f70667ac11052b686891085290d871db528b5cfdc10a6d563925227609f10d1768a0e02dc7471ad424f94f737d4e7eb0fb167f1434fc4ae2d49e152f06f0845b6db0a44f0d6f5e7410420e6bd1f430b1af956005bf72b51405a04d9a5d9906ceca52c22c855785c3c3ac4c3e9bf532d31bab321e1db66f6a9f7dc9c017f2b7d8dfeb933cf5bbae71311ae318f6d187ebc5c843be342b08a9a0ff7c4b9c4b0f4fa74b13296afe84b6481440d58332e07b3d051ed55219d28e77af6612134da4431b797c63ef55bc53831e2f421db620fee51ba0967e4ed7009ef90af2204259bbfbb54537fd35c2132fa8e7f9c84bf9938d248862c6ca1cca9f48b0b33aa1589185c4eabc1c32".HexToByteArray();
        var result = hasher.Verify(header, solution);

        Assert.False(result);
    }

    [Fact]
    public void EquihashVerifier_Should_Not_Verify_Fake_Solution()
    {
        var hasher = new EquihashSolver_200_9("ZcashPoW");
        var header = "0400000008e9694cc2120ec1b5733cc12687b609058eec4f7046a521ad1d1e3049b400003e7420ed6f40659de0305ef9b7ec037f4380ed9848bc1c015691c90aa16ff3930000000000000000000000000000000000000000000000000000000000000000c9310d5874e0001f000000000000000000000000000000010b000000000000000000000000000040".HexToByteArray();
        var solution = new byte[1344];
        var result = hasher.Verify(header, solution);

        Assert.False(result);
    }
}
