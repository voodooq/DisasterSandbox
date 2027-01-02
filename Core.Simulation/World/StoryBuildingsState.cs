using Core.Simulation.Agents;
using Core.Simulation.Crises;
using Core.Simulation.Traffic;

namespace Core.Simulation.World;

/// <summary>
/// 方案 B 剧情建筑高光事件（供 BroadcastEventBus / AutoDirector / VFX / 2D 告警带与 .jsonl 统一消费）
/// </summary>
public enum StoryBuildingEventKind : byte
{
    PharmacyDepleted = 0,
    PowerOutage = 1,
    PowerRestored = 2,
    WorkshopCrafted = 3,
    WorkshopDepleted = 4,
    RadarOmenLocked = 5,
    RadarClueDebunked = 6,
    SupermarketDepleted = 7
}

public sealed record StoryBuildingEvent(
    StoryBuildingEventKind Kind,
    string BuildingId,
    string EventName,
    string Headline,
    int PrimaryNpcId,
    float WorldX,
    float WorldZ,
    float FocusX,
    float FocusZ,
    bool IsHighPriority);

/// <summary>
/// 方案 B 四大新增剧情建筑的有限守恒物理状态与结算内核（纯 C#、零 LLM 依赖、严格遵守物理诚实与零作弊）：
/// - 社区药店 pharmacy：有限急救药库存（快速止血 + 回血 + 抗毒/减伤缓冲，绝不发口粮）；
/// - 气象预警与变电塔 power_station：供电在线状态与完整度（0~100，灾变或内奸破坏跳闸，市民到场抢修恢复防死锁）；
/// - 五金工坊 workshop：有限建材备件池（强化打造工具耐久/效能 + 维修/补油附近车辆）；
/// - 海岸观潮雷达哨 radar_station：T-12h 前兆锁定与假线索证伪（受 PowerOnline 影响，断电降级为近距目视）。
/// </summary>
public sealed class StoryBuildingsState
{
    public int PharmacyInitialStock { get; private set; }
    public int PharmacyStock { get; private set; }
    public bool PharmacyDepleted => PharmacyStock <= 0;
    public bool PharmacyDepletedAnnounced { get; private set; }

    public bool PowerOnline { get; private set; } = true;
    public float PowerIntegrity { get; private set; } = 100f;
    public bool PowerOutageAnnounced { get; private set; }
    public float LastPowerSabotageSimHour { get; private set; } = -99f;

    public int WorkshopInitialParts { get; private set; }
    public int WorkshopParts { get; private set; }
    public bool WorkshopDepleted => WorkshopParts <= 0;
    public bool WorkshopDepletedAnnounced { get; private set; }
    public float WorkshopCraftPulseSec { get; private set; }
    public float WorkshopCraftProgressRatio { get; private set; }
    public int WorkshopLastCrafterId { get; private set; } = -1;

    public bool RadarOmenLocked { get; private set; }
    public string RadarOmenSummary { get; private set; } = string.Empty;
    public float RadarPulseSec { get; private set; }

    private readonly Dictionary<int, float> _lastPharmacyUseSimHour = new();
    private readonly Dictionary<int, float> _pharmacyAntidoteUntilSimHour = new();
    private readonly Dictionary<int, float> _lastRadarScanSimHour = new();
    private readonly Dictionary<int, float> _lastVehicleRepairSimHour = new();

    public void Initialize(int populationCount)
    {
        PharmacyInitialStock = Math.Clamp(populationCount / 2 + 2, 8, 22);
        PharmacyStock = PharmacyInitialStock;
        PharmacyDepletedAnnounced = false;

        PowerOnline = true;
        PowerIntegrity = 100f;
        PowerOutageAnnounced = false;
        LastPowerSabotageSimHour = -99f;

        WorkshopInitialParts = Math.Clamp(populationCount / 2, 6, 18);
        WorkshopParts = WorkshopInitialParts;
        WorkshopDepletedAnnounced = false;
        WorkshopCraftPulseSec = 0f;
        WorkshopCraftProgressRatio = 0f;
        WorkshopLastCrafterId = -1;

        RadarOmenLocked = false;
        RadarOmenSummary = string.Empty;
        RadarPulseSec = 0f;

        _lastPharmacyUseSimHour.Clear();
        _pharmacyAntidoteUntilSimHour.Clear();
        _lastRadarScanSimHour.Clear();
        _lastVehicleRepairSimHour.Clear();
    }

