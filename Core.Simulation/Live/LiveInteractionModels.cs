using System.Collections.Concurrent;
using System.Text.Json;
using Core.Simulation.Broadcast;

namespace Core.Simulation.Live;

/// <summary>
/// L0-1 下局参数弹幕投票白名单配置快照。
/// </summary>
public sealed record NextRoundBallotResult(
    string DisasterCategory,
    string DisasterIntensity,
    string SaboteurMode,
    string PovArchetype,
    int TotalVotes,
    bool HasCategoryVote,
    bool HasIntensityVote,
    bool HasSaboteurVote,
    bool HasPovVote);

/// <summary>
/// L0-1 下局参数弹幕投票器（纯 C# 无引擎依赖）：
/// 按 viewerId 去重（每人每局每类 1 票，重复投票覆盖旧选择），局末无票或平票按固定优先级回退默认配置。
/// </summary>
public sealed class NextRoundBallot
{
    private readonly object _lock = new();

    public static readonly IReadOnlyDictionary<string, string[]> Whitelists =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["disaster_category"] = new[] { "mixed", "natural", "kaiju", "other" },
            ["disaster_intensity"] = new[] { "high", "abyss", "standard" },
            ["saboteur_mode"] = new[] { "off", "random", "fixed2" },
            ["pov_archetype"] = new[] { "off", "random", "medic", "engineer", "hoarder", "whistleblower", "elder", "youth" }
        };

    // category -> (viewerId -> optionValue)
    private readonly Dictionary<string, Dictionary<string, string>> _votes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["disaster_category"] = new(StringComparer.OrdinalIgnoreCase),
        ["disaster_intensity"] = new(StringComparer.OrdinalIgnoreCase),
        ["saboteur_mode"] = new(StringComparer.OrdinalIgnoreCase),
        ["pov_archetype"] = new(StringComparer.OrdinalIgnoreCase)
    };

    public static bool IsValidVote(string? category, string? option)
    {
        if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(option))
            return false;
        if (!Whitelists.TryGetValue(category.Trim(), out var allowed))
            return false;
        string normOpt = option.Trim().ToLowerInvariant();
        return allowed.Contains(normOpt, StringComparer.OrdinalIgnoreCase);
    }

    public bool SubmitVote(string viewerId, string category, string option, out string code, out string message)
    {
        code = "invalid_vote";
        message = "投票参数不在白名单内";
        if (string.IsNullOrWhiteSpace(viewerId))
        {
            code = "missing_viewer";
            message = "缺少 viewerId";
            return false;
        }
        if (!IsValidVote(category, option))
            return false;

        string normCat = category.Trim().ToLowerInvariant();
        string normOpt = option.Trim().ToLowerInvariant();
        string normViewer = viewerId.Trim();

        lock (_lock)
        {
            var bucket = _votes[normCat];
            bool replaced = bucket.ContainsKey(normViewer);
            bucket[normViewer] = normOpt;
            code = replaced ? "vote_updated" : "vote_accepted";
            message = $"已记录 {normCat}={normOpt}";
            return true;
        }
    }

    public NextRoundBallotResult ResolveWinningConfig(
        string defaultCategory = "mixed",
        string defaultIntensity = "high",
        string defaultSaboteur = "off",
        string defaultPov = "off")
    {
        lock (_lock)
        {
            var (cat, hasCat) = ResolveWinner("disaster_category", defaultCategory);
            var (inten, hasInten) = ResolveWinner("disaster_intensity", defaultIntensity);
            var (sab, hasSab) = ResolveWinner("saboteur_mode", defaultSaboteur);
            var (pov, hasPov) = ResolveWinner("pov_archetype", defaultPov);
            int total = _votes.Values.Sum(b => b.Count);
            return new NextRoundBallotResult(cat, inten, sab, pov, total, hasCat, hasInten, hasSab, hasPov);
        }
    }

    public Dictionary<string, Dictionary<string, int>> GetSummary()
    {
        lock (_lock)
        {
            var summary = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (cat, bucket) in _votes)
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (string val in bucket.Values)
                    counts[val] = counts.GetValueOrDefault(val) + 1;
                summary[cat] = counts;
            }
            return summary;
        }
    }

    public void ResetForNextRound()
    {
        lock (_lock)
        {
            foreach (var bucket in _votes.Values)
                bucket.Clear();
        }
    }

    private (string Winner, bool HasDecisiveVote) ResolveWinner(string category, string fallback)
    {
        var bucket = _votes[category];
        if (bucket.Count == 0)
            return (fallback, false);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string opt in bucket.Values)
            counts[opt] = counts.GetValueOrDefault(opt) + 1;

        int maxVotes = counts.Values.Max();
        var topOptions = counts.Where(kv => kv.Value == maxVotes).Select(kv => kv.Key).ToList();
        // 平票时若默认项并列最高优先回退默认项，否则按白名单固定优先级回退默认配置避免抖动
        if (topOptions.Count > 1)
            return (fallback, false);

        return (topOptions[0], true);
    }
}

