namespace Core.Simulation.Broadcast;

public enum BroadcastEventTier : byte
{
    D_Chatter = 0,     // 日常碰面/普通线索分享：仅 3D 气泡，严禁上 L1 与主字幕
    C_Faction = 1,     // KOL 成立、结盟、新建防空洞：空闲时入 L1
    B_Milestone = 2,   // 阶段突破、最终部署、专家遇难、超市搬空
    A_Drama = 3,       // 内奸破坏/口误暴露、公决驱逐清场、高额打赏落地
    S_Cataclysm = 4    // 灾爆、直升机升空、化解奇迹、全城覆灭
}

public sealed record BroadcastEvent(
    BroadcastEventTier Tier,
    int BaseScore,
    string CategoryKey,
    string Headline,
    int PrimaryNpcId,
    float WorldX,
    float WorldZ,
    bool ForceCameraCut,
    float EmittedAtSec,
    int MergeCount = 1)
{
    public string FormattedHeadline => MergeCount > 1 ? $"{Headline} ×{MergeCount}" : Headline;
}

/// <summary>
/// P2 广播级事件打分与限流总线：
/// - 统一接收世界事件并按 S/A/B/C/D 分级打分；
/// - 丢弃 D 级高频杂音（防街头会面刷屏淹没高光）；
/// - L1 快讯每秒最多放行 1 条，同类事件 10s 内自动合并计数（×N），队列上限 5 条且高分可顶掉低分。
/// </summary>
public sealed class BroadcastEventBus
{
    public const int MaxQueueSize = 5;
    public const float MinEmitIntervalSec = 1.0f;
    public const float MergeWindowSec = 10.0f;

    private readonly List<BroadcastEvent> _queue = new(8);
    private readonly List<BroadcastEvent> _recentHighEvents = new(12);
    private float _lastEmitSec = -99f;
    private BroadcastEvent? _lastEmitted;

    public int PendingCount => _queue.Count;
    public IReadOnlyList<BroadcastEvent> RecentHighEvents => _recentHighEvents;

    public void Reset()
    {
        _queue.Clear();
        _recentHighEvents.Clear();
        _lastEmitSec = -99f;
        _lastEmitted = null;
    }

    /// <summary>
    /// 按文本语义与事件类别自动评定 S/A/B/C/D 等级并尝试入队（D 级直接过滤不进入 Killfeed）
    /// </summary>
    public bool TryPublishClassified(
        string rawText,
        int primaryNpcId,
        float worldX,
        float worldZ,
        float nowSec,
        bool isFeaturedHero = false)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        var (tier, baseScore, key, forceCut) = ClassifyEvent(rawText);
        if (tier == BroadcastEventTier.D_Chatter) return false;

