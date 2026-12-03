using System.Text.Json;
using FlowLedger.Application.Monitoring;
using FlowLedger.Application.Proxy;
using FlowLedger.Domain.Accounting;
using FlowLedger.Domain.Network;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FlowLedger.Application.Tests;

[TestClass]
public sealed class DataQualityTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void HealthySnapshotKeepsZeroDnsCacheHealthyAndExplainsDoH()
    {
        var report = DataQualityAssessor.Assess(HealthyInput() with { DnsCacheEntries = 0 }, CapturedAt);

        Assert.AreEqual(QualityStatus.Healthy, report.Overall);
        Assert.AreEqual("4/4 个数据层正常", report.Summary);
        Assert.AreEqual(QualityStatus.Healthy, report.Layers.Single(layer => layer.Key == "dns").Status);
        Assert.IsTrue(report.Notices.Any(notice => notice.Contains("DoH", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void MissingCriticalLayersAreUnavailableRatherThanZeroTraffic()
    {
        var report = DataQualityAssessor.Assess(HealthyInput() with
        {
            Application = null,
            ProxyState = ProxyReadState.Unavailable,
        }, CapturedAt);

        Assert.AreEqual(QualityStatus.Unavailable, report.Overall);
        Assert.AreEqual(QualityStatus.Unavailable, report.Layers.Single(layer => layer.Key == "etw").Status);
        Assert.IsTrue(report.Notices.Any(notice => notice.Contains("不是没有流量", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NonElevatedProcessCannotReportRunningEtwAsHealthy()
    {
        var report = DataQualityAssessor.Assess(HealthyInput() with { Elevated = false }, CapturedAt);

        var etw = report.Layers.Single(layer => layer.Key == "etw");
        Assert.AreEqual(QualityStatus.Unavailable, etw.Status);
        Assert.IsTrue(etw.Summary.Contains("管理员", StringComparison.Ordinal));
    }

    [TestMethod]
    public void EtwQualityAlarmsDegradeAnOtherwiseHealthySnapshot()
    {
        var application = ApplicationSnapshot() with
        {
            LossCounterAvailable = false,
            Ledger = new ApplicationLedgerSnapshot([], default, null, 100, 2, 1, true, true),
            Recovery = new EtwRecoverySummary(1, 1, 1),
            Direct = new DirectConnectionSnapshot([], 10, true),
        };
        var report = DataQualityAssessor.Assess(HealthyInput() with { Application = application }, CapturedAt);

        var etw = report.Layers.Single(layer => layer.Key == "etw");
        Assert.AreEqual(QualityStatus.Degraded, etw.Status);
        Assert.AreEqual(QualityStatus.Degraded, report.Overall);
        Assert.IsTrue(etw.Metrics.Any(metric => metric.Label == "丢失事件" && metric.Value == "1" && metric.IsGood == false));
        Assert.IsTrue(etw.Metrics.Any(metric => metric.Label == "归属不确定" && metric.Value == "是" && metric.IsGood == false));
        Assert.IsTrue(etw.Metrics.Any(metric => metric.Label == "会话回收" && metric.IsGood == false));
    }

    [TestMethod]
    public void UnconfirmedMihomoCoreDegradesProxyLayer()
    {
        var report = DataQualityAssessor.Assess(HealthyInput() with
        {
            ProxyState = ProxyReadState.CoreUnconfirmed,
            CoreProcessId = null,
        }, CapturedAt);

        var proxy = report.Layers.Single(layer => layer.Key == "proxy");
        Assert.AreEqual(QualityStatus.Degraded, proxy.Status);
        Assert.IsTrue(proxy.Summary.Contains("身份未确认", StringComparison.Ordinal));
        Assert.AreEqual(QualityStatus.Degraded, report.Overall);
    }

    [TestMethod]
    public void PartialStorageAvailabilityDegradesStorageLayer()
    {
        var report = DataQualityAssessor.Assess(HealthyInput() with { ConnectionStoreAvailable = false }, CapturedAt);

        var storage = report.Layers.Single(layer => layer.Key == "storage");
        Assert.AreEqual(QualityStatus.Degraded, storage.Status);
        Assert.IsTrue(storage.Metrics.Any(metric => metric.Label == "连接事件库" && metric.IsGood == false));
    }

    [TestMethod]
    public void JsonUsesStringStatusesAndInitializedCollections()
    {
        var report = DataQualityAssessor.Assess(HealthyInput(), CapturedAt);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(report, options));

        Assert.AreEqual("Healthy", document.RootElement.GetProperty("overall").GetString());
        Assert.AreEqual(JsonValueKind.Array, document.RootElement.GetProperty("layers").ValueKind);
        Assert.AreEqual(4, document.RootElement.GetProperty("layers").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Array, document.RootElement.GetProperty("notices").ValueKind);
    }

    private static DataQualityInput HealthyInput() => new(
        true,
        ApplicationSnapshot(),
        ProxyReadState.Available,
        "v1.19.33",
        0,
        "http://127.0.0.1:9097",
        100,
        100,
        3,
        true,
        2,
        true,
        true);

    private static ApplicationTrafficSnapshot ApplicationSnapshot() => new(
        Guid.NewGuid(),
        ApplicationCaptureState.Running,
        new ApplicationLedgerSnapshot([], default, null, 10, 0, 0, false, false),
        true,
        0,
        new EtwRecoverySummary(0, 0, 0),
        null,
        new DirectConnectionSnapshot([], 0, false));
}
