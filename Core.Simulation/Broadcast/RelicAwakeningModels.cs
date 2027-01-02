using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Live;

namespace Core.Simulation.Broadcast;

/// <summary>
/// 跨代遗物唤醒 5 秒特写浮窗数据模型（纯 C# 无引擎依赖，全部文本均经 BroadcastContentGuard 清洗）。
/// </summary>
public sealed record RelicAwakeningBanner(
    string RelicId,
    int SourceGeneration,
    string CarrierLabel,
    int DiscovererNpcId,
    string DiscovererName,
    string SummaryText,
    float WorldX,
    float WorldZ,
    float DisplayDurationSec = 5.0f);

/// <summary>
/// 单局遗物唤醒去重与清洗构建器：同一 RelicId 单局最多触发一次唤醒卡片与特写请求。
/// </summary>
public sealed class RelicAwakeningTracker
{
    public const int MaxSummaryChars = 64;
    public const float DefaultDisplayDurationSec = 5.0f;

    private readonly HashSet<string> _awakenedRelicIds = new(StringComparer.OrdinalIgnoreCase);

    public int AwakenedCount => _awakenedRelicIds.Count;

    public void Reset() => _awakenedRelicIds.Clear();

    public bool TryCreateBanner(
        CivilizationRelic relic,
        NPCAgent discoverer,
        BroadcastContentGuard? guard,
        out RelicAwakeningBanner banner)
    {
        banner = default!;
        if (relic == null || discoverer == null || string.IsNullOrWhiteSpace(relic.Id))
            return false;

        if (!_awakenedRelicIds.Add(relic.Id.Trim()))
            return false;

        var sanitizer = guard ?? new BroadcastContentGuard();
        string rawSummary = !string.IsNullOrWhiteSpace(relic.RenderedMessage)
            ? relic.RenderedMessage
            : relic.RawMessage;
        if (string.IsNullOrWhiteSpace(rawSummary))
            rawSummary = $"发掘出第{Math.Max(1, relic.OriginGeneration)}代留存的{relic.GetCarrierLabel()}";

        string cleanSummary = sanitizer.SanitizeBroadcastText(rawSummary).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleanSummary.Length > MaxSummaryChars)
            cleanSummary = cleanSummary[..(MaxSummaryChars - 1)] + "…";

        string cleanDiscoverer = sanitizer.SanitizeBroadcastText($"{discoverer.Occupation}{discoverer.Name}", "未知市民");
        string carrierLabel = sanitizer.SanitizeBroadcastText(relic.GetCarrierLabel(), "遗物载体");

        banner = new RelicAwakeningBanner(
            RelicId: relic.Id.Trim(),
            SourceGeneration: Math.Max(1, relic.OriginGeneration),
            CarrierLabel: carrierLabel,
            DiscovererNpcId: discoverer.Id,
            DiscovererName: cleanDiscoverer,
            SummaryText: cleanSummary,
            WorldX: relic.X,
            WorldZ: relic.Z,
            DisplayDurationSec: DefaultDisplayDurationSec);
        return true;
    }
}