public enum PredictionKind : byte
{
    OutcomeVictory = 0,
    OutcomeDefeat = 1,
    SurvivorNpc = 2
}

public sealed record PredictionEntry(
    string ViewerId,
    string MaskedNickname,
    PredictionKind Kind,
    int TargetNpcId);

public sealed record RoundPredictionSettlement(
    int TotalParticipants,
    int CorrectCount,
    float HitRatePct,
    IReadOnlyList<string> TopWinners,
    string SummaryText);

/// <summary>
/// L0-2 局内结局与幸存者竞猜（纯 C# 无引擎依赖）：
/// 仅在灾前 T > 2.0h 开放，<= 2.0h 自动封盘返回 BettingClosed；昵称全量经 BroadcastContentGuard 清洗。
/// </summary>
public sealed class RoundPredictionBook
{
    public const float CloseThresholdHours = 2.0f;
    private readonly object _lock = new();
    private readonly Dictionary<string, PredictionEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int ParticipantCount
    {
        get { lock (_lock) return _entries.Count; }
    }

    public bool SubmitPrediction(
        float remainingPreDisasterHours,
        string viewerId,
        string nickname,
        string predictionType,
        int targetNpcId,
        BroadcastContentGuard guard,
        out string code,
        out string message)
    {
        if (remainingPreDisasterHours <= CloseThresholdHours)
        {
            code = "BettingClosed";
            message = "距灾爆不足 2 小时，竞猜已封盘";
            return false;
        }
        if (string.IsNullOrWhiteSpace(viewerId))
        {
            code = "missing_viewer";
            message = "缺少 viewerId";
            return false;
        }

        string norm = (predictionType ?? string.Empty).Trim().ToLowerInvariant();
        PredictionKind kind;
        int npcId = -1;
        switch (norm)
        {
            case "victory":
            case "win":
            case "outcome_victory":
                kind = PredictionKind.OutcomeVictory;
                break;
            case "defeat":
            case "lose":
            case "outcome_defeat":
                kind = PredictionKind.OutcomeDefeat;
                break;
            case "survivor":
            case "npc":
            case "survivor_npc":
                if (targetNpcId < 0)
                {
                    code = "invalid_target";
                    message = "押注存活市民必须提供合法 targetNpcId";
                    return false;
                }
                kind = PredictionKind.SurvivorNpc;
                npcId = targetNpcId;
                break;
            default:
                code = "invalid_prediction";
                message = "不支持的竞猜类型（支持 victory/defeat/survivor）";
                return false;
        }

        string safeNick = SanitizeNickname(nickname, viewerId, guard);
        lock (_lock)
        {
            bool updated = _entries.ContainsKey(viewerId.Trim());
            _entries[viewerId.Trim()] = new PredictionEntry(viewerId.Trim(), safeNick, kind, npcId);
            code = updated ? "prediction_updated" : "prediction_accepted";
            message = $"已登记 {safeNick} 的竞猜";
            return true;
        }
    }

    public RoundPredictionSettlement Settle(SimulationEngine engine, BroadcastContentGuard guard)
    {
        ArgumentNullException.ThrowIfNull(engine);
        List<PredictionEntry> snapshot;
        lock (_lock)
            snapshot = _entries.Values.ToList();

        if (snapshot.Count == 0)
            return new RoundPredictionSettlement(0, 0, 0f, Array.Empty<string>(), "本局无观众参与竞猜");

        bool isVictory = engine.EndState == SimulationEndState.DisasterAvertedVictory
            || (engine.EndState == SimulationEndState.SurvivorsVictory && engine.AliveCount > 0);
        var winners = new List<string>();
        foreach (var e in snapshot)
        {
            bool hit = e.Kind switch
            {
                PredictionKind.OutcomeVictory => isVictory,
                PredictionKind.OutcomeDefeat => !isVictory,
                PredictionKind.SurvivorNpc => e.TargetNpcId >= 0
                    && e.TargetNpcId < engine.Agents.Count
                    && engine.Agents[e.TargetNpcId].IsAlive,
                _ => false
            };
            if (hit)
                winners.Add(guard.SanitizeBroadcastText(e.MaskedNickname, "神秘观众"));
        }

        float hitRate = winners.Count * 100f / snapshot.Count;
        var top3 = winners.Take(3).ToList();
        string winList = top3.Count > 0 ? $" · 命中先锋：{string.Join("、", top3)}" : string.Empty;
        string summary = guard.SanitizeBroadcastText($"局内竞猜结算：{winners.Count}/{snapshot.Count} 人猜中（{hitRate:F0}%）{winList}");
        return new RoundPredictionSettlement(snapshot.Count, winners.Count, hitRate, top3, summary);
    }

