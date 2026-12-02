using FlowLedger.Domain.Accounting;
using FlowLedger.Domain.Network;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FlowLedger.Domain.Tests;

[TestClass]
public sealed class DirectConnectionLedgerTests
{
    [TestMethod]
    public void AggregatesEndpointsAcrossAppsAndAccumulatesTraffic()
    {
        var ledger = new DirectConnectionLedger();
        ledger.Observe("msedge", "1.1.1.1:443", DirectPath.Unknown, new(100, 10));
        ledger.Observe("msedge", "1.1.1.1:443", DirectPath.Unknown, new(50, 5));
        ledger.Observe("wechat", "1.2.3.4:443", DirectPath.Unknown, new(1000, 100));

        var snapshot = ledger.Snapshot();
        Assert.AreEqual(3UL, snapshot.Events);
        Assert.HasCount(2, snapshot.Endpoints);
        var edge = snapshot.Endpoints.Single(item => item.Remote == "1.1.1.1:443");
        Assert.AreEqual("msedge", edge.App);
        Assert.AreEqual(150UL, edge.Traffic.ReceivedBytes);
        Assert.AreEqual(15UL, edge.Traffic.SentBytes);
    }

    [TestMethod]
    public void ZeroDeltaEventsAreIgnored()
    {
        var ledger = new DirectConnectionLedger();
        ledger.Observe("app", "1.1.1.1:443", DirectPath.Unknown, default);
        Assert.AreEqual(0UL, ledger.Snapshot().Events);
    }

    [TestMethod]
    public void CapacityIsBoundedAndFlagged()
    {
        var ledger = new DirectConnectionLedger(maximumEndpoints: 2);
        ledger.Observe("a", "1.1.1.1:443", DirectPath.Unknown, new(10, 0));
        ledger.Observe("b", "2.2.2.2:443", DirectPath.Unknown, new(10, 0));
        Assert.IsFalse(ledger.Snapshot().CapacityReached);
        ledger.Observe("c", "3.3.3.3:443", DirectPath.Unknown, new(10, 0));
        Assert.IsTrue(ledger.Snapshot().CapacityReached);
        Assert.HasCount(2, ledger.Snapshot().Endpoints);
    }
}