    public bool HasPharmacyProtection(int npcId, float elapsedSimHours) =>
        _pharmacyAntidoteUntilSimHour.TryGetValue(npcId, out float until) && elapsedSimHours < until;

    /// <summary>
    /// 供 6 步破局最终部署与雷达远程测距读取供电倍率（断电不永久锁死，仅施加真实物理减速惩罚）
    /// </summary>
    public float DeploymentPowerMultiplier => PowerOnline ? 1.0f : 0.45f;

    /// <summary>
    /// 外部灾变（磁暴/雷击/怪兽吐息等）对变电预警塔造成的真实物理损毁
    /// </summary>
    public void DamagePowerStation(
        CityLayout layout,
        float damage,
        string reason,
        float elapsedSimHours,
        Action<StoryBuildingEvent>? emit,
        int causeNpcId = -1)
    {
        if (damage <= 0f || !PowerOnline) return;
        PowerIntegrity = MathF.Max(0f, PowerIntegrity - damage);
        if (PowerIntegrity <= 0.01f)
        {
            PowerIntegrity = 0f;
            PowerOnline = false;
            PowerOutageAnnounced = true;
            LastPowerSabotageSimHour = elapsedSimHours;
            emit?.Invoke(new StoryBuildingEvent(
                StoryBuildingEventKind.PowerOutage,
                "power_station",
                "power_outage",
                $"变电预警塔跳闸断电（{reason}），急需人员赴东北塔抢修",
                causeNpcId,
                layout.PowerStationPoint.X, layout.PowerStationPoint.Z,
                layout.PowerStationPoint.X, layout.PowerStationPoint.Z,
                IsHighPriority: true));
        }
    }

    /// <summary>
    /// 暗流内奸在 <= 20m 内蓄意破坏变电预警塔（严格遵守身份、冷却 >= 2.0h 与现场目击传播）
    /// </summary>
    public bool TrySabotagePowerStation(
        NPCAgent actor,
        CityLayout layout,
        IReadOnlyList<NPCAgent> allAgents,
        float elapsedSimHours,
        Action<StoryBuildingEvent>? emit,
        out string rejectedReason)
    {
        rejectedReason = string.Empty;
        if (!actor.IsSaboteur || actor.IsExposedOrExpelled || !actor.IsAlive || actor.HasEscapedRegion)
        {
            rejectedReason = "invalid_actor";
            return false;
        }
        if (!PowerOnline)
        {
            rejectedReason = "already_offline";
            return false;
        }
        if (elapsedSimHours - LastPowerSabotageSimHour < 2.0f || elapsedSimHours - actor.LastSabotageSimHour < SaboteurHelper.SabotageCooldownHours)
        {
            rejectedReason = "cooldown";
            return false;
        }

        float dx = actor.X - layout.PowerStationPoint.X;
        float dz = actor.Z - layout.PowerStationPoint.Z;
        if (dx * dx + dz * dz > 20f * 20f)
        {
            rejectedReason = "too_far";
            return false;
        }

        actor.LastSabotageSimHour = elapsedSimHours;
        actor.SabotageCount++;
        actor.PushMemory(elapsedSimHours, "暗中破坏东北变电预警塔，触发全城跳闸停电", 0.90f);

        // 严格目击传播：22m 内清醒市民可察觉可疑行径
        for (int i = 0; i < allAgents.Count; i++)
        {
            var peer = allAgents[i];
            if (!peer.IsAlive || peer.HasEscapedRegion || peer.Id == actor.Id) continue;
            float pdx = peer.X - actor.X;
            float pdz = peer.Z - actor.Z;
            if (pdx * pdx + pdz * pdz <= 22f * 22f)
            {
                bool clear = peer.Traits.Skepticism >= 0.45f || (pdx * pdx + pdz * pdz <= 12f * 12f);
                peer.PushMemory(
                    elapsedSimHours,
                    clear
                        ? $"目击 {actor.Occupation}{actor.Name} 在东北变电塔旁动手破坏导致跳闸！"
                        : $"变电塔跳闸前瞥见一名{actor.Occupation}匆忙离开配电箱",
                    0.92f);
            }
        }

        DamagePowerStation(layout, 100f, "疑似线路遭蓄意破坏", elapsedSimHours, emit, actor.Id);
        return true;
    }

