using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Miningcore.Payments.PaymentSchemes;
using Xunit;
using Xunit.Abstractions;

namespace Miningcore.Tests.Payments;

public class WindowAllocationLoadTests(ITestOutputHelper output)
{
    [Fact]
    public void PerBlockRetargets_DoNotRescaleTheWindowForEveryShare()
    {
        var addresses = Enumerable.Range(0,40).Select(i=>$"miner-{i}").ToArray();
        var window = new WindowAllocation(1);
        var credits = new Dictionary<string,decimal>();
        var start=GC.GetAllocatedBytesForCurrentThread();
        var timer=Stopwatch.StartNew();
        for(var i=0;i<200_000;i++)
            if(window.Add(addresses[i%40],1+i%50,1_000_000_000_000d+(i/40)*1.0009765625d))
                Assert.Fail("Window should still be partial");
        window.Allocate(10_000m,0m,addresses[0],credits);
        var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        output.WriteLine($"200,000 shares / 5,000 fractional retargets / all 40 miners per retarget: {timer.ElapsedMilliseconds} ms; {bytes} allocated bytes");
        Assert.Equal(40,credits.Count);
        Assert.InRange(credits.Values.Sum(),0.0509999997m,0.051m);
        Assert.InRange(bytes,1,1_073_741_824L);
        Assert.True(timer.Elapsed < TimeSpan.FromMinutes(1), "Allocator exceeded its one-minute regression budget");
    }

    [Fact]
    public void LargePartialWindow_ConservesEarnedUnits()
    {
        var addresses = Enumerable.Range(0, 5000).Select(i => $"miner-{i}").ToArray();
        var window = new WindowAllocation(250_000m);
        var credits = new Dictionary<string, decimal>();
        var start = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        // 100k thirds and 100k fifths: deliberately not an integral amount of work.
        for(var i = 0; i < 200_000; i++)
            if(window.Add(addresses[i % addresses.Length], 1, i / 1000 % 2 == 0 ? 3 : 5))
                Assert.Fail("Partial window unexpectedly closed");
        window.Allocate(15m, 0m, addresses[0], credits);
        output.WriteLine($"200,000 shares / 5,000 miners: {timer.ElapsedMilliseconds} ms; " +
            $"{GC.GetAllocatedBytesForCurrentThread() - start:N0} managed bytes (allocator only)");
        Assert.Equal(5000, credits.Count);
        Assert.Equal(3.2m, credits.Values.Sum());
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowAllocation.Scaled(-1m));
    }
}
