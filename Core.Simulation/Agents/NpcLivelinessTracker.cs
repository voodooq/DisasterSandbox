using Core.Simulation.Crises;
using Core.Simulation.World;

namespace Core.Simulation.Agents;

/// <summary>
/// 纯视觉微动作姿态枚举（仅驱动 MultiMeshInstance3D 渲染矩阵，绝对不参与任何物理逻辑/战斗/距离判定）
/// </summary>
public enum NpcVisualPose : byte
{
    Normal = 0,
    Working = 1,     // 现场作业俯仰（修停机坪、建/修地堡、领粮、施救、危机排查、医院/资料馆操作）
    Chatting = 2,    // 聚谈圈面向圆心微前倾点头
    AlertScan = 3,   // 警觉左右扫视（警员、高确信度市民、独处内奸）
    Cheering = 4,    // 单条线索攻克时全城欢呼跳跃挥手
    Celebrating = 5  // 全部破解彻底阻止灾难时的盛大欢庆高跳与庆典挥舞
}

/// <summary>
/// 现场任务演出类型（驱动手持道具配色、作业动作节奏与地面柔和脉冲任务细环，仅用于视觉呈现）
/// </summary>
public enum NpcTaskKind : byte
{
    None = 0,
    Research = 1, // 资料馆查档 / 线索分析 / 频段解码
    Medical = 2,  // 医院检验 / 配药 / 医疗包扎
    Repair = 3,   // 工程抢修 / 造装备 / 停机坪加油检修 / 建地堡
    Supply = 4,   // 超市筹粮 / 物资装运
    Command = 5,  // 中心广场会诊 / KOL 统筹 / 外交协调
    Rescue = 6    // 救援脱困 / 灭险排障
}

/// <summary>
/// P1 NPC 动态增强器（纯 C#，零 Godot 依赖）：
/// 1. A 层步行无进展三级看门狗（6s 切向直步 / 12s 强推离建筑+±45°绕障 / 22s 标记 L3 认知重决策且 0 扣时）；
/// 2. A 层抵达目标事件检测（触发 JustArrivedTarget 交由调度器统一公平打分，不绕过限流）与空闲等待计时；
/// 3. B 层空档表演层（严格「视觉与逻辑分离」：微踱步 <= 4.0m 与聚谈圈朝向仅写入 VisualOffset/VisualHeading，
///    绝不修改 NPCAgent 逻辑坐标 (X, Z) 或逻辑朝向 (HeadingX, HeadingZ)，确保 28m/18m/22m 判定 100% 物理纯净！）。
/// </summary>
public sealed class NpcLivelinessTracker
{
    public const float StuckTier1Seconds = 6.0f;
    public const float StuckTier2Seconds = 12.0f;
    public const float StuckTier3Seconds = 22.0f;
    public const float StuckMinProgressMeters = 1.2f;
    public const float MaxVisualAnchorRadiusMeters = 4.0f;
    public const float VisualStrollSpeedMps = 0.65f;
    public const float HuddleSearchRadiusMeters = 10.0f;

    private sealed class ProgressState
    {
        public bool HadActiveGoal;
        public string GoalKey = string.Empty;
        public string GoalLabel = string.Empty;
        public float BestRemainingDist = float.MaxValue;
        public float NoProgressSec;
        public int HighestTierTriggered;
        public float EscapeSteerTimerSec;
        public float EscapeSteerX;
        public float EscapeSteerZ;

        // 视觉锚点微踱步私有状态（绝不回写 NPCAgent.X / Z）
        public bool HasAnchor;
        public float AnchorLogicX;
        public float AnchorLogicZ;
        public float TargetOffsetX;
        public float TargetOffsetZ;
        public float StrollWaitSec;

        // Schmitt Trigger 姿态迟滞防抖（杜绝 speed 在 0.25 附近震荡引发 [施救]/Normal 每帧抽搐）
        public bool IsMovingPose;
        public float PoseHoldRemainSec;
    }

    private readonly Dictionary<int, ProgressState> _states = new();

    public int StuckTier1Count { get; private set; }
    public int StuckTier2Count { get; private set; }
    public int StuckTier3Count { get; private set; }
    public int ArrivalEventsCount { get; private set; }