    /// <summary>
    /// 在五金工坊 18m 内造物时消耗 1 份有限建材备件，返回强化后的新工具对象并触发高亮演出
    /// </summary>
    public CraftedTool TryApplyWorkshopCraftBonus(
        NPCAgent inventor,
        CraftedTool tool,
        CityLayout layout,
        float elapsedSimHours,
        Action<StoryBuildingEvent>? emit,
        bool compactLivePacing = false)
    {
        if (WorkshopParts <= 0) return tool;
        float dx = inventor.X - layout.WorkshopPoint.X;
        float dz = inventor.Z - layout.WorkshopPoint.Z;
        if (dx * dx + dz * dz > 18f * 18f) return tool;

        WorkshopParts = Math.Max(0, WorkshopParts - 1);
        WorkshopCraftPulseSec = compactLivePacing ? 2.5f : 4.0f;
        WorkshopCraftProgressRatio = 1.0f;
        WorkshopLastCrafterId = inventor.Id;

        var upgraded = new CraftedTool
        {
            Name = tool.Name,
            Description = tool.Description,
            CreatorName = tool.CreatorName,
            CreatorOccupation = tool.CreatorOccupation,
            FireSuppression = MathF.Min(1f, tool.FireSuppression * 1.18f),
            MedicalProtection = MathF.Min(1f, tool.MedicalProtection * 1.18f),
            CombatPower = MathF.Min(1f, tool.CombatPower * 1.18f),
            BlastShielding = MathF.Min(1f, tool.BlastShielding * 1.18f),
            MobilityUtility = MathF.Min(1f, tool.MobilityUtility * 1.18f),
            Durability = 1.0f
        };

        inventor.TriggerTaskPerformance(NpcTaskKind.Repair, compactLivePacing ? 8.5f : 14.0f);
        inventor.PushMemory(elapsedSimHours, $"在五金工坊消耗 1 份备件强化【{upgraded.Name}】（余备件 {WorkshopParts} 份）", 0.88f);
        emit?.Invoke(new StoryBuildingEvent(
            StoryBuildingEventKind.WorkshopCrafted,
            "workshop",
            "workshop_crafted",
            $"五金工坊出炉：{inventor.Occupation}{inventor.Name} 强化打造【{upgraded.Name}】",
            inventor.Id,
            layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
            layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
            IsHighPriority: true));

        if (WorkshopParts <= 0 && !WorkshopDepletedAnnounced)
        {
            WorkshopDepletedAnnounced = true;
            emit?.Invoke(new StoryBuildingEvent(
                StoryBuildingEventKind.WorkshopDepleted,
                "workshop",
                "workshop_depleted",
                "五金工坊备件已耗尽，后续打造与修车无工坊加成",
                -1,
                layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
                layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
                IsHighPriority: false));
        }
        return upgraded;
    }