    public void ResetForNextRound()
    {
        lock (_lock) _entries.Clear();
    }

    private static string SanitizeNickname(string? rawNick, string viewerId, BroadcastContentGuard guard)
    {
        string baseNick = string.IsNullOrWhiteSpace(rawNick)
            ? $"观众{Math.Abs(viewerId.GetHashCode()) % 10000:D4}"
            : rawNick.Trim();
        if (baseNick.Length > 16)
            baseNick = baseNick[..16];
        string cleaned = guard.SanitizeBroadcastText(baseNick, "神秘观众");
        return string.IsNullOrWhiteSpace(cleaned) ? "神秘观众" : cleaned;
    }
}

public sealed record L1EventResult(
    bool Accepted,
    string Code,
    string Message,
    int RemainingQuota,
    float CooldownRemainSec);

public sealed record L1GatewayStatusSnapshot(
    bool Enabled,
    int UsedCount,
    int MaxPerRun,
    int RemainingQuota,
    float GlobalCooldownRemainSec,
    IReadOnlyDictionary<string, float> CategoryCooldownRemainSec);

/// <summary>
/// L1 物理诚实外源环境事件引擎（对接 ENABLE_L1_PAID_EVENTS 总阀门，零上帝之手）：
/// - supply_airdrop：向超市/广场物资池有限补充 +2.0 人日（不直接回血，市民仍需步行领取）；
/// - localized_blackout：触发变电预警塔短暂断电（复用可修复规则与环境光保底）；
/// - anonymous_tip_note：向指定存活市民投递经 BroadcastContentGuard 清洗、<= 40 字的动态线索/记忆纸条。
/// </summary>
public sealed class L1EnvironmentEventEngine
{
    public const int MaxTipLengthChars = 40;
    public const float DefaultAirdropFoodDays = 2.0f;

    private readonly object _lock = new();
    private readonly Func<double> _nowSecProvider;
    private readonly HashSet<string> _seenEventIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _lastCategoryTriggerSec = new(StringComparer.OrdinalIgnoreCase);
    private double _lastGlobalTriggerSec = double.NegativeInfinity;

    public bool Enabled { get; set; }
    public float GlobalCooldownSec { get; set; } = 180.0f;
    public float CategoryCooldownSec { get; set; } = 300.0f;
    public int MaxEventsPerRun { get; set; } = 3;
    public int UsedEventsThisRun { get; private set; }

    public L1EnvironmentEventEngine(Func<double>? nowSecProvider = null)
    {
        _nowSecProvider = nowSecProvider ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        Enabled = ResolveEnabledFromEnv(Environment.GetEnvironmentVariable("ENABLE_L1_PAID_EVENTS"));
    }

