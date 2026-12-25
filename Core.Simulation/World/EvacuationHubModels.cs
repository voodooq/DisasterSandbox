using Core.Simulation.Agents;
using Core.Simulation.Crises;

namespace Core.Simulation.World;

/// <summary>
/// 城郊固定停机坪应急直升机运行状态（每局仅 1 架次，8 座）
/// </summary>
public enum EvacAircraftState : byte
{
    StandbyRefueling = 0, // 待补给燃油 / 待检修（油量 < 100% 或未检修，严禁任何人先坐进去）
    ReadyBoarding = 1,    // 油满且检修就绪，等待满员 8/8 或临爆(<=4h)/险情触发起飞
    WarmingUp = 2,        // 引擎预热 1.2h 倒计时中（仍允许未满员普通市民赶来登机）
    Departed = 3,         // 已起飞脱离受灾城市，停机坪永久清空
    Destroyed = 4         // 起飞前遭极端打击/重灾损毁报废，舱内乘客被迫负伤下机
}

/// <summary>
/// 城郊固定停机坪与 8 座应急直升机实体：
/// - 彻底取代旧的四边自由跨线脱离，成为唯一可彻底离开受灾城市的固定特殊载具枢纽；
/// - 具备稀缺核载（8 座）、最后 5.0h 开放窗口、强制先完成检修并加满 100% 燃油后才可登机、防早期 1 人误飞护栏与极端打击损毁迫降；
/// - 严格职责隔离：KOL 领袖与解题关键人物必须留城攻坚，严禁乘坐直升机；只有普通非关键市民可在最后 5.0h 自发前往停机坪检修加油并抢占 8 个座位！
/// </summary>
public sealed class EvacuationHelipad
{
    public const int DefaultCapacity = 8;
    public const float DefaultInitialFuelPercent = 35f;
    public const float DefaultWarmupHours = 1.2f;
    public const float EarlyLaunchCountdownThresholdHours = 4.0f;
    public const float BoardingWindowCountdownHours = 5.0f;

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

    /// <summary>
    /// 最后 5.0h 自发抢修与抢座窗口是否已开启播报
    /// </summary>
    public bool FinalWindowAnnounced { get; set; }

    public bool IsOperational => State is EvacAircraftState.StandbyRefueling or EvacAircraftState.ReadyBoarding or EvacAircraftState.WarmingUp;
    public bool IsFuelAndCheckReady => FuelPercent >= 99.9f && IsInspected;
    public int SeatsRemaining => IsOperational ? Math.Max(0, Capacity - BoardedNpcIds.Count) : 0;

    /// <summary>
    /// 判断某位 NPC 是否为必须留城统筹与攻坚的关键人物（KOL 或危机解谜核心人物）：
    /// - 正式 KOL 严禁弃城乘机；
    /// - 危机仍活跃时，已推进过危机破解（CrisisContributionsCount > 0）或掌握 >= 3 条保密线索且具备专业身份的解题关键人物严禁登机！
    /// 只有普通无关紧要的市民可自发赶往停机坪抢修抢座。
    /// </summary>
    public static bool IsRestrictedFromBoarding(NPCAgent a, bool crisisStillActive, out string reason)
    {
        if (a.IsKol)
        {
            reason = "作为正式KOL领袖，你肩负统筹全城与守护追随者的重任，不能撇下大家独自乘机逃离";
            return true;
        }
        if (crisisStillActive)
        {
            if (a.CrisisContributionsCount > 0)
            {
                reason = "你是已推进危机破解的核心功臣，必须留在城中完成破局，不能登上直升机";
                return true;
            }
            if (a.KnownClues.Count >= 3 && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation))
            {
                reason = "你掌握多条核心危机线索且具备关键专业背景，是破局关键人物，不能登上直升机";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// 判断市民是否具备快速专业机械/机动检修能力（持有对应工具或具备工程/交通/维修/退伍等职业背景）
    /// </summary>
    public static bool CanInspectAircraft(NPCAgent a)
    {
        bool hasTechTool = a.EquippedTool != null && a.EquippedTool.Durability > 0.05f
            && (a.EquippedTool.MobilityUtility >= 0.35f
                || a.EquippedTool.Name.Contains("油", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("修", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("扳手", StringComparison.Ordinal)
                || a.EquippedTool.Name.Contains("钳", StringComparison.Ordinal));
        if (hasTechTool) return true;

        return a.Role is AgentRole.Engineer or AgentRole.Police
            || a.Occupation.Contains("工", StringComparison.Ordinal)
            || a.Occupation.Contains("修", StringComparison.Ordinal)
            || a.Occupation.Contains("车", StringComparison.Ordinal)
            || a.Occupation.Contains("退", StringComparison.Ordinal)
            || a.Occupation.Contains("电", StringComparison.Ordinal);
    }

    public string GetShortHudLabel()
    {
        return State switch
        {
            EvacAircraftState.Departed      => $"🚁 已起飞({DepartedNpcIds.Count}人)",
            EvacAircraftState.Destroyed     => "🚁 坠毁报废",
            EvacAircraftState.WarmingUp     => $"🚁 预热({BoardedNpcIds.Count}/{Capacity}·剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h)",
            EvacAircraftState.ReadyBoarding => $"🚁 待飞({BoardedNpcIds.Count}/{Capacity}·油满✓)",
            _                               => $"🚁 机坪({BoardedNpcIds.Count}/{Capacity}·油{FuelPercent:F0}%{(IsInspected ? "✓" : "待检")})"
        };
    }

    /// <summary>
    /// 为 AI 构建客观中性的停机坪情报：
    /// 明确同步最后 5.0h 窗口状态、当前油量与检修状态（须先检修并加满 100% 油方可登机），以及本人是否属于禁登机的核心人物。
    /// </summary>
    public object BuildBriefForAi(float remainingCountdownHours, NPCAgent? viewer = null, bool crisisStillActive = true)
    {
        bool finalWindowOpen = remainingCountdownHours <= BoardingWindowCountdownHours;
        string restrictReason = string.Empty;
        bool restricted = viewer != null && IsRestrictedFromBoarding(viewer, crisisStillActive, out restrictReason);
        bool canBoardNow = IsOperational && IsFuelAndCheckReady && SeatsRemaining > 0 && !restricted;

        string status = State switch
        {
            EvacAircraftState.Departed  => $"直升机已载{DepartedNpcIds.Count}人飞走，停机坪已空",
            EvacAircraftState.Destroyed => "直升机已损毁报废",
            EvacAircraftState.WarmingUp => $"引擎预热中(剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h，余{SeatsRemaining}座)",
            EvacAircraftState.ReadyBoarding => $"油满检毕！可登机抢座(仅{Capacity}座，余{SeatsRemaining}座，满员或临爆<=4h起飞)",
            _ => $"当前油{FuelPercent:F0}%、{(IsInspected ? "已检修" : "尚未检修")}，必须先在停机坪完成检修并加满100%油后才能登机(仅{Capacity}座)"
        };

        return new
        {
            landmark = "helipad",
            pos = new[] { MathF.Round(X, 0), MathF.Round(Z, 0) },
            state = State.ToString(),
            seats = $"{BoardedNpcIds.Count}/{Capacity}",
            fuel = $"{FuelPercent:F0}%",
            inspected = IsInspected,
            readyToBoard = IsFuelAndCheckReady,
            finalWindowOpen,
            hp = $"{Integrity * 100f:F0}%",
            canIEnterAircraft = restricted ? false : (bool?)true,
            restrictedReason = restricted ? restrictReason : null,
            canBoardNow,
            note = status
        };
    }
}