    /// <summary>
    /// 推进全部 4 栋新剧情建筑每帧物理交互（严格不发口粮、有限守恒）
    /// </summary>
    public void Step(
        CityLayout layout,
        IReadOnlyList<NPCAgent> agents,
        IReadOnlyList<VehicleAgent> vehicles,
        CrisisSolutionPlan? crisisPlan,
        float remainingCountdownHours,
        float elapsedSimHours,
        float dtSec,
        bool hasActiveOmen,
        string omenSummary,
        float omenFocusX,
        float omenFocusZ,
        Action<StoryBuildingEvent>? emit,
        bool compactLivePacing = false)
    {
        // 直播紧凑模式下各类建筑动作时长与冷却统一缩短约 40%，非直播模式保持 1.0x 原样
        float durationMul = compactLivePacing ? 0.60f : 1.0f;
        float pharmacyCooldown = 0.8f * durationMul;
        float radarCooldown = 1.0f * durationMul;
        float carRepairCooldown = 1.5f * durationMul;

        if (WorkshopCraftPulseSec > 0f)
        {
            WorkshopCraftPulseSec = MathF.Max(0f, WorkshopCraftPulseSec - dtSec);
            if (WorkshopCraftPulseSec <= 0.01f) WorkshopCraftProgressRatio = 0f;
        }
        if (RadarPulseSec > 0f)
            RadarPulseSec = MathF.Max(0f, RadarPulseSec - dtSec);

        // 1) 社区药店：<= 18m 受伤/流血/高恐慌市民限量领药（绝不发口粮！）
        const float interactR2 = 18f * 18f;
        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft || a.ShelteredInId.HasValue || a.VehicleId != null)
                continue;

            // A. 社区药店
            if (PharmacyStock > 0)
            {
                float pdx = a.X - layout.PharmacyPoint.X;
                float pdz = a.Z - layout.PharmacyPoint.Z;
                if (pdx * pdx + pdz * pdz <= interactR2)
                {
                    bool needsMed = a.IsBleeding || a.Health < 0.85f || a.Panic > 0.45f;
                    if (needsMed && (!_lastPharmacyUseSimHour.TryGetValue(a.Id, out float lastMed) || elapsedSimHours - lastMed >= pharmacyCooldown))
                    {
                        PharmacyStock = Math.Max(0, PharmacyStock - 1);
                        _lastPharmacyUseSimHour[a.Id] = elapsedSimHours;
                        _pharmacyAntidoteUntilSimHour[a.Id] = elapsedSimHours + 2.5f;
                        a.IsBleeding = false;
                        a.BleedingSeverity = 0f;
                        a.Health = MathF.Min(1f, a.Health + 0.22f);
                        a.Panic = MathF.Max(0f, a.Panic - 0.25f);
                        a.TriggerTaskPerformance(NpcTaskKind.Medical, 12.0f * durationMul);
                        a.PushMemory(elapsedSimHours, $"在社区药店领到应急药品并完成包扎（余药 {PharmacyStock} 份）", 0.84f);

                        if (PharmacyStock <= 0 && !PharmacyDepletedAnnounced)
                        {
                            PharmacyDepletedAnnounced = true;
                            emit?.Invoke(new StoryBuildingEvent(
                                StoryBuildingEventKind.PharmacyDepleted,
                                "pharmacy",
                                "pharmacy_depleted",
                                "药荒警报：社区药店急救药品已领空，伤员请转赴医院",
                                a.Id,
                                layout.PharmacyPoint.X, layout.PharmacyPoint.Z,
                                layout.PharmacyPoint.X, layout.PharmacyPoint.Z,
                                IsHighPriority: false));
                        }
                    }
                }
            }

