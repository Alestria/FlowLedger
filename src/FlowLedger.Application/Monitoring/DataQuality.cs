using System.Text.Json.Serialization;
using FlowLedger.Application.Proxy;

namespace FlowLedger.Application.Monitoring;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum QualityStatus
{
    Healthy,
    Degraded,
    Unavailable,
}

public sealed record QualityMetric(string Label, string Value, bool? IsGood = null);

public sealed record QualityLayer(
    string Key,
    string Title,
    QualityStatus Status,
    string Summary,
    IReadOnlyList<QualityMetric> Metrics);

public sealed record DataQualityReport(
    DateTimeOffset CapturedAt,
    QualityStatus Overall,
    string Summary,
    IReadOnlyList<QualityLayer> Layers,
    IReadOnlyList<string> Notices);

public sealed record DataQualityInput(
    bool Elevated,
    ApplicationTrafficSnapshot? Application,
    ProxyReadState ProxyState,
    string ProxyVersion,
    int ProxyErrorCode,
    string Controller,
    int? CoreProcessId,
    int? OwnerProcessId,
    int ActiveConnections,
    bool DnsMonitorRunning,
    int DnsCacheEntries,
    bool HistoryStoreAvailable,
    bool ConnectionStoreAvailable);

public static class DataQualityAssessor
{
    public static DataQualityReport Assess(DataQualityInput input, DateTimeOffset? capturedAt = null)
    {
        var etw = AssessEtw(input);
        var proxy = AssessProxy(input);
        var dns = AssessDns(input);
        var storage = AssessStorage(input);
        var layers = new QualityLayer[] { etw, proxy, dns, storage };
        var healthy = layers.Count(layer => layer.Status == QualityStatus.Healthy);
        var overall = etw.Status == QualityStatus.Unavailable && proxy.Status == QualityStatus.Unavailable
            ? QualityStatus.Unavailable
            : layers.Any(layer => layer.Status != QualityStatus.Healthy) ? QualityStatus.Degraded : QualityStatus.Healthy;

        return new(
            capturedAt ?? DateTimeOffset.UtcNow,
            overall,
            $"{healthy}/{layers.Length} 个数据层正常",
            layers,
            BuildNotices(input, etw, proxy, dns));
    }

    private static QualityLayer AssessEtw(DataQualityInput input)
    {
        var snapshot = input.Application;
        var metrics = new List<QualityMetric>
        {
            new("进程权限", input.Elevated ? "管理员" : "非管理员", input.Elevated),
            new("采集状态", snapshot?.State.ToString() ?? "未启动", snapshot?.State == ApplicationCaptureState.Running),
            new("错误码", snapshot is null || snapshot.ErrorCode == 0 ? "无" : snapshot.ErrorCode.ToString(), snapshot?.ErrorCode is null or 0),
            new("网络事件", snapshot?.Ledger.NetworkEvents.ToString() ?? "未观察"),
            new("拒收事件", snapshot?.Ledger.RejectedEvents.ToString() ?? "未观察", snapshot is null || snapshot.Ledger.RejectedEvents == 0),
            new("丢失事件", snapshot?.Ledger.LostEvents.ToString() ?? "未观察", snapshot is null || snapshot.Ledger.LostEvents == 0),
            new("丢失计数器", snapshot is null ? "未观察" : snapshot.LossCounterAvailable ? "可用" : "不可用", snapshot?.LossCounterAvailable == true),
            new("归属不确定", snapshot is null ? "未观察" : YesNo(snapshot.Ledger.IdentityUncertain), snapshot is null || !snapshot.Ledger.IdentityUncertain),
            new("进程容量上限", snapshot is null ? "未观察" : YesNo(snapshot.Ledger.CapacityReached), snapshot is null || !snapshot.Ledger.CapacityReached),
            new("已归属进程", snapshot?.Ledger.Processes.Count.ToString() ?? "未观察"),
            new("直连端点", snapshot?.Direct?.Endpoints.Length.ToString() ?? "未观察"),
            new("直连容量上限", snapshot?.Direct is null ? "未观察" : YesNo(snapshot.Direct.CapacityReached), snapshot?.Direct is null || !snapshot.Direct.CapacityReached),
        };
        if (snapshot?.Recovery is { } recovery)
        {
            metrics.Add(new("会话回收", $"已回收 {recovery.Recovered} · 待确认 {recovery.Unconfirmed} · 失败 {recovery.Failed}",
                recovery.Unconfirmed == 0 && recovery.Failed == 0));
        }

        if (snapshot is null || snapshot.State != ApplicationCaptureState.Running || !input.Elevated)
        {
            return new("etw", "ETW 应用与直连层", QualityStatus.Unavailable,
                snapshot?.State == ApplicationCaptureState.AccessDenied || !input.Elevated
                    ? "需要管理员权限，当前未观察应用与直连流量"
                    : $"采集未运行（{snapshot?.State.ToString() ?? "未启动"}）", metrics);
        }

        var degraded = snapshot.Ledger.LostEvents > 0 || snapshot.Ledger.RejectedEvents > 0 ||
            snapshot.Ledger.IdentityUncertain || snapshot.Ledger.CapacityReached || !snapshot.LossCounterAvailable ||
            snapshot.Direct?.CapacityReached == true || snapshot.Recovery is { Unconfirmed: > 0 } or { Failed: > 0 };
        return new("etw", "ETW 应用与直连层", degraded ? QualityStatus.Degraded : QualityStatus.Healthy,
            degraded ? "采集运行中，但存在丢失、拒收、容量或归属质量告警" : "采集运行中，未发现已知质量告警", metrics);
    }

