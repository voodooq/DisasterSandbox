namespace Core.LLMBridge;

/// <summary>
/// 成本治理分级降级档位（Phase 1 成本控制阀）：
/// Normal -> L1_ThrottleNonCritical（拉长非关键 NPC 节拍）-> L2_LightweightSocial（普通社交切轻量/本地模型）-> L3_CoreCrisisOnly（仅保危机核心与裁判）。
/// </summary>
public enum CostDegradeLevel : byte
{
    Normal = 0,
    L1_ThrottleNonCritical = 1,
    L2_LightweightSocial = 2,
    L3_CoreCrisisOnly = 3
}

/// <summary>
/// LLM 成本治理器与观众感知调度器 v1：
/// 1. 记录日累计 Token、调用数与估算美元成本（按可配单价核算）；
/// 2. 独立封顶两个无上限黑洞：P0 零扣时礼物回应每分钟上限 & TTS 单日预算硬顶；
/// 3. 触达日预算警戒线（70% / 88% / 100%）自动执行三级降级，绝不透支账单；
/// 4. 提供观众感知思考节拍缩放（低谷/深夜自动降频，黄金时段全速运行）。
/// </summary>
public sealed class LLMCostGovernor
{
    private readonly object _lock = new();
    private DateOnly _currentDayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly Queue<double> _p0GiftCallTimestampsSec = new();

    public double DailyBudgetUsd { get; set; } = 10.0;
    public double DailyTtsBudgetUsd { get; set; } = 1.5;
    public double InputCostPer1kTokensUsd { get; set; } = 0.0004;
    public double OutputCostPer1kTokensUsd { get; set; } = 0.0012;
    public int MaxP0GiftCallsPerMinute { get; set; } = 6;

    public double SpentTodayUsd { get; private set; }
    public double TtsSpentTodayUsd { get; private set; }
    public long InputTokensToday { get; private set; }
    public long OutputTokensToday { get; private set; }
    public long CachedTokensToday { get; private set; }
    public int CallsToday { get; private set; }

    public CostDegradeLevel CurrentLevel
    {
        get
        {
            lock (_lock)
            {
                EnsureDayRolledUnlocked(DateTime.UtcNow);
                if (DailyBudgetUsd <= 0.0) return CostDegradeLevel.L3_CoreCrisisOnly;
                double ratio = SpentTodayUsd / DailyBudgetUsd;
                if (ratio >= 1.0) return CostDegradeLevel.L3_CoreCrisisOnly;
                if (ratio >= 0.88) return CostDegradeLevel.L2_LightweightSocial;
                if (ratio >= 0.70) return CostDegradeLevel.L1_ThrottleNonCritical;
                return CostDegradeLevel.Normal;
            }
        }
    }

    public void RecordLlmUsage(int inputTokens, int outputTokens, int cachedTokens = 0, DateTime? utcNow = null)
    {
        lock (_lock)
        {
            EnsureDayRolledUnlocked(utcNow ?? DateTime.UtcNow);
            int billableInput = Math.Max(0, inputTokens - Math.Clamp(cachedTokens, 0, Math.Max(0, inputTokens)));
            int outTok = Math.Max(0, outputTokens);
            double cost = (billableInput / 1000.0) * InputCostPer1kTokensUsd
                        + (Math.Clamp(cachedTokens, 0, Math.Max(0, inputTokens)) / 1000.0) * (InputCostPer1kTokensUsd * 0.25)
                        + (outTok / 1000.0) * OutputCostPer1kTokensUsd;
            InputTokensToday += Math.Max(0, inputTokens);
            OutputTokensToday += outTok;
            CachedTokensToday += Math.Max(0, cachedTokens);
            SpentTodayUsd += cost;
            CallsToday++;
        }
    }