            // B. 东北变电预警塔：断电时允许工程师或普通市民到场抢修复电（防永久死锁）
            if (!PowerOnline)
            {
                float tx = a.X - layout.PowerStationPoint.X;
                float tz = a.Z - layout.PowerStationPoint.Z;
                if (tx * tx + tz * tz <= interactR2)
                {
                    bool isTech = a.Role == AgentRole.Engineer
                        || a.Occupation.Contains("电", StringComparison.Ordinal)
                        || a.Occupation.Contains("工程", StringComparison.Ordinal)
                        || a.Occupation.Contains("通信", StringComparison.Ordinal)
                        || a.Occupation.Contains("汽修", StringComparison.Ordinal);
                    float repairRate = isTech
                        ? (compactLivePacing ? 23.0f : 14.0f)
                        : (compactLivePacing ? 8.5f : 5.0f);
                    PowerIntegrity = MathF.Min(100f, PowerIntegrity + repairRate * dtSec);
                    a.TriggerTaskPerformance(NpcTaskKind.Repair, 8.0f * durationMul);
                    if (PowerIntegrity >= 100f)
                    {
                        PowerOnline = true;
                        PowerOutageAnnounced = false;
                        a.PushMemory(elapsedSimHours, "成功抢修东北变电预警塔，全城恢复供电与雷达远程监测！", 0.92f);
                        emit?.Invoke(new StoryBuildingEvent(
                            StoryBuildingEventKind.PowerRestored,
                            "power_station",
                            "power_restored",
                            $"恢复供电：{a.Occupation}{a.Name} 抢修完成，全城照明与雷达恢复",
                            a.Id,
                            layout.PowerStationPoint.X, layout.PowerStationPoint.Z,
                            layout.PowerStationPoint.X, layout.PowerStationPoint.Z,
                            IsHighPriority: false));
                    }
                }
            }