    private static QualityLayer AssessProxy(DataQualityInput input)
    {
        var metrics = new[]
        {
            new QualityMetric("读取状态", input.ProxyState.ToString(), input.ProxyState == ProxyReadState.Available),
            new QualityMetric("核心版本", string.IsNullOrWhiteSpace(input.ProxyVersion) ? "未确认" : input.ProxyVersion, !string.IsNullOrWhiteSpace(input.ProxyVersion)),
            new QualityMetric("错误码", input.ProxyErrorCode == 0 ? "无" : input.ProxyErrorCode.ToString(), input.ProxyErrorCode == 0),
            new QualityMetric("Controller", string.IsNullOrWhiteSpace(input.Controller) ? "未配置" : input.Controller),
            new QualityMetric("核心进程", input.CoreProcessId?.ToString() ?? "未确认", input.CoreProcessId is not null),
            new QualityMetric("代理端口进程", input.OwnerProcessId?.ToString() ?? "未确认", input.OwnerProcessId is not null),
            new QualityMetric("活动连接", input.ActiveConnections.ToString()),
        };
        var status = input.ProxyState switch
        {
            ProxyReadState.Available => QualityStatus.Healthy,
            ProxyReadState.Unavailable => QualityStatus.Unavailable,
            _ => QualityStatus.Degraded,
        };
        var summary = input.ProxyState switch
        {
            ProxyReadState.Available => "Mihomo API 与核心身份均已确认",
            ProxyReadState.CoreUnconfirmed => "API 可读，但监听端口的核心进程身份未确认",
            ProxyReadState.AccessDenied => "Controller 拒绝访问，请检查本机密钥",
            ProxyReadState.InvalidResponse => "Controller 返回了无法解析的数据",
            _ => "无法读取 Mihomo Controller",
        };
        return new("proxy", "Mihomo 代理层", status, summary, metrics);
    }

    private static QualityLayer AssessDns(DataQualityInput input)
    {
        var metrics = new[]
        {
            new QualityMetric("Monitor", input.DnsMonitorRunning ? "运行中" : "未运行", input.DnsMonitorRunning),
            new QualityMetric("缓存条目", input.DnsCacheEntries.ToString()),
        };
        return new("dns", "DNS 域名归属", input.DnsMonitorRunning ? QualityStatus.Healthy : QualityStatus.Degraded,
            input.DnsMonitorRunning
                ? "DNS monitor 运行中；缓存为 0 不等于没有 DNS 活动"
                : "DNS monitor 未运行，直连端点可能只显示 IP", metrics);
    }

    private static QualityLayer AssessStorage(DataQualityInput input)
    {
        var metrics = new[]
        {
            new QualityMetric("历史账本", input.HistoryStoreAvailable ? "可读写" : "不可用", input.HistoryStoreAvailable),
            new QualityMetric("连接事件库", input.ConnectionStoreAvailable ? "可读写" : "不可用", input.ConnectionStoreAvailable),
        };
        var available = (input.HistoryStoreAvailable ? 1 : 0) + (input.ConnectionStoreAvailable ? 1 : 0);
        var status = available == 2 ? QualityStatus.Healthy : available == 1 ? QualityStatus.Degraded : QualityStatus.Unavailable;
        return new("storage", "本地存储", status,
            available == 2 ? "历史与连接事件数据库均可读写" : "至少一个本地数据库不可读写，历史或下钻数据可能缺失", metrics);
    }

    private static IReadOnlyList<string> BuildNotices(DataQualityInput input, QualityLayer etw, QualityLayer proxy, QualityLayer dns)
    {
        var notices = new List<string>
        {
            "接口、应用、代理与直连端点属于不同计量层，不能相加作为整机总用量。",
            "未观察、不可用或空列表不等于零流量。",
        };
        if (etw.Status == QualityStatus.Unavailable)
        {
            notices.Add("应用与直连端点层当前不可用；这些区域为空是采集状态导致，不是没有流量。");
        }
        if (proxy.Status != QualityStatus.Healthy)
        {
            notices.Add($"代理层状态为 {input.ProxyState}；代理连接、规则和域名统计可能不完整。");
        }
        if (dns.Status == QualityStatus.Healthy && input.DnsCacheEntries == 0)
        {
            notices.Add("DNS 缓存为 0 可能因为本机 DNS 由 Mihomo 内部 DoH 处理，Windows DNS ETW 不一定产生事件。");
        }
        return notices;
    }

    private static string YesNo(bool value) => value ? "是" : "否";
}