    public void Reset()
    {
        _states.Clear();
        StuckTier1Count = 0;
        StuckTier2Count = 0;
        StuckTier3Count = 0;
        ArrivalEventsCount = 0;
    }

    private ProgressState GetOrCreate(int npcId)
    {
        if (!_states.TryGetValue(npcId, out var st))
        {
            st = new ProgressState();
            _states[npcId] = st;
        }
        return st;
    }

    /// <summary>
    /// 在步行推进帧中更新单名 NPC 的进度监控、三级脱困自愈与抵达事件。
    /// 返回的 (forceDirectStep, steerX, steerZ) 仅用于 L1/L2 物理绕障引导。
    /// </summary>
    public (bool ForceDirectStep, float SteerX, float SteerZ, bool ForcePushOut) UpdateWalkingProgress(
        NPCAgent npc,
        bool hasActiveGoal,
        string goalKey,
        string goalLabel,
        float targetX,
        float targetZ,
        float arriveRadius,
        float dtSec,
        float elapsedSimHours,
        Random rng,
        bool isHealthyBuildingDetour = false)
    {
        var st = GetOrCreate(npc.Id);

        if (!npc.IsAlive || npc.HasEscapedRegion || npc.VehicleId != null
            || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft
            || npc.IsTrapped || npc.IsShockFrozen || npc.LegacyActionLockTimer > 0f)
        {
            st.HadActiveGoal = false;
            st.NoProgressSec = 0f;
            st.HighestTierTriggered = 0;
            st.EscapeSteerTimerSec = 0f;
            npc.IdleWaitSeconds = 0f;
            return (false, 0f, 0f, false);
        }

        if (!hasActiveGoal)
        {
            st.HadActiveGoal = false;
            st.NoProgressSec = 0f;
            st.HighestTierTriggered = 0;
            st.EscapeSteerTimerSec = 0f;
            // 非主动驻守 Hold、未在掩体/机舱内的空转步行市民累加静止等待时长
            float speedSq = npc.VelX * npc.VelX + npc.VelZ * npc.VelZ;
            bool activeHold = npc.MovePlan is { Mode: MoveMode.Hold } || npc.CurrentAction == ActionType.FortifyShelter;
            if (!activeHold && speedSq <= 0.16f)
                npc.IdleWaitSeconds += dtSec;
            else
                npc.IdleWaitSeconds = 0f;
            return (false, 0f, 0f, false);
        }

        float dx = targetX - npc.X;
        float dz = targetZ - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);

        // 若目标变更则重置无进展计时
        if (!st.HadActiveGoal || !string.Equals(st.GoalKey, goalKey, StringComparison.Ordinal))
        {
            st.HadActiveGoal = true;
            st.GoalKey = goalKey;
            st.GoalLabel = goalLabel;
            st.BestRemainingDist = dist;
            st.NoProgressSec = 0f;
            st.HighestTierTriggered = 0;
            st.EscapeSteerTimerSec = 0f;
        }

        // 1. 抵达目标判定：首次跨入 arriveRadius 时标记 JustArrivedTarget 供公平调度唤醒
        if (dist <= arriveRadius)
        {
            if (st.HighestTierTriggered >= 0 && !string.Equals(npc.JustArrivedLabel, goalLabel, StringComparison.Ordinal))
            {
                npc.JustArrivedTarget = true;
                npc.JustArrivedLabel = goalLabel;
                npc.PushMemory(elapsedSimHours, $"[已抵达] 已到达{goalLabel}附近", 0.72f);
                ArrivalEventsCount++;
            }
            st.NoProgressSec = 0f;
            st.BestRemainingDist = dist;
            st.HighestTierTriggered = 0;
            st.EscapeSteerTimerSec = 0f;

            // 抵达后若静止且非主动驻守，累加空闲等待时间以便尽快获得下一步思考
            float speedSq = npc.VelX * npc.VelX + npc.VelZ * npc.VelZ;
            if (speedSq <= 0.16f)
                npc.IdleWaitSeconds += dtSec;
            else
                npc.IdleWaitSeconds = 0f;
            return (false, 0f, 0f, false);
        }

        // 正在朝未抵达目标行进中：清空空闲等待计数并清空同目标旧抵达标记
        npc.IdleWaitSeconds = 0f;
        if (dist > arriveRadius + 4f && string.Equals(npc.JustArrivedLabel, goalLabel, StringComparison.Ordinal))
            npc.JustArrivedLabel = string.Empty;