            // C. 海岸观潮雷达哨：T-12h 前兆锁定与假线索证伪（断电降级为近距目视核查）
            float rdx = a.X - layout.RadarStationPoint.X;
            float rdz = a.Z - layout.RadarStationPoint.Z;
            if (rdx * rdx + rdz * rdz <= interactR2
                && (!_lastRadarScanSimHour.TryGetValue(a.Id, out float lastScan) || elapsedSimHours - lastScan >= radarCooldown))
            {
                bool omenReady = hasActiveOmen || (remainingCountdownHours > 0f && remainingCountdownHours <= 12.0f);
                if (omenReady && !RadarOmenLocked)
                {
                    RadarOmenLocked = true;
                    RadarPulseSec = compactLivePacing ? 5.0f : 8.0f;
                    RadarOmenSummary = string.IsNullOrWhiteSpace(omenSummary)
                        ? "海岸雷达锁定外围异常波动，请高度戒备"
                        : omenSummary;
                    _lastRadarScanSimHour[a.Id] = elapsedSimHours;
                    a.TriggerTaskPerformance(NpcTaskKind.Research, 12.0f * durationMul);
                    string modeNote = PowerOnline ? "雷达远程确认" : "断电降级目视核查";
                    a.PushMemory(elapsedSimHours, $"在海岸观潮哨({modeNote})锁定前兆：{RadarOmenSummary}", 0.92f);
                    emit?.Invoke(new StoryBuildingEvent(
                        StoryBuildingEventKind.RadarOmenLocked,
                        "radar_station",
                        "radar_omen_locked",
                        $"前兆警报：{a.Name} 通过海岸雷达锁定异常（{RadarOmenSummary}）",
                        a.Id,
                        layout.RadarStationPoint.X, layout.RadarStationPoint.Z,
                        omenFocusX, omenFocusZ,
                        IsHighPriority: true));
                }

                // 在线供电状态下可额外揭穿 1 条尚未识破的假线索（标记 [已证伪]）
                if (PowerOnline && crisisPlan != null && TryDebunkOnePoisonedClue(crisisPlan, out string debunked))
                {
                    _lastRadarScanSimHour[a.Id] = elapsedSimHours;
                    RadarPulseSec = MathF.Max(RadarPulseSec, compactLivePacing ? 3.0f : 4.5f);
                    a.TriggerTaskPerformance(NpcTaskKind.Research, 10.0f * durationMul);
                    a.PushMemory(elapsedSimHours, $"海岸雷达比对实测数据，证伪假线索：{debunked}", 0.88f);
                    emit?.Invoke(new StoryBuildingEvent(
                        StoryBuildingEventKind.RadarClueDebunked,
                        "radar_station",
                        "radar_clue_debunked",
                        $"雷达证伪：{a.Name} 拆穿一条误导线索",
                        a.Id,
                        layout.RadarStationPoint.X, layout.RadarStationPoint.Z,
                        layout.RadarStationPoint.X, layout.RadarStationPoint.Z,
                        IsHighPriority: false));
                }
            }
        }

        // 2) 五金工坊车辆维修补油：<= 22m 低油/抛锚车消耗 1 份备件修复
        if (WorkshopParts > 0)
        {
            const float carRepairR2 = 22f * 22f;
            for (int vIdx = 0; vIdx < vehicles.Count && WorkshopParts > 0; vIdx++)
            {
                var v = vehicles[vIdx];
                if (!v.OutOfFuel && v.FuelRatio >= 0.45f) continue;
                float vdx = v.X - layout.WorkshopPoint.X;
                float vdz = v.Z - layout.WorkshopPoint.Z;
                if (vdx * vdx + vdz * vdz > carRepairR2) continue;
                if (_lastVehicleRepairSimHour.TryGetValue(v.Id, out float lastRep) && elapsedSimHours - lastRep < carRepairCooldown)
                    continue;

                WorkshopParts = Math.Max(0, WorkshopParts - 1);
                _lastVehicleRepairSimHour[v.Id] = elapsedSimHours;
                v.Fuel = MathF.Max(v.Fuel, v.MaxFuel * 0.75f);
                v.OutOfFuel = false;
                if (WorkshopParts <= 0 && !WorkshopDepletedAnnounced)
                {
                    WorkshopDepletedAnnounced = true;
                    emit?.Invoke(new StoryBuildingEvent(
                        StoryBuildingEventKind.WorkshopDepleted,
                        "workshop",
                        "workshop_depleted",
                        "五金工坊备件已耗尽，后续无法再修车或强化工具",
                        -1,
                        layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
                        layout.WorkshopPoint.X, layout.WorkshopPoint.Z,
                        IsHighPriority: false));
                }
            }
        }
    }

    private static bool TryDebunkOnePoisonedClue(CrisisSolutionPlan plan, out string debunked)
    {
        debunked = string.Empty;
        for (int i = 0; i < plan.PoisonedClues.Count; i++)
        {
            var pc = plan.PoisonedClues[i];
            if (pc.IsDiscredited || string.IsNullOrWhiteSpace(pc.ClueText)) continue;
            pc.IsDiscredited = true;
            debunked = pc.ClueText;
            for (int j = 0; j < plan.DiscoveredClues.Count; j++)
            {
                if (string.Equals(plan.DiscoveredClues[j], pc.ClueText, StringComparison.Ordinal))
                {
                    plan.DiscoveredClues[j] = $"[已证伪] {pc.ClueText}";
                    break;
                }
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// 仅在存在异常或与当前市民直接相关时返回 <= 45 字的紧凑 cityInfra（正常且无关返回 null，0 额外 Token）
    /// </summary>
    public string? BuildCompactInfraHint(NPCAgent me)
    {
        var parts = new List<string>(3);
        if (!PowerOnline)
            parts.Add($"供电中断(去power_station抢修,{PowerIntegrity:F0}%)");
        if (PharmacyStock <= 0 && (me.IsBleeding || me.Health < 0.85f))
            parts.Add("药店告急(转hospital)");
        else if (PharmacyStock > 0 && (me.IsBleeding || me.Health < 0.75f))
            parts.Add($"药店余{PharmacyStock}份");
        if (RadarOmenLocked)
            parts.Add("雷达已锁定外围前兆");
        if (WorkshopParts <= 0 && me.EquippedTool == null)
            parts.Add("工坊备件空");
        if (parts.Count == 0) return null;
        string s = string.Join("/", parts);
        return s.Length > 45 ? s[..45] : s;
    }
}