    public static bool ResolveEnabledFromEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    public L1GatewayStatusSnapshot GetStatusSnapshot()
    {
        double now = _nowSecProvider();
        lock (_lock)
        {
            float globalRem = MathF.Max(0f, (float)(_lastGlobalTriggerSec + GlobalCooldownSec - now));
            var catRem = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in new[] { "supply_airdrop", "localized_blackout", "anonymous_tip_note" })
            {
                float rem = _lastCategoryTriggerSec.TryGetValue(key, out double last)
                    ? MathF.Max(0f, (float)(last + CategoryCooldownSec - now))
                    : 0f;
                catRem[key] = rem;
            }
            int remain = Math.Max(0, MaxEventsPerRun - UsedEventsThisRun);
            return new L1GatewayStatusSnapshot(Enabled, UsedEventsThisRun, MaxEventsPerRun, remain, globalRem, catRem);
        }
    }

    public L1EventResult ApplyEvent(
        SimulationEngine engine,
        BroadcastContentGuard guard,
        BroadcastEventBus? eventBus,
        string eventId,
        string eventType,
        int targetNpcId,
        string tipText,
        float nowBroadcastClockSec = 0f)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(guard);

        if (!Enabled)
            return new L1EventResult(false, "Disabled", "L1 外源环境事件阀门未开启（ENABLE_L1_PAID_EVENTS=0）", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);

        string normId = (eventId ?? string.Empty).Trim();
        string normType = (eventType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normId))
            return new L1EventResult(false, "InvalidEventId", "缺少幂等 eventId", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);

        double now = _nowSecProvider();
        lock (_lock)
        {
            if (_seenEventIds.Contains(normId))
                return new L1EventResult(false, "Duplicate", $"事件 {normId} 已处理过，已拦截重放", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);

            if (UsedEventsThisRun >= MaxEventsPerRun)
                return new L1EventResult(false, "QuotaExceeded", $"已达单局最大触发上限（{MaxEventsPerRun} 次）", 0, 0f);

            float globalRem = (float)(_lastGlobalTriggerSec + GlobalCooldownSec - now);
            if (globalRem > 0.01f)
                return new L1EventResult(false, "GlobalCooldown", $"全局冷却中（剩 {globalRem:F0}s）", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), globalRem);

            if (_lastCategoryTriggerSec.TryGetValue(normType, out double lastCat))
            {
                float catRem = (float)(lastCat + CategoryCooldownSec - now);
                if (catRem > 0.01f)
                    return new L1EventResult(false, "CategoryCooldown", $"该类事件冷却中（剩 {catRem:F0}s）", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), catRem);
            }

            string publicMsg;
            switch (normType)
            {
                case "supply_airdrop":
                    engine.AddSupermarketSupplyAirdrop(DefaultAirdropFoodDays);
                    publicMsg = guard.SanitizeBroadcastText($"广场空投送达 +{DefaultAirdropFoodDays:F1} 人日有限口粮，市民需自行前往领取");
                    eventBus?.Publish(new BroadcastEvent(
                        BroadcastEventTier.B_Milestone, 82, "l1_airdrop", publicMsg, -1,
                        engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, false, nowBroadcastClockSec));
                    break;

                case "localized_blackout":
                    bool triggered = engine.TriggerLocalizedBlackout("外部强扰动导致局部断电");
                    if (!triggered)
                        return new L1EventResult(false, "AlreadyBlackout", "变电预警塔当前已处于断电状态，等待抢修", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);
                    publicMsg = guard.SanitizeBroadcastText("外部强扰动触发局部断电，可赴东北变电预警塔抢修复电");
                    eventBus?.Publish(new BroadcastEvent(
                        BroadcastEventTier.A_Drama, 90, "l1_blackout", publicMsg, -1,
                        engine.Layout.PowerStationPoint.X, engine.Layout.PowerStationPoint.Z, true, nowBroadcastClockSec));
                    break;

                case "anonymous_tip_note":
                    if (targetNpcId < 0 || targetNpcId >= engine.Agents.Count || !engine.Agents[targetNpcId].IsAlive)
                        return new L1EventResult(false, "InvalidTarget", "指定市民不存在或已非存活状态", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);
                    string sanitized = guard.SanitizeBroadcastText(tipText, string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                    if (string.IsNullOrWhiteSpace(sanitized))
                        return new L1EventResult(false, "EmptyTip", "匿名纸条内容清洗后为空", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);
                    if (sanitized.Length > MaxTipLengthChars)
                        sanitized = sanitized[..MaxTipLengthChars];

                    var target = engine.Agents[targetNpcId];
                    string clueLine = $"[匿名纸条] {sanitized}";
                    if (!target.KnownClues.Contains(clueLine))
                    {
                        if (target.KnownClues.Count >= 16)
                            target.KnownClues.RemoveAt(0);
                        target.KnownClues.Add(clueLine);
                    }
                    target.PushMemory(engine.ElapsedSimHours, clueLine, 0.72f);
                    publicMsg = guard.SanitizeBroadcastText($"匿名线索纸条已投递给 {target.Name}");
                    eventBus?.Publish(new BroadcastEvent(
                        BroadcastEventTier.C_Faction, 65, "l1_tip", publicMsg, target.Id, target.X, target.Z, false, nowBroadcastClockSec));
                    break;

                default:
                    return new L1EventResult(false, "UnknownEventType", $"不支持的 L1 事件类型：{normType}", Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);
            }

            _seenEventIds.Add(normId);
            _lastGlobalTriggerSec = now;
            _lastCategoryTriggerSec[normType] = now;
            UsedEventsThisRun++;
            return new L1EventResult(true, "Accepted", publicMsg, Math.Max(0, MaxEventsPerRun - UsedEventsThisRun), 0f);
        }
    }

    public void ResetForNextRound()
    {
        lock (_lock)
        {
            _seenEventIds.Clear();
            _lastCategoryTriggerSec.Clear();
            _lastGlobalTriggerSec = double.NegativeInfinity;
            UsedEventsThisRun = 0;
        }
    }
}

public enum LiveGatewayCommandKind : byte
{
    L0Vote = 0,
    L0Predict = 1,
    L1Event = 2,
    L0Focus = 3,
    AdminCommand = 4
}

public sealed record LiveGatewayQueuedCommand(
    LiveGatewayCommandKind Kind,
    string ViewerId,
    string Nickname,
    string CategoryOrType,
    string ValueOrTip,
    int TargetNpcId = -1,
    string EventId = "");
