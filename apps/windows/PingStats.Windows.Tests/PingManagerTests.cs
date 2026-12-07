using Xunit;

namespace PingStats.Tests;

public class PingManagerTests
{
    [Fact]
    public void Callback_does_not_hold_the_lock()
    {
        using var mgr = new PingManager();
        var failed = false;
        void Handler()
        {
            var worker = new Thread(() => mgr.PingResultsSnapshot());
            worker.Start();
            if (!worker.Join(TimeSpan.FromSeconds(2)))
                failed = true;
        }

        mgr.StateChanged += Handler;
        try
        {
            mgr.StartPinging("127.0.0.1");
            Assert.False(failed);
        }
        finally
        {
            mgr.StateChanged -= Handler;
            mgr.StopPinging();
        }
    }

    [Fact]
    public void Invalid_host_does_not_start()
    {
        using var mgr = new PingManager();
        mgr.StartPinging("-c");
        Assert.False(mgr.IsRunning);
        Assert.Equal("Invalid host", mgr.StatusMessage);
    }

    [Fact]
    public void Unresolvable_host_waits_for_dns_and_never_fakes_the_ip()
    {
        using var mgr = new PingManager();
        try
        {
            mgr.StartPinging("pingstats-test.invalid");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && mgr.StatusMessage == "Resolving...")
                Thread.Sleep(100);

            Assert.Equal("Waiting for DNS...", mgr.StatusMessage);
            Assert.True(mgr.IsRunning);
            Assert.Equal(string.Empty, mgr.ResolvedIP);
            Assert.Empty(mgr.PingResultsSnapshot());
        }
        finally
        {
            mgr.StopPinging();
        }
    }

    [Theory]
    [InlineData(7, 5)]
    [InlineData(0, 1)]
    [InlineData(100, 60)]
    [InlineData(45, 30)]
    public void Interval_snaps_to_nearest_supported_value(double input, double expected)
    {
        using var mgr = new PingManager();
        mgr.SetInterval(input);
        Assert.Equal(expected, mgr.IntervalSeconds);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("example.com", true)]
    [InlineData("fe80::1", true)]
    [InlineData("-c", false)]
    [InlineData("bad host", false)]
    [InlineData("", false)]
    public void Host_rejects_flags_and_spaces(string host, bool valid)
    {
        Assert.Equal(valid, PingManager.IsValidHost(host));
    }

    [Fact]
    public void Probe_address_strips_brackets()
    {
        Assert.Equal("::1", PingManager.NormalizeProbeAddress("[::1]"));
        Assert.Equal("8.8.8.8", PingManager.NormalizeProbeAddress("8.8.8.8"));
    }

    [Theory]
    [InlineData(59, LatencyTier.Green)]
    [InlineData(60, LatencyTier.Yellow)]
    [InlineData(120, LatencyTier.Yellow)]
    [InlineData(121, LatencyTier.Red)]
    public void Tier_matches_the_documented_scale(double ms, LatencyTier tier)
    {
        Assert.Equal(tier, LatencyScale.FromMilliseconds(ms));
    }

    [Fact]
    public void Refreshes_the_resolved_address_while_monitoring()
    {
        using var mgr = new PingManager();
        var lookups = 0;
        mgr.ResolveAddress = (_, done) =>
        {
            var lookup = Interlocked.Increment(ref lookups);
            done(lookup == 1 ? "127.0.0.1" : "::1");
        };
        mgr.AddressRefreshInterval = TimeSpan.FromMilliseconds(100);
        mgr.StartPinging("refresh.test");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (mgr.ResolvedIP != "::1" && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        Assert.Equal("::1", mgr.ResolvedIP);
        Assert.True(mgr.IsRunning);
        mgr.StopPinging();
    }

    [Fact]
    public void Failed_refresh_keeps_the_address_and_samples()
    {
        using var mgr = new PingManager();
        var lookups = 0;
        mgr.ResolveAddress = (_, done) =>
        {
            var lookup = Interlocked.Increment(ref lookups);
            done(lookup == 1 ? "127.0.0.1" : null);
        };
        mgr.AddressRefreshInterval = TimeSpan.FromMilliseconds(100);
        mgr.StartPinging("refresh.test");

        var sampleDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (mgr.PingResultsSnapshot().Length == 0 && DateTime.UtcNow < sampleDeadline)
            Thread.Sleep(20);
        var samples = mgr.PingResultsSnapshot().Length;
        Assert.True(samples > 0);

        Thread.Sleep(300);

        Assert.Equal("127.0.0.1", mgr.ResolvedIP);
        Assert.True(mgr.PingResultsSnapshot().Length >= samples);
        mgr.StopPinging();
    }

    [Fact]
    public void Discards_a_lookup_from_a_stopped_session()
    {
        using var mgr = new PingManager();
        using var oldLookupStarted = new ManualResetEventSlim();
        using var releaseOldLookup = new ManualResetEventSlim();
        using var newLookupStarted = new ManualResetEventSlim();
        using var releaseNewLookup = new ManualResetEventSlim();
        var lookups = 0;
        mgr.ResolveAddress = (_, done) =>
        {
            Task.Run(() =>
            {
                switch (Interlocked.Increment(ref lookups))
                {
                    case 1:
                        done("127.0.0.1");
                        break;
                    case 2:
                        oldLookupStarted.Set();
                        releaseOldLookup.Wait(TimeSpan.FromSeconds(5));
                        done("::1");
                        break;
                    case 3:
                        newLookupStarted.Set();
                        releaseNewLookup.Wait(TimeSpan.FromSeconds(5));
                        done("127.0.0.1");
                        break;
                    default:
                        done("127.0.0.1");
                        break;
                }
            });
        };
        mgr.AddressRefreshInterval = TimeSpan.FromMilliseconds(50);
        mgr.StartPinging("refresh.test");

        Assert.True(oldLookupStarted.Wait(TimeSpan.FromSeconds(5)));

        mgr.StopPinging();
        mgr.StartPinging("refresh.test");
        releaseOldLookup.Set();

        Assert.True(newLookupStarted.Wait(TimeSpan.FromSeconds(5)));
        Thread.Sleep(200);
        Assert.NotEqual("::1", mgr.ResolvedIP);

        releaseNewLookup.Set();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (mgr.ResolvedIP != "127.0.0.1" && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        Assert.Equal("127.0.0.1", mgr.ResolvedIP);
        mgr.StopPinging();
    }
}
