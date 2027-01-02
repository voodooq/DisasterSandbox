using Core.Simulation.World;

namespace Core.Simulation.Broadcast;

/// <summary>
/// 直播极简战况顶条的视觉氛围阶段，与三段式 BGM 严格同步。
/// </summary>
public enum BroadcastMoodStage : byte
{
    Calm = 0,    // T > 8h（灾前柔和解谜期）
    Tension = 1, // 0 < T <= 8h（灾前紧迫筹备期）
    Climax = 2   // T <= 0h（灾变高潮爆发期）
}

/// <summary>
/// 顶部极简胶囊战况顶条的只读数据快照（零额外 LLM 调用，纯确定性推导）。
/// </summary>
public sealed record BroadcastStatusSnapshot(
    int Generation,
    string DisasterTitle,
    string ComplexityTier,
    int CrisisStepsResolved,
    int CrisisTotalSteps,
    int HelipadEvacuatedCount,
    int HelipadCapacity,
    bool IsEvacuationPhase,
    int AliveCount,
    int TotalPopulation,
    string TimeStatusText,
    BroadcastMoodStage MoodStage)
{
    /// <summary>
    /// 阶段性核心目标短文本：解谜阶段显示解谜步数，停机坪撤离阶段切换/补充展示撤离人数。
    /// </summary>
    public string ObjectiveText => IsEvacuationPhase
        ? $"撤离 {HelipadEvacuatedCount}/{HelipadCapacity}"
        : $"解谜 {CrisisStepsResolved}/{CrisisTotalSteps}";

    /// <summary>
    /// 按剩余模拟小时计算三段式氛围阶段（Calm / Tension / Climax）。
    /// </summary>
    public static BroadcastMoodStage ResolveMoodStage(float remainingCountdownHours)
    {
        if (remainingCountdownHours <= 0f)
            return BroadcastMoodStage.Climax;
        if (remainingCountdownHours <= 8f)
            return BroadcastMoodStage.Tension;
        return BroadcastMoodStage.Calm;
    }

    /// <summary>
    /// 格式化灾前/灾后时间状态：灾前输出 T-XX:XX，灾后默认输出「灾变进行中」（保留旧重载兼容既有单测）。
    /// </summary>
    public static string FormatTimeStatus(float remainingCountdownHours)
    {
        if (remainingCountdownHours <= 0f)
            return "灾变进行中";
        int totalMinutes = Math.Max(0, (int)MathF.Round(remainingCountdownHours * 60f));
        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        return $"T-{hours:00}:{minutes:00}";
    }

    /// <summary>
    /// 格式化灾前/灾后时间状态（带灾后进度/剩余现实时间）：
    /// 直播模式有目标分钟数时输出「灾变进行中 · 剩 MM:SS」，否则输出「灾变进行中 XX%」。
    /// </summary>
    public static string FormatTimeStatus(
        float remainingCountdownHours,
        float totalPostDisasterHours,
        float postDisasterTargetMinutes = 0f)
    {
        if (remainingCountdownHours > 0f)
            return FormatTimeStatus(remainingCountdownHours);
        if (totalPostDisasterHours <= 0f)
            return "灾变进行中";

        float elapsedPostHours = Math.Clamp(-remainingCountdownHours, 0f, totalPostDisasterHours);
        float progressRatio = Math.Clamp(elapsedPostHours / totalPostDisasterHours, 0f, 1f);
        if (postDisasterTargetMinutes > 0f)
        {
            float remainRatio = Math.Clamp(1f - progressRatio, 0f, 1f);
            int remainSec = Math.Max(0, (int)MathF.Ceiling(remainRatio * postDisasterTargetMinutes * 60f));
            return $"灾变进行中 · 剩 {remainSec / 60:00}:{remainSec % 60:00}";
        }

        int pct = Math.Clamp((int)MathF.Round(progressRatio * 100f), 0, 100);
        return $"灾变进行中 {pct}%";
    }

    /// <summary>
    /// 从当前仿真引擎确定性导出战况顶条只读快照。
    /// </summary>
    public static BroadcastStatusSnapshot BuildFromEngine(SimulationEngine engine, string disasterTitle = "")
    {
        ArgumentNullException.ThrowIfNull(engine);
        int solved = engine.CrisisPlan?.SolvedStepCount ?? 0;
        int totalSteps = engine.CrisisPlan?.TotalStepCount ?? 0;
        string tier = engine.CrisisPlan?.DifficultySpec.TierLabel ?? "推演中";
        float crisisProgress = engine.CrisisPlan?.ComputeOverallProgressRatio() ?? 0f;
        int evacuated = engine.Helipad.DepartedNpcIds.Count;
        int boarded = engine.Helipad.BoardedNpcIds.Count;
        bool helipadActive = engine.Helipad.State is EvacAircraftState.ReadyBoarding
            or EvacAircraftState.WarmingUp
            or EvacAircraftState.Departed;
        bool isEvacPhase = helipadActive
            || boarded > 0
            || evacuated > 0
            || (engine.RemainingCountdownHours <= 0f && engine.Helipad.IsOperational)
            || EvacuationHelipad.IsWindowOpen(engine.RemainingCountdownHours, crisisProgress);

        string title = string.IsNullOrWhiteSpace(disasterTitle) ? "灾难推演" : disasterTitle.Trim();
        return new BroadcastStatusSnapshot(
            Generation: Math.Max(1, engine.GenerationNumber),
            DisasterTitle: title,
            ComplexityTier: tier,
            CrisisStepsResolved: solved,
            CrisisTotalSteps: totalSteps,
            HelipadEvacuatedCount: evacuated,
            HelipadCapacity: Math.Max(1, engine.Helipad.Capacity),
            IsEvacuationPhase: isEvacPhase,
            AliveCount: Math.Max(0, engine.AliveCount),
            TotalPopulation: Math.Max(0, engine.Agents.Count),
            TimeStatusText: FormatTimeStatus(
                engine.RemainingCountdownHours,
                engine.Config.PostDisasterHours,
                engine.Config.PostDisasterTargetMinutes),
            MoodStage: ResolveMoodStage(engine.RemainingCountdownHours));
    }
}