    /// <summary>
    /// 尝试预占 1 次 P0 零扣时礼物回应配额（独立每分钟硬上限，防止打赏刷屏打穿 API 预算）
    /// </summary>
    public bool TryAcquireP0GiftQuota(double monotonicClockSec)
    {
        lock (_lock)
        {
            EnsureDayRolledUnlocked(DateTime.UtcNow);
            if (CurrentLevel == CostDegradeLevel.L3_CoreCrisisOnly)
                return false;

            while (_p0GiftCallTimestampsSec.Count > 0 && monotonicClockSec - _p0GiftCallTimestampsSec.Peek() >= 60.0)
                _p0GiftCallTimestampsSec.Dequeue();

            if (_p0GiftCallTimestampsSec.Count >= Math.Max(0, MaxP0GiftCallsPerMinute))
                return false;

            _p0GiftCallTimestampsSec.Enqueue(monotonicClockSec);
            return true;
        }
    }

    /// <summary>
    /// 尝试扣减单条系统旁白 TTS 预算；超额立即拒签保持静音字幕，严守音频成本上限
    /// </summary>
    public bool TryConsumeTtsBudget(double estimatedCostUsd, DateTime? utcNow = null)
    {
        lock (_lock)
        {
            EnsureDayRolledUnlocked(utcNow ?? DateTime.UtcNow);
            double cost = Math.Max(0.0, estimatedCostUsd);
            if (TtsSpentTodayUsd + cost > DailyTtsBudgetUsd)
                return false;
            TtsSpentTodayUsd += cost;
            return true;
        }
    }

    /// <summary>
    /// 根据预算等级决定是否允许调度本次普通 NPC 思考（危机核心/裁判永远保留至最后防线）
    /// </summary>
    public bool ShouldDispatchCall(bool isCrisisCoreOrJudge, out bool preferLightweightModel)
    {
        var lvl = CurrentLevel;
        preferLightweightModel = false;
        if (isCrisisCoreOrJudge) return true;

        switch (lvl)
        {
            case CostDegradeLevel.Normal:
                return true;
            case CostDegradeLevel.L1_ThrottleNonCritical:
                return true;
            case CostDegradeLevel.L2_LightweightSocial:
                preferLightweightModel = true;
                return true;
            case CostDegradeLevel.L3_CoreCrisisOnly:
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    /// 观众感知思考节拍缩放：低流量或深夜自动拉长间隔省成本，叠加 L1 降级系数，黄金时段全速运行
    /// </summary>
    public double ComputeEffectiveThoughtIntervalSec(double baseIntervalSec, int activeViewers, bool isOffPeakHour)
    {
        double interval = Math.Max(0.5, baseIntervalSec);
        if (activeViewers <= 2 && isOffPeakHour)
            interval *= 2.4;
        else if (activeViewers <= 5 || isOffPeakHour)
            interval *= 1.5;

        var lvl = CurrentLevel;
        if (lvl == CostDegradeLevel.L1_ThrottleNonCritical) interval *= 1.5;
        else if (lvl == CostDegradeLevel.L2_LightweightSocial) interval *= 1.8;
        else if (lvl == CostDegradeLevel.L3_CoreCrisisOnly) interval *= 2.5;

        return Math.Clamp(interval, 0.5, 30.0);
    }

    public string BuildCompactStatusSummary()
    {
        lock (_lock)
        {
            double pct = DailyBudgetUsd > 0.0 ? Math.Clamp(SpentTodayUsd * 100.0 / DailyBudgetUsd, 0.0, 999.0) : 100.0;
            return $"预算{pct:F0}% (${SpentTodayUsd:F3}/${DailyBudgetUsd:F2}) · {CurrentLevel}";
        }
    }

    private void EnsureDayRolledUnlocked(DateTime utcNow)
    {
        var today = DateOnly.FromDateTime(utcNow);
        if (today != _currentDayUtc)
        {
            _currentDayUtc = today;
            SpentTodayUsd = 0.0;
            TtsSpentTodayUsd = 0.0;
            InputTokensToday = 0;
            OutputTokensToday = 0;
            CachedTokensToday = 0;
            CallsToday = 0;
            _p0GiftCallTimestampsSec.Clear();
        }
    }
}