        // 2. 无进展检测（距离相比历史最优缩短 >= 1.2m 视为有真实进展）
        if (dist <= st.BestRemainingDist - StuckMinProgressMeters)
        {
            st.BestRemainingDist = dist;
            st.NoProgressSec = 0f;
            st.HighestTierTriggered = 0;
        }
        else
        {
            // 若市民正沿 Dijkstra 路网以正常速度绕过建筑背面（视线被遮挡时欧氏直线距离会短暂变大），
            // 大幅放缓无进展累计（0.15x），防止 6s L1 看门狗误杀正确绕楼路径并把人拉回背墙反复抽搐！
            st.NoProgressSec += isHealthyBuildingDetour ? dtSec * 0.15f : dtSec;
        }

        bool forceDirect = false;
        bool forcePushOut = false;

        // L1（6s）：清除 WalkEdgeId，切换切向直步尝试脱困
        if (st.NoProgressSec >= StuckTier1Seconds && st.HighestTierTriggered < 1)
        {
            st.HighestTierTriggered = 1;
            StuckTier1Count++;
            npc.WalkEdgeId = -1;
            forceDirect = true;
        }

        // L2（12s）：加大排斥半径推离建筑 + 随机 ±45° 侧向绕障偏置（持续 2.5s）
        if (st.NoProgressSec >= StuckTier2Seconds && st.HighestTierTriggered < 2)
        {
            st.HighestTierTriggered = 2;
            StuckTier2Count++;
            npc.WalkEdgeId = -1;
            forcePushOut = true;
            forceDirect = true;

            float inv = dist > 0.01f ? 1f / dist : 0f;
            float baseX = dx * inv;
            float baseZ = dz * inv;
            float sign = rng.NextDouble() < 0.5 ? 1f : -1f;
            float ang = sign * (MathF.PI * 0.25f); // ±45°
            float c = MathF.Cos(ang);
            float s = MathF.Sin(ang);
            st.EscapeSteerX = baseX * c - baseZ * s;
            st.EscapeSteerZ = baseX * s + baseZ * c;
            st.EscapeSteerTimerSec = 2.5f;
        }

        // L3（22s）：写入受阻记忆并触发 0 扣时认知重决策，让 AI 自己改道或放弃
        if (st.NoProgressSec >= StuckTier3Seconds && st.HighestTierTriggered < 3)
        {
            st.HighestTierTriggered = 3;
            StuckTier3Count++;
            npc.PendingStuckRecoveryThink = true;
            npc.PendingStuckRecoveryNote = $"前往{goalLabel}途中受阻";
            npc.PushMemory(elapsedSimHours, $"[路线受阻] 前往{goalLabel}途中道路拥堵或受阻，需调整路线或改换计划", 0.85f);
            // 重置无进展计时以防止同一段路反复高频刷 L3 通知
            st.NoProgressSec = 0f;
            st.BestRemainingDist = dist;
        }

        float sx = 0f, sz = 0f;
        if (st.EscapeSteerTimerSec > 0f)
        {
            st.EscapeSteerTimerSec = MathF.Max(0f, st.EscapeSteerTimerSec - dtSec);
            sx = st.EscapeSteerX;
            sz = st.EscapeSteerZ;
            forceDirect = true;
        }
        else if (st.HighestTierTriggered >= 1)
        {
            forceDirect = true;
        }

