using FlowLedger.Domain.Network;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FlowLedger.Domain.Tests;

[TestClass]
public sealed class DnsResolutionCacheTests
{
    private static long T(long seconds) => System.Diagnostics.Stopwatch.GetTimestamp() + seconds * System.Diagnostics.Stopwatch.Frequency;

    [TestMethod]
    public void ObserveThenResolveAttachesDomain()
    {
        var cache = new DnsResolutionCache();
        cache.Observe("github.com", "140.82.112.3", T(0));
        Assert.AreEqual("github.com", cache.Resolve("140.82.112.3"));
        Assert.IsNull(cache.Resolve("140.82.112.4"));
    }

    [TestMethod]
    public void EntriesExpireAfterTtl()
    {
        var cache = new DnsResolutionCache(ttl: TimeSpan.FromSeconds(1));
        cache.Observe("example.com", "93.184.216.34", T(0));
        Assert.AreEqual("example.com", cache.Resolve("93.184.216.34"));
        var alive = cache.Snapshot(T(0));
        Assert.AreEqual("example.com", alive["93.184.216.34"]);
        var dead = cache.Snapshot(T(600));
        Assert.IsFalse(dead.ContainsKey("93.184.216.34"));
    }

    [TestMethod]
    public void LaterQueryOverwritesEarlierDomain()
    {
        var cache = new DnsResolutionCache();
        cache.Observe("first.example", "1.2.3.4", T(0));
        cache.Observe("second.example", "1.2.3.4", T(1));
        Assert.AreEqual("second.example", cache.Resolve("1.2.3.4"));
    }

    [TestMethod]
    public void InvalidAddressesAndDomainsAreIgnored()
    {
        var cache = new DnsResolutionCache();
        cache.Observe("", "1.2.3.4", T(0));
        cache.Observe("example.com", "not-an-ip", T(0));
        cache.Observe("example.com", "1.2.3.4", T(0));
        Assert.AreEqual(1, cache.Count);
    }
}