        int score = baseScore + (isFeaturedHero ? 10 : 0);
        string compact = ToCompactKillfeedLine(rawText);
        return Publish(new BroadcastEvent(tier, score, key, compact, primaryNpcId, worldX, worldZ, forceCut, nowSec));
    }

    public bool Publish(BroadcastEvent evt)
    {
        if (evt.Tier == BroadcastEventTier.D_Chatter) return false;

        // 1. 10s 内同类合并计数
        for (int i = 0; i < _queue.Count; i++)
        {
            var q = _queue[i];
            if (string.Equals(q.CategoryKey, evt.CategoryKey, StringComparison.Ordinal)
                && (evt.EmittedAtSec - q.EmittedAtSec) <= MergeWindowSec)
            {
                _queue[i] = evt with
                {
                    BaseScore = Math.Max(q.BaseScore, evt.BaseScore),
                    MergeCount = q.MergeCount + evt.MergeCount,
                    ForceCameraCut = q.ForceCameraCut || evt.ForceCameraCut
                };
                return true;
            }
        }

        // 2. 记录最近高分事件供规则/云端解说员摘要使用
        if (evt.Tier >= BroadcastEventTier.B_Milestone)
        {
            _recentHighEvents.Insert(0, evt);
            if (_recentHighEvents.Count > 10)
                _recentHighEvents.RemoveAt(_recentHighEvents.Count - 1);
        }

        // 3. 队列上限 5 条：低分让位高分
        if (_queue.Count >= MaxQueueSize)
        {
            int lowestIdx = 0;
            for (int i = 1; i < _queue.Count; i++)
                if (_queue[i].BaseScore < _queue[lowestIdx].BaseScore)
                    lowestIdx = i;

            if (evt.BaseScore <= _queue[lowestIdx].BaseScore)
                return false;
            _queue.RemoveAt(lowestIdx);
        }

        _queue.Add(evt);
        return true;
    }

    /// <summary>
    /// 按每秒最多 1 条的节拍取出当前最高分事件用于 Killfeed 展示
    /// </summary>
    public bool TryDequeueNext(float nowSec, out BroadcastEvent nextEvent)
    {
        nextEvent = default!;
        if (_queue.Count == 0) return false;
        if ((nowSec - _lastEmitSec) < MinEmitIntervalSec) return false;

        int bestIdx = 0;
        for (int i = 1; i < _queue.Count; i++)
        {
            if (_queue[i].BaseScore > _queue[bestIdx].BaseScore)
                bestIdx = i;
        }

        var chosen = _queue[bestIdx];
        _queue.RemoveAt(bestIdx);
        if (_lastEmitted != null
            && string.Equals(_lastEmitted.CategoryKey, chosen.CategoryKey, StringComparison.Ordinal)
            && (nowSec - _lastEmitSec) <= MergeWindowSec)
        {
            chosen = chosen with { MergeCount = _lastEmitted.MergeCount + chosen.MergeCount };
        }

        _lastEmitted = chosen;
        _lastEmitSec = nowSec;
        nextEvent = chosen;
        return true;
    }

    public static (BroadcastEventTier Tier, int BaseScore, string CategoryKey, bool ForceCut) ClassifyEvent(string text)
    {
        // S 级：终局 / 灾爆 / 起飞 / 化解奇迹
        if (ContainsAny(text, "正式爆发", "灾难降临", "已搭乘", "升空脱离", "停机坪永久清空", "终局判定", "成功化解危机", "彻底覆灭"))
            return (BroadcastEventTier.S_Cataclysm, 100, "cataclysm", true);

        // A 级：内奸破坏 / 口误暴露 / 公决驱逐 / 停机坪毁机
        if (ContainsAny(text, "公决驱逐", "疑似有内鬼", "异常骤降", "口误暴露", "遭人为干扰", "毁机", "被迫迫降", "蓄意破坏", "暗中夺走", "不明人工起火"))
            return (BroadcastEventTier.A_Drama, 90, "sabotage_drama", true);

        // B 级：阶段突破 / 最终部署 / 超市搬空 / 遇难 / 公开质询
        if (ContainsAny(text, "攻克", "阶段突破", "关键难题突破", "最终物理部署", "部署启动", "已搬空", "公开质询", "遇难", "身亡", "不幸"))
            return (BroadcastEventTier.B_Milestone, 80, text.Contains("遇难") || text.Contains("身亡") ? "death" : "milestone", false);

        // C 级：KOL 成立 / 结盟 / 地堡建成 / 停机坪开放 / 自制装备 / 遗物
        if (ContainsAny(text, "正式成立", "众望所归", "结盟", "防空堡", "地堡建成", "停机坪开放", "自制【", "发掘"))
            return (BroadcastEventTier.C_Faction, 55, "faction", false);

        // D 级：高频日常杂音，直接屏蔽不进 Killfeed
        return (BroadcastEventTier.D_Chatter, 10, "chatter", false);
    }

    /// <summary>
    /// 压缩事件文案为 <= 18 字电竞快讯短句，去除多余表情与冗长括注
    /// </summary>
    public static string ToCompactKillfeedLine(string raw)
    {
        string s = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        int parenIdx = s.IndexOf('（');
        if (parenIdx >= 8)
            s = s[..parenIdx].Trim();
        return s.Length > 22 ? s[..21] + "…" : s;
    }

    private static bool ContainsAny(string text, params string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
            if (text.Contains(tokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }
}