        return (forceDirect, sx, sz, forcePushOut);
    }

    /// <summary>
    /// B 层空档表演更新（严禁修改 NPCAgent.X / Z / HeadingX / HeadingZ！）：
    /// - 当 enabled == false 时立即清零全部视觉偏移与姿态覆写；
    /// - 驻足时围绕锚点做 <= 3.8m（硬钳位 <= 4.0m）微踱步，自动检测 10m 聚谈圈朝向彼此点头，并标记作业/警觉姿态。
    /// </summary>
    public void UpdateIdlePerformance(
        IReadOnlyList<NPCAgent> agents,
        CityLayout layout,
        bool enabled,
        float remainingCountdownHours,
        EvacuationHelipad? helipad,
        float dtSec,
        Random rng)
    {
        int n = agents.Count;
        if (!enabled)
        {
            for (int i = 0; i < n; i++)
            {
                var a = agents[i];
                a.VisualOffsetX = 0f;
                a.VisualOffsetZ = 0f;
                a.HasVisualHeadingOverride = false;
                a.VisualPose = NpcVisualPose.Normal;
            }
            return;
        }

        const float moveLerp = 1.0f;
        float stepLimit = VisualStrollSpeedMps * MathF.Max(0.01f, dtSec) * moveLerp;
        float maxRadius = MathF.Min(3.8f, MaxVisualAnchorRadiusMeters);
        float huddleR2 = HuddleSearchRadiusMeters * HuddleSearchRadiusMeters;

        for (int i = 0; i < n; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.VehicleId != null
                || a.ShelteredInId.HasValue || a.IsBoardedEvacAircraft
                || a.IsTrapped || a.IsShockFrozen || a.LegacyActionLockTimer > 0f)
            {
                a.VisualOffsetX = 0f;
                a.VisualOffsetZ = 0f;
                a.HasVisualHeadingOverride = false;
                a.VisualPose = NpcVisualPose.Normal;
                continue;
            }

            if (a.CelebrationAnimTimerSec > 0f)
                a.CelebrationAnimTimerSec = MathF.Max(0f, a.CelebrationAnimTimerSec - MathF.Max(0f, dtSec));

            float speed = MathF.Sqrt(a.VelX * a.VelX + a.VelZ * a.VelZ);
            if (a.TaskWorkAnimTimerSec > 0f)
                a.TaskWorkAnimTimerSec = MathF.Max(0f, a.TaskWorkAnimTimerSec - MathF.Max(0f, dtSec));

            // 正在全城欢呼/大捷欢庆期间：即使仍在缓慢行进中也保持欢呼/欢庆演出姿态（零修改逻辑位置！）
            if (a.CelebrationAnimTimerSec > 0f)
            {
                a.VisualPose = a.IsGrandCelebration ? NpcVisualPose.Celebrating : NpcVisualPose.Cheering;
                a.HasVisualHeadingOverride = false;
                if (speed > 0.25f)
                {
                    a.VisualOffsetX *= MathF.Max(0f, 1f - dtSec * 6f);
                    a.VisualOffsetZ *= MathF.Max(0f, 1f - dtSec * 6f);
                    if (_states.TryGetValue(a.Id, out var celMoveSt))
                        celMoveSt.HasAnchor = false;
                }
                continue;
            }
            if (a.IsGrandCelebration)
                a.IsGrandCelebration = false;

            var st = GetOrCreate(a.Id);
            if (st.PoseHoldRemainSec > 0f)
                st.PoseHoldRemainSec = MathF.Max(0f, st.PoseHoldRemainSec - MathF.Max(0f, dtSec));

            // 迟滞阈值：静止→行走需 >=0.60 m/s；行走→驻足需 <=0.22 m/s，并至少保持 0.65s 防高频闪跳！
            bool wantsMove = st.IsMovingPose ? speed > 0.22f : speed >= 0.60f;
            if (wantsMove != st.IsMovingPose && st.PoseHoldRemainSec <= 0f)
            {
                st.IsMovingPose = wantsMove;
                st.PoseHoldRemainSec = 0.65f;
            }

            if (st.IsMovingPose)
            {
                // 行走中平滑收拢视觉偏移归零，保证起步/奔跑时与逻辑位置严格贴合
                a.VisualOffsetX *= MathF.Max(0f, 1f - dtSec * 6f);
                a.VisualOffsetZ *= MathF.Max(0f, 1f - dtSec * 6f);
                a.HasVisualHeadingOverride = false;
                a.VisualPose = NpcVisualPose.Normal;
                if (a.TaskWorkAnimTimerSec <= 0f)
                    a.ActiveTaskKind = NpcTaskKind.None;
                st.HasAnchor = false;
                continue;
            }

            if (!st.HasAnchor || MathF.Abs(a.X - st.AnchorLogicX) > 2.5f || MathF.Abs(a.Z - st.AnchorLogicZ) > 2.5f)
            {
                st.HasAnchor = true;
                st.AnchorLogicX = a.X;
                st.AnchorLogicZ = a.Z;
                st.TargetOffsetX = 0f;
                st.TargetOffsetZ = 0f;
                st.StrollWaitSec = 1.5f + (float)rng.NextDouble() * 3.0f;
            }

            // 1. 判定当前静止情境姿态（现场任务演出 > 聚谈圈 > 警觉环视 > 常规）
            var siteTaskKind = ResolveSiteTaskKind(a, layout, helipad);
            bool isWorking = a.TaskWorkAnimTimerSec > 0f
                || a.CurrentAction is ActionType.FortifyShelter or ActionType.HoardSupplies or ActionType.HelpOthers
                || siteTaskKind != NpcTaskKind.None;

            // 寻找 10m 内 1~3 名同处静止非逃命的同伴组成聚谈圈（使用逻辑坐标保持纯净）
            int peerCount = 0;
            float sumPx = 0f, sumPz = 0f;
            for (int j = 0; j < n && peerCount < 3; j++)
            {
                if (i == j) continue;
                var o = agents[j];
                if (!o.IsAlive || o.HasEscapedRegion || o.VehicleId != null || o.ShelteredInId.HasValue || o.IsBoardedEvacAircraft) continue;
                if (o.CurrentAction == ActionType.FleeDanger) continue;
                float oSpeedSq = o.VelX * o.VelX + o.VelZ * o.VelZ;
                if (oSpeedSq > 0.36f) continue;
                if (DistanceSq(a.X, a.Z, o.X, o.Z) <= huddleR2)
                {
                    sumPx += o.X;
                    sumPz += o.Z;
                    peerCount++;
                }
            }

            if (isWorking)
            {
                a.VisualPose = NpcVisualPose.Working;
                if (a.TaskWorkAnimTimerSec <= 0f)
                    a.ActiveTaskKind = siteTaskKind != NpcTaskKind.None ? siteTaskKind : InferFallbackTaskKind(a);
            }
            else if (peerCount >= 1)
            {
                a.VisualPose = NpcVisualPose.Chatting;
                a.ActiveTaskKind = NpcTaskKind.None;
                float cx = sumPx / peerCount;
                float cz = sumPz / peerCount;
                float hx = cx - a.X;
                float hz = cz - a.Z;
                float hLen = MathF.Sqrt(hx * hx + hz * hz);
                if (hLen > 0.3f)
                {
                    a.VisualHeadingX = hx / hLen;
                    a.VisualHeadingZ = hz / hLen;
                    a.HasVisualHeadingOverride = true;
                }
            }
            else if (a.Role == AgentRole.Police || a.DisasterConfidence >= 0.55f || (a.IsSaboteur && remainingCountdownHours > 0f))
            {
                a.VisualPose = NpcVisualPose.AlertScan;
                a.ActiveTaskKind = NpcTaskKind.None;
                a.HasVisualHeadingOverride = false;
            }
            else
            {
                a.VisualPose = NpcVisualPose.Normal;
                a.ActiveTaskKind = NpcTaskKind.None;
                a.HasVisualHeadingOverride = false;
            }

            // 2. 锚点微踱步（仅修改 VisualOffsetX/Z，且严格钳位 <= 1.6m；严禁微踱步把人拖近建筑墙根 < 2.2m！）
            st.StrollWaitSec -= dtSec;
            if (st.StrollWaitSec <= 0f)
            {
                st.StrollWaitSec = 4.5f + (float)rng.NextDouble() * 3.5f;
                float pickRadius = a.VisualPose == NpcVisualPose.Working
                    ? 0.4f
                    : (a.VisualPose == NpcVisualPose.Chatting ? 0.6f : MathF.Min(1.6f, maxRadius));
                float ang = (float)(rng.NextDouble() * Math.PI * 2.0);
                float rad = (float)rng.NextDouble() * pickRadius;
                float candOx = MathF.Cos(ang) * rad;
                float candOz = MathF.Sin(ang) * rad;

                // 若候选视觉落脚点落入任意建筑外墙 2.2m 缓冲内，直接放弃微踱步停在原位，彻底杜绝贴墙面向墙壁点头
                if (layout.IsInsideAnyBuilding(a.X + candOx, a.Z + candOz, padding: 2.2f))
                {
                    st.TargetOffsetX = 0f;
                    st.TargetOffsetZ = 0f;
                }
                else
                {
                    ClampOffset(ref candOx, ref candOz, MaxVisualAnchorRadiusMeters);
                    st.TargetOffsetX = candOx;
                    st.TargetOffsetZ = candOz;
                }
            }

            float odx = st.TargetOffsetX - a.VisualOffsetX;
            float odz = st.TargetOffsetZ - a.VisualOffsetZ;
            float oDist = MathF.Sqrt(odx * odx + odz * odz);
            if (oDist > 0.02f)
            {
                float move = MathF.Min(oDist, stepLimit);
                float nx = a.VisualOffsetX + (odx / oDist) * move;
                float nz = a.VisualOffsetZ + (odz / oDist) * move;
                ClampOffset(ref nx, ref nz, MaxVisualAnchorRadiusMeters);
                a.VisualOffsetX = nx;
                a.VisualOffsetZ = nz;

                if (a.VisualPose != NpcVisualPose.Chatting)
                {
                    a.VisualHeadingX = odx / oDist;
                    a.VisualHeadingZ = odz / oDist;
                    a.HasVisualHeadingOverride = true;
                }
            }
        }
    }

    private static NpcTaskKind ResolveSiteTaskKind(NPCAgent a, CityLayout layout, EvacuationHelipad? helipad)
    {
        const float siteR2 = 26f * 26f;
        if (helipad != null && DistanceSq(a.X, a.Z, helipad.X, helipad.Z) <= siteR2)
            return NpcTaskKind.Repair;
        if (DistanceSq(a.X, a.Z, layout.HospitalPoint.X, layout.HospitalPoint.Z) <= siteR2)
            return NpcTaskKind.Medical;
        if (DistanceSq(a.X, a.Z, layout.LibraryPoint.X, layout.LibraryPoint.Z) <= siteR2)
            return NpcTaskKind.Research;
        if (DistanceSq(a.X, a.Z, layout.SupermarketPoint.X, layout.SupermarketPoint.Z) <= siteR2)
            return NpcTaskKind.Supply;

        // 仅当市民带着明确目的地并真实抵达目标 26m 内，才进入对应现场任务演出（绝不把半路静止误判为干活）
        if (a.MovePlan is { Mode: MoveMode.GotoLandmark } mp && !string.IsNullOrWhiteSpace(mp.Landmark))
        {
            string lm = mp.Landmark.Trim().ToLowerInvariant();
            if (layout.TryResolveLandmarkPoint(lm, out float lx, out float lz,
                    helipad?.X ?? 0f, helipad?.Z ?? 0f, hasHelipad: helipad != null)
                && DistanceSq(a.X, a.Z, lx, lz) <= siteR2)
            {
                return lm switch
                {
                    "hospital" => NpcTaskKind.Medical,
                    "library" => NpcTaskKind.Research,
                    "supermarket" => NpcTaskKind.Supply,
                    "helipad" => NpcTaskKind.Repair,
                    "center" => NpcTaskKind.Command,
                    _ => InferFallbackTaskKind(a)
                };
            }
        }
        if (a.MovePlan is { Mode: MoveMode.GotoPoint, TargetX: float tx, TargetZ: float tz }
            && DistanceSq(a.X, a.Z, tx, tz) <= 22f * 22f)
        {
            return InferFallbackTaskKind(a);
        }
        return NpcTaskKind.None;
    }

    private static NpcTaskKind InferFallbackTaskKind(NPCAgent a)
    {
        if (a.CurrentAction == ActionType.HoardSupplies) return NpcTaskKind.Supply;
        if (a.CurrentAction == ActionType.FortifyShelter) return NpcTaskKind.Repair;
        if (a.IsKol || a.Role == AgentRole.CommunityLeader) return NpcTaskKind.Command;
        if (a.Role == AgentRole.Doctor) return NpcTaskKind.Medical;
        if (a.Role == AgentRole.Engineer) return NpcTaskKind.Repair;
        if (a.Role == AgentRole.Police) return NpcTaskKind.Rescue;
        if (a.CurrentAction == ActionType.HelpOthers) return NpcTaskKind.Rescue;
        return NpcTaskKind.Research;
    }

    private static void ClampOffset(ref float ox, ref float oz, float maxR)
    {
        float d2 = ox * ox + oz * oz;
        if (d2 > maxR * maxR)
        {
            float inv = maxR / MathF.Sqrt(d2);
            ox *= inv;
            oz *= inv;
        }
    }

    private static float DistanceSq(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx;
        float dz = az - bz;
        return dx * dx + dz * dz;
    }
}
