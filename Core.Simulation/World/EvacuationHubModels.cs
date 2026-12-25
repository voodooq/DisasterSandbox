namespace Core.Simulation.World;

/// <summary>
/// 城郊固定停机坪应急直升机运行状态（每局仅 1 架次，8 座）
/// </summary>
public enum EvacAircraftState : byte
{
    StandbyRefueling = 0, // 待补给燃油 / 待检修（油量 < 100% 或未检修）
    ReadyBoarding = 1,    // 油满且检修就绪，等待满员 8/8 或临爆(<=4h)/险情触发起飞
    WarmingUp = 2,        // 引擎预热 1.2h 倒计时中（仍允许未满员同伴赶来登机）
    Departed = 3,         // 已起飞脱离受灾城市，停机坪永久清空
    Destroyed = 4         // 起飞前遭极端打击/重灾损毁报废，舱内乘客被迫负伤下机
}

/// <summary>
/// 城郊固定停机坪与 8 座应急直升机实体：
/// - 彻底取代旧的四边自由跨线脱离，成为唯一可彻底离开受灾城市的固定特殊载具枢纽；
/// - 具备稀缺核载（8 座）、增量燃油/检修准备、防早期 1 人误飞护栏、1.2h 真实预热倒计时与极端打击损毁迫降。
/// </summary>
public sealed class EvacuationHelipad
{
    public const int DefaultCapacity = 8;
    public const float DefaultInitialFuelPercent = 35f;
    public const float DefaultWarmupHours = 1.2f;
    public const float EarlyLaunchCountdownThresholdHours = 4.0f;

    public float X { get; init; }
    public float Z { get; init; }
    public float BaseY { get; init; }
    public int Capacity { get; init; } = DefaultCapacity;

    public float FuelPercent { get; set; } = DefaultInitialFuelPercent;
    public bool IsInspected { get; set; }
    public float Integrity { get; set; } = 1.0f;
    public float WarmupRequiredHours { get; set; } = DefaultWarmupHours;
    public float WarmupElapsedHours { get; set; }
    public EvacAircraftState State { get; set; } = EvacAircraftState.StandbyRefueling;

    /// <summary>
    /// 当前已在机舱内等待起飞的乘客 NPC ID（上限 8 人）
    /// </summary>
    public List<int> BoardedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 本架次最终成功乘机脱离城市的乘客 NPC ID
    /// </summary>
    public List<int> DepartedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 为直升机加油或完成起飞前检修的功臣摘要
    /// </summary>
    public List<string> Contributors { get; } = new(8);

    /// <summary>
    /// 记录每位 NPC 上次为停机坪加油的模拟时间（防同帧刷满，支持多人协作增量加油）
    /// </summary>
    public Dictionary<int, float> LastRefuelSimHourByNpc { get; } = new();

    public bool IsOperational => State is EvacAircraftState.StandbyRefueling or EvacAircraftState.ReadyBoarding or EvacAircraftState.WarmingUp;
    public bool IsFuelAndCheckReady => FuelPercent >= 99.9f && IsInspected;
    public int SeatsRemaining => IsOperational ? Math.Max(0, Capacity - BoardedNpcIds.Count) : 0;

    public string GetShortHudLabel() => State switch
    {
        EvacAircraftState.Departed         => $"🚁 已起飞({DepartedNpcIds.Count}人)",
        EvacAircraftState.Destroyed        => "🚁 坠毁报废",
        EvacAircraftState.WarmingUp        => $"🚁 预热({BoardedNpcIds.Count}/{Capacity}·剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h)",
        EvacAircraftState.ReadyBoarding    => $"🚁 待飞({BoardedNpcIds.Count}/{Capacity}·油满)",
        _                                  => $"🚁 机坪({BoardedNpcIds.Count}/{Capacity}·油{FuelPercent:F0}%{(IsInspected ? "✓" : "待检")})"
    };

    /// <summary>
    /// 为 AI 构建客观中性的停机坪地理情报（绝不鼓吹“唯一生路”，明确 8 座远容不下 50 人，仅作客观设施信息）
    /// </summary>
    public object BuildBriefForAi(float remainingCountdownHours)
    {
        string status = State switch
        {
            EvacAircraftState.Departed  => $"直升机已载{DepartedNpcIds.Count}人飞走，停机坪已空",
            EvacAircraftState.Destroyed => "直升机已损毁报废",
            EvacAircraftState.WarmingUp => $"引擎预热中(剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h，余{SeatsRemaining}座)",
            EvacAircraftState.ReadyBoarding => $"油满检毕(仅{Capacity}座，余{SeatsRemaining}座，满员或临爆<=4h起飞)",
            _ => $"仅{Capacity}座(远容不下全城50人)，当前油{FuelPercent:F0}%{(IsInspected ? "已检" : "未检修")}，需大量整备"
        };

        return new
        {
            landmark = "helipad",
            pos = new[] { MathF.Round(X, 0), MathF.Round(Z, 0) },
            state = State.ToString(),
            seats = $"{BoardedNpcIds.Count}/{Capacity}",
            fuel = $"{FuelPercent:F0}%",
            inspected = IsInspected,
            hp = $"{Integrity * 100f:F0}%",
            note = status
        };
    }
}
