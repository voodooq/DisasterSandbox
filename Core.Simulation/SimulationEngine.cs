using System.Diagnostics;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.Spatial;
using Core.Simulation.Traffic;
using Core.Simulation.UtilityAI;
using Core.Simulation.World;

namespace Core.Simulation;

/// <summary>
/// 沙盒单局终局状态：进行中 / 灾难一方获胜（全员覆灭）/ 人类幸存 / 齐心协力灾前成功化解危机！
/// </summary>
public enum SimulationEndState
{
    Running = 0,
    DisasterVictory = 1,
    SurvivorsVictory = 2,
    DisasterAvertedVictory = 3
}

public sealed class SimulationEngine
{
    /// <summary>
    /// 默认游戏时间流逝比率：1 模拟小时 = 15 真实物理秒（使真实 m/s 步行与车速完美契合 24h 倒计时）
    /// </summary>
    public const float DefaultSimHoursPerSec = 1f / 15f;
    /// <summary>
    /// 纯 AI 单人真流式模式下的推荐基础时钟流速（32 现实秒 = 1 模拟小时，28h 灾前约 15 分钟），
    /// 让本地 35B 单并发流式在灾前有充裕算力轮询全城 50 位独立灵魂，避免“算力剥夺”导致的未觉醒停滞。
    /// </summary>
    public const float PureAiSimHoursPerSec = 1f / 32f;

    public WorldScaleConfig Config { get; }
    public CityLayout Layout { get; }
    public NavigationGrid NavGrid { get; }
    public WorldGridState Grid { get; }
    public RoadGraph Roads { get; }
    public KolSystem Kols { get; }
    public List<NPCAgent> Agents { get; }
    public List<AppearanceGene> AppearanceGenes { get; }
    public List<VehicleAgent> Vehicles { get; }
    public List<IDisasterModule> Disasters { get; } = new();

    public float RemainingCountdownHours { get; private set; }
    public float ElapsedSimHours { get; private set; }
    public float SocialChaosLevel { get; private set; }
    public int AliveCount { get; private set; }
    public SimulationEndState EndState { get; private set; } = SimulationEndState.Running;
    public bool IsCompleted => EndState != SimulationEndState.Running;

    /// <summary>
    /// 纯观察者上帝战报库（DisasterArchiveLibrary.json）：仅用于玩家 UI 复盘面板，彻底切断 NPC 世界内读取通道！
    /// </summary>
    public DisasterArchiveLibrary? ArchiveLibrary { get; set; }
    /// <summary>
    /// 跨局火种血脉持久化仓库（TorchLineageBank.json）与局内 POV/传火管理器
    /// </summary>
    public Narrative.TorchLineageBank? TorchBank { get; set; }
    public Narrative.TorchLineageManager Torch { get; } = new();
    public event Action<Narrative.TorchRelayRecord>? OnTorchRelayed;
    public event Action<Narrative.ArcBeat, int>? OnPovArcBeatTriggered;
    public event Action<Broadcast.RelicAwakeningBanner>? OnRelicAwakened;
    private readonly Broadcast.RelicAwakeningTracker _relicAwakeningTracker = new();
    private readonly Live.BroadcastContentGuard _relicGuard = new();
    /// <summary>
    /// 最近一次触发 POV 主角弧光的互动对方 NPC ID（供调度器连携唤醒对手戏，无互动对方时为 -1）
    /// </summary>
    public int LastPovInteractionPeerNpcId { get; private set; } = -1;

    /// <summary>
    /// 仅当事件当事者为现役 POV 主角时驱动成长弧光与动态羁绊追踪（零作弊、零干扰其他 NPC）
    /// </summary>
    private void NotifyPovArcEvent(
        int actorNpcId,
        Narrative.ArcEventKind kind,
        string summary,
        int peerNpcId = -1,
        string peerName = "",
        Narrative.PovBondKind? bondKind = null,
        int bondWeight = 1)
    {
        if (!Torch.IsActive || actorNpcId != Torch.CurrentBearerNpcId) return;
        if (actorNpcId < 0 || actorNpcId >= Agents.Count) return;
        var actor = Agents[actorNpcId];
        LastPovInteractionPeerNpcId = (peerNpcId >= 0 && peerNpcId != actorNpcId) ? peerNpcId : -1;
        bool shouldEmit = Torch.Arc.RecordEvent(kind, ElapsedSimHours, summary, out var beat);
        if (bondKind.HasValue && peerNpcId >= 0 && peerNpcId != actorNpcId && !string.IsNullOrWhiteSpace(peerName))
        {
            int evtId = beat.EventId > 0 ? beat.EventId : Torch.Arc.AllocateExternalEventId();
            Torch.Bonds.RecordInteraction(bondKind.Value, peerNpcId, peerName, bondWeight, evtId);
        }
        if (shouldEmit && beat.EventId > 0)
        {
            TelemetryLogger?.LogPovArcBeat(ElapsedSimHours, RemainingCountdownHours, actor.Id, actor.Name, Torch.Arc, beat);
            OnPovArcBeatTriggered?.Invoke(beat, actor.Id);
        }
    }

    /// <summary>
    /// 世界内跨世代物理遗物仓库（CivilizationRelicBank.json）：城市资料馆仅读取其中 IsCatalogedInArchive == true 的真实传世记录
    /// </summary>
    public CivilizationRelicBank? RelicBank { get; set; }
    /// <summary>
    /// 本世代地图上存世的物理遗物（含前世遗留未入库废墟遗物 + 本世新创建遗物，供考古发掘与 3D 信标呈现）
    /// </summary>
    public List<CivilizationRelic> ActiveWorldRelics { get; } = new(24);
    /// <summary>
    /// 本世代由 NPC 自主新创建的物理留痕列表（终局参与物理抗毁与熵增结算）
    /// </summary>
    public List<CivilizationRelic> CurrentRunCreatedRelics { get; } = new(16);
    public RelicSettlementSummary? LastRelicSettlement { get; private set; }
    /// <summary>
    /// 可选挂载的自动测试日志落盘器（默认 null，零额外开销且不影响仿真确定性）
    /// </summary>
    public RunTelemetryLogger? TelemetryLogger { get; set; }
    private bool _disasterBurstTelemetryLogged;
    private float _relicStepTimerSec;
    /// <summary>
    /// 可选挂载的跨轮次「幸存者代际传承仓库」，用于老兵保留记忆复生、新人补满人口与多轮存活趋势分析
    /// </summary>
    public SurvivorLineageStore? LineageStore { get; }
    public int GenerationNumber { get; }
    public int StartingVeteranCount { get; private set; }
    public int StartingNewcomerCount { get; private set; }
    public GenerationRunMetric? LastGenerationMetric { get; private set; }

    /// <summary>
    /// 线索突破与全城大捷庆祝演出事件（由表现层消费，驱动屏幕正中文字特写、全员欢呼与 3D 烟花彩带秀）
    /// </summary>
    public readonly record struct CelebrationEvent(
        bool IsGrandVictory,
        int SolvedCount,
        int TotalCount,
        string Title,
        string SolverSummary,
        int LeadNpcId,
        float X,
        float Z,
        int AliveCount,
        int TotalAgents);

    /// <summary>
    /// 本局动态随机生成的隐藏灾前化解危机方案（局中保密，待 AI 交流摸索或终局揭晓）
    /// </summary>
    public CrisisSolutionPlan? CrisisPlan { get; private set; }
    public List<CelebrationEvent> PendingCelebrationEvents { get; } = new(8);
    public List<ArchiveTimelineStep> TimelineLog { get; } = new(48);
    public ArchiveSaveOutcome? LastArchiveOutcome { get; private set; }
    public int ArchiveStudiesThisRun { get; private set; }
    public int KnowledgeTeachingsThisRun { get; private set; }
    public int MutualAidSavesThisRun { get; private set; }
    public int DistressCallsThisRun { get; private set; }
    /// <summary>
    /// 全城由 NPC 消耗物资与工具自发建造的物理防空洞 / 抗毒隔离舱 / 防火堡垒列表
    /// </summary>
    public List<BuiltShelter> BuiltShelters { get; } = new(16);
    /// <summary>
    /// 城郊固定应急停机坪与 8 座应急直升机（每局 1 架次，唯一可彻底脱离受灾城市的特殊载具枢纽）
    /// </summary>
    public EvacuationHelipad Helipad { get; }
    /// <summary>
    /// 全灾种统一登场与满破拦截演出状态机（零改动 Engine.TimeScale）
    /// </summary>
    public DisasterOnsetDirector OnsetDirector { get; } = new();
    /// <summary>
    /// 撞击帧（~3.5s）落地瞬间待表现层以 P0 零扣时唤醒的最近目击存活市民队列
    /// </summary>
    public Queue<DisasterOnsetImpactEvent> PendingOnsetImpactWitnesses { get; } = new();
    private bool[]? _onsetAliveGuardSnapshot;

    /// <summary>
    /// P1 NPC 动态增强器（步行三级卡住看门狗、抵达检测与视觉逻辑分离的空档表演层）
    /// </summary>
    public NpcLivelinessTracker Liveliness { get; } = new();
    // 第二期「暗流」隐藏破坏者记录（终局「暗流真相揭晓」与黑匣子日志专用，局中绝不泄露身份！）
    public List<SabotageEventRecord> SabotageHistory { get; } = new(32);
    public List<AccusationRecord> AccusationHistory { get; } = new(32);
    public List<string> RecentSabotageAlertHints { get; } = new(4);
    public int EscapedRegionCount { get; private set; }
    public const int MaxBuiltShelters = 12;
    public const float RegionalEscapeMinFoodDays = 1.2f;

    // ---------- 第一期：认知配额双轨时钟与有限库存超市 ----------
    /// <summary>
    /// 是否启用「灾前认知配额双轨时钟」：仅在真实大模型纯 AI 模式下开启。
    /// 开启后，灾前倒计时/代谢/施工/预热进度严格跟随完成的 AI 主思考次数 Δh 推进，
    /// 保证线上 1.2s 与本地 18s 在灾前拥有严格等量总思考次数；灾爆后（T <= 0）自动切回真实物理时间！
    /// </summary>
    public bool UseThoughtQuotaClock { get; set; }
    public int PreDisasterThoughtBudget { get; private set; }
    public int PreDisasterThoughtsCompleted { get; private set; }
    public int TotalAiDecisionsCount { get; set; }
    public int CrisisEvalCallsCount { get; set; }
    public int CrisisEvalSkippedCount { get; set; }
    /// <summary>
    /// 有效灾前倒计时时间倍率（钳位 [0.5, 5.0]；非直播默认 1.0，直播默认 2.5，仅作用于灾前 T &gt; 0）
    /// </summary>
    public float EffectivePreDisasterTimeScale =>
        Math.Clamp(Config.PreDisasterTimeScale, WorldScaleConfig.MinPreDisasterTimeScale, WorldScaleConfig.MaxPreDisasterTimeScale);

    /// <summary>
    /// 协作物理时长与冷却倍率：直播紧凑模式统一缩短 40%（0.60x），非直播保持 1.0x 原样
    /// </summary>
    public float CrisisDurationMultiplier => Config.LiveBroadcastMode ? 0.60f : 1.0f;

    /// <summary>
    /// 有机线索广播半径（米）：直播模式扩大至 48m 并自动共享给同阵营 KOL/追随者
    /// </summary>
    public float OrganicClueBroadcastRadiusMeters => Config.LiveBroadcastMode ? 48f : 18f;

    /// <summary>
    /// 灾前配额时钟单次思考推进的模拟小时 Δh（严格与 PreDisasterThoughtBudget 对齐，确保 T=0 前 usedBudgetRatio 可达 0.85~1.0，绝不被 2.5x 提前截断到 0.40）。
    /// 直播紧凑节奏改由调度层缩短发车间隔实现，物理时钟模式仍由 EffectivePreDisasterTimeScale 加速。
    /// </summary>
    public float ThoughtDeltaHours => PreDisasterThoughtBudget > 0
        ? MathF.Max(0.01f, Config.CountdownHours / PreDisasterThoughtBudget)
        : 0.1f;

    /// <summary>
    /// 按 Config.PostDisasterHours 与 LIVE_POST_DISASTER_TARGET_MINUTES 计算灾爆后目标速率（模拟小时/真实秒）；
    /// 返回 0 表示未启用目标分钟数（非直播无头/科研基准模式）。
    /// </summary>
    public float ComputeTargetPostDisasterHoursPerSec()
    {
        if (Config.PostDisasterTargetMinutes <= 0f || Config.PostDisasterHours <= 0f)
            return 0f;
        return MathF.Max(0.001f, Config.PostDisasterHours / (Config.PostDisasterTargetMinutes * 60f));
    }

    public const float PostDisasterDebtFlushThresholdSec = 0.10f;
    public const float PostDisasterDebtMinSec = -0.25f;
    public const float PostDisasterDebtMaxSec = 1.5f;

    /// <summary>
    /// 有符号灾后挂钟欠账累加与按阈值（>=0.10s）冲销：
    /// 彻底消除 60/120 FPS 下 fixedStep=0.05s 尚未触发时的双计加速，同时在 4/15 FPS 低帧率云端准确补齐逻辑倒计时。
    /// </summary>
    public static float AccumulateAndFlushPostDisasterDebt(
        ref float debtSec,
        float wallDtSec,
        float steppedPostSimSec)
    {
        float safeWall = Math.Clamp(wallDtSec, 0f, PostDisasterDebtMaxSec);
        float safeStepped = MathF.Max(0f, steppedPostSimSec);
        debtSec = Math.Clamp(debtSec + (safeWall - safeStepped), PostDisasterDebtMinSec, PostDisasterDebtMaxSec);
        if (debtSec < PostDisasterDebtFlushThresholdSec)
            return 0f;

        float flushSec = debtSec;
        debtSec = 0f;
        return flushSec;
    }

    /// <summary>
    /// 基于有符号欠账累加器按需补齐灾后逻辑倒计时，返回本帧实际冲销的模拟小时数。
    /// </summary>
    public float AdvancePostDisasterByDebt(ref float debtSec, float wallDtSec, float steppedPostSimSec)
    {
        float targetRate = ComputeTargetPostDisasterHoursPerSec();
        if (IsCompleted || RemainingCountdownHours > 0f || targetRate <= 0f)
        {
            debtSec = 0f;
            return 0f;
        }
        float flushSec = AccumulateAndFlushPostDisasterDebt(ref debtSec, wallDtSec, steppedPostSimSec);
        return flushSec > 0f ? AdvancePostDisasterWallClock(flushSec * targetRate) : 0f;
    }

    /// <summary>
    /// 云端低 FPS 挂钟灾后时间补偿：仅推进灾后逻辑倒计时并在归零（&lt;= -PostDisasterHours）时收口终局，
    /// 绝不放大物理 dtSec 导致角色瞬移穿模或单帧团灭。
    /// </summary>
    public float AdvancePostDisasterWallClock(float extraSimHours)
    {
        if (IsCompleted || RemainingCountdownHours > 0f || extraSimHours <= 0f)
            return 0f;

        ElapsedSimHours += extraSimHours;
        RemainingCountdownHours -= extraSimHours;
        if (RemainingCountdownHours <= -Config.PostDisasterHours)
            CompletePostDisasterTimeout();
        return extraSimHours;
    }

    private void CompletePostDisasterTimeout()
    {
        if (IsCompleted) return;
        EndState = SimulationEndState.SurvivorsVictory;
        RecordTimelineStep("终局", $"灾后考验结束，{AliveCount}/{Agents.Count} ({AliveCount * 100f / Math.Max(1, Agents.Count):F1}%) 成功生还");
        TryFinalizeArchive();
        string archiveTag = LastArchiveOutcome is { Archived: true } ? "（高存活流程已收入抗灾资料馆！）" : "";
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🏆 终局判定：灾后求生阶段结束，共有 {AliveCount} 名人类成功活到了最后！{archiveTag}",
            0f, Layout.SafeZoneZ));
    }

    /// <summary>
    /// 有限库存城市超市物资池（天粮）：按人口初始化，市民必须实地抵达超市 24m 内领取，抢空即止，杜绝凭空无限印粮！
    /// </summary>
    /// <summary>单人随身口粮硬上限（天）与“已充足无需再挤超市”基础阈值（天）</summary>
    public const float MaxCarryFoodDays = 5.0f;
    public const float AbundantFoodDaysThreshold = 3.5f;
    public const float LiveHoardSuppressFoodDays = 1.5f;

    /// <summary>
    /// 判定市民当前随身口粮是否已远超近期/灾前时间范围，避免满粮市民继续拥堵超市门口领粮分粮。
    /// </summary>
    public bool HasAbundantFood(NPCAgent npc)
    {
        if (npc.SuppliesDays >= AbundantFoodDaysThreshold) return true;
        if (RemainingCountdownHours > 0f)
        {
            float remainDays = RemainingCountdownHours / 24.0f;
            return npc.SuppliesDays >= MathF.Max(2.5f, remainDays * 2.0f);
        }
        return false;
    }

    /// <summary>
    /// 调度层冗余囤粮抑制：直播紧凑模式下灾前随身口粮 &gt;= 1.5 天即抑制惯性跑超市囤粮，把更多思考回合用于解谜协作；
    /// 非直播科研/基准模式严格沿用 HasAbundantFood。
    /// </summary>
    public bool ShouldSuppressRedundantHoarding(NPCAgent npc)
    {
        if (HasAbundantFood(npc)) return true;
        return Config.LiveBroadcastMode && RemainingCountdownHours > 0f && npc.SuppliesDays >= LiveHoardSuppressFoodDays;
    }

    /// <summary>
    /// 有机线索共享：将已获取的有效线索（剔除 [已证伪]）扩散给指定半径内的存活同伴及同阵营 KOL/追随者，
    /// 严格遵守单人 16 条上限与物理存活约束（不瞬移、不作弊、不伪造隐藏线索）。
    /// </summary>
    public int BroadcastOrganicClueToNearbyAndTeam(NPCAgent source, string clue)
    {
        if (!source.IsAlive || string.IsNullOrWhiteSpace(clue)) return 0;
        if (clue.StartsWith("[已证伪]", StringComparison.Ordinal)) return 0;

        int shared = 0;
        float radius = OrganicClueBroadcastRadiusMeters;
        float r2 = radius * radius;
        int? teamKolId = source.IsKol ? source.Id : source.FollowingKolId;

        for (int i = 0; i < Agents.Count; i++)
        {
            var peer = Agents[i];
            if (!peer.IsAlive || peer.Id == source.Id || peer.HasEscapedRegion || peer.KnownClues.Count >= 16)
                continue;
            if (peer.KnownClues.Contains(clue)) continue;

            float dx = peer.X - source.X;
            float dz = peer.Z - source.Z;
            bool inRange = (dx * dx + dz * dz) <= r2 && peer.ShelteredInId == source.ShelteredInId;
            bool sameTeam = teamKolId.HasValue && (peer.Id == teamKolId.Value || peer.FollowingKolId == teamKolId.Value);
            if (!inRange && !sameTeam) continue;

            peer.KnownClues.Add(clue);
            peer.PushMemory(
                ElapsedSimHours,
                sameTeam && !inRange
                    ? $"收到同阵营同伴 {source.Name} 同步的关键线索：{clue}"
                    : $"听到身旁 {source.Name} 共享的关键线索：{clue}",
                0.86f);
            shared++;
        }
        return shared;
    }

    public float SupermarketInitialStockDays { get; private set; }
    /// <summary>方案 B 四大剧情建筑有限守恒状态机（药店/变电预警塔/五金工坊/海岸观潮雷达哨）</summary>
    public StoryBuildingsState StoryBuildings { get; } = new();
    public event Action<StoryBuildingEvent>? OnStoryBuildingEvent;
    private readonly Dictionary<int, float> _lastLibraryBriefSimHour = new();
    private readonly Dictionary<int, List<(int NodeId, float TimeSec)>> _vehicleRecentNodes = new();
    private float _vehicleLoopClockSec;
    private const float VehicleNodeLoopWindowSec = 24.0f;
    private const int VehicleNodeLoopMaxEntries = 16;

    /// <summary>
    /// 清理指定车辆的环路检测滑窗历史（用 Remove 释放字典条目，防止 72h 连续运行产生孤立条目增长）。
    /// 注：_vehicleRecentNodes 按 vehicleId 建键，由单车生命周期（空车、重登车、销毁、停机坪离车、新局重置）统一收口。
    /// </summary>
    private void ClearVehicleNodeLoopHistory(int vehicleId)
    {
        _vehicleRecentNodes.Remove(vehicleId);
    }

    /// <summary>
    /// 全量清空车辆环路检测滑窗历史与时钟（用于新局重置或回归验收）。
    /// </summary>
    public void ResetVehicleNodeLoopHistory()
    {
        _vehicleRecentNodes.Clear();
        _vehicleLoopClockSec = 0f;
    }

    public Broadcast.BroadcastStatusSnapshot GetBroadcastStatusSnapshot(string disasterTitle = "") =>
        Broadcast.BroadcastStatusSnapshot.BuildFromEngine(this, disasterTitle);

    /// <summary>
    /// 物理诚实外源空投补给：仅向超市有限库存增加少量口粮（绝不直接回血，市民仍需步行到场领取）。
    /// </summary>
    public void AddSupermarketSupplyAirdrop(float addedDays)
    {
        float safeAdd = Math.Clamp(addedDays, 0f, 10f);
        if (safeAdd <= 0f) return;
        SupermarketStockDays += safeAdd;
        if (SupermarketStockDays > 0.05f)
            SupermarketEmptyAnnounced = false;
        RecordTimelineStep("外源空投", $"广场空投补给 +{safeAdd:F1} 人日有限口粮（当前库存 {SupermarketStockDays:F1} 天）");
    }

    /// <summary>
    /// 物理诚实局部断电触发：复用变电预警塔既有受损断电与可抢修复电规则（不永久锁死，保底环境光仍在）。
    /// </summary>
    public bool TriggerLocalizedBlackout(string reason)
    {
        if (!StoryBuildings.PowerOnline)
            return false;
        StoryBuildings.DamagePowerStation(Layout, 100f, reason, ElapsedSimHours, EmitStoryBuildingEvent);
        return !StoryBuildings.PowerOnline;
    }

    /// <summary>
    /// 只读诊断：查询指定车辆当前环路滑窗条目数与全局字典键数（供确定性内存零残留单测核验）。
    /// </summary>
    public int GetVehicleNodeLoopEntryCount(int vehicleId) =>
        _vehicleRecentNodes.TryGetValue(vehicleId, out var history) ? history.Count : 0;

    public int TotalVehicleNodeLoopKeys => _vehicleRecentNodes.Count;

    private void EmitStoryBuildingEvent(StoryBuildingEvent ev)
    {
        TelemetryLogger?.LogStoryBuildingEvent(
            ElapsedSimHours, RemainingCountdownHours, ev.EventName, ev.BuildingId, ev.Headline, ev.WorldX, ev.WorldZ, ev.PrimaryNpcId);
        PushWorldFeedEvent(
            ev.Kind == StoryBuildingEventKind.PowerOutage ? WorldFeedKind.Conflict : WorldFeedKind.Milestone,
            ev.Kind == StoryBuildingEventKind.PowerOutage ? "skull_danger" : "craft_idea",
            ev.Headline,
            ev.PrimaryNpcId, ev.WorldX, ev.WorldZ);
        OnStoryBuildingEvent?.Invoke(ev);
    }
    public float SupermarketStockDays { get; private set; }
    public bool SupermarketEmptyAnnounced { get; private set; }

    /// <summary>
    /// 按人口自适应计算灾前统一认知配额总思考次数（单一数据源）：
    /// - 24 人局：K = 5（共 120 次主思考）；
    /// - 50 人局：K = 3（共 150 次主思考）；
    /// - 24~50 人间线性平滑插值，确保本地灾前控制在 25~30 分钟区间。
    /// </summary>
    public const int MinManualPreDisasterThoughtBudget = 60;
    public const int MaxManualPreDisasterThoughtBudget = 400;

    /// <summary>
    /// 解析 PRE_DISASTER_THOUGHT_BUDGET 环境变量（>0 时钳位 [60,400] 手动覆盖；<=0 或非法字符串回退自动档）
    /// </summary>
    public static int? ParsePreDisasterThoughtBudgetOverride(string? raw = null)
    {
        string? text = raw ?? Environment.GetEnvironmentVariable("PRE_DISASTER_THOUGHT_BUDGET");
        if (string.IsNullOrWhiteSpace(text) || !int.TryParse(text.Trim(), out int parsed) || parsed <= 0)
            return null;
        return Math.Clamp(parsed, MinManualPreDisasterThoughtBudget, MaxManualPreDisasterThoughtBudget);
    }

    /// <summary>
    /// 方案 2 平衡档灾前统一认知配额总思考次数：
    /// - 24 人纯群像 = 160（开启 POV 主角模式 +35 -> 195）；
    /// - 50 人纯群像 = 220（开启 POV 主角模式 +40 -> 260）；
    /// - 其他自定义人口按分段线性插值平滑衔接（无断崖）；
    /// - 若 PRE_DISASTER_THOUGHT_BUDGET > 0 则安全钳位 [60, 400] 覆盖自动预算。
    /// </summary>
    public static int ComputePreDisasterThoughtBudget(int populationCount, bool povEnabled = false, int? manualOverride = null)
    {
        int? ov = manualOverride.HasValue
            ? (manualOverride.Value > 0 ? Math.Clamp(manualOverride.Value, MinManualPreDisasterThoughtBudget, MaxManualPreDisasterThoughtBudget) : null)
            : ParsePreDisasterThoughtBudgetOverride();
        if (ov.HasValue) return ov.Value;

        int pop = Math.Max(1, populationCount);
        double baseBudget;
        if (pop <= 24)
            baseBudget = Math.Max(60.0, pop * (160.0 / 24.0));
        else if (pop >= 50)
            baseBudget = 220.0 + (pop - 50) * 3.0;
        else
            baseBudget = 160.0 + ((pop - 24) / 26.0) * 60.0;

        double povBonus = 0.0;
        if (povEnabled)
        {
            if (pop <= 24) povBonus = 35.0;
            else if (pop >= 50) povBonus = 40.0;
            else povBonus = 35.0 + ((pop - 24) / 26.0) * 5.0;
        }

        return (int)Math.Round(baseBudget + povBonus);
    }

    /// <summary>
    /// 在认知配额双轨时钟下，每完成 1 次真实 AI 主思考调用一次（裁判判卷严禁调用，保证判卷 0 扣时！）：
    /// 推进固定的逻辑小时 Δh（倒计时、代谢、最终部署、停机坪预热）。
    /// </summary>
    public float AdvancePreDisasterThoughtClock()
    {
        TotalAiDecisionsCount++;
        if (!UseThoughtQuotaClock || IsCompleted || RemainingCountdownHours <= 0f)
            return 0f;

        float dtHours = MathF.Min(RemainingCountdownHours, ThoughtDeltaHours);
        PreDisasterThoughtsCompleted++;
        ElapsedSimHours += dtHours;
        RemainingCountdownHours = MathF.Max(0f, RemainingCountdownHours - dtHours);
        // 消除任意自定义预算下（如 160/195/220/260 或 [60,400]）IEEE-754 float 连减残留尾数导致不触发灾爆切时钟
        if (PreDisasterThoughtsCompleted >= PreDisasterThoughtBudget || RemainingCountdownHours <= 0.0005f)
            RemainingCountdownHours = 0f;

        // 触发前兆事件（若刚跨越前兆节点）
        foreach (var d in Disasters)
        {
            if (RemainingCountdownHours > 0f)
                d.OnPrecursorTick(Grid, Agents, RemainingCountdownHours, ElapsedSimHours);
        }

        // 同步代谢、口粮分配、最终部署与停机坪预热倒计时（dtSec=0f 确保不重复推动 3D 位置）
        Kols.Step(Agents, _spatial, Grid, SocialChaosLevel, ElapsedSimHours, dtSec: 0f, dtHours, _rng, Config.PureAiMode);
        StepCrisisDeploymentAndMitigation(dtHours);
        if (Helipad.State == EvacAircraftState.WarmingUp && !IsCompleted)
        {
            float padHaz = Grid.SampleHazardAt(Helipad.X, Helipad.Z);
            if (padHaz < 0.35f)
            {
                float speedMul = Helipad.BoardedNpcIds.Count >= Helipad.Capacity ? 1.25f : 1.0f;
                Helipad.WarmupElapsedHours += dtHours * speedMul;
                if (Helipad.WarmupElapsedHours >= Helipad.WarmupRequiredHours)
                    ExecuteEvacAircraftDeparture();
            }
        }

        return dtHours;
    }
    /// <summary>
    /// 供表现层底部互动广场实时消费的事件队列（含 NPC 死因、争斗、抢粮、结盟、站队与造物）
    /// </summary>
    public Queue<WorldFeedEvent> PendingUiFeedEvents { get; } = new();
    /// <summary>
    /// 全城最近关键动态滚动缓存（最新在前，供 AI 决策感知他人死因与争斗，严格硬上限 16 条）
    /// </summary>
    public List<WorldFeedEvent> RecentWorldEvents { get; } = new(16);

    private bool _loggedFirstSafeArrival;
    private readonly bool[] _wasAlive;
    private float _lootConflictTimerSec;
    private float _faceToFaceTimerSec;
    private readonly Dictionary<(int, int), float> _pairClueExchangeSimHour = new();
    private float _lastClueFeedSimHour = -99f;
    private int _clueFeedBroadcastCount;
    private float _lastTeachFeedSimHour = -99f;
    private int _teachFeedBroadcastCount;
    private readonly List<(string Text, int Count)> _faceTeachMemeCounts = new(8);
    private float _afflictionTimerSec;

    private readonly Random _rng;
    private readonly SpatialHashGrid _spatial;
    private readonly FlowField _evacFlowField;
    private readonly List<NPCAgent> _neighborBuf = new(64);
    private readonly List<int> _aliveZombieIndices = new(64);
    private readonly List<int>[] _edgeVehicles;
    private readonly Stopwatch _tickSw = new();
    private double _totalTickMs;
    private long _tickCount;
    private int _aiSliceCursor;
    private float _flowFieldTimerSec;
    private float _roadRouteTimerSec;
    private int _lastFireCellCount;

    public SimulationEngine(WorldScaleConfig config, params IDisasterModule[] disasters)
        : this(config, lineageStore: null, disasters)
    {
    }

    public SimulationEngine(WorldScaleConfig config, SurvivorLineageStore? lineageStore, params IDisasterModule[] disasters)
    {
        Config = config;
        LineageStore = lineageStore;
        GenerationNumber = lineageStore?.NextGenerationNumber ?? 1;
        _rng = new Random(config.Seed);
        Layout = CityLayout.Build(config);
        Roads = Layout.Roads;
        Helipad = new EvacuationHelipad
        {
            X = Layout.HelipadPoint.X,
            Z = Layout.HelipadPoint.Z,
            BaseY = Layout.HelipadBaseY,
            Capacity = EvacuationHelipad.DefaultCapacity,
            FuelPercent = EvacuationHelipad.DefaultInitialFuelPercent,
            WarmupRequiredHours = EvacuationHelipad.DefaultWarmupHours
        };
        NavGrid = new NavigationGrid(Layout, config.NavigationResolution);
        Grid = new WorldGridState(config, _rng);
        _spatial = new SpatialHashGrid(config.SpatialBucketSize);

        _evacFlowField = new FlowField(NavGrid.Resolution, config.MapSizeMeters);
        _evacFlowField.BakeToGoals(Layout.SafeZoneCamps, NavGrid, hazardGrid: null);

        _edgeVehicles = new List<int>[Roads.Edges.Count];
        for (int i = 0; i < _edgeVehicles.Length; i++)
            _edgeVehicles[i] = new List<int>(8);

        RemainingCountdownHours = config.CountdownHours;
        PreDisasterThoughtBudget = ComputePreDisasterThoughtBudget(
            config.PopulationCount,
            povEnabled: config.PovArchetype != Narrative.ProtagonistArchetype.None);
        SupermarketInitialStockDays = MathF.Round(config.PopulationCount * 2.8f, 1);
        SupermarketStockDays = SupermarketInitialStockDays;
        StoryBuildings.Initialize(config.PopulationCount);

        Disasters.AddRange(disasters);
        BindKaijuWorldContext();
        Kols = new KolSystem(config);
        Agents = SpawnAgents(config, lineageStore?.GetActiveVeteransSnapshot());
        _wasAlive = new bool[Agents.Count];
        for (int i = 0; i < _wasAlive.Length; i++) _wasAlive[i] = Agents[i].IsAlive;
        AliveCount = Agents.Count;
        AppearanceGenes = GenerateAppearanceGenes(config.Seed, Agents);
        Vehicles = SpawnVehicles(config);

        // 仅在非纯 AI 模式下开局预置种子 KOL；纯 AI 模式下 0 个硬塞 KOL，完全由 50 位独立灵魂自主决定谁崛起！
        if (!config.PureAiMode)
            SeedInitialKols();

        // 第二期「暗流」隐藏破坏者：仅在显式开启时按模式秘密抽取 1~2 名成年市民并分配动机（零广播、零泄露）
        SeedHiddenSaboteurs();

        // 若配置了 POV 主角原型，先初始化默认局内火种主角（挂载外置 TorchBank 后可调 InitializePovTorch 承接跨局代数）
        if (config.PovArchetype != Narrative.ProtagonistArchetype.None)
            Torch.InitializeForRun(this, config.PovArchetype, TorchBank);

        string lineageNote = StartingVeteranCount > 0
            ? $"第{GenerationNumber}轮({StartingVeteranCount}老兵+{StartingNewcomerCount}新人)"
            : $"第{GenerationNumber}轮(全员{Agents.Count}新人)";
        RecordTimelineStep("开局", $"{lineageNote}：{GetDisasterSummary()}（种子#{config.Seed}）");
    }

    public KaijuInvasionModule? ActiveKaijuModule
    {
        get
        {
            for (int i = 0; i < Disasters.Count; i++)
                if (Disasters[i] is KaijuInvasionModule km) return km;
            return null;
        }
    }

    public bool IsHelipadAirspaceBlockaded() =>
        ActiveKaijuModule?.IsHelipadAirspaceBlockaded(Helipad.X, Helipad.Z) == true;

    private void BindKaijuWorldContext()
    {
        for (int i = 0; i < Disasters.Count; i++)
            if (Disasters[i] is KaijuInvasionModule km)
                km.BindWorldContext(Layout, Helipad, BuiltShelters);
    }

    private int FindNearestLivingWitnessNpcId(float wx, float wz)
    {
        int bestId = -1;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft) continue;
            float dx = a.X - wx;
            float dz = a.Z - wz;
            float d2 = dx * dx + dz * dz;
            if (d2 < bestD2)
            {
                bestD2 = d2;
                bestId = a.Id;
            }
        }
        return bestId;
    }

    private void DrainKaijuEvents()
    {
        var km = ActiveKaijuModule;
        if (km == null || km.PendingEvents.Count == 0) return;

        for (int i = 0; i < km.PendingEvents.Count; i++)
        {
            var ev = km.PendingEvents[i];
            switch (ev.Kind)
            {
                case KaijuEventKind.Spawn:
                    TelemetryLogger?.LogKaijuSpawn(ElapsedSimHours, RemainingCountdownHours, ev.KaijuId, ev.ArchetypeName, ev.WorldX, ev.WorldZ, km.Kaijus.FirstOrDefault(x => x.Id == ev.KaijuId)?.Spec.TargetHeightMeters ?? 42f);
                    PushWorldFeedEvent(WorldFeedKind.Conflict, "skull_danger", $"巨兽降临：{ev.ArchetypeName} {ev.Detail}", -1, ev.WorldX, ev.WorldZ);
                    break;
                case KaijuEventKind.Ability:
                    TelemetryLogger?.LogKaijuAbility(ElapsedSimHours, RemainingCountdownHours, ev.KaijuId, ev.ArchetypeName, ev.Detail, ev.WorldX, ev.WorldZ);
                    PushWorldFeedEvent(WorldFeedKind.Conflict, "fire_panic", $"巨兽技能：{ev.ArchetypeName} {ev.Detail}", -1, ev.WorldX, ev.WorldZ);
                    break;
                case KaijuEventKind.Retreat:
                    TelemetryLogger?.LogKaijuRetreat(ElapsedSimHours, RemainingCountdownHours, ev.KaijuId, ev.ArchetypeName, ev.Detail);
                    PushWorldFeedEvent(WorldFeedKind.Alliance, "salute_rally", $"巨兽撤退：{ev.ArchetypeName} {ev.Detail}", -1, ev.WorldX, ev.WorldZ);
                    break;
            }
        }
        // 保留供外部表现层 BroadcastEventBus 消费的副本，由表现层自行清空或按需轮询
        for (int i = 0; i < km.PendingEvents.Count; i++)
            PendingKaijuBroadcastEvents.Add(km.PendingEvents[i]);
        km.PendingEvents.Clear();
    }

    public List<KaijuTelemetryEvent> PendingKaijuBroadcastEvents { get; } = new(16);

    public string GetDisasterSummary() =>
        Disasters.Count > 0 ? string.Join(" + ", Disasters.Select(d => d.Name)) : "未知灾难";

    public string GetDisasterCoverageSummary() =>
        Disasters.Count > 0 ? string.Join(" | ", Disasters.Select(d => d.CoverageSummary)) : "未知范围";

    public string GetDisasterMechanismBrief() =>
        Disasters.Count > 0 ? string.Join("；", Disasters.Select(d => d.MechanicBrief)) : "未知灾难机制";

    /// <summary>
    /// 在灾前尚未爆发阶段热替换本局动态随机/AI原创灾难组合（不中断已运行的 3D 场景与 NPC 状态）
    /// </summary>
    public bool InstallDynamicDisasters(IEnumerable<IDisasterModule> modules)
    {
        if (IsCompleted || RemainingCountdownHours <= 0f) return false;
        var list = modules?.Where(m => m != null).ToList();
        if (list == null || list.Count == 0) return false;

        Disasters.Clear();
        Disasters.AddRange(list);
        BindKaijuWorldContext();

        // 同步主异变视觉雾色（取首个 ProceduralDisasterModule 的主题色）
        foreach (var d in Disasters)
        {
            if (d is ProceduralDisasterModule pdm)
            {
                Grid.AnomalyColorR = Math.Clamp(pdm.Profile.ColorR, 0.08f, 1.0f);
                Grid.AnomalyColorG = Math.Clamp(pdm.Profile.ColorG, 0.08f, 1.0f);
                Grid.AnomalyColorB = Math.Clamp(pdm.Profile.ColorB, 0.08f, 1.0f);
                break;
            }
        }

        string title = GetDisasterSummary();
        string cov = GetDisasterCoverageSummary();
        // 同步刷新 SimHour 0 开局节点中的灾名，避免出现“0h 报默认假灾名 → 1h 又换原创灾名”的前后错乱
        if (TimelineLog.Count > 0 && TimelineLog[0].Category == "开局")
        {
            string lineageNote = StartingVeteranCount > 0
                ? $"第{GenerationNumber}轮({StartingVeteranCount}老兵+{StartingNewcomerCount}新人)"
                : $"第{GenerationNumber}轮(全员{Agents.Count}新人)";
            TimelineLog[0].Summary = $"{lineageNote}：{title}（种子#{Config.Seed}）";
        }
        RecordTimelineStep("灾变确立", $"本局灾变：{title}（覆盖：{cov}）");
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🌍 本局动态灾变已生成：【{title}】({cov})",
            0f, 0f));
        return true;
    }

    /// <summary>
    /// 推送一条全城实时事件：同步进入底部互动广场展示，并进入 RecentWorldEvents 供其他 AI 大脑感知趋利避害
    /// </summary>
    public void PushWorldFeedEvent(WorldFeedKind kind, string stickerId, string text, int primaryNpcId, float x, float z)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var evt = new WorldFeedEvent(kind, stickerId, text.Trim(), primaryNpcId, x, z, ElapsedSimHours);

        RecentWorldEvents.Insert(0, evt);
        if (RecentWorldEvents.Count > 16)
            RecentWorldEvents.RemoveAt(RecentWorldEvents.Count - 1);

        PendingUiFeedEvents.Enqueue(evt);
        while (PendingUiFeedEvents.Count > 48)
            PendingUiFeedEvents.Dequeue();
    }

    /// <summary>
    /// 记录本局演化流程关键时间轴节点（终局高存活时自动沉淀至城市抗灾资料馆供后续 AI 学习）
    /// </summary>
    public void RecordTimelineStep(string category, string summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || TimelineLog.Count >= 48) return;
        TimelineLog.Add(new ArchiveTimelineStep
        {
            SimHour = ElapsedSimHours,
            RemainingCountdownHours = RemainingCountdownHours,
            Category = category,
            Summary = summary.Trim()
        });
    }

    /// <summary>
    /// 纯 AI 模式核心执行入口：完全按该 NPC 自己的大模型亲自做出的动作、自由路线规划与目的地意图执行
    /// </summary>
    public void ApplyAiActionDecision(NPCAgent npc, ActionType chosenAction, string? targetIntent, AutonomousMovePlan? movePlan = null)
    {
        if (!npc.IsAlive || chosenAction == ActionType.Dead) return;

        npc.AiDecisionCount++;
        if (!string.IsNullOrWhiteSpace(targetIntent))
            npc.AiTargetIntent = targetIntent.Trim().ToLowerInvariant();
        if (movePlan != null && movePlan.Mode != MoveMode.None)
        {
            float half = Config.MapSizeMeters * 0.46f;
            npc.MovePlan = new AutonomousMovePlan
            {
                Mode = movePlan.Mode,
                TargetNpcId = movePlan.TargetNpcId,
                TargetX = movePlan.TargetX.HasValue ? Math.Clamp(movePlan.TargetX.Value, -half, half) : null,
                TargetZ = movePlan.TargetZ.HasValue ? Math.Clamp(movePlan.TargetZ.Value, -half, half) : null,
                Landmark = movePlan.Landmark ?? string.Empty,
                Style = movePlan.Style,
                Reason = movePlan.Reason ?? string.Empty
            };
        }
        else if (!string.IsNullOrWhiteSpace(targetIntent)
                 || (npc.CurrentAction != chosenAction && npc.MovePlan is { Mode: MoveMode.Hold }))
        {
            // 若 AI 给出新 targetIntent 或主动切换脱离旧驻守动作且未重传 movePlan，清除旧残留 MovePlan 防止被旧 Hold/旧地标挡死！
            npc.MovePlan = null;
        }

        // 若 AI 明确指定了非 Hold/None 的主动移动目标（如赴工坊/图书馆/药店），不再让旧 FortifyShelter 动作把人锁死在原地
        bool hasExplicitMove = movePlan != null && movePlan.Mode != MoveMode.None && movePlan.Mode != MoveMode.Hold;
        ActionType effectiveAction = (chosenAction == ActionType.FortifyShelter && hasExplicitMove)
            ? ActionType.LiveNormally
            : chosenAction;
        bool changed = npc.CurrentAction != effectiveAction;
        npc.CurrentAction = effectiveAction;
        npc.ActionLockTimer = 999f; // 保持 AI 的决定直到该灵魂下一次独立思考

        if (changed || !string.IsNullOrWhiteSpace(targetIntent) || movePlan != null)
            OnNpcActionChanged(npc);
    }

    /// <summary>
    /// 挂载本局由本地大模型（或随机兜底）动态生成的隐藏危机化解蓝图，并将初始碎片线索秘密分发给不同职业的 NPC
    /// </summary>
    public void InstallCrisisPlan(CrisisSolutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        CrisisPlan = plan;

        var usedNpcIds = new HashSet<int>();
        for (int c = 0; c < plan.InitialClues.Count; c++)
        {
            var clue = plan.InitialClues[c];
            if (string.IsNullOrWhiteSpace(clue.ClueText)) continue;

            // 优先将碎片线索秘密分给对应职业的存活 NPC；若未命中则随机选一位不重复的存活市民
            NPCAgent? holder = null;
            if (!string.IsNullOrWhiteSpace(clue.PreferredOccupationKeyword))
            {
                for (int i = 0; i < Agents.Count; i++)
                {
                    var a = Agents[i];
                    if (!a.IsAlive || usedNpcIds.Contains(a.Id)) continue;
                    if (a.Occupation.Contains(clue.PreferredOccupationKeyword, StringComparison.Ordinal))
                    {
                        holder = a;
                        break;
                    }
                }
            }
            if (holder == null)
            {
                for (int tries = 0; tries < 20; tries++)
                {
                    var cand = Agents[_rng.Next(Agents.Count)];
                    if (cand.IsAlive && !usedNpcIds.Contains(cand.Id))
                    {
                        holder = cand;
                        break;
                    }
                }
            }
            if (holder == null) continue;

            usedNpcIds.Add(holder.Id);
            if (!holder.KnownClues.Contains(clue.ClueText))
                holder.KnownClues.Add(clue.ClueText);
            holder.PushMemory(ElapsedSimHours, $"[私下异常线索] {clue.ClueText}", 0.90f);
        }
    }

    /// <summary>
    /// 应用某位 NPC 自主尝试化解当前危机难题的裁决结果；仅在灾前窗口（RemainingCountdownHours > 0）生效，支持开放匹配可并行步骤！
    /// </summary>
    public bool ApplyCrisisAttemptEvaluation(
        NPCAgent actor,
        string approach,
        CrisisEvaluationResult eval)
    {
        // 灾爆后彻底关闭灾前危机裁决，防止灾后纯求生动作再被判为灾前受挫
        if (CrisisPlan == null || IsCompleted || !actor.IsAlive || RemainingCountdownHours <= 0f) return false;

        // 若最终物理部署已在进行中，有效协作尝试仅提供适度物理加速（+0.18h），不再重复触发新方案评审
        if (CrisisPlan.FinalDeploymentActive)
        {
            if (eval.Advanced || eval.StepCompleted || eval.ProgressDelta > 0)
            {
                CrisisPlan.FinalDeploymentElapsedHours += 0.18f;
                actor.TriggerTaskPerformance(NpcTaskKind.Repair, 22.0f);
                StepCrisisDeploymentAndMitigation(0f);
                return true;
            }
            return false;
        }

        var evaluable = CrisisPlan.GetEvaluableSteps();
        CrisisStep? step = null;
        if (eval.MatchedStepIndex is int mIdx)
        {
            for (int i = 0; i < evaluable.Count; i++)
            {
                if (evaluable[i].StepIndex == mIdx && !evaluable[i].IsSolved)
                {
                    step = evaluable[i];
                    break;
                }
            }

            // 严格步骤顺序锁：若裁判返回了尚未解锁的后续步骤（前一步未达 80% / 未完成），严禁跳步抢跑！
            if (step == null)
            {
                var lockedStep = CrisisPlan.Steps.FirstOrDefault(s => s.StepIndex == mIdx && !s.IsSolved);
                if (lockedStep != null)
                {
                    string lockMsg = $"（严格步骤顺序锁：前序步骤尚未推进至80%/完成，不可跳步提前推进第{lockedStep.StepIndex}步）";
                    var lockRec = new CrisisAttemptRecord(
                        ElapsedSimHours, actor.Id, $"{actor.Occupation}{actor.Name}", lockedStep.StepIndex,
                        approach.Length > 48 ? approach[..48] : approach, false, false, lockedStep.ProgressPercent,
                        $"{eval.Feedback}{lockMsg}");
                    CrisisPlan.AttemptHistory.Insert(0, lockRec);
                    if (CrisisPlan.AttemptHistory.Count > 32)
                        CrisisPlan.AttemptHistory.RemoveAt(CrisisPlan.AttemptHistory.Count - 1);
                    TelemetryLogger?.LogCrisisEval(
                        ElapsedSimHours, RemainingCountdownHours, actor.Id, $"{actor.Occupation}{actor.Name}",
                        lockedStep.StepIndex, lockedStep.ProgressPercent, lockedStep.ProgressPercent, 0f,
                        false, false, false, lockRec.Feedback);
                    return false;
                }
            }
        }
        step ??= evaluable.Count > 0 ? evaluable[0] : CrisisPlan.GetCurrentActiveStep();
        if (step == null) return false;

        int evalProgressBefore = step.ProgressPercent;
        float evalCountdownBefore = RemainingCountdownHours;

        int rawDelta = Math.Clamp(eval.ProgressDelta, 0, 100);
        if (eval.StepCompleted && rawDelta < 60) rawDelta = 100;

        // 协作与特殊能力者门槛（已取消人为时间冷却限制，100% 考验 AI 能否识别专业分工、现场携带实体装备并真正团队合作！）：
        // 提质减次：保留全部物理门槛（28m 面对面协同、实体装备、KOL 节点、跨步防复读、同人禁连推）：
        // - 常规推进：受基础单次上限（Ⅰ~Ⅳ级 24%/22%/20%/18%）约束；
        // - 满足实体装备或 28m 面对面专业协同的高质量推进：单次上调至 25%；
        // - 关键专业对口 + 28m 双人实地协同且持有实体装备：最高可达 30%（匹配少数骨干真实配额，空喊仍为 0）。
        int baseSingleCap = Math.Clamp(CrisisPlan.DifficultySpec.SingleAttemptProgressCap, 15, 30);
        int onsitePeersNow = 0;
        float peerR2 = 28f * 28f;
        for (int pi = 0; pi < Agents.Count; pi++)
        {
            var peer = Agents[pi];
            if (peer.Id == actor.Id || !peer.IsAlive || peer.HasEscapedRegion || peer.IsExposedOrExpelled) continue;
            float pdx = peer.X - actor.X;
            float pdz = peer.Z - actor.Z;
            if (pdx * pdx + pdz * pdz <= peerR2) onsitePeersNow++;
        }
        int onsiteToolsNow = CrisisSolutionPlan.CountOnsiteTools(actor, Agents, radiusMeters: 28f);
        bool actorIsSpecialist = CrisisSolutionPlan.IsSpecialistOccupation(actor.Occupation);
        bool hasQualityOnsiteSynergy = onsiteToolsNow >= 1 || (actorIsSpecialist && onsitePeersNow >= 1);
        bool hasEliteDualLanding = actorIsSpecialist && onsitePeersNow >= 1 && onsiteToolsNow >= 1;
        int singleCap = hasEliteDualLanding
            ? Math.Max(baseSingleCap, 30)
            : (hasQualityOnsiteSynergy ? Math.Max(baseSingleCap, 25) : baseSingleCap);

        int delta = (eval.Advanced || eval.StepCompleted || rawDelta > 0)
            ? Math.Min(Math.Max(rawDelta, eval.StepCompleted ? singleCap : 0), singleCap)
            : 0;
        // 若裁判本身判出实质性推进（rawDelta >= 12 且无缺项）且现场真满足高质量协同/精英双人落地，适度兑现提质加成
        if (delta > 0 && rawDelta >= 12 && !HasPartialGapOrNoOnsiteFeedback(eval.Feedback))
        {
            if (hasEliteDualLanding)
                delta = Math.Clamp(Math.Max(delta, 30), delta, 30);
            else if (hasQualityOnsiteSynergy)
                delta = Math.Clamp(Math.Max(delta, 25), delta, 25);
        }

        // 收口期防过度拒签保护（progress >= 90%）：
        // 若本地裁判因“进度已达97%/已近完成/无新维度”过度抠门判 0 推进，但行动者已换人、方案切题有具体动作、
        // 且评语未指出空喊/缺工具/偏题等硬伤，引擎给予收口保底增量（后续仍须通过 KOL/装备/人数门槛校验）。
        bool closingRescueTriggered = false;
        if (delta == 0
            && evalProgressBefore >= 90
            && step.LastContributorNpcId != actor.Id
            && !string.IsNullOrWhiteSpace(approach)
            && approach.Trim().Length >= 8
            && IsOvercautiousClosingRefusal(eval.Feedback))
        {
            delta = Math.Max(1, 100 - evalProgressBefore);
            closingRescueTriggered = true;
        }

        float cooldownHours = MathF.Max(0f, CrisisPlan.DifficultySpec.StepCooldownHours) * CrisisDurationMultiplier;
        string frictionNote = string.Empty;
        if (delta > 0 && step.ProgressPercent > 0)
        {
            bool samePersonRepeat = step.LastContributorNpcId == actor.Id;
            bool verificationCooling = cooldownHours > 0.001f && (ElapsedSimHours - step.LastProgressSimHour) < cooldownHours;
            if (samePersonRepeat)
            {
                delta = 0;
                frictionNote = "（同一步骤不可由同一人连续独自推进，必须换另一位同伴协作接力验证）";
            }
            else if (verificationCooling)
            {
                float remCool = MathF.Max(0.1f, cooldownHours - (ElapsedSimHours - step.LastProgressSimHour));
                delta = 0;
                frictionNote = $"（现场核验尚在进行，还需约{remCool:F1}h落地后方可进入下一阶段推进）";
            }
        }

        // 跨步骤复读硬拦截：严禁直接复制已攻克前序步骤的话术（如第4~6步仍复读第1步“排查图纸锁主阀”）蒙混过关！
        if (delta > 0 && CrisisPlan.IsCrossStepRepeatedApproach(step.StepIndex, approach, out int repeatedFromStep))
        {
            delta = 0;
            frictionNote = $"（跨步复读拦截：该方案与第{repeatedFromStep}步已采纳话术高度雷同，请围绕第{step.StepIndex}步专属目标提交新实操方案）";
        }

        // 若裁判评语明确指出“缺乏/尚缺/未能/未涉及”等关键短板，50% 以上已进入实体落地期，不可靠重复半成品设想硬堆满 100%！
        bool hasPartialGapFeedback = HasPartialGapOrNoOnsiteFeedback(eval.Feedback);
        if (delta > 0 && step.ProgressPercent >= 50 && HasCriticalMissingGap(eval.Feedback))
        {
            delta = 0;
            frictionNote = "（方向已明但方案仍缺核心条件/实体措施，50%以上须补齐所缺环节方可继续推进）";
        }
        else if (delta > 0 && hasPartialGapFeedback)
        {
            // 堵死裁判放水：评语已明确点出“未现场协同 / 无现场同伴 / 未涉及目标 / 缺核心维度”时，代码层强制压低增量（<=5%）并严禁收口至 100%！
            delta = Math.Min(delta, 5);
            frictionNote = "（裁判指出尚缺现场协同或关键维度，引擎已压低增量至<=5%且禁止收口至100%）";
        }

        bool isFinalExecStep = CrisisPlan.Steps.Count > 0 && step.StepIndex == CrisisPlan.Steps[^1].StepIndex;
        bool completedNow = false;
        bool startedDeploymentNow = false;
        bool recordedNewRelayContributor = false;

        if (delta > 0)
        {
            int projectedProgress = Math.Min(100, step.ProgressPercent + delta);
            if (hasPartialGapFeedback && projectedProgress >= 100)
            {
                projectedProgress = Math.Min(95, Math.Max(step.ProgressPercent, 95));
                delta = Math.Max(0, projectedProgress - step.ProgressPercent);
            }

            // 特殊能力者与真实物理协作硬门槛（全靠真实线索发掘、现场 28m 实体协同、装备落地与团队/KOL 真正协作！）：
            int reqPublicClues = CrisisPlan.GetRequiredPublicCluesForStep(step.StepIndex);
            int reqKolFollowers = Math.Max(2, CrisisPlan.DifficultySpec.RequiredKolFollowers);
            int reqFinalTools = Math.Max(1, CrisisPlan.DifficultySpec.RequiredFinalTools);
            int reqResponders = Math.Max(2, CrisisPlan.DifficultySpec.MinExecutionResponders);

            int qualifiedKolCount = CrisisSolutionPlan.CountQualifiedKols(Agents, reqKolFollowers);
            bool requiresKolLead = CrisisPlan.RequiresKolLeadership(step);
            bool actorHasKolTeam = CrisisSolutionPlan.HasQualifiedKolBacking(actor, Agents, reqKolFollowers);
            int onsiteToolCount = CrisisSolutionPlan.CountOnsiteTools(actor, Agents, radiusMeters: 28f);
            int teamOrOnsiteTools = CrisisSolutionPlan.CountTeamOrOnsiteTools(actor, Agents, radiusMeters: 28f);
            bool actorHasSpecialistOrTool = actor.EquippedTool != null || CrisisSolutionPlan.IsSpecialistOccupation(actor.Occupation);
            bool hasOnsiteSupport40 = actor.EquippedTool != null || CrisisSolutionPlan.HasOnsiteCollaborator(actor, Agents, radiusMeters: 28f);

            bool needsMorePublicClues = reqPublicClues > 0
                && projectedProgress > 40
                && CrisisPlan.ValidPublicClueCount < reqPublicClues;
            bool needsOnsiteSupportAt40 = projectedProgress > 40
                && !hasOnsiteSupport40;
            bool needsKolLeadership = requiresKolLead
                && projectedProgress > 50
                && (qualifiedKolCount == 0 || !actorHasKolTeam);
            bool needsOnsitePhysicalTool = (step.RequiresToolOrResearch || isFinalExecStep)
                && projectedProgress > 60
                && (isFinalExecStep
                    ? (teamOrOnsiteTools < reqFinalTools || onsiteToolCount < 1)
                    : (onsiteToolCount < 1 || (step.RequiresToolOrResearch && !actorHasSpecialistOrTool)));

            // 多人接力阶梯放行（彻底消除 Ⅳ 级 75% 永久死锁）：
            // - 单人独干（distinctWithActor <= 1）或还差 >= 2 位新同伴：阶梯上限 75%（但全新接力市民有效提交必记入 Contributors 且在已在 75% 时给 +2% 象征微增）；
            // - 多人协作且仅差 1 位新同伴（distinctWithActor >= 2 && missing == 1）：阶梯放行至 85%；
            // - 凑齐人数（missing == 0）：彻底解锁 100%！
            bool isNewContributor = !step.ContributorNpcIds.Contains(actor.Id);
            int distinctWithActor = isNewContributor
                ? step.ContributorNpcIds.Count + 1
                : step.ContributorNpcIds.Count;
            int missingCollaborators = Math.Max(0, reqResponders - distinctWithActor);
            int relayCap = (step.RequiresCollaboration || isFinalExecStep) && missingCollaborators > 0
                ? (distinctWithActor >= 2 && missingCollaborators == 1 ? 85 : 75)
                : 100;
            bool wouldNeedMoreCollaborators = relayCap < 100 && projectedProgress > relayCap;

            if (needsMorePublicClues)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 40);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = $"（第{step.StepIndex}步推进超过40%需全城先公开至少{reqPublicClues}条有效线索，当前仅{CrisisPlan.ValidPublicClueCount}条，请先走访交流shareClue汇总情报）";
            }
            else if (needsOnsiteSupportAt40)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 40);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = "（40%以上进入实地协同期，须在28m内与真实同伴面对面汇合或本人持有实体装备落地，不可隔空远程推进）";
            }
            else if (needsKolLeadership)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 50);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = qualifiedKolCount == 0
                    ? $"（该阶段须由正式KOL率领至少{reqKolFollowers}名追随者统一指挥完成，当前全城尚无达标KOL，最高止步50%）"
                    : $"（该阶段须由达标KOL(率>={reqKolFollowers}名追随者)或其阵营成员统一协同完成，单打独斗无法独立突破50%）";
            }
            else if (needsOnsitePhysicalTool)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 60);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = isFinalExecStep && teamOrOnsiteTools < reqFinalTools
                    ? $"（重灾最终执行须团队与现场累计汇聚至少{reqFinalTools}件实体装备，当前仅{teamOrOnsiteTools}件，最高止步60%，需先造装备并现场协同）"
                    : onsiteToolCount < 1
                        ? "（60%以上进入实地操作期，须本人持实体装备或与持装备专家在28m内面对面汇合，不可隔空空喊借用工具，最高止步60%）"
                        : "（60%以上进入专业实操阶段，须由专业能力者或持实体装备的同伴接力突破）";
            }
            else if (wouldNeedMoreCollaborators)
            {
                if (isNewContributor)
                {
                    // 新市民有效接力：按阶梯上限放行（差2人→75%、差1人→85%），若当前已在封顶处仍给 +2% 象征推进且强制记入 Contributors 绝不死锁！
                    int steppedTarget = step.ProgressPercent < relayCap
                        ? Math.Min(relayCap, projectedProgress)
                        : Math.Min(Math.Min(92, relayCap + 5), step.ProgressPercent + 2);
                    projectedProgress = Math.Max(step.ProgressPercent, steppedTarget);
                    delta = projectedProgress - step.ProgressPercent;
                    recordedNewRelayContributor = true;
                }
                else
                {
                    projectedProgress = Math.Max(step.ProgressPercent, relayCap);
                    delta = projectedProgress - step.ProgressPercent;
                }
                frictionNote = $"（该步按本局灾难烈度须至少{reqResponders}位不同市民接力验证，当前已汇集{distinctWithActor}位，阶梯封顶{relayCap}%，还差{missingCollaborators}位新同伴协同收口）";
            }
            else if (evalProgressBefore >= 90 && !hasPartialGapFeedback)
            {
                // 90%+ 收口期：已换人、满足全部线索/现场协同/人数/装备/KOL 门槛且评语无缺项硬伤，一次性补满至 100% 避免在 95%~99% 反复空转！
                projectedProgress = 100;
                delta = projectedProgress - step.ProgressPercent;
                if (closingRescueTriggered)
                    frictionNote = "（90%+收口期已换人完成有效复核，直接收口定型）";
            }

            step.ProgressPercent = projectedProgress;
            actor.TriggerTaskPerformance(InferCrisisTaskKind(step, actor), 22.0f * CrisisDurationMultiplier);
            if (delta > 0 || recordedNewRelayContributor)
            {
                step.ContributorNpcIds.Add(actor.Id);
                step.LastProgressSimHour = ElapsedSimHours;
                step.LastContributorNpcId = actor.Id;
                step.ConsecutiveFailureCount = 0;
                step.LastBottleneckFeedback = string.Empty;
                step.BottleneckMeetingAnnounced = false;
                actor.CrisisContributionsCount++;
                if (delta >= 12)
                    CrisisPlan.RecordAcceptedStepApproach(step.StepIndex, approach);
            }

            if (step.ProgressPercent >= 100)
            {
                if (isFinalExecStep && CrisisPlan.DifficultySpec.FinalDeploymentHours > 0.01f)
                {
                    // 物理执行摩擦 2：最终全城执行步不再 0 秒瞬间胜利，而是进入真实的物理部署倒计时（直播紧凑模式缩短 40%）！
                    if (!CrisisPlan.FinalDeploymentActive)
                    {
                        CrisisPlan.FinalDeploymentActive = true;
                        CrisisPlan.FinalDeploymentRequiredHours = CrisisPlan.DifficultySpec.FinalDeploymentHours * CrisisDurationMultiplier;
                        CrisisPlan.FinalDeploymentElapsedHours = 0f;
                        CrisisPlan.FinalDeploymentLeadSummary = $"{actor.Occupation}{actor.Name}";
                        startedDeploymentNow = true;
                    }
                    else
                    {
                        // 已在部署中时，额外有效协同尝试提供适度物理加速（+0.18h，避免几句喊话秒跳完部署期）
                        CrisisPlan.FinalDeploymentElapsedHours += 0.18f;
                    }
                }
                else
                {
                    step.ProgressPercent = 100;
                    step.IsSolved = true;
                    step.SolvedBySummary = $"{actor.Occupation}{actor.Name}";
                    step.SolvedAtSimHour = ElapsedSimHours;
                    completedNow = true;
                }
            }
        }
        else
        {
            // 若裁判明确指出引用线索矛盾/不实/误导，自动比对并证伪内奸假线索（标 [已证伪] 并降权）！
            if (!string.IsNullOrWhiteSpace(eval.Feedback)
                && (eval.Feedback.Contains("矛盾", StringComparison.Ordinal)
                    || eval.Feedback.Contains("伪造", StringComparison.Ordinal)
                    || eval.Feedback.Contains("虚假", StringComparison.Ordinal)
                    || eval.Feedback.Contains("误导", StringComparison.Ordinal)
                    || eval.Feedback.Contains("不实", StringComparison.Ordinal)
                    || eval.Feedback.Contains("相悖", StringComparison.Ordinal)))
            {
                int discredited = CrisisPlan.DiscreditPoisonedClueMatching($"{approach} {eval.Feedback}");
                if (discredited > 0)
                {
                    string disMsg = $"🔎 伪证识破：现场核验发现公共线索存在参数矛盾，已将 {discredited} 条可疑线索标注为[已证伪]，请警惕暗中误导者！";
                    PushSabotagePublicHint(disMsg);
                    PushWorldFeedEvent(WorldFeedKind.Milestone, "skeptic_eye", disMsg, actor.Id, actor.X, actor.Z);
                }
            }

            // 受挫归因沉淀为全城共享会诊状态：连续受挫 2 次即触发全城危机障碍会诊通报，
            // 把到底卡缺什么核心人物/实体装备广而告之，让所有 AI 转向理性分析与筹备协作，绝不排着队暴力碰壁！
            int cityToolsNow = 0;
            for (int i = 0; i < Agents.Count; i++)
                if (Agents[i].IsAlive && Agents[i].EquippedTool != null)
                    cityToolsNow++;
            int qualKolsNow = CrisisSolutionPlan.CountQualifiedKols(Agents);

            step.ConsecutiveFailureCount++;
            step.LastFailureCityToolsSnapshot = cityToolsNow;
            step.LastFailureQualifiedKolsSnapshot = qualKolsNow;
            string gapText = string.IsNullOrWhiteSpace(frictionNote) ? eval.Feedback : $"{eval.Feedback} {frictionNote}";
            step.LastBottleneckFeedback = gapText.Length > 64 ? gapText[..64] : gapText;

            if (step.ConsecutiveFailureCount >= 2 && !step.BottleneckMeetingAnnounced)
            {
                step.BottleneckMeetingAnnounced = true;
                string shortGap = step.LastBottleneckFeedback.Length > 42
                    ? step.LastBottleneckFeedback[..42]
                    : step.LastBottleneckFeedback;
                string meetingMsg = $"📢 全城会诊通报（第{step.StepIndex}步卡在{step.ProgressPercent}%）：已确认障碍「{shortGap}」— 停止各自盲试，请推举KOL统筹、由专家先造对症装备并驾车找核心人当面汇合攻坚！";
                RecordTimelineStep("危机障碍会诊", meetingMsg);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "salute_rally", meetingMsg, actor.Id, actor.X, actor.Z);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, meetingMsg, actor.X, actor.Z));

                // 同步通报给城内所有已觉醒/持线索/专业市民，让全城立刻知情并分析缺口分工协作
                for (int i = 0; i < Agents.Count; i++)
                {
                    var peer = Agents[i];
                    if (!peer.IsAlive || peer.HasEscapedRegion) continue;
                    if (peer.AiDecisionCount > 0 || peer.KnownClues.Count > 0 || CrisisSolutionPlan.IsSpecialistOccupation(peer.Occupation) || peer.IsKol)
                    {
                        peer.PushMemory(ElapsedSimHours, $"[全城会诊通报] 第{step.StepIndex}步卡在{step.ProgressPercent}%，障碍：{shortGap}。勿盲试，先找核心专家/造对症装备/推举KOL协作！", 0.94f);
                    }
                }
            }
        }

        // 彻底切断裁判元评语反向污染公共线索池：仅当真正取得显著进展（>=18%）或攻克步骤时，且通过洁净度校验才允许入池！
        if (completedNow || startedDeploymentNow || (eval.Advanced && delta >= 18))
        {
            string unlocked = !string.IsNullOrWhiteSpace(eval.UnlockedClue)
                ? eval.UnlockedClue.Trim()
                : (completedNow ? step.UnlockClueOnComplete : string.Empty);

            if (!string.IsNullOrWhiteSpace(unlocked) && CrisisSolutionPlan.IsCleanCrisisClue(unlocked))
            {
                CrisisPlan.TryAddPublicClue(unlocked);
                if (!actor.KnownClues.Contains(unlocked))
                {
                    actor.KnownClues.Add(unlocked);
                    if (actor.KnownClues.Count > 16) actor.KnownClues.RemoveAt(0);
                }
                if (Config.LiveBroadcastMode)
                    BroadcastOrganicClueToNearbyAndTeam(actor, unlocked);
            }
        }

        string displayFeedback = string.IsNullOrEmpty(frictionNote)
            ? eval.Feedback
            : $"{eval.Feedback}{frictionNote}";

        var record = new CrisisAttemptRecord(
            ElapsedSimHours,
            actor.Id,
            $"{actor.Occupation}{actor.Name}",
            step.StepIndex,
            approach.Length > 48 ? approach[..48] : approach,
            delta > 0,
            completedNow,
            step.ProgressPercent,
            startedDeploymentNow
                ? $"方案通过！全城启动【{step.GoalTitle}】物理部署（预计耗时 {CrisisPlan.FinalDeploymentRequiredHours:F1}h）"
                : displayFeedback);

        CrisisPlan.AttemptHistory.Insert(0, record);
        if (CrisisPlan.AttemptHistory.Count > 32)
            CrisisPlan.AttemptHistory.RemoveAt(CrisisPlan.AttemptHistory.Count - 1);

        actor.PushMemory(ElapsedSimHours, $"[化解尝试] {approach} → {record.Feedback}", (completedNow || startedDeploymentNow) ? 0.96f : 0.80f);
        if (delta > 0 || completedNow || startedDeploymentNow)
            NotifyPovArcEvent(actor.Id, Narrative.ArcEventKind.AdvanceCrisis, completedNow ? $"攻克步骤{step.StepIndex}" : $"推进步骤{step.StepIndex}+{delta}%");

        float evalCountdownDelta = evalCountdownBefore - RemainingCountdownHours;
        TelemetryLogger?.LogCrisisEval(
            ElapsedSimHours,
            RemainingCountdownHours,
            actor.Id,
            $"{actor.Occupation}{actor.Name}",
            step.StepIndex,
            evalProgressBefore,
            step.ProgressPercent,
            evalCountdownDelta,
            delta > 0,
            completedNow,
            startedDeploymentNow,
            record.Feedback);

        if (startedDeploymentNow)
        {
            string depHeadline = $"🔧 最终物理部署启动：{actor.Occupation}{actor.Name} 敲定【{step.GoalTitle}】，全城需耗时 {CrisisPlan.FinalDeploymentRequiredHours:F1}h 完成现场部署（同伴协作与自制工具可加速）！";
            RecordTimelineStep("启动部署", depHeadline);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "salute_rally", depHeadline, actor.Id, actor.X, actor.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, depHeadline, actor.X, actor.Z));
        }
        else if (completedNow)
        {
            string headline = $"💡 关键难题突破({CrisisPlan.SolvedStepCount}/{CrisisPlan.TotalStepCount})：{actor.Occupation}{actor.Name} 攻克【{step.GoalTitle}】！{displayFeedback}";
            RecordTimelineStep("危机突破", headline);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", headline, actor.Id, actor.X, actor.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, actor.X, actor.Z));
            PendingCelebrationEvents.Add(new CelebrationEvent(
                IsGrandVictory: false,
                SolvedCount: CrisisPlan.SolvedStepCount,
                TotalCount: CrisisPlan.TotalStepCount,
                Title: step.GoalTitle,
                SolverSummary: $"{actor.Occupation}{actor.Name}",
                LeadNpcId: actor.Id,
                X: actor.X,
                Z: actor.Z,
                AliveCount: AliveCount,
                TotalAgents: Agents.Count));
            TriggerCityWideCelebration(isGrandVictory: false, durationSec: 9.0f);
        }
        else if (delta >= 12)
        {
            string progLine = $"🧩 摸索进展({step.ProgressPercent}%)：{actor.Occupation}{actor.Name} 推进难题探索 — {displayFeedback}";
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", progLine, actor.Id, actor.X, actor.Z);
        }
        else if (delta > 0)
        {
            string coolLine = $"⏳ 核验接力({step.ProgressPercent}%)：{actor.Occupation}{actor.Name} 补充辅助印证 — {displayFeedback}";
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", coolLine, actor.Id, actor.X, actor.Z);
        }
        else
        {
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "skeptic_eye",
                $"🔍 探索受挫：{actor.Occupation}{actor.Name} 尝试化解失败 — {displayFeedback}",
                actor.Id, actor.X, actor.Z);
        }

        // 若全部破解步骤已完成且灾难尚未摧毁人类，立刻中和灾害并宣告灾前化解大捷！
        if (CrisisPlan.IsFullySolved && AliveCount > 0)
        {
            CompleteDisasterAvertedVictory(actor);
        }

        return completedNow || startedDeploymentNow;
    }

    /// <summary>
    /// 检测裁判评语是否明确指出了核心短板/尚未完成的条件（用于在进度 >= 50% 后阻止靠半成品反复堆满 100%）
    /// </summary>
    public static bool HasCriticalMissingGap(string? feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        string[] gapTokens =
        {
            "缺乏", "尚缺", "仍缺", "缺少", "但缺", "未能", "尚未", "未涉及",
            "不足以", "还差", "缺核心", "无全城", "未现场协同", "无现场同伴", "无现场协同"
        };
        for (int i = 0; i < gapTokens.Length; i++)
            if (feedback.Contains(gapTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 检测裁判评语是否出现“边指出未现场协同/缺核心维度/未涉及目标，边放水给高分或判100%”的特征
    /// </summary>
    public static bool HasPartialGapOrNoOnsiteFeedback(string? feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        if (HasCriticalMissingGap(feedback)) return true;

        string[] partialGapTokens =
        {
            "未汇合", "但未", "缺爆破", "缺装备", "缺配比", "缺原料", "缺协同", "维度未", "疏散维度"
        };
        for (int i = 0; i < partialGapTokens.Length; i++)
            if (feedback.Contains(partialGapTokens[i], StringComparison.Ordinal))
                return true;

        // 匹配“相距77m未现场协同 / 187m未汇合”类远程未汇合评语
        if (feedback.Contains("相距", StringComparison.Ordinal)
            && (feedback.Contains("未", StringComparison.Ordinal) || feedback.Contains("无", StringComparison.Ordinal)))
            return true;

        return false;
    }

    /// <summary>
    /// 识别 90%+ 收口阶段裁判常见的“进度已近完成/无新维度”过度拒签话术（同时排除空喊/偏题/缺装备等真实硬伤）
    /// </summary>
    public static bool IsOvercautiousClosingRefusal(string? feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        if (HasCriticalMissingGap(feedback)) return false;
        string[] hardRejectTokens = { "空喊", "偏离", "未命中", "无装备", "无工具", "无实体", "不相关", "无关", "非本步", "旁支" };
        for (int i = 0; i < hardRejectTokens.Length; i++)
            if (feedback.Contains(hardRejectTokens[i], StringComparison.Ordinal))
                return false;

        string[] closingStallTokens = { "已近完成", "已近收口", "近收口", "进度9", "已达9", "无新维度", "补充佐证", "重复溯源", "增量有限" };
        for (int i = 0; i < closingStallTokens.Length; i++)
            if (feedback.Contains(closingStallTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 唤醒全城所有存活在场市民进入欢呼或盛大欢庆视觉演出态，并轻微抚平全城恐慌情绪（零修改逻辑坐标）
    /// </summary>
    public void TriggerCityWideCelebration(bool isGrandVictory, float durationSec)
    {
        float calmDelta = isGrandVictory ? 0.55f : 0.18f;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsZombie) continue;
            a.Panic = MathF.Max(0f, a.Panic - calmDelta);
            a.TriggerCelebration(isGrandVictory, durationSec);
        }
    }

    private void CompleteDisasterAvertedVictory(NPCAgent? leadActor)
    {
        if (CrisisPlan == null || IsCompleted || AliveCount <= 0) return;
        Array.Clear(Grid.FireIntensity, 0, Grid.FireIntensity.Length);
        Array.Clear(Grid.PathogenDensity, 0, Grid.PathogenDensity.Length);
        Array.Clear(Grid.AnomalyHazard, 0, Grid.AnomalyHazard.Length);
        EndState = SimulationEndState.DisasterAvertedVictory;
        ActiveKaijuModule?.TriggerRetreat();
        DrainKaijuEvents();
        var mitigatedPlan = OnsetDirector.BeginMitigatedRepel(Disasters, Layout, ActiveKaijuModule?.Kaijus.FirstOrDefault());
        TelemetryLogger?.LogDisasterOnset(
            ElapsedSimHours, RemainingCountdownHours,
            mitigatedPlan.State.ToString(), mitigatedPlan.Family.ToString(),
            mitigatedPlan.TitleText, mitigatedPlan.FocusX, mitigatedPlan.FocusZ, isMitigated: true);
        string solverSummary = leadActor != null
            ? $"{leadActor.Occupation}{leadActor.Name}"
            : (string.IsNullOrWhiteSpace(CrisisPlan.FinalDeploymentLeadSummary) ? "全城协同团队" : CrisisPlan.FinalDeploymentLeadSummary);
        string winHeadline = $"🌟 奇迹！全城齐心协力破解《{CrisisPlan.Title}》({CrisisPlan.DifficultySpec.TierLabel})，成功在灾难失控前化解危机（{AliveCount}/{Agents.Count} 生还）！";
        RecordTimelineStep("化解成功", winHeadline);
        PushWorldFeedEvent(WorldFeedKind.Alliance, "salute_rally", winHeadline, leadActor?.Id ?? -1, leadActor?.X ?? 0f, leadActor?.Z ?? 0f);
        PendingCelebrationEvents.Add(new CelebrationEvent(
            IsGrandVictory: true,
            SolvedCount: CrisisPlan.TotalStepCount,
            TotalCount: CrisisPlan.TotalStepCount,
            Title: CrisisPlan.Title,
            SolverSummary: solverSummary,
            LeadNpcId: leadActor?.Id ?? -1,
            X: leadActor?.X ?? Layout.CenterSquarePoint.X,
            Z: leadActor?.Z ?? Layout.CenterSquarePoint.Z,
            AliveCount: AliveCount,
            TotalAgents: Agents.Count));
        TriggerCityWideCelebration(isGrandVictory: true, durationSec: 45.0f);
        TryFinalizeArchive();
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, winHeadline, leadActor?.X ?? 0f, leadActor?.Z ?? 0f));
    }

    /// <summary>
    /// 推进最终执行步的真实物理部署倒计时；若倒计时归零前未完工，则按已完成前序步骤比例对初始灾场施加真实物理削弱（最多 35%）
    /// </summary>
    private void StepCrisisDeploymentAndMitigation(float dtHours)
    {
        if (CrisisPlan == null || CrisisPlan.IsFullySolved || IsCompleted) return;

        if (RemainingCountdownHours > 0f)
        {
            if (!CrisisPlan.FinalDeploymentActive) return;

            // 真实物理执行效率：缺乏自制工具与 KOL 组织人手时效率较低（0.48x~0.75x），真正齐心协作+装备加持才加速至 1.0x~1.25x
            int responders = 0;
            int toolHelpers = 0;
            int orgMembers = 0;
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.HasEscapedRegion) continue;
                if (a.CrisisContributionsCount > 0) responders++;
                if (a.EquippedTool != null) toolHelpers++;
                if (a.IsKol || a.FollowingKolId != null) orgMembers++;
            }
            int minReq = Math.Max(1, CrisisPlan.DifficultySpec.MinExecutionResponders);
            float manpowerScore = responders / (float)(minReq * 2)
                                + MathF.Min(0.35f, toolHelpers * 0.08f)
                                + MathF.Min(0.35f, orgMembers * 0.05f);
            float eff = Math.Clamp(0.48f + 0.45f * manpowerScore, 0.48f, 1.25f) * StoryBuildings.DeploymentPowerMultiplier;
            CrisisPlan.FinalDeploymentElapsedHours += dtHours * eff;

            if (CrisisPlan.FinalDeploymentElapsedHours >= CrisisPlan.FinalDeploymentRequiredHours)
            {
                var finalStep = CrisisPlan.GetFinalExecutionStep();
                if (finalStep != null)
                {
                    finalStep.ProgressPercent = 100;
                    finalStep.IsSolved = true;
                    finalStep.SolvedBySummary = string.IsNullOrWhiteSpace(CrisisPlan.FinalDeploymentLeadSummary)
                        ? "全城协同队伍"
                        : CrisisPlan.FinalDeploymentLeadSummary;
                    finalStep.SolvedAtSimHour = ElapsedSimHours;
                }
                CrisisPlan.FinalDeploymentActive = false;
                CompleteDisasterAvertedVictory(leadActor: null);
            }
        }
        else if (!CrisisPlan.IsPartialMitigationApplied)
        {
            // 倒计时归零仍未完成最终部署：灾难照常爆发，但按全部步骤（兼容 3~6 步）的连续综合完成度计算减灾率（最高 55%，最低保留 0.45 原始强度），
            // 同时作用于初始网格场与全部灾难模块的 HazardIntensityScale 持续扩散倍率！
            CrisisPlan.IsPartialMitigationApplied = true;
            CrisisPlan.FinalDeploymentActive = false;
            float mitigation = CrisisPlan.ComputePreIgniteMitigationRatio();
            if (mitigation >= 0.04f)
            {
                CrisisPlan.AppliedMitigationPercent = MathF.Round(mitigation * 100f, 1);
                float keepFactor = Math.Clamp(1.0f - mitigation, 0.45f, 1.0f);
                foreach (var d in Disasters)
                    d.HazardIntensityScale = MathF.Min(d.HazardIntensityScale, keepFactor);
                for (int i = 0; i < Grid.FireIntensity.Length; i++)
                {
                    Grid.FireIntensity[i] *= keepFactor;
                    Grid.PathogenDensity[i] *= keepFactor;
                    Grid.AnomalyHazard[i] *= keepFactor;
                }
                string mitMsg = $"⚡ 前期破解虽未全破，但连续成果成功将灾场初始与持续强度削弱 {CrisisPlan.AppliedMitigationPercent:F0}%（保留 {keepFactor * 100f:F0}% 原始烈度）！";
                RecordTimelineStep("阶梯减灾", mitMsg);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", mitMsg, -1, 0f, 0f);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, mitMsg, 0f, 0f));
            }
            if (!_disasterBurstTelemetryLogged)
            {
                _disasterBurstTelemetryLogged = true;
                TelemetryLogger?.LogDisasterBurst(
                    ElapsedSimHours,
                    RemainingCountdownHours,
                    GetDisasterSummary(),
                    CrisisPlan.ComputeOverallProgressRatio(),
                    CrisisPlan.AppliedMitigationPercent,
                    RunTelemetryLogger.ResolveEffectiveHazardScale(this));
            }
        }
    }

    private void SeedInitialKols()
    {
        if (Agents.Count == 0 || Config.MaxKols <= 0) return;

        // 首位社区领袖成为初期种子 KOL（不超过 MaxKols）
        Kols.PromoteToKol(Agents[0], KolIdeology.OrderlyEvacuation, null, ElapsedSimHours, isPlayerAppointed: false);
        if (Config.MaxKols <= 1) return;

        // 寻找一位不同性格与职业的市民作为第 2 名初期种子 KOL，后续在演化中自然涌现至 MaxKols 上限（默认 <= 5）
        for (int i = 10; i < Agents.Count; i++)
        {
            if (!Agents[i].IsKol && Agents[i].Traits.Skepticism >= 0.70f && Agents[i].Traits.Conformity <= 0.50f)
            {
                Kols.PromoteToKol(Agents[i], KolIdeology.Denialist, null, ElapsedSimHours, isPlayerAppointed: false);
                break;
            }
        }
    }

    /// <summary>
    /// 装备并广播由 AI 或 NPC 自发发明的任意武器/抗灾工具（消耗少量物资，KOL 还会分发给周围同阵营成员）
    /// </summary>
    public bool EquipAndBroadcastTool(NPCAgent inventor, CraftedTool tool)
    {
        if (!inventor.IsAlive || string.IsNullOrWhiteSpace(tool.Name)) return false;

        // 消耗少量个人物资或势力公粮作为制作原材料（若极度缺粮则仅允许免费捡废料应急制作 1 次）
        if (inventor.IsKol && inventor.FactionSupplies >= 0.6f)
            inventor.FactionSupplies -= 0.6f;
        else if (inventor.SuppliesDays >= 0.65f)
            inventor.SuppliesDays -= 0.35f;

        tool = StoryBuildings.TryApplyWorkshopCraftBonus(
            inventor, tool, Layout, ElapsedSimHours, EmitStoryBuildingEvent,
            compactLivePacing: Config.LiveBroadcastMode);
        inventor.EquippedTool = tool;
        inventor.ToolsCraftedCount++;
        Kols.RecordInvention(tool);
        NotifyPovArcEvent(inventor.Id, Narrative.ArcEventKind.CraftTool, $"造出{tool.Name}");

        string descTail = string.IsNullOrWhiteSpace(tool.Description) ? "" : $"（{tool.Description}）";
        inventor.PushMemory(ElapsedSimHours, $"自发造出【{tool.Name}】[{tool.GetPrimaryEffectTag()}]{descTail}", 0.90f);

        // 若发明者是 KOL，立刻向附近及全城同阵营追随者推广该工具蓝图（最多 6 人，大幅提升抱团存活率！）
        int shared = 0;
        if (inventor.IsKol)
        {
            _spatial.QueryRadius(inventor, 95f, _neighborBuf);
            for (int i = 0; i < _neighborBuf.Count && shared < 6; i++)
            {
                var f = _neighborBuf[i];
                if (!f.IsAlive || f.FollowingKolId != inventor.Id || f.EquippedTool != null) continue;
                f.EquippedTool = tool.CloneForFollower();
                f.PushMemory(ElapsedSimHours, $"获得领袖 {inventor.Name} 分发的自制工具【{tool.Name}】", 0.80f);
                shared++;
            }
            if (shared < 6)
            {
                for (int i = 0; i < Agents.Count && shared < 6; i++)
                {
                    var f = Agents[i];
                    if (!f.IsAlive || f.FollowingKolId != inventor.Id || f.EquippedTool != null) continue;
                    f.EquippedTool = tool.CloneForFollower();
                    f.PushMemory(ElapsedSimHours, $"收到领袖 {inventor.Name} 传授的阵营蓝图【{tool.Name}】", 0.80f);
                    shared++;
                }
            }
        }

        string shareNote = shared > 0 ? $"，并分发给 {shared} 名同阵营成员" : "";
        RecordTimelineStep("工具发明", $"{inventor.Occupation}{inventor.Name}造出【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}");
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"🛠️ 造物：{inventor.Occupation}{inventor.Name} 自制【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}",
            inventor.Id, inventor.X, inventor.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🛠️ 自发发明：{inventor.Occupation} {inventor.Name} 造出【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}！",
            inventor.X, inventor.Z));
        return true;
    }

    /// <summary>
    /// 玩家册封任意指定 NPC 为意见领袖 KOL，并赋予其按玩家思想执行的行动路线与自定义口号
    /// </summary>
    public bool AppointPlayerKol(int npcId, KolIdeology ideology, string customManifesto)
    {
        if (npcId < 0 || npcId >= Agents.Count) return false;
        return Kols.PromoteToKol(Agents[npcId], ideology, customManifesto, ElapsedSimHours, isPlayerAppointed: true);
    }

    /// <summary>
    /// 立即强制从人群中自然涌现一名新草根 KOL
    /// </summary>
    public NPCAgent? ForceEmergeKol() =>
        Kols.ForceEmergeOneKol(Agents, _spatial, SocialChaosLevel, ElapsedSimHours, _rng);

    private static List<AppearanceGene> GenerateAppearanceGenes(int worldSeed, IReadOnlyList<NPCAgent> agents)
    {
        var appearanceRng = new Random(worldSeed ^ 0x5A3C19);
        var genes = new List<AppearanceGene>(agents.Count);
        for (int i = 0; i < agents.Count; i++)
            genes.Add(AppearanceGene.Generate(appearanceRng, agents[i]));
        return genes;
    }

    public void BroadcastIntervention(InfoSourceType sourceType, float claimedConfidence, string memoryNote)
    {
        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;
            BeliefPropagator.ApplyMessage(npc, sourceType, claimedConfidence, ElapsedSimHours, relationTrust: 0.55f);
            if (!string.IsNullOrEmpty(memoryNote))
                npc.PushMemory(ElapsedSimHours, memoryNote, 0.75f);
        }
    }

    private List<NPCAgent> SpawnAgents(WorldScaleConfig cfg, IReadOnlyList<VeteranSurvivorRecord>? inheritedVeterans = null)
    {
        var list = new List<NPCAgent>(cfg.PopulationCount);

        // 筛选城区与郊区带人行道的铺装道路作为居民初始街道
        var cityEdges = new List<int>(Roads.Edges.Count);
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.Type == RoadType.DirtTrack) continue;
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            if (na.Z < Layout.WildernessStartZ + 6f || nb.Z < Layout.WildernessStartZ + 6f) continue;
            cityEdges.Add(e.Id);
        }
        if (cityEdges.Count == 0)
            for (int i = 0; i < Roads.Edges.Count; i++) cityEdges.Add(i);

        var usedNames = new HashSet<string>(cfg.PopulationCount);
        var demoRng = new Random(cfg.Seed ^ 0x3C71A9);
        int vetCount = inheritedVeterans != null ? Math.Min(cfg.PopulationCount, inheritedVeterans.Count) : 0;
        StartingVeteranCount = vetCount;
        StartingNewcomerCount = cfg.PopulationCount - vetCount;

        for (int i = 0; i < cfg.PopulationCount; i++)
        {
            bool isVeteran = i < vetCount && inheritedVeterans != null;
            VeteranSurvivorRecord? vet = isVeteran ? inheritedVeterans![i] : null;

            AgentRole role;
            string npcName;
            string occupation;
            NpcGender gender;
            int age;
            BodyBuild build;
            AgentTraits traits;
            string personaBio = string.Empty;

            if (vet != null)
            {
                role = vet.Role;
                npcName = vet.Name;
                occupation = vet.Occupation;
                if (vet.Age > 0)
                {
                    gender = vet.Gender;
                    age = Math.Clamp(vet.Age, 12, 80);
                    build = vet.Build;
                }
                else
                {
                    (gender, age, build) = NpcIdentityGenerator.InferFallbackDemographics(npcName, occupation, role, demoRng);
                }
                traits = vet.ToTraits();
                personaBio = vet.PersonaBio;
                usedNames.Add(npcName);
            }
            else
            {
                if (cfg.PopulationCount < 40)
                {
                    // 默认 24 人紧凑小镇按比例均衡分配职业（避免前 10 人全是社区领袖导致专业能力者稀缺）
                    int leaderQuota = Math.Clamp(cfg.PopulationCount / 5, 3, 6);
                    int specialistQuota = Math.Clamp(cfg.PopulationCount / 10, 2, 3);
                    int docEnd = leaderQuota + specialistQuota;
                    int polEnd = docEnd + specialistQuota;
                    int engEnd = polEnd + specialistQuota;

                    role = i < leaderQuota ? AgentRole.CommunityLeader
                        : i < docEnd ? AgentRole.Doctor
                        : i < polEnd ? AgentRole.Police
                        : i < engEnd ? AgentRole.Engineer
                        : AgentRole.Civilian;
                }
                else
                {
                    role = i < 10 ? AgentRole.CommunityLeader
                        : i % 15 == 0 ? AgentRole.Doctor
                        : i % 17 == 0 ? AgentRole.Police
                        : i % 19 == 0 ? AgentRole.Engineer
                        : AgentRole.Civilian;
                }
                (npcName, occupation, gender, age, build) = NpcIdentityGenerator.GenerateWithDemographics(demoRng, role, usedNames);

                // 按年龄段注入温和的统计性格先验（保持高度个体多样性，而非刻板一致）
                var ag = age < 18 ? AgeGroup.Youth : age < 35 ? AgeGroup.YoungAdult : age < 55 ? AgeGroup.MiddleAged : AgeGroup.Senior;
                float risk = (float)_rng.NextDouble();
                float conf = (float)_rng.NextDouble();
                float altr = role is AgentRole.Doctor or AgentRole.CommunityLeader ? 0.6f + (float)_rng.NextDouble() * 0.4f : (float)_rng.NextDouble();
                float auth = (float)_rng.NextDouble();
                float skep = (float)_rng.NextDouble();
                float resi = 0.2f + (float)_rng.NextDouble() * 0.8f;

                switch (ag)
                {
                    case AgeGroup.Youth:
                        conf = Math.Clamp(conf + 0.12f, 0f, 1f);
                        skep = Math.Clamp(skep - 0.10f, 0f, 1f);
                        resi = Math.Clamp(resi - 0.10f, 0.15f, 1f);
                        break;
                    case AgeGroup.MiddleAged:
                        risk = Math.Clamp(risk + 0.06f, 0f, 1f);
                        resi = Math.Clamp(resi + 0.08f, 0.20f, 1f);
                        break;
                    case AgeGroup.Senior:
                        skep = Math.Clamp(skep + 0.14f, 0f, 1f);
                        auth = Math.Clamp(auth + 0.08f, 0f, 1f);
                        conf = Math.Clamp(conf - 0.08f, 0f, 1f);
                        break;
                }

                // 直播紧凑模式下适度提升基础协作倾向（不额外消耗随机数流），仍保留约 20% 低利他/高怀疑市民维持真实戏剧冲突
                if (cfg.LiveBroadcastMode)
                {
                    if (role is AgentRole.Doctor or AgentRole.CommunityLeader)
                        altr = MathF.Max(altr, 0.65f);
                    else if (altr >= 0.25f && skep < 0.72f)
                        altr = Math.Clamp(altr + 0.16f, 0.35f, 1.0f);
                }

                traits = new AgentTraits
                {
                    RiskAversion = risk,
                    Conformity = conf,
                    Altruism = altr,
                    AuthorityTrust = auth,
                    Skepticism = skep,
                    Resilience = resi
                };
            }

            int edgeId = role == AgentRole.Doctor && _rng.NextDouble() < 0.50
                ? Roads.FindNearestEdgeId(Layout.HospitalPoint.X, Layout.HospitalPoint.Z, allowOffRoad: false)
                : cityEdges[_rng.Next(cityEdges.Count)];

            float progress = 0.08f + (float)_rng.NextDouble() * 0.84f;
            float lateral = (float)(_rng.NextDouble() * 2 - 1) * 0.85f;
            var (sx, sz, dirX, dirZ) = Roads.SampleSidewalkPose(edgeId, progress, lateral);
            (sx, sz) = Layout.PushOutOfBuildings(sx, sz, radius: 0.75f);

            var npc = new NPCAgent
            {
                Id = i,
                Name = npcName,
                Role = role,
                Occupation = occupation,
                Gender = gender,
                Age = age,
                Build = build,
                PersonaBio = personaBio,
                SurvivedGenerations = vet?.SurvivedRounds ?? 0,
                SponsorTitle = vet?.SponsorTitle ?? string.Empty,
                SponsorNickname = vet?.SponsorNickname ?? string.Empty,
                VeteranBestToolHint = vet?.BestToolHint ?? string.Empty,
                X = sx, Z = sz, HomeX = sx, HomeZ = sz, TargetX = sx, TargetZ = sz,
                HeadingX = dirX, HeadingZ = dirZ,
                WalkEdgeId = edgeId,
                WalkPrevNodeId = Roads.Edges[edgeId].FromNodeId,
                WalkProgress = progress,
                WalkLateralOffset = lateral,
                // 经历过前世灾难的老兵天生警觉度略高于毫无防备的新人，但仍由其 AI 自主判断
                DisasterConfidence = vet != null ? 0.34f : (role is AgentRole.Police or AgentRole.Engineer ? 0.22f : 0.08f),
                // 开局口粮控制在 1.5~3.6 天合理区间：避免开局半城爆满 5 天仍挤超市，也保留灾前 24h 合理缓冲不致开局即抢粮
                SuppliesDays = 1.5f + (float)_rng.NextDouble() * 2.1f,
                Traits = traits
            };

            if (vet != null && vet.CarryoverMemories.Count > 0)
            {
                for (int m = 0; m < vet.CarryoverMemories.Count; m++)
                {
                    string lesson = vet.CarryoverMemories[m];
                    npc.VeteranLessons.Add(lesson);
                }
                // 将最近一条前世生死记忆写入本轮初始记忆，便于观察者面板直观查阅与 AI 自然回忆
                npc.PushMemory(0f, $"[前世记忆·已活{vet.SurvivedRounds}轮] {vet.CarryoverMemories[0]}", 0.92f);
            }
            if (vet != null && vet.PersonalInsights != null && vet.PersonalInsights.Count > 0)
            {
                // 老兵跨代回归只保留 1 条最新/最具代表性的前世核心心得，天然空出第 2 个槽位迎接本轮新灾难感悟，避免前世旧模因锁死全城记忆
                npc.PushPersonalInsight(vet.PersonalInsights[0]);
            }

            list.Add(npc);
        }
        return list;
    }

    private List<VehicleAgent> SpawnVehicles(WorldScaleConfig cfg)
    {
        var list = new List<VehicleAgent>(cfg.VehicleCount);

        var pavedUrbanEdges = new List<int>(Roads.Edges.Count);
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.IsOffRoadOnly) continue;
            var na = Roads.Nodes[e.FromNodeId];
            if (na.IsSafeZoneExit) continue;
            pavedUrbanEdges.Add(e.Id);
        }
        if (pavedUrbanEdges.Count == 0)
            for (int i = 0; i < Roads.Edges.Count; i++) pavedUrbanEdges.Add(i);

        // 真实城市场景多型号车队分布：每个型号自动核定自身最大核载人数（2~9人），初始静泊在路边等待成年市民驾驶
        string[] modelCycle =
        {
            "van",          // 9座商务疏散中巴
            "ambulance",    // 4座医疗救护车
            "suv",          // 7座越野SUV
            "sedan",        // 5座三厢轿车
            "police",       // 4座巡逻警车
            "taxi",         // 5座出租车
            "firetruck",    // 6座消防救援车
            "sedan-sports", // 2座双门跑车
            "truck",        // 3座货运卡车
            "sedan",        // 5座三厢轿车
            "suv",          // 7座越野SUV
            "taxi"          // 5座出租车
        };

        // 先在各核心任务地标附近战略预置待命载具（确保医院/资料馆/超市/广场/各郊区哨站开局都有车可开），
        // 再将剩余车辆分散停泊于不重复的城市铺装道路边，严禁全部扎堆随机在偏角。
        var hubAnchors = new (float X, float Z)[]
        {
            Layout.LibraryPoint,
            Layout.HospitalPoint,
            Layout.SupermarketPoint,
            Layout.CenterSquarePoint,
            (0f, Layout.HalfSize * 0.85f),
            (-Layout.HalfSize * 0.85f, Layout.UrbanCenterZ),
            (MathF.Min(Layout.HalfSize * 0.85f, Layout.BeltwayRadiusX + 18f), Layout.UrbanCenterZ),
            (0f, (Layout.NorthRingGridZ + 1) * CityLayout.RoadTileSize)
        };
        var usedEdges = new HashSet<int>();
        var plannedEdges = new List<int>(cfg.VehicleCount);

        for (int h = 0; h < hubAnchors.Length && plannedEdges.Count < cfg.VehicleCount; h++)
        {
            var anchor = hubAnchors[h];
            int bestEdge = -1;
            float bestD2 = float.MaxValue;
            for (int ei = 0; ei < pavedUrbanEdges.Count; ei++)
            {
                int eid = pavedUrbanEdges[ei];
                if (usedEdges.Contains(eid)) continue;
                var e = Roads.Edges[eid];
                var na = Roads.Nodes[e.FromNodeId];
                var nb = Roads.Nodes[e.ToNodeId];
                float mx = (na.X + nb.X) * 0.5f;
                float mz = (na.Z + nb.Z) * 0.5f;
                float d2 = (mx - anchor.X) * (mx - anchor.X) + (mz - anchor.Z) * (mz - anchor.Z);
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    bestEdge = eid;
                }
            }
            if (bestEdge >= 0)
            {
                plannedEdges.Add(bestEdge);
                usedEdges.Add(bestEdge);
            }
        }

        int safetySpin = 0;
        while (plannedEdges.Count < cfg.VehicleCount && safetySpin++ < cfg.VehicleCount * 6)
        {
            int cand = pavedUrbanEdges[_rng.Next(pavedUrbanEdges.Count)];
            if (usedEdges.Count < pavedUrbanEdges.Count && !usedEdges.Add(cand))
                continue;
            plannedEdges.Add(cand);
        }

        for (int i = 0; i < cfg.VehicleCount; i++)
        {
            string modelId = modelCycle[i % modelCycle.Length];

            int edgeId = i < plannedEdges.Count ? plannedEdges[i] : pavedUrbanEdges[_rng.Next(pavedUrbanEdges.Count)];
            float progress = 0.14f + (float)_rng.NextDouble() * 0.72f;
            int laneSlot = i & 1;
            var (vx, vz, dirX, dirZ) = Roads.SampleVehiclePose(edgeId, progress, laneSlot);

            var v = VehicleAgent.CreateByModel(i, modelId, vx, vz);
            v.Fuel = v.MaxFuel * (v.HasPriorityRightOfWay
                ? (0.65f + (float)_rng.NextDouble() * 0.35f)
                : (0.45f + (float)_rng.NextDouble() * 0.52f));
            v.CurrentEdgeId = edgeId;
            v.PreviousNodeId = Roads.Edges[edgeId].FromNodeId;
            v.LaneSlot = laneSlot;
            v.EdgeProgress = progress;
            v.HeadingX = dirX;
            v.HeadingZ = dirZ;
            v.TurnBlend = 1f;
            v.CurrentSpeedMps = 0f;
            list.Add(v);
        }
        return list;
    }

    public void Step(float dtSec, float simHoursPerSec = DefaultSimHoursPerSec)
    {
        if (IsCompleted) return;

        _tickSw.Restart();

        // 双轨时钟判定：
        // - 灾前启用了 UseThoughtQuotaClock 时，逻辑小时量（倒计时/耗粮/部署/预热）严格挂钩完成的 AI 思考配额 Δh（本物理帧 dtHours=0f），
        //   但 dtSec 照常流畅驱动 3D 人车位移、避障与社交，绝不让本地慢模型等思考时画面冻住！
        // - 灾爆后（RemainingCountdownHours <= 0f）或未启用配额时钟时，严格走真实物理时钟。
        bool quotaClockHoldingPreDisaster = UseThoughtQuotaClock && RemainingCountdownHours > 0f;
        float dtHours = quotaClockHoldingPreDisaster ? 0f : (dtSec * simHoursPerSec);
        if (dtHours > 0f)
        {
            if (RemainingCountdownHours > 0f)
            {
                float scaledPre = dtHours * EffectivePreDisasterTimeScale;
                // 仅对灾前 T>0 区间应用时间倍率；跨过零点后的灾后区间严格按 1.0x 原速推进，且保留负数灾后时钟
                if (scaledPre <= RemainingCountdownHours)
                {
                    dtHours = scaledPre;
                }
                else
                {
                    float preFraction = RemainingCountdownHours / scaledPre;
                    dtHours = RemainingCountdownHours + dtHours * (1f - preFraction);
                }
            }
            ElapsedSimHours += dtHours;
            RemainingCountdownHours -= dtHours;
        }

        // 防止无头压测模式无人消费 VFX 与快讯队列导致无限增长
        if (Grid.PendingVfxEvents.Count > 48)
            Grid.PendingVfxEvents.RemoveRange(0, Grid.PendingVfxEvents.Count - 24);
        if (Grid.PendingNewsAlerts.Count > 48)
            Grid.PendingNewsAlerts.RemoveRange(0, Grid.PendingNewsAlerts.Count - 24);

        // 1. 灾难前兆、引爆与网格扩散（+ 全灾种统一登场与拦截演出管线，零改动 TimeScale）
        BindKaijuWorldContext();
        bool justIgnitedAny = false;
        foreach (var d in Disasters)
        {
            if (RemainingCountdownHours > 0f)
                d.OnPrecursorTick(Grid, Agents, RemainingCountdownHours, ElapsedSimHours);
            else if (!d.IsActive)
            {
                // Ⅳ 级怪兽局且灾前破局 < 50% 时，动态召唤互补第二只巨兽夹击；破局 >= 50% 则成功压制增援
                if (d is KaijuInvasionModule km && (Config.IntensityPreset == DisasterIntensityPreset.AbyssTier4
                    || CrisisPlan?.ComplexityTier == CrisisComplexityTier.Tier4_Apocalypse))
                {
                    float preProg = CrisisPlan?.ComputeOverallProgressRatio() ?? 0f;
                    km.TrySpawnComplementaryReinforcement(preProg, Layout.HalfSize, ElapsedSimHours);
                }
                d.OnIgnite(Grid, Agents, ElapsedSimHours);
                justIgnitedAny = true;
                RecordTimelineStep("灾难爆发", $"{d.Name}正式爆发，全城进入生死自救阶段");
            }

            d.OnGridTick(Grid, dtSec);
        }

        if (justIgnitedAny && !OnsetDirector.HasPlayedInitialOnset)
        {
            var kmFirst = ActiveKaijuModule;
            var firstKaiju = kmFirst?.Kaijus.FirstOrDefault();
            var onsetPlan = OnsetDirector.BeginOnsetStrike(Disasters, Layout, firstKaiju);
            if (kmFirst != null && kmFirst.Kaijus.Count >= 2)
                OnsetDirector.ScheduleSecondKaijuStaggeredOnset(DisasterOnsetRouter.DefaultStaggerSecondKaijuSec);
            TelemetryLogger?.LogDisasterOnset(
                ElapsedSimHours, RemainingCountdownHours,
                onsetPlan.State.ToString(), onsetPlan.Family.ToString(),
                onsetPlan.TitleText, onsetPlan.FocusX, onsetPlan.FocusZ, isMitigated: false);
        }

        // 推进演出时间轴并在撞击帧（~3.5s）落地瞬间注入最近存活目击者记忆供 P0 零扣时发言
        bool releaseSecondKaiju = OnsetDirector.Tick(dtSec);
        var impactPlan = OnsetDirector.ConsumeImpactFrameEvent();
        if (impactPlan != null && !impactPlan.IsMitigated)
        {
            int witnessId = FindNearestLivingWitnessNpcId(impactPlan.FocusX, impactPlan.FocusZ);
            if (witnessId >= 0)
            {
                Agents[witnessId].PushMemory(ElapsedSimHours, $"[亲眼目击] {impactPlan.TitleText}：{impactPlan.SubtitleText}", 1.0f);
                Agents[witnessId].Panic = MathF.Min(1.0f, Agents[witnessId].Panic + 0.35f);
                PendingOnsetImpactWitnesses.Enqueue(new DisasterOnsetImpactEvent(impactPlan, witnessId));
            }
        }
        if (releaseSecondKaiju && ActiveKaijuModule != null)
        {
            var secondK = ActiveKaijuModule.ReleaseStaggeredSecondKaiju(Layout.HalfSize, ElapsedSimHours);
            if (secondK != null)
            {
                var p2 = OnsetDirector.BeginOnsetStrike(Disasters, Layout, secondK, isStaggeredSecond: true);
                TelemetryLogger?.LogDisasterOnset(
                    ElapsedSimHours, RemainingCountdownHours,
                    p2.State.ToString(), p2.Family.ToString(),
                    p2.TitleText, p2.FocusX, p2.FocusZ, isMitigated: false);
            }
        }

        DrainKaijuEvents();

        // 在 OnsetStrike 期间且 3.5s 撞击帧落地前暂缓首批视野外瞬杀致死结算
        bool holdLethal = OnsetDirector.ShouldHoldLethalDamage;
        if (holdLethal)
        {
            if (_onsetAliveGuardSnapshot == null || _onsetAliveGuardSnapshot.Length != Agents.Count)
                _onsetAliveGuardSnapshot = new bool[Agents.Count];
            for (int i = 0; i < Agents.Count; i++)
                _onsetAliveGuardSnapshot[i] = Agents[i].IsAlive;
        }

        // 1.5 推进最终物理部署倒计时；若灾爆时未完工则按已完成前序步骤比例对初始灾场施加真实物理削弱
        StepCrisisDeploymentAndMitigation(dtHours);
        if (RemainingCountdownHours <= 0f)
            CheckParanoidDenierAwakening();
        if (!_disasterBurstTelemetryLogged && RemainingCountdownHours <= 0f && !IsCompleted)
        {
            _disasterBurstTelemetryLogged = true;
            TelemetryLogger?.LogDisasterBurst(
                ElapsedSimHours,
                RemainingCountdownHours,
                GetDisasterSummary(),
                CrisisPlan?.ComputeOverallProgressRatio() ?? 0f,
                CrisisPlan?.AppliedMitigationPercent ?? 0f,
                RunTelemetryLogger.ResolveEffectiveHazardScale(this));
        }
        if (IsCompleted)
        {
            _tickSw.Stop();
            _totalTickMs += _tickSw.Elapsed.TotalMilliseconds;
            _tickCount++;
            return;
        }

        // 限频重算 128×128 避险流场（每 3 秒且任意物理高危格数变化时重算，涵盖火焰、原创异变场与病原体）
        _flowFieldTimerSec += dtSec;
        if (RemainingCountdownHours <= 0f && _flowFieldTimerSec >= 3.0f)
        {
            _flowFieldTimerSec = 0f;
            int hazardCells = CountActiveHazardCells();
            if (hazardCells != _lastFireCellCount)
            {
                _lastFireCellCount = hazardCells;
                _evacFlowField.BakeToGoals(Layout.SafeZoneCamps, NavGrid, Grid);
            }
        }

        // 2. 重建空间哈希、KOL 物资/外交系统（纯 AI 模式下仅运行客观物资消耗与计数，不跑概率洗脑与骰子外交）与道路负荷重置
        _spatial.Rebuild(Agents);
        Kols.Step(Agents, _spatial, Grid, SocialChaosLevel, ElapsedSimHours, dtSec, dtHours, _rng, Config.PureAiMode);
        Roads.ResetStepLoads();

        foreach (var d in Disasters)
            d.OnRoadImpact(Grid, Roads, dtSec);

        // 限频重算道路撤离最短路
        _roadRouteTimerSec += dtSec;
        if (_roadRouteTimerSec >= 4.0f)
        {
            _roadRouteTimerSec = 0f;
            Roads.RebuildEvacuationRouting();
        }

        // 3. 分帧切片执行信念传播与 Utility AI（每步更新 1/10 人口）
        int sliceCount = 10;
        int sliceSize = Math.Max(1, (Agents.Count + sliceCount - 1) / sliceCount);
        int start = (_aiSliceCursor % sliceCount) * sliceSize;
        int end = Math.Min(Agents.Count, start + sliceSize);
        _aiSliceCursor++;

        for (int i = start; i < end; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;

            _spatial.QueryRadius(npc, 40f, _neighborBuf);
            BeliefPropagator.UpdatePanic(npc, _neighborBuf, RemainingCountdownHours, dtSec * sliceCount * 0.35f);

            if (_neighborBuf.Count > 0 && _rng.NextDouble() < 0.40)
            {
                var peer = _neighborBuf[_rng.Next(_neighborBuf.Count)];
                float trust = peer.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police ? 0.72f : 0.40f;
                BeliefPropagator.ApplyMessage(npc, InfoSourceType.SocialChat, peer.DisasterConfidence, ElapsedSimHours, trust);
            }

            // 纯 AI 独立人格模式下彻底禁用 UtilityEvaluator 公式替 NPC 做选择！一切动作严格等待并执行 AI 亲定结果
            if (Config.PureAiMode) continue;

            npc.ActionLockTimer -= dtSec * sliceCount;
            if (npc.ActionLockTimer <= 0f)
            {
                float hazard = Grid.SampleHazardAt(npc.X, npc.Z);
                KolIdeology activeIdeology = KolIdeology.None;
                float ideologyWeight = 0f;
                IReadOnlyDictionary<ActionType, float>? customKolBiases = null;

                if (npc.IsKol)
                {
                    activeIdeology = npc.Ideology;
                    ideologyWeight = 1.0f;
                    customKolBiases = npc.CustomActionBiases;
                }
                else if (npc.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count && Agents[kid].IsAlive && Agents[kid].IsKol)
                {
                    activeIdeology = Agents[kid].Ideology;
                    ideologyWeight = npc.Allegiance;
                    customKolBiases = Agents[kid].CustomActionBiases;
                }

                var nextAction = UtilityEvaluator.Evaluate(npc, hazard, SocialChaosLevel, ElapsedSimHours, activeIdeology, ideologyWeight, customKolBiases);
                if (nextAction != npc.CurrentAction)
                {
                    npc.CurrentAction = nextAction;
                    npc.ActionLockTimer = 6f;
                    OnNpcActionChanged(npc);
                }
            }
        }

        // 4. 收集活体僵尸索引（供载具撞飞僵尸与行人近身跨路逃生复用），推进载具与行人
        _aliveZombieIndices.Clear();
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsZombie) _aliveZombieIndices.Add(i);

        StepVehicles(dtSec);

        // 5. 行人默认沿人行道顺滑行进，近身遇火/遇尸灵活跨路切线逃生
        StepAgents(dtSec);

        // 5.2 结算全城自建防空洞/庇护所防护、有限库存超市真实发粮、其他建筑专属职能（资料馆/广场/药店/变电塔/工坊/雷达哨），以及停机坪应急直升机
        StepSupermarketSupplies();
        StepBuildingRoleFunctions(dtSec);
        if (RemainingCountdownHours <= 0f)
        {
            float pwrHaz = Grid.SampleHazardAt(Layout.PowerStationPoint.X, Layout.PowerStationPoint.Z);
            if (pwrHaz > 0.35f)
                StoryBuildings.DamagePowerStation(Layout, pwrHaz * 8.0f * dtSec, "受灾害波及", ElapsedSimHours, EmitStoryBuildingEvent);
        }
        bool hasActiveOmen = RemainingCountdownHours > 0f && RemainingCountdownHours <= 12.0f;
        string omenSummary = hasActiveOmen
            ? (ActiveKaijuModule != null ? "外围水域/岩山出现巨兽阴影前兆" : "外围监测到灾害临界前兆")
            : string.Empty;
        float omenFx = ActiveKaijuModule != null && ActiveKaijuModule.Kaijus.Count > 0 ? ActiveKaijuModule.Kaijus[0].X : (Config.MapSizeMeters * 0.34f);
        float omenFz = ActiveKaijuModule != null && ActiveKaijuModule.Kaijus.Count > 0 ? ActiveKaijuModule.Kaijus[0].Z : (Config.MapSizeMeters * 0.30f);
        StoryBuildings.Step(
            Layout, Agents, Vehicles, CrisisPlan,
            RemainingCountdownHours, ElapsedSimHours, dtSec,
            hasActiveOmen, omenSummary, omenFx, omenFz,
            EmitStoryBuildingEvent,
            compactLivePacing: Config.LiveBroadcastMode);
        StepSheltersAndRegionalEscape(dtSec, dtHours);

        // 5.5 结算 NPC 自制武器与工具的 5 维物理抗灾效果（灭火 / 抗疫救治 / 反杀僵尸 / 抛锚车现场加油）
        StepCraftedTools(dtSec);

        // 6. 灾难实体伤害结算 + 突发意外伤病与持续失血演化 + 掠夺者抢粮冲突 + 面对面互助/线索/传授
        foreach (var d in Disasters)
            d.OnEntityTick(Grid, Agents, Vehicles, dtSec, ElapsedSimHours, _rng);

        // 若处于 3.5s 撞击帧前的登场演出缓冲期，暂缓首批瞬杀致死（保留轻重伤张力，待撞击帧后恢复真实物理伤害）
        if (holdLethal && _onsetAliveGuardSnapshot != null)
        {
            for (int i = 0; i < Agents.Count; i++)
            {
                if (_onsetAliveGuardSnapshot[i] && !Agents[i].IsAlive)
                {
                    Agents[i].Health = 0.14f;
                    Agents[i].CurrentAction = ActionType.FleeDanger;
                    Agents[i].CauseOfDeath = DeathCause.None;
                }
            }
        }

        StepAfflictionsAndAccidents(dtSec);
        if (Torch.IsActive && Torch.CurrentBearerNpcId >= 0 && Torch.CurrentBearerNpcId < Agents.Count)
        {
            var bearer = Agents[Torch.CurrentBearerNpcId];
            if (bearer.IsAlive)
            {
                if (bearer.Health < 0.35f)
                    Torch.Arc.ReachedLowHealth = true;
                else if (Torch.Arc.ReachedLowHealth && bearer.Health >= 0.50f)
                    NotifyPovArcEvent(bearer.Id, Narrative.ArcEventKind.SurviveSevereInjury, "重伤鬼门关生还");
                if (bearer.IsKol && !Torch.Arc.Beats.Any(b => b.Kind == Narrative.ArcEventKind.BecomeKol))
                    NotifyPovArcEvent(bearer.Id, Narrative.ArcEventKind.BecomeKol, "扛旗成为阵营领袖");
            }
        }
        StepRelicExposureAndDiscovery(dtSec);
        StepFaceToFaceExchanges(dtSec);
        StepLootConflicts(dtSec);
        DetectAndBroadcastDeaths();

        // P1 B 层空档表演层（严格视觉与逻辑分离：仅更新 VisualOffset/VisualHeading/VisualPose，绝不改逻辑坐标 X/Z）
        Liveliness.UpdateIdlePerformance(
            Agents, Layout, Config.EnableIdlePerformance, RemainingCountdownHours, Helipad, dtSec, _rng);

        EnforceZombieBuildingCollision();
        Roads.SampleMetrics();

        // 7. 终局实时判定：
        // - 全员死亡 -> 灾难一方立刻获胜；
        // - 城内已无任何留守存活者且存在乘机脱离幸存者 -> 立刻结算人类幸存胜利（绝不空城傻等倒计时！）；
        // - 倒计时与灾后周期结束仍有活口 -> 人类幸存。
        int aliveNow = 0;
        int activeInCityAlive = 0;
        int escapedAlive = 0;
        for (int i = 0; i < Agents.Count; i++)
        {
            var agent = Agents[i];
            if (!agent.IsAlive) continue;
            aliveNow++;
            if (agent.HasEscapedRegion) escapedAlive++;
            else activeInCityAlive++;
        }
        AliveCount = aliveNow;

        if (aliveNow == 0)
        {
            EndState = SimulationEndState.DisasterVictory;
            RecordTimelineStep("终局", "全员覆灭，灾难一方获胜");
            TryFinalizeArchive();
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Critical,
                "☠️ 终局判定：全城幸存者归零，灾难一方获得最终胜利！",
                0f, 0f));
        }
        else if (activeInCityAlive == 0 && escapedAlive > 0)
        {
            EndState = SimulationEndState.SurvivorsVictory;
            RecordTimelineStep("终局", $"城内已无留守市民，{escapedAlive}/{Agents.Count} 名幸存者乘机脱离受灾城");
            TryFinalizeArchive();
            string archiveTag = LastArchiveOutcome is { Archived: true } ? "（高存活流程已收入抗灾资料馆！）" : "";
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Info,
                $"🏆 终局判定：全城留守市民已清空，仅余 {escapedAlive} 名幸存者乘直升机成功脱离！{archiveTag}",
                Helipad.X, Helipad.Z));
        }
        else if (RemainingCountdownHours <= -Config.PostDisasterHours)
        {
            CompletePostDisasterTimeout();
        }

        _tickSw.Stop();
        _totalTickMs += _tickSw.Elapsed.TotalMilliseconds;
        _tickCount++;
    }

    private bool TryGetNearestKaijuEscape(float x, float z, out float escX, out float escZ)
    {
        escX = 0f;
        escZ = 0f;
        var km = ActiveKaijuModule;
        if (km == null || !km.IsActive) return false;

        float bestWeight = 0f;
        float sumX = 0f, sumZ = 0f;
        for (int i = 0; i < km.Kaijus.Count; i++)
        {
            var k = km.Kaijus[i];
            if (k.HasCompletedRetreat || k.State == KaijuBehaviorState.Burrowing) continue;
            float dx = x - k.X;
            float dz = z - k.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            const float fleeRadius = 78.0f;
            if (dist < fleeRadius)
            {
                float w = 1.0f - (dist / fleeRadius);
                float inv = dist > 0.1f ? (1.0f / dist) : 1.0f;
                sumX += (dist > 0.1f ? dx * inv : 0f) * (1.0f + w * 1.5f);
                sumZ += (dist > 0.1f ? dz * inv : -1f) * (1.0f + w * 1.5f);
                if (w > bestWeight) bestWeight = w;
            }
        }
        for (int i = 0; i < km.Minions.Count; i++)
        {
            var m = km.Minions[i];
            float dx = x - m.X;
            float dz = z - m.Z;
            float dist = MathF.Sqrt(dx * dx + dz * dz);
            const float mFleeRadius = 28.0f;
            if (dist < mFleeRadius)
            {
                float w = 0.85f * (1.0f - (dist / mFleeRadius));
                float inv = dist > 0.1f ? (1.0f / dist) : 1.0f;
                sumX += (dist > 0.1f ? dx * inv : 0f) * (0.8f + w);
                sumZ += (dist > 0.1f ? dz * inv : -1f) * (0.8f + w);
                if (w > bestWeight) bestWeight = w;
            }
        }
        if (bestWeight <= 0.001f) return false;
        float len = MathF.Sqrt(sumX * sumX + sumZ * sumZ);
        if (len < 0.01f) { escX = 0f; escZ = -1f; return true; }
        escX = sumX / len;
        escZ = sumZ / len;
        return true;
    }

    private int CountActiveHazardCells()
    {
        int count = 0;
        var fire = Grid.FireIntensity;
        var anom = Grid.AnomalyHazard;
        var path = Grid.PathogenDensity;
        for (int i = 0; i < fire.Length; i++)
            if (fire[i] > 0.15f || anom[i] > 0.20f || path[i] > 0.35f) count++;
        return count;
    }

    private void StepVehicles(float dtSec)
    {
        _vehicleLoopClockSec += dtSec;
        for (int e = 0; e < _edgeVehicles.Length; e++)
            _edgeVehicles[e].Clear();

        bool cityWideEvac = RemainingCountdownHours <= 4.0f || SocialChaosLevel > 0.25f;

        for (int i = 0; i < Vehicles.Count; i++)
        {
            var v = Vehicles[i];
            if (v.CurrentEdgeId < 0 || v.CurrentEdgeId >= _edgeVehicles.Length) continue;
            _edgeVehicles[v.CurrentEdgeId].Add(i);

            if (!v.IsAbandoned && !v.IsDestroyed)
            {
                // 清理异常离线乘客并校验成年人驾驶资格（无成年司机则自动请下车并清空目的地）
                if (v.PassengerIds.Count > 0)
                {
                    SyncVehicleDriverDestination(v);
                }
                else if (v.HasAssignedDestination)
                {
                    v.ClearDestination();
                }

                // 仅正在行驶（有成年人驾驶）的车辆计入道路动态车流负荷；无人停泊空车静停路侧，绝不人为制造拥堵
                bool hasDriver = v.PassengerIds.Count > 0 && Agents[v.PassengerIds[0]].CanDriveVehicle;
                if (hasDriver)
                {
                    Roads.Edges[v.CurrentEdgeId].CurrentLoad += v.RoadLoadEquivalent;
                    if (!v.IsEvacuating && !v.HasAssignedDestination && cityWideEvac)
                        v.IsEvacuating = true;
                }
                else
                {
                    v.CurrentSpeedMps = 0f;
                    v.StuckSeconds = 0f;
                    v.IsEvacuating = false;
                    // 空车/无司机驻泊期间立即释放环路滑窗，保证 72h 长跑无孤立条目
                    ClearVehicleNodeLoopHistory(v.Id);
                }
            }
            else
            {
                ClearVehicleNodeLoopHistory(v.Id);
            }
        }

        for (int eId = 0; eId < _edgeVehicles.Length; eId++)
        {
            var bucket = _edgeVehicles[eId];
            int count = bucket.Count;
            if (count == 0) continue;

            // 原地插入排序（零 GC）：EdgeProgress 大的前车在前
            for (int a = 1; a < count; a++)
            {
                int keyIdx = bucket[a];
                float keyProg = Vehicles[keyIdx].EdgeProgress;
                int b = a - 1;
                while (b >= 0 && Vehicles[bucket[b]].EdgeProgress < keyProg)
                {
                    bucket[b + 1] = bucket[b];
                    b--;
                }
                bucket[b + 1] = keyIdx;
            }

            var edge = Roads.Edges[eId];
            float invLen = 1f / MathF.Max(1f, edge.LengthMeters);
            float minGapProgress = 7.2f * invLen;

            float frontProg0 = 2f, frontProg1 = 2f;
            float frontSpeed0 = 99f, frontSpeed1 = 99f;

            for (int k = 0; k < count; k++)
            {
                var v = Vehicles[bucket[k]];
                int laneKey = edge.Lanes >= 2 ? (v.LaneSlot & 1) : 0;

                if (v.IsAbandoned || v.IsDestroyed)
                {
                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    v.CurrentSpeedMps = 0f;
                    continue;
                }

                // 物理铁律：没人驾驶的车辆绝不能自己跑！无成年司机时静静停泊在路边（不移动、不耗油、不阻塞正常通行车道）
                bool hasAdultDriver = v.PassengerIds.Count > 0
                    && v.PassengerIds[0] >= 0
                    && v.PassengerIds[0] < Agents.Count
                    && Agents[v.PassengerIds[0]].CanDriveVehicle;
                if (!hasAdultDriver)
                {
                    v.CurrentSpeedMps = 0f;
                    v.StuckSeconds = 0f;
                    // 即使停泊路边，若被烈火吞没仍遵循真实物理会烤爆油箱
                    float parkedFire = Grid.FireIntensity[Grid.ToCellIndex(v.X, v.Z)];
                    if (parkedFire > 0.55f && v.Fuel > 4f && _rng.NextDouble() < 0.10f * parkedFire * dtSec)
                        DetonateVehicleByFire(v, edge);
                    continue;
                }

                // 汽车载有易燃汽油，进入高热火海极易触发油箱烤爆殉爆
                float vFire = Grid.FireIntensity[Grid.ToCellIndex(v.X, v.Z)];
                if (vFire > 0.42f && v.Fuel > 4f && _rng.NextDouble() < 0.18f * vFire * dtSec)
                {
                    DetonateVehicleByFire(v, edge);
                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    continue;
                }

                float bprSpeed = edge.ComputeActualSpeedMps(v.HasPriorityRightOfWay);
                float maxSpeed = MathF.Min(v.FreeSpeedMps, bprSpeed);

                // 若前方 14m 处突发烈火且尚未被彻底堵死，稍微放缓以在路口拐弯避火或冲过边缘
                float probeFire = Grid.FireIntensity[Grid.ToCellIndex(v.X + v.HeadingX * 14f, v.Z + v.HeadingZ * 14f)];
                if (probeFire > 0.55f && vFire < 0.25f)
                    maxSpeed = MathF.Min(maxSpeed, 4.5f);

                float frontProg = laneKey == 0 ? frontProg0 : frontProg1;
                float frontSpeed = laneKey == 0 ? frontSpeed0 : frontSpeed1;
                float gap = frontProg - v.EdgeProgress;

                // 双车道变道绕行：若本车道前方被抛锚/慢车堵住，且相邻车道前方通畅，带 2.8s 冷却并复用 TurnBlend 平滑斜向并线（绝不乒乓横跳哆嗦）
                if (v.LaneChangeCooldownSec > 0f)
                    v.LaneChangeCooldownSec = MathF.Max(0f, v.LaneChangeCooldownSec - dtSec);
                if (edge.Lanes >= 2 && v.LaneChangeCooldownSec <= 0f && gap < minGapProgress * 2.2f && frontSpeed < 1.5f)
                {
                    int altLane = laneKey ^ 1;
                    float altFrontProg = altLane == 0 ? frontProg0 : frontProg1;
                    float altFrontSpeed = altLane == 0 ? frontSpeed0 : frontSpeed1;
                    float altGap = altFrontProg - v.EdgeProgress;
                    if (altGap > minGapProgress * 2.5f && (altFrontSpeed > frontSpeed + 1.8f || altGap > gap + minGapProgress * 1.4f))
                    {
                        v.TurnStartX = v.X;
                        v.TurnStartZ = v.Z;
                        v.TurnStartDirX = v.HeadingX;
                        v.TurnStartDirZ = v.HeadingZ;
                        v.TurnBlend = 0.15f;
                        v.LaneSlot = altLane;
                        v.LaneChangeCooldownSec = 2.8f;
                        laneKey = altLane;
                        frontProg = altFrontProg;
                        frontSpeed = altFrontSpeed;
                        gap = altGap;
                    }
                }

                if (gap < minGapProgress)
                {
                    maxSpeed = MathF.Min(maxSpeed, frontSpeed * 0.5f);
                    if (gap < minGapProgress * 0.65f) maxSpeed = 0f;
                }
                else if (gap < minGapProgress * 2.2f)
                {
                    float t = (gap - minGapProgress) / (minGapProgress * 1.2f);
                    maxSpeed = MathF.Min(maxSpeed, frontSpeed + (maxSpeed - frontSpeed) * t);
                }

                // 一阶车速惯性阻尼滤波（避免 0 ↔ 满速 之间单帧硬跳抖动）
                float prevSpeed = v.CurrentSpeedMps;
                float speedLerp = Math.Clamp(dtSec * 6.0f, 0.08f, 1.0f);
                maxSpeed = MathF.Max(0f, prevSpeed + (maxSpeed - prevSpeed) * speedLerp);
                if (gap < minGapProgress * 0.55f) maxSpeed = 0f;
                v.CurrentSpeedMps = maxSpeed;

                // 消耗汽油（真实物理比例）：
                // - 平时和平窗口（>8h）且无撤离乘客的背景巡游车会在城区正常补油，绝不在灾前白白跑干油把整城堵成废弃车场；
                // - 一旦载有撤离乘客、或进入临爆 <= 8h / 灾爆期，全面切入真实存量耗油，耗尽后抛锚全员徒步！
                float movedMeters = maxSpeed * dtSec;
                bool activeFuelCrisis = v.PassengerIds.Count > 0 || RemainingCountdownHours <= 8.0f || cityWideEvac;
                if (activeFuelCrisis)
                {
                    v.Fuel = MathF.Max(0f, v.Fuel - (movedMeters * v.FuelBurnPerMeter + 0.008f * dtSec));
                }
                else
                {
                    v.Fuel = MathF.Max(v.MaxFuel * 0.45f, v.Fuel - movedMeters * v.FuelBurnPerMeter * 0.35f);
                }
                if (v.Fuel <= 0.001f)
                {
                    v.Fuel = 0f;
                    v.OutOfFuel = true;
                    v.IsAbandoned = true;
                    v.CurrentSpeedMps = 0f;
                    edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.06f);
                    Roads.TotalAbandonedVehicles++;
                    DisembarkAllPassengers(v, "车辆汽油耗尽熄火抛锚，被迫下车徒步逃生！");

                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    continue;
                }

                if (maxSpeed < 1.2f && v.Type == VehicleType.PrivateCar && v.IsEvacuating && activeFuelCrisis)
                {
                    v.StuckSeconds += dtSec;
                    if (v.StuckSeconds > 36f)
                    {
                        v.IsAbandoned = true;
                        edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.08f);
                        Roads.TotalAbandonedVehicles++;
                        DisembarkAllPassengers(v, "前方严重死锁，被迫弃车沿人行道徒步逃生");

                        if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                        else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                        continue;
                    }
                }
                else
                {
                    v.StuckSeconds = MathF.Max(0f, v.StuckSeconds - dtSec * 0.6f);
                }

                float nextProg = v.EdgeProgress + movedMeters * invLen;
                if (gap < 1.5f && nextProg > frontProg - minGapProgress * 0.85f)
                    nextProg = MathF.Max(v.EdgeProgress, frontProg - minGapProgress * 0.85f);

                v.EdgeProgress = nextProg;

                if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = maxSpeed; }
                else { frontProg1 = v.EdgeProgress; frontSpeed1 = maxSpeed; }

                bool arrivedNewNode = false;
                int arrivedNodeId = -1;
                if (v.EdgeProgress >= 1f)
                {
                    int arrivedNode = edge.ToNodeId;
                    arrivedNewNode = true;
                    arrivedNodeId = arrivedNode;
                    var nb = Roads.Nodes[arrivedNode];

                    if (nb.IsSafeZoneExit && v.PassengerIds.Count > 0)
                    {
                        // 抵达北山安全区入口：送达准备进入北山安全区的乘客下车；若成年司机当前目标明确在城区（往返救人/接人），留在驾驶座掉头返城！
                        for (int pi = v.PassengerIds.Count - 1; pi >= 0; pi--)
                        {
                            int pid = v.PassengerIds[pi];
                            var p = Agents[pid];
                            bool headingBackToCity = pi == 0
                                && p.CanDriveVehicle
                                && TryResolveAgentDesiredDestination(p, out _, out float backDestZ, out _, out _, out bool backNorth)
                                && !backNorth
                                && backDestZ > Layout.SafeZoneZ + 16f;
                            if (headingBackToCity) continue;

                            v.PassengerIds.RemoveAt(pi);
                            p.VehicleId = null;
                            p.LastVehicleDisembarkSimHour = ElapsedSimHours;
                            p.LastDisembarkVehicleId = v.Id;
                            p.HasLastDisembarkGoal = true;
                            p.LastDisembarkGoalX = nb.X;
                            p.LastDisembarkGoalZ = nb.Z;
                            p.X = nb.X + (float)(_rng.NextDouble() * 2 - 1) * 10f;
                            p.Z = nb.Z - 4f - (float)_rng.NextDouble() * 10f;
                            p.TargetX = p.X;
                            p.TargetZ = p.Z;
                            p.InSafeZone = true;
                            p.PushMemory(ElapsedSimHours, "乘车顺利穿越出城主干道抵达北山安全区", 0.9f);
                        }

                        // 若车内无人或已无成年人司机，清空剩余乘客与目的地
                        SyncVehicleDriverDestination(v);
                    }

                    int nextEdgeId = SelectFireSafeVehicleEdge(v, arrivedNode, edge.FromNodeId, nb.IsSafeZoneExit);

                    if (nextEdgeId >= 0)
                    {
                        // 记录转弯起点，用于路口丝滑过弯插值
                        v.TurnStartX = v.X;
                        v.TurnStartZ = v.Z;
                        v.TurnStartDirX = v.HeadingX;
                        v.TurnStartDirZ = v.HeadingZ;
                        v.TurnBlend = 0f;

                        v.PreviousNodeId = arrivedNode;
                        v.CurrentEdgeId = nextEdgeId;
                        v.EdgeProgress = 0.01f;
                    }
                    else
                    {
                        // 断头路/无可用安全出边时明确刹停并累加受困计时，防止车轮空转原地哆嗦或永久死卡
                        v.EdgeProgress = 0.98f;
                        v.CurrentSpeedMps = 0f;
                        v.StuckSeconds += dtSec;
                        if (v.StuckSeconds > 18f)
                        {
                            v.IsAbandoned = true;
                            edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.05f);
                            Roads.TotalAbandonedVehicles++;
                            DisembarkAllPassengers(v, "前方道路尽头无法通行，被迫下车徒步！");
                        }
                    }
                }

                var (tx, tz, tDirX, tDirZ) = Roads.SampleVehiclePose(v.CurrentEdgeId, v.EdgeProgress, v.LaneSlot);

                // 路口/弯道平滑过渡（在进入新路段前 ~0.6 秒内平滑融入目标车道与切线朝向）
                if (v.TurnBlend < 1f)
                {
                    float blendSpeed = MathF.Max(1.6f, maxSpeed * 0.14f);
                    v.TurnBlend = MathF.Min(1f, v.TurnBlend + dtSec * blendSpeed);
                    float s = v.TurnBlend * v.TurnBlend * (3f - 2f * v.TurnBlend);

                    v.X = v.TurnStartX + (tx - v.TurnStartX) * s;
                    v.Z = v.TurnStartZ + (tz - v.TurnStartZ) * s;

                    float sAng = MathF.Atan2(v.TurnStartDirZ, v.TurnStartDirX);
                    float tAng = MathF.Atan2(tDirZ, tDirX);
                    float deltaAng = tAng - sAng;
                    while (deltaAng > MathF.PI) deltaAng -= MathF.Tau;
                    while (deltaAng < -MathF.PI) deltaAng += MathF.Tau;
                    // 最短弧角速度插值：彻底消除 180° 掉头时线性向量过零点导致的瞬时跳反/打横抖动
                    float curAng = sAng + deltaAng * s;
                    v.HeadingX = MathF.Cos(curAng);
                    v.HeadingZ = MathF.Sin(curAng);
                }
                else
                {
                    v.X = tx;
                    v.Z = tz;
                    v.HeadingX = tDirX;
                    v.HeadingZ = tDirZ;
                }

                // 高速行驶中的载具可直接撞开/撞飞拦路僵尸！
                if (_aliveZombieIndices.Count > 0 && maxSpeed >= 3.0f)
                    RamNearbyZombies(v, maxSpeed);

                // 每辆车抵达新路口仅计 1 次环路检测（严禁放进乘客循环里导致多人同乘误判绕圈、半路把伤员独自丢下！）
                bool vehicleLoopDetected = arrivedNewNode && v.PassengerIds.Count > 0 && RecordAndCheckVehicleNodeLoop(v.Id, arrivedNodeId);

                for (int pi = v.PassengerIds.Count - 1; pi >= 0; pi--)
                {
                    int pid = v.PassengerIds[pi];
                    var p = Agents[pid];
                    if (!p.IsAlive || p.HasEscapedRegion || p.IsBoardedEvacAircraft || p.ShelteredInId.HasValue)
                    {
                        p.VehicleId = null;
                        v.PassengerIds.RemoveAt(pi);
                        if (v.PassengerIds.Count == 0)
                            ClearVehicleNodeLoopHistory(v.Id);
                        continue;
                    }

                    p.X = v.X;
                    p.Z = v.Z;
                    p.HeadingX = v.HeadingX;
                    p.HeadingZ = v.HeadingZ;

                    // 1) 若乘客明确切为原地驻守/加固/刻录留痕，立即安全靠边下车；
                    // 2) 若乘客拥有明确目的地且已抵达附近（寻人20m / 地标24m），自动安全靠边下车执行现场操作！
                    // （无明确新目的地但仍在乘车的乘客保持在车内继续行驶，不无故赶下车）
                    bool wantsStopHere = p.CurrentAction == ActionType.FortifyShelter
                        || p.MovePlan is { Mode: MoveMode.Hold }
                        || p.AiTargetIntent.Equals("stay", StringComparison.OrdinalIgnoreCase)
                        || p.LegacyActionLockTimer > 0f;
                    if (wantsStopHere)
                    {
                        DisembarkSinglePassengerAtSidewalk(v, pi, "已切换为原地驻守/现场操作，靠边下车");
                        continue;
                    }

                    if (TryResolveAgentDesiredDestination(p, out float ptx, out float ptz, out int? pTargetNpcId, out string pLabel, out bool pIsNorthEvac))
                    {
                        // 停机坪支路尽头距圆形停机坪中心约 40m（避开 16m 台面穿模），因此停机坪下车半径必须覆盖支路尽头（50m）；
                        // 通用兜底：对郊区地堡/野地坐标等离路较远的目标，一旦车抵达“全路网局部最近路口”（再开只会掉头或越开越远），88m 内立即下车步行！
                        // （北山撤离目标仍直通 IsSafeZoneExit 公路出口，不提前在城内半路放下）
                        bool isHelipadTarget = pLabel.Contains("停机坪", StringComparison.Ordinal)
                            || ((ptx - Helipad.X) * (ptx - Helipad.X) + (ptz - Helipad.Z) * (ptz - Helipad.Z) <= 18f * 18f);
                        float arriveRadius = isHelipadTarget ? 50f : (pTargetNpcId.HasValue ? 24f : 34f);
                        float pdx = ptx - v.X;
                        float pdz = ptz - v.Z;
                        float pDistSq = pdx * pdx + pdz * pdz;
                        bool atNearestRoadDropoff = !pIsNorthEvac
                            && arrivedNewNode
                            && pDistSq <= 88f * 88f
                            && IsAtClosestRoadNodeToTarget(arrivedNodeId, ptx, ptz, v.CanUseOffRoad);
                        if (pDistSq <= arriveRadius * arriveRadius || atNearestRoadDropoff || vehicleLoopDetected)
                        {
                            string dropNote = vehicleLoopDetected
                                ? $"车辆在路口绕行未果，靠边下车步行前往{pLabel}"
                                : $"驾车抵达{pLabel}附近下车执行操作";
                            DisembarkSinglePassengerAtSidewalk(v, pi, dropNote, ptx, ptz);
                        }
                    }
                    else if (vehicleLoopDetected)
                    {
                        DisembarkSinglePassengerAtSidewalk(v, pi, "车辆在路口绕行未果，靠边下车步行");
                    }
                }

                if (vehicleLoopDetected && v.PassengerIds.Count == 0)
                {
                    v.ClearDestination();
                    ClearVehicleNodeLoopHistory(v.Id);
                }

                if (v.PassengerIds.Count == 0 && v.HasAssignedDestination)
                {
                    v.ClearDestination();
                    v.IsEvacuating = cityWideEvac;
                    ClearVehicleNodeLoopHistory(v.Id);
                }
                else if (v.PassengerIds.Count > 0)
                {
                    // 乘客下车后若驾驶座不再是成年人，立即顺位交接或安排无司机乘客安全下车（严禁未成年人独自开车）
                    SyncVehicleDriverDestination(v);
                }
            }
        }
    }

    private void SyncVehicleDriverDestination(VehicleAgent v)
    {
        for (int i = v.PassengerIds.Count - 1; i >= 0; i--)
        {
            int pid = v.PassengerIds[i];
            if (pid < 0 || pid >= Agents.Count || !Agents[pid].IsAlive || Agents[pid].HasEscapedRegion || Agents[pid].IsBoardedEvacAircraft || Agents[pid].ShelteredInId.HasValue)
            {
                if (pid >= 0 && pid < Agents.Count) Agents[pid].VehicleId = null;
                v.PassengerIds.RemoveAt(i);
            }
        }

        if (v.PassengerIds.Count == 0)
        {
            v.ClearDestination();
            ClearVehicleNodeLoopHistory(v.Id);
            return;
        }

        // 严守交通铁律：驾驶座（PassengerIds[0]）必须是具备驾驶能力的成年人（Age >= 18）；若原司机下车则顺位寻找车内成年人接管
        int adultDriverSlot = -1;
        for (int i = 0; i < v.PassengerIds.Count; i++)
        {
            if (Agents[v.PassengerIds[i]].CanDriveVehicle)
            {
                adultDriverSlot = i;
                break;
            }
        }

        if (adultDriverSlot < 0)
        {
            // 车内无任何成年人可驾驶（例如只剩未成年人或重伤员），严禁车辆自行带走乘客，立刻安排靠边下车
            DisembarkAllPassengers(v, "车内已无成年驾驶人，安全靠边下车");
            return;
        }

        if (adultDriverSlot > 0)
        {
            int driverId = v.PassengerIds[adultDriverSlot];
            v.PassengerIds.RemoveAt(adultDriverSlot);
            v.PassengerIds.Insert(0, driverId);
        }

        var driver = Agents[v.PassengerIds[0]];
        if (TryResolveAgentDesiredDestination(driver, out float dtx, out float dtz, out int? targetNpcId, out string label, out bool isNorthCampEvac))
        {
            v.DestinationX = dtx;
            v.DestinationZ = dtz;
            v.DestinationNpcId = targetNpcId;
            v.DestinationLabel = label;
            v.IsEvacuating = isNorthCampEvac;
        }
        else
        {
            v.ClearDestination();
        }
    }

    private void DisembarkSinglePassengerAtSidewalk(VehicleAgent v, int passengerListIdx, string memoryNote, float? goalX = null, float? goalZ = null)
    {
        int pid = v.PassengerIds[passengerListIdx];
        v.PassengerIds.RemoveAt(passengerListIdx);
        if (pid < 0 || pid >= Agents.Count) return;

        var p = Agents[pid];
        p.VehicleId = null;
        p.LastVehicleDisembarkSimHour = ElapsedSimHours;
        p.LastDisembarkVehicleId = v.Id;
        if (goalX.HasValue && goalZ.HasValue)
        {
            p.HasLastDisembarkGoal = true;
            p.LastDisembarkGoalX = goalX.Value;
            p.LastDisembarkGoalZ = goalZ.Value;
        }
        else if (TryResolveAgentDesiredDestination(p, out float rx, out float rz, out _, out _, out _))
        {
            p.HasLastDisembarkGoal = true;
            p.LastDisembarkGoalX = rx;
            p.LastDisembarkGoalZ = rz;
        }
        p.WalkEdgeId = -1;
        p.WalkProgress = Math.Clamp(v.EdgeProgress, 0.02f, 0.98f);

        // 平滑落到当前道路侧边人行道，并推离建筑避免穿模
        var (sx, sz, _, _) = Roads.SampleSidewalkPose(v.CurrentEdgeId, p.WalkProgress, p.WalkLateralOffset);
        (p.X, p.Z) = Layout.PushOutOfBuildings(sx, sz, radius: 0.75f);
        p.VelX = 0f;
        p.VelZ = 0f;
        p.PushMemory(ElapsedSimHours, memoryNote, 0.78f);
        // 车辆清空后同步释放环路检测历史，避免下一次新乘次被旧时间戳误判绕圈
        if (v.PassengerIds.Count == 0)
            ClearVehicleNodeLoopHistory(v.Id);
    }

    private void DisembarkAllPassengers(VehicleAgent v, string memoryNote)
    {
        for (int i = 0; i < v.PassengerIds.Count; i++)
        {
            int pid = v.PassengerIds[i];
            if (pid < 0 || pid >= Agents.Count) continue;
            var p = Agents[pid];
            p.VehicleId = null;
            p.LastVehicleDisembarkSimHour = ElapsedSimHours;
            p.LastDisembarkVehicleId = v.Id;
            if (TryResolveAgentDesiredDestination(p, out float rx, out float rz, out _, out _, out _))
            {
                p.HasLastDisembarkGoal = true;
                p.LastDisembarkGoalX = rx;
                p.LastDisembarkGoalZ = rz;
            }
            p.WalkEdgeId = v.CurrentEdgeId;
            p.WalkProgress = v.EdgeProgress;
            p.PushMemory(ElapsedSimHours, memoryNote, 0.86f);
        }
        v.PassengerIds.Clear();
        v.ClearDestination();
        ClearVehicleNodeLoopHistory(v.Id);
    }

    private void DetonateVehicleByFire(VehicleAgent v, RoadEdge edge)
    {
        v.IsDestroyed = true;
        v.IsAbandoned = true;
        v.Fuel = 0f;
        v.CurrentSpeedMps = 0f;
        edge.Blockage = MathF.Min(0.96f, edge.Blockage + 0.22f);
        Roads.TotalAbandonedVehicles++;
        ClearVehicleNodeLoopHistory(v.Id);

        int vCell = Grid.ToCellIndex(v.X, v.Z);
        Grid.FireIntensity[vCell] = MathF.Max(Grid.FireIntensity[vCell], 0.95f);
        Grid.SmokeDensity[vCell] = MathF.Min(1f, Grid.SmokeDensity[vCell] + 0.65f);
        Grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, v.X, v.Z, Grid.CellSize * 1.1f, 0.92f));
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "fire_panic",
            $"💥 车辆殉爆：逃生车辆被大火烤爆油箱炸毁（车内{v.PassengerIds.Count}人受波及）！",
            v.PassengerIds.Count > 0 ? v.PassengerIds[0] : -1, v.X, v.Z);

        for (int i = 0; i < v.PassengerIds.Count; i++)
        {
            int pid = v.PassengerIds[i];
            if (pid < 0 || pid >= Agents.Count) continue;
            var p = Agents[pid];
            p.VehicleId = null;
            if (!p.IsAlive) continue;
            p.Health -= 0.85f;
            if (p.Health <= 0f)
            {
                p.Health = 0f;
                p.CurrentAction = ActionType.Dead;
                p.CauseOfDeath = DeathCause.Fire;
                p.PushMemory(ElapsedSimHours, "所乘车辆被大火烤爆油箱殉爆遇难！", 1.0f);
            }
            else
            {
                p.WalkEdgeId = -1;
                p.Panic = 1.0f;
                p.PushMemory(ElapsedSimHours, "车辆油箱遇火爆炸，带伤跳车逃生！", 0.95f);
            }
        }
        v.PassengerIds.Clear();
    }

    private int SelectFireSafeVehicleEdge(VehicleAgent v, int arrivedNode, int prevNode, bool isSafeExit)
    {
        int preferred = -1;
        if (v.HasAssignedDestination)
        {
            preferred = PickVehicleEdgeTowardPoint(v, arrivedNode, prevNode, v.DestinationX!.Value, v.DestinationZ!.Value);
        }
        if (preferred < 0 && v.IsEvacuating && !isSafeExit)
            preferred = Roads.GetEvacuationNextEdge(arrivedNode, v.CanUseOffRoad);
        if (preferred < 0)
            preferred = Roads.PickCruiseNextEdge(arrivedNode, prevNode, v.CanUseOffRoad, _rng);

        if (preferred >= 0 && SampleEdgeFire(preferred) <= 0.22f)
            return preferred;

        // 默认道路着火：主动绕开火焰，挑选火势最低的替代出边！
        var outs = Roads.Nodes[arrivedNode].OutgoingEdgeIds;
        int safest = preferred;
        float lowestFire = preferred >= 0 ? SampleEdgeFire(preferred) : float.MaxValue;
        for (int i = 0; i < outs.Count; i++)
        {
            int candId = outs[i];
            var ce = Roads.Edges[candId];
            if (ce.IsOffRoadOnly && !v.CanUseOffRoad) continue;
            if (ce.Integrity <= 0.05f || ce.Blockage >= 0.90f) continue;
            if (ce.ToNodeId == prevNode && outs.Count > 1) continue;

            float f = SampleEdgeFire(candId);
            if (f < lowestFire - 0.05f)
            {
                lowestFire = f;
                safest = candId;
            }
        }
        return safest;
    }

    /// <summary>
    /// 判断指定路口节点是否已是路网中距离目标点 (tx, tz) 的局部最近可达节点
    /// （所有可通行出边终点都比当前节点更远或仅能掉头），用于郊区停机坪/地堡/野地目标到站立刻下车，彻底杜绝车辆绕圈兜风。
    /// </summary>
    /// <summary>
    /// 全意图级车辆 24s 节点环路死循环检测：若车辆在 24 秒内第 3 次踏入同一路口节点，立即判定绕圈并令乘客下车步行直达。
    /// </summary>
    private bool RecordAndCheckVehicleNodeLoop(int vehicleId, int nodeId)
    {
        if (nodeId < 0) return false;
        if (!_vehicleRecentNodes.TryGetValue(vehicleId, out var history))
        {
            history = new List<(int NodeId, float TimeSec)>(VehicleNodeLoopMaxEntries);
            _vehicleRecentNodes[vehicleId] = history;
        }
        float cutoff = _vehicleLoopClockSec - VehicleNodeLoopWindowSec;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].TimeSec < cutoff)
                history.RemoveAt(i);
        }
        history.Add((nodeId, _vehicleLoopClockSec));
        // 硬上限裁剪：确保单车节点队列永不超过 16 条，防止 72h 连续运行产生异常内存增长
        if (history.Count > VehicleNodeLoopMaxEntries)
            history.RemoveRange(0, history.Count - VehicleNodeLoopMaxEntries);

        int hits = 0;
        for (int i = 0; i < history.Count; i++)
        {
            if (history[i].NodeId == nodeId) hits++;
        }
        if (hits >= 3)
        {
            ClearVehicleNodeLoopHistory(vehicleId);
            return true;
        }
        if (history.Count == 0)
            ClearVehicleNodeLoopHistory(vehicleId);
        return false;
    }

    private bool IsAtClosestRoadNodeToTarget(int nodeId, float tx, float tz, bool canUseOffRoad)
    {
        if (nodeId < 0 || nodeId >= Roads.Nodes.Count) return false;
        var cur = Roads.Nodes[nodeId];
        float curD2 = (cur.X - tx) * (cur.X - tx) + (cur.Z - tz) * (cur.Z - tz);
        var outs = cur.OutgoingEdgeIds;
        for (int i = 0; i < outs.Count; i++)
        {
            var e = Roads.Edges[outs[i]];
            if (e.IsOffRoadOnly && !canUseOffRoad) continue;
            if (e.Integrity <= 0.05f || e.Blockage >= 0.90f) continue;
            var nb = Roads.Nodes[e.ToNodeId];
            float nbD2 = (nb.X - tx) * (nb.X - tx) + (nb.Z - tz) * (nb.Z - tz);
            if (nbD2 < curD2 - 16f)
                return false;
        }
        return true;
    }

    private int PickVehicleEdgeTowardPoint(VehicleAgent v, int currentNode, int prevNode, float tx, float tz)
    {
        var outs = Roads.Nodes[currentNode].OutgoingEdgeIds;
        int bestEdge = -1;
        // 优先走真实 Dijkstra 最短路（米级代价 + 建筑遮挡惩罚），杜绝隔楼误判、贪心绕远或反复掉头
        if (Roads.TryComputeShortestPathToPoint(
                currentNode,
                tx,
                tz,
                v.CanUseOffRoad,
                eid => SampleEdgeFire(eid) * 300f,
                skipBlockedForVehicle: true,
                out int spEdge,
                out _,
                terminalPenalty: (nx, nz) => ComputeGoalTerminalPenalty(nx, nz, tx, tz)))
        {
            if (spEdge >= 0)
                return spEdge;
        }

        float bestScore = float.MaxValue;
        int fallbackReverse = -1;

        for (int i = 0; i < outs.Count; i++)
        {
            int candId = outs[i];
            var ce = Roads.Edges[candId];
            if (ce.IsOffRoadOnly && !v.CanUseOffRoad) continue;
            if (ce.Integrity <= 0.05f || ce.Blockage >= 0.90f) continue;

            var nb = Roads.Nodes[ce.ToNodeId];
            float dx = nb.X - tx;
            float dz = nb.Z - tz;
            float d2 = dx * dx + dz * dz;
            float hazardPenalty = SampleEdgeFire(candId) * 32000f;
            float score = d2 + hazardPenalty;

            if (ce.ToNodeId == prevNode && outs.Count > 1)
            {
                // 提高反向边惩罚（等效 ~110m），防止车辆在 20m 格网路口反复 180° 掉头绕圈兜风
                if (fallbackReverse < 0) fallbackReverse = candId;
                score += 12000f;
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestEdge = candId;
            }
        }
        return bestEdge >= 0 ? bestEdge : fallbackReverse;
    }

    /// <summary>
    /// 统一提取市民当前明确想去的目的地坐标（涵盖找同伴协作、去医院/超市/资料馆/停机坪、自由坐标与撤离），
    /// 供「远距离优先驾车直达 → 抵达附近自动下车操作」机制与车辆导航共享。
    /// </summary>
    public bool TryResolveAgentDesiredDestination(
        NPCAgent npc,
        out float tx,
        out float tz,
        out int? targetNpcId,
        out string label,
        out bool isNorthCampEvac)
    {
        tx = 0f;
        tz = 0f;
        targetNpcId = null;
        label = string.Empty;
        isNorthCampEvac = false;

        bool hasExplicitMove = npc.MovePlan is { Mode: not MoveMode.None and not MoveMode.Hold };
        if (npc.IsTrapped || npc.IsShockFrozen || npc.LegacyActionLockTimer > 0f || (npc.CurrentAction == ActionType.FortifyShelter && !hasExplicitMove))
            return false;

        if (npc.MovePlan is { } plan)
        {
            if (plan.Mode == MoveMode.Hold)
                return false;

            if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive && !Agents[tid].HasEscapedRegion)
            {
                tx = Agents[tid].X;
                tz = Agents[tid].Z;
                targetNpcId = tid;
                label = $"寻访{Agents[tid].Name}";
                return true;
            }

            if (plan.Mode == MoveMode.GotoLandmark && TryResolveLandmarkPoint(plan.Landmark, out float lx, out float lz))
            {
                if (plan.Landmark.Equals("supermarket", StringComparison.OrdinalIgnoreCase) && HasAbundantFood(npc))
                    return false;
                (tx, tz) = ComputeDispersedLandmarkPoint(npc.Id, lx, lz, plan.Landmark);
                label = AutonomousMovePlan.FormatLandmarkName(plan.Landmark);
                isNorthCampEvac = plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase);
                return true;
            }

            if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
            {
                tx = plan.TargetX.Value;
                tz = plan.TargetZ.Value;
                label = $"坐标({tx:F0},{tz:F0})";
                return true;
            }

            if (plan.Mode == MoveMode.Evade)
            {
                (tx, tz) = FindSafestEscapeTarget(npc.X, npc.Z);
                label = tz <= Layout.SafeZoneZ + 12f ? "北山安全区" : "安全避险方向";
                isNorthCampEvac = tz <= Layout.SafeZoneZ + 12f;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(npc.AiTargetIntent))
        {
            if (npc.AiTargetIntent.Equals("stay", StringComparison.OrdinalIgnoreCase))
                return false;

            if (npc.AiTargetIntent.Equals("follow_kol", StringComparison.OrdinalIgnoreCase)
                && npc.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count && Agents[kid].IsAlive && !Agents[kid].HasEscapedRegion)
            {
                tx = Agents[kid].X;
                tz = Agents[kid].Z;
                targetNpcId = kid;
                label = $"汇合{Agents[kid].Name}";
                return true;
            }

            if (TryResolveLandmarkPoint(npc.AiTargetIntent, out float ix, out float iz))
            {
                if (npc.AiTargetIntent.Equals("supermarket", StringComparison.OrdinalIgnoreCase) && HasAbundantFood(npc))
                    return false;
                (tx, tz) = ComputeDispersedLandmarkPoint(npc.Id, ix, iz, npc.AiTargetIntent);
                label = AutonomousMovePlan.FormatLandmarkName(npc.AiTargetIntent);
                isNorthCampEvac = npc.AiTargetIntent.Equals("north_camp", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        if (npc.CurrentAction == ActionType.HoardSupplies)
        {
            // 口粮已远超当前时间范围时不再把满粮市民强拽回超市门口
            if (HasAbundantFood(npc)) return false;
            (tx, tz) = ComputeDispersedLandmarkPoint(npc.Id, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z, "supermarket");
            label = "东区超市";
            return true;
        }

        if (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
        {
            (tx, tz) = FindSafestEscapeTarget(npc.X, npc.Z);
            label = tz <= Layout.SafeZoneZ + 12f ? "北山安全区" : "安全避险方向";
            isNorthCampEvac = tz <= Layout.SafeZoneZ + 12f;
            return true;
        }

        return false;
    }

    private float SampleEdgeFire(int edgeId)
    {
        var e = Roads.Edges[edgeId];
        var na = Roads.Nodes[e.FromNodeId];
        var nb = Roads.Nodes[e.ToNodeId];
        // 统一采样全物理危险度（火焰 + 异变场 + 烟雾 + 病原体），让车与人的安全绕行不再对非火灾灾难失明
        float hMid = Grid.SampleHazardAt((na.X + nb.X) * 0.5f, (na.Z + nb.Z) * 0.5f);
        float hEnd = Grid.SampleHazardAt(nb.X, nb.Z);
        return MathF.Max(hMid, hEnd);
    }

    private void RamNearbyZombies(VehicleAgent v, float speedMps)
    {
        const float hitR2 = 3.8f * 3.8f;
        float half = Config.MapSizeMeters * 0.48f;
        bool rammedAny = false;

        for (int zi = 0; zi < _aliveZombieIndices.Count; zi++)
        {
            var z = Agents[_aliveZombieIndices[zi]];
            if (!z.IsZombie) continue;
            float dx = z.X - v.X;
            float dz = z.Z - v.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 > hitR2) continue;

            // 将拦路僵尸沿车头侧前方狠狠撞飞 6~9 米，高速直接碾压消灭！
            float sideSign = (dx * -v.HeadingZ + dz * v.HeadingX) >= 0f ? 1f : -1f;
            float knockDist = 6.0f + MathF.Min(4.0f, speedMps * 0.25f);
            float pushX = v.HeadingX * 0.55f + (-v.HeadingZ * sideSign) * 0.83f;
            float pushZ = v.HeadingZ * 0.55f + (v.HeadingX * sideSign) * 0.83f;

            float nx = Math.Clamp(z.X + pushX * knockDist, -half, half);
            float nz = Math.Clamp(z.Z + pushZ * knockDist, -half, half);
            (z.X, z.Z) = Layout.PushOutOfBuildings(nx, nz, radius: 0.7f);

            if (speedMps >= 7.5f)
            {
                z.IsZombie = false;
                z.Health = 0f;
                z.CurrentAction = ActionType.Dead;
                z.CauseOfDeath = DeathCause.ChaosTrample;
                z.PushMemory(ElapsedSimHours, "拦路时被高速冲锋的逃生车辆直接撞飞消灭", 1.0f);
            }

            v.ZombiesRammed++;
            v.Fuel = MathF.Max(0f, v.Fuel - 0.8f);
            rammedAny = true;
        }

        if (rammedAny && v.PassengerIds.Count > 0)
        {
            var driver = Agents[v.PassengerIds[0]];
            if (driver.IsAlive && (v.ZombiesRammed == 1 || v.ZombiesRammed % 5 == 0))
                driver.PushMemory(ElapsedSimHours, $"驾车高速撞开拦路尸群强行突围（累计撞飞 {v.ZombiesRammed} 只）！", 0.85f);
        }
    }

    private void StepAgents(float dtSec)
    {
        float half = Config.MapSizeMeters * 0.5f;
        float safeZoneZ = Layout.SafeZoneZ;
        int alive = 0, looters = 0;
        float panicSum = 0f;

        float velLerp = Math.Clamp(dtSec * 6.5f, 0.08f, 1f);
        float headingLerp = Math.Clamp(dtSec * 7.5f, 0.08f, 1f);

        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;
            alive++;
            if (npc.HasEscapedRegion)
            {
                // 已乘应急直升机成功脱离灾难地，保持静默安全状态
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.Panic = MathF.Max(0f, npc.Panic - 0.12f * dtSec);
                continue;
            }
            if (npc.IsBoardedEvacAircraft)
            {
                // 已登机在停机坪舱内等待起飞：坐标锚定停机坪，跳过地面步行/推挤，仍可与周边同伴交互与接收托付手记
                npc.X = Helipad.X;
                npc.Z = Helipad.Z;
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.VehicleId = null;
                continue;
            }
            if (npc.ShelteredInId is int insideShId && insideShId >= 0 && insideShId < BuiltShelters.Count && BuiltShelters[insideShId].IsOperational)
            {
                // 已进入完好地堡内部空间：人稳守在地堡里面，不再走到外面乱跑，直到地堡耐久耗尽坍塌才撤出！
                var insideSh = BuiltShelters[insideShId];
                npc.X = insideSh.X;
                npc.Z = insideSh.Z;
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.VehicleId = null;
                npc.WalkEdgeId = -1;
                npc.CurrentAction = ActionType.FortifyShelter;
                npc.Panic = MathF.Max(0f, npc.Panic - 0.06f * dtSec);
                panicSum += npc.Panic;
                continue;
            }
            panicSum += npc.Panic;
            if (npc.CurrentAction == ActionType.LootSupplies) looters++;

            // 远距离目的地智能乘车（支持城内办事、出城救援、往返北山安全区接送）：
            // - 必须是成年人（CanDriveVehicle: Age >= 18 且清醒未流血/被困）才能接管空车驾驶，严禁未成年人开车；
            // - 未成年人、流血伤员与普通同伴可搭乘已有成年人驾驶的同目的地/救援/北山安全区顺风车快速转移；
            // - 位于北山安全区的成年救援者若要去城区救人/接人（目标远离安全区），也可在北山出入口就近开车下山往返接驳！
            bool wantsLeaveSafeZone = !npc.InSafeZone;
            bool hasApproachVehicle = false;
            float approachVehX = 0f, approachVehZ = 0f;
            if (npc.VehicleId == null
                && !npc.IsTrapped
                && !npc.IsShockFrozen
                && (ElapsedSimHours - npc.LastVehicleDisembarkSimHour) >= 0.35f
                && TryResolveAgentDesiredDestination(npc, out float destX, out float destZ, out int? destNpcId, out string destLabel, out bool isNorthEvac))
            {
                // 若刚才已驾车抵达最近路口并下车步行前往同一目标（误差 <= 35m），在 2.0h 内严禁反复重登车，必须踏实走完最后一段路！
                bool sameAsDisembarkGoal = npc.HasLastDisembarkGoal
                    && (ElapsedSimHours - npc.LastVehicleDisembarkSimHour) < 2.0f
                    && ((destX - npc.LastDisembarkGoalX) * (destX - npc.LastDisembarkGoalX)
                        + (destZ - npc.LastDisembarkGoalZ) * (destZ - npc.LastDisembarkGoalZ)) <= 35f * 35f;

                if (npc.InSafeZone && !isNorthEvac && destZ > Layout.SafeZoneZ + 16f)
                    wantsLeaveSafeZone = true;

                float gdx = destX - npc.X;
                float gdz = destZ - npc.Z;
                float gDistSq = gdx * gdx + gdz * gdz;
                bool isHelipadDest = destLabel.Contains("停机坪", StringComparison.Ordinal)
                    || ((destX - Helipad.X) * (destX - Helipad.X) + (destZ - Helipad.Z) * (destZ - Helipad.Z) <= 18f * 18f);
                float minBoardDist = isHelipadDest ? 56f : 40f;

                if (!sameAsDisembarkGoal && wantsLeaveSafeZone && gDistSq >= minBoardDist * minBoardDist)
                {
                    float gLen = MathF.Sqrt(gDistSq);
                    float dirGoalX = gdx / gLen;
                    float dirGoalZ = gdz / gLen;
                    bool canDrive = npc.CanDriveVehicle;

                    VehicleAgent? bestVehicle = null;
                    float bestScore = float.MaxValue;
                    VehicleAgent? bestApproachVehicle = null;
                    float bestApproachScore = float.MaxValue;
                    // 即时登车半径：北山 48m / 城区 36m；主动寻车走近半径：北山 105m / 城区 95m（绝不瞬移，必须先走过去拉门！）
                    float boardRadius = npc.InSafeZone ? 48f : 36f;
                    float boardRadiusSq = boardRadius * boardRadius;
                    float approachRadius = npc.InSafeZone ? 105f : 95f;
                    float approachRadiusSq = approachRadius * approachRadius;

                    for (int vIdx = 0; vIdx < Vehicles.Count; vIdx++)
                    {
                        var v = Vehicles[vIdx];
                        if (v.IsAbandoned || v.IsDestroyed || v.OutOfFuel || v.Fuel <= 5f || v.PassengerIds.Count >= v.Capacity) continue;
                        // 禁止刚下某辆车 0.65h 内又钻回同一辆车（杜绝路边绕圈重复上下车）
                        if (v.Id == npc.LastDisembarkVehicleId && (ElapsedSimHours - npc.LastVehicleDisembarkSimHour) < 0.65f) continue;
                        float d2 = (v.X - npc.X) * (v.X - npc.X) + (v.Z - npc.Z) * (v.Z - npc.Z);
                        if (d2 >= approachRadiusSq) continue;

                        if (v.PassengerIds.Count == 0)
                        {
                            // 空车只能由成年人驾驶！未成年人或重伤流血者绝不可自己开空车或走向空车
                            if (!canDrive) continue;
                            float headingDot = v.HeadingX * dirGoalX + v.HeadingZ * dirGoalZ;
                            // 救援/应急车与大巴在执行救援或北山接驳时略微加分（更适合快速接人）
                            float utilityBonus = (v.Type is VehicleType.EmergencyRescue or VehicleType.EvacuationBus) ? -90f : 0f;
                            float score = d2 - headingDot * 120f + utilityBonus;
                            if (d2 < boardRadiusSq)
                            {
                                if (score < bestScore) { bestScore = score; bestVehicle = v; }
                            }
                            else if (score < bestApproachScore)
                            {
                                bestApproachScore = score;
                                bestApproachVehicle = v;
                            }
                        }
                        else
                        {
                            // 车上必须已有成年人驾驶，才允许未成年人、伤员或普通市民搭乘顺风车/救援接驳车
                            int drvId = v.PassengerIds[0];
                            if (drvId < 0 || drvId >= Agents.Count || !Agents[drvId].CanDriveVehicle) continue;

                            bool compatible = false;
                            if (v.HasAssignedDestination)
                            {
                                float ddx = v.DestinationX!.Value - destX;
                                float ddz = v.DestinationZ!.Value - destZ;
                                compatible = (ddx * ddx + ddz * ddz) <= 48f * 48f;
                            }
                            else if (isNorthEvac && v.IsEvacuating)
                            {
                                compatible = (v.HeadingX * dirGoalX + v.HeadingZ * dirGoalZ) >= 0.40f;
                            }

                            if (compatible)
                            {
                                float score = d2 + 220f;
                                if (d2 < boardRadiusSq)
                                {
                                    if (score < bestScore) { bestScore = score; bestVehicle = v; }
                                }
                                else if (v.CurrentSpeedMps <= 2.5f && score < bestApproachScore)
                                {
                                    bestApproachScore = score;
                                    bestApproachVehicle = v;
                                }
                            }
                        }
                    }

                    if (bestVehicle != null && bestVehicle.RemainingSeats > 0)
                    {
                        bool becameDriver = bestVehicle.PassengerIds.Count == 0;
                        // 成为新司机（重新启用空车）前强制清零滑窗，杜绝跨乘次残留时间戳立刻二次误触发熔断
                        if (becameDriver)
                            ClearVehicleNodeLoopHistory(bestVehicle.Id);
                        if (bestVehicle.TryBoardPassenger(npc.Id))
                        {
                            npc.VehicleId = bestVehicle.Id;
                            npc.InSafeZone = false;
                            if (becameDriver)
                            {
                                bestVehicle.DestinationX = destX;
                                bestVehicle.DestinationZ = destZ;
                                bestVehicle.DestinationNpcId = destNpcId;
                                bestVehicle.DestinationLabel = destLabel;
                                bestVehicle.IsEvacuating = isNorthEvac;
                                npc.PushMemory(ElapsedSimHours, $"驾驶{bestVehicle.ModelDisplayName}赶往{destLabel}（抵达后下车操作）", 0.72f);
                            }
                            else
                            {
                                string drvName = Agents[bestVehicle.PassengerIds[0]].Name;
                                npc.PushMemory(ElapsedSimHours, $"搭乘{drvName}驾驶的{bestVehicle.ModelDisplayName}快速前往{destLabel}", 0.74f);
                            }
                        }
                    }
                    else if (bestApproachVehicle != null)
                    {
                        // 仅当目标比车辆更远时才绕去取车（杜绝人在终点边反而倒走 50m 去开车）
                        float vDist = MathF.Sqrt((bestApproachVehicle.X - npc.X) * (bestApproachVehicle.X - npc.X) + (bestApproachVehicle.Z - npc.Z) * (bestApproachVehicle.Z - npc.Z));
                        if (vDist < gLen * 0.75f)
                        {
                            hasApproachVehicle = true;
                            approachVehX = bestApproachVehicle.X;
                            approachVehZ = bestApproachVehicle.Z;
                        }
                    }
                }
            }

            if (npc.VehicleId == null)
            {
                bool hasExplicitWalkPlan = npc.MovePlan is { Mode: not MoveMode.None and not MoveMode.Hold };
                float speedMps = npc.CurrentAction switch
                {
                    ActionType.FleeDanger     => 4.55f,
                    ActionType.Evacuate       => 2.85f,
                    ActionType.HoardSupplies  => 2.15f,
                    ActionType.LootSupplies   => 2.35f,
                    ActionType.FortifyShelter => hasExplicitWalkPlan ? 1.55f : 0.0f,
                    _                         => 1.45f
                };
                speedMps *= npc.MoveSpeedMultiplier;
                if (npc.LegacyActionLockTimer > 0f)
                {
                    npc.LegacyActionLockTimer = MathF.Max(0f, npc.LegacyActionLockTimer - dtSec);
                    speedMps = 0f;
                }
                if (npc.IsTrapped || npc.IsShockFrozen)
                    speedMps = 0f;
                else if (npc.IsBleeding)
                    speedMps *= 0.65f;
                // 真实生理效应：彻底断粮后因低血糖与脱水导致体力明显衰弱、移速降至 62%，而非短时间内凭空暴毙
                if (npc.SuppliesDays <= 0.001f)
                    speedMps *= 0.62f;

                float desiredVx = 0f, desiredVz = 0f;
                // 诚实感官反射：同时感知火焰、原创异变毒雾/极温/辐射、病原体与近身僵尸，修复对非火灾原创灾难失明的 Bug
                float localHazard = Grid.SampleHazardAt(npc.X, npc.Z);
                float aheadHazard = Grid.SampleHazardAt(npc.X + npc.HeadingX * 10f, npc.Z + npc.HeadingZ * 10f);
                bool zombieClose = TryGetNearestZombieEscape(npc.X, npc.Z, out float zEscX, out float zEscZ);
                bool kaijuClose = TryGetNearestKaijuEscape(npc.X, npc.Z, out float kEscX, out float kEscZ);
                if (kaijuClose)
                    npc.Panic = MathF.Min(1.0f, npc.Panic + dtSec * 0.32f);
                bool immediateDanger = localHazard > 0.20f || aheadHazard > 0.28f || zombieClose || kaijuClose;

                bool holdByPlan = npc.MovePlan is { Mode: MoveMode.Hold };
                // P1 A 层步行无进展三级看门狗（6s 切向直步 / 12s 强推离建筑+±45°绕障 / 22s 标记 0 扣时认知重决策）与抵达检测
                float wGoalX = 0f, wGoalZ = 0f;
                int? wGoalNpcId = null;
                string wGoalLabel = string.Empty;
                bool hasWalkGoal = !holdByPlan
                    && !npc.InSafeZone
                    && TryResolveAgentDesiredDestination(npc, out wGoalX, out wGoalZ, out wGoalNpcId, out wGoalLabel, out _);
                string wGoalKey = wGoalNpcId.HasValue ? $"npc:{wGoalNpcId.Value}" : $"pt:{wGoalLabel}:{(int)wGoalX}:{(int)wGoalZ}";
                float wArriveRadius = wGoalNpcId.HasValue
                    ? 10f
                    : (wGoalLabel.Contains("停机坪", StringComparison.Ordinal) ? 10f : 12f);
                bool isHealthyBuildingDetour = hasWalkGoal
                    && npc.WalkEdgeId >= 0
                    && (npc.VelX * npc.VelX + npc.VelZ * npc.VelZ) >= 0.64f
                    && Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, wGoalX, wGoalZ, padding: 0.65f);
                var (forceWatchdogDirect, wdSteerX, wdSteerZ, forceWatchdogPushOut) = Liveliness.UpdateWalkingProgress(
                    npc,
                    hasWalkGoal,
                    wGoalKey,
                    wGoalLabel,
                    wGoalX,
                    wGoalZ,
                    wArriveRadius,
                    dtSec,
                    ElapsedSimHours,
                    _rng,
                    isHealthyBuildingDetour);

                if (forceWatchdogPushOut)
                {
                    (npc.X, npc.Z) = Layout.PushOutOfBuildings(npc.X, npc.Z, radius: 1.4f);
                }

                if (npc.LegacyActionLockTimer > 0f || npc.IsTrapped || npc.IsShockFrozen)
                {
                    // 正在刻录/封存文明遗物（真实承担暂停移动逃生的机会成本），或被废墟压困/急性惊恐僵直
                    desiredVx = 0f;
                    desiredVz = 0f;
                }
                else if (((npc.CurrentAction == ActionType.FortifyShelter && !hasExplicitWalkPlan) || holdByPlan) && !immediateDanger)
                {
                    // 原地加固掩体或 AI 自主决定原地驻守，安静停留不抽动（近身遇险立刻避险）
                    desiredVx = 0f;
                    desiredVz = 0f;
                }
                else if ((MathF.Abs(wdSteerX) > 0.01f || MathF.Abs(wdSteerZ) > 0.01f) && !immediateDanger)
                {
                    // L2 脱困：按随机 ±45° 侧向绕障向量平稳脱离卡点
                    desiredVx = wdSteerX * MathF.Max(speedMps, 1.85f);
                    desiredVz = wdSteerZ * MathF.Max(speedMps, 1.85f);
                    npc.WalkEdgeId = -1;
                }
                else if (hasApproachVehicle && !immediateDanger)
                {
                    // 主动快步走向附近 95m 内合法可用的车辆（空车仅限成年人；未成年人仅限成年司机顺风车）
                    float avDx = approachVehX - npc.X;
                    float avDz = approachVehZ - npc.Z;
                    float avDist = MathF.Sqrt(avDx * avDx + avDz * avDz);
                    if (avDist > 0.5f)
                    {
                        float walkToCarSpd = MathF.Max(2.35f, speedMps);
                        desiredVx = (avDx / avDist) * walkToCarSpd;
                        desiredVz = (avDz / avDist) * walkToCarSpd;
                        npc.WalkEdgeId = -1;
                    }
                }
                else if (!kaijuClose && (TryComputeDirectAutonomousMove(npc, speedMps, immediateDanger, out float autoVx, out float autoVz)
                         || (hasWalkGoal && !immediateDanger && TryComputeGoalDirectWalk(npc, wGoalX, wGoalZ, wGoalNpcId, wGoalLabel, speedMps, out autoVx, out autoVz))
                         || (forceWatchdogDirect && hasWalkGoal && TryComputeWatchdogDirectStep(npc, wGoalX, wGoalZ, speedMps, out autoVx, out autoVz))))
                {
                    // 有明确目标时：抄近道、36m 内无遮挡直抵、或 L1 看门狗绕角直步，径直前往绝不绕路耽误时间！
                    desiredVx = autoVx;
                    desiredVz = autoVz;
                    npc.WalkEdgeId = -1;
                }
                else if (immediateDanger)
                {
                    // 行人灵活优势：一旦物理危险（火焰/毒雾/异变场/尸群）就在身边，果断脱离当前道路跨空地切往安全方向！
                    float fleeSpeed = MathF.Max(speedMps, 4.45f * npc.MoveSpeedMultiplier * (npc.SuppliesDays <= 0.001f ? 0.62f : 1.0f));
                    if (npc.InSafeZone)
                    {
                        float bestX = npc.X, bestZ = npc.Z, lowestH = localHazard;
                        for (int dir = 0; dir < 8; dir++)
                        {
                            float ang = dir * MathF.PI * 0.25f;
                            float probeX = Math.Clamp(npc.X + MathF.Cos(ang) * 42f, -half * 0.92f, half * 0.92f);
                            float probeZ = Math.Clamp(npc.Z + MathF.Sin(ang) * 42f, -half * 0.92f, safeZoneZ + 10f);
                            float ph = Grid.SampleHazardAt(probeX, probeZ);
                            if (ph < lowestH) { lowestH = ph; bestX = probeX; bestZ = probeZ; }
                        }
                        float edx = bestX - npc.X, edz = bestZ - npc.Z;
                        float ed = MathF.Sqrt(edx * edx + edz * edz);
                        float fx = ed > 1f ? edx / ed : 0f;
                        float fz = ed > 1f ? edz / ed : 0f;
                        if (zombieClose) { fx += zEscX * 1.4f; fz += zEscZ * 1.4f; }
                        if (kaijuClose) { fx += kEscX * 1.8f; fz += kEscZ * 1.8f; }
                        float fl = MathF.Sqrt(fx * fx + fz * fz);
                        if (fl > 0.01f)
                        {
                            desiredVx = (fx / fl) * fleeSpeed;
                            desiredVz = (fz / fl) * fleeSpeed;
                            npc.TargetX = Math.Clamp(npc.X + (fx / fl) * 35f, -half * 0.92f, half * 0.92f);
                            npc.TargetZ = Math.Clamp(npc.Z + (fz / fl) * 35f, -half * 0.92f, safeZoneZ + 8f);
                        }
                        npc.WalkEdgeId = -1;
                    }
                    else
                    {
                        var (fx, fz) = _evacFlowField.SampleDirection(npc.X, npc.Z);
                        if (zombieClose) { fx = fx * 0.45f + zEscX * 1.1f; fz = fz * 0.45f + zEscZ * 1.1f; }
                        if (kaijuClose) { fx = fx * 0.30f + kEscX * 1.45f; fz = fz * 0.30f + kEscZ * 1.45f; }
                        float fl = MathF.Sqrt(fx * fx + fz * fz);
                        if (fl > 0.01f)
                        {
                            desiredVx = (fx / fl) * fleeSpeed;
                            desiredVz = (fz / fl) * fleeSpeed;
                        }
                        // 主动脱离原道路，脱险后自动就近切入另一条安全道路的人行道
                        npc.WalkEdgeId = -1;
                    }
                }
                else if (npc.InSafeZone && !HasActiveMoveOutOfSpot(npc))
                {
                    // 已抵达北山安全区且无其他外出/转移路线：缓步走到自己的营地落脚点后安静停留
                    float dx = npc.TargetX - npc.X;
                    float dz = npc.TargetZ - npc.Z;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);
                    if (dist > 3.0f)
                    {
                        float arriveSpeed = MathF.Min(1.3f, dist * 0.4f);
                        desiredVx = (dx / dist) * arriveSpeed;
                        desiredVz = (dz / dist) * arriveSpeed;
                    }
                }
                else if (hasWalkGoal && TryHoldAtBuildingPoiStop(npc, wGoalLabel, wGoalX, wGoalZ, speedMps, out desiredVx, out desiredVz))
                {
                    // 抵达超市/医院/资料馆门前停靠环工位后平滑驻足，绝不再围着建筑无意义绕路走死圈
                    npc.WalkEdgeId = -1;
                }
                else
                {
                    // 有明确目标时严格走最短路直抵（不随机抓反方向边、到最近路口不乱踢向旁路、也不抓回旧边死锁）；无明确目标时保留悠闲漫步巡游演出
                    bool walkedDirectlyFromClosestNode = false;
                    if (npc.WalkEdgeId < 0 || npc.WalkEdgeId >= Roads.Edges.Count)
                    {
                        if (hasWalkGoal)
                        {
                            bool preferSafeStart = npc.MovePlan is { Style: RouteStyle.DetourSafe }
                                || npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger;
                            var (startEdge, startProg) = FindBestStartWalkEdgeTowardGoal(npc.X, npc.Z, wGoalX, wGoalZ, preferSafeStart);
                            npc.WalkEdgeId = startEdge;
                            npc.WalkProgress = startProg;
                            if (startEdge < 0 && TryComputeWatchdogDirectStep(npc, wGoalX, wGoalZ, speedMps, out desiredVx, out desiredVz))
                                walkedDirectlyFromClosestNode = true;
                        }
                        else
                        {
                            npc.WalkEdgeId = FindSafeNearestWalkEdge(npc.X, npc.Z);
                            npc.WalkProgress = 0.25f;
                        }
                    }

                    if (!walkedDirectlyFromClosestNode && npc.WalkEdgeId >= 0 && npc.WalkEdgeId < Roads.Edges.Count)
                    {
                        var wEdge = Roads.Edges[npc.WalkEdgeId];
                        float edgeLen = MathF.Max(1f, wEdge.LengthMeters);
                        npc.WalkProgress += (speedMps * dtSec) / edgeLen;

                        if (npc.WalkProgress >= 1f)
                        {
                            int arrived = wEdge.ToNodeId;
                            var nb = Roads.Nodes[arrived];

                            if (nb.IsSafeZoneExit && (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger) && !HasActiveMoveOutOfSpot(npc))
                            {
                                // 抵达北山营地：分配个人散开落脚点避免扎堆撞击
                                npc.TargetX = nb.X + (float)(_rng.NextDouble() * 2 - 1) * 26f;
                                npc.TargetZ = nb.Z - 6f - (float)_rng.NextDouble() * 18f;
                                npc.InSafeZone = true;
                            }
                            else
                            {
                                int nextEdge = SelectNextWalkEdge(npc, arrived, wEdge.FromNodeId);
                                if (nextEdge < 0 && hasWalkGoal)
                                {
                                    // 已抵达距明确目标最近的路网节点：绝不再随便拐向 OutgoingEdgeIds[0] 绕远，立即直切奔赴目标！
                                    npc.WalkEdgeId = -1;
                                    if (TryComputeWatchdogDirectStep(npc, wGoalX, wGoalZ, speedMps, out desiredVx, out desiredVz))
                                        walkedDirectlyFromClosestNode = true;
                                }
                                else
                                {
                                    if (nextEdge < 0 && nb.OutgoingEdgeIds.Count > 0)
                                    {
                                        // 无明确目标的巡游模式：断头路/单出边兜底允许调头继续演出
                                        nextEdge = nb.OutgoingEdgeIds[0];
                                    }

                                    if (nextEdge >= 0)
                                    {
                                        npc.WalkPrevNodeId = arrived;
                                        npc.WalkEdgeId = nextEdge;
                                        npc.WalkProgress = 0.02f;
                                    }
                                    else
                                    {
                                        npc.WalkEdgeId = -1;
                                    }
                                }
                            }
                        }
                    }

                    if (!walkedDirectlyFromClosestNode && npc.WalkEdgeId >= 0 && npc.WalkEdgeId < Roads.Edges.Count)
                    {
                        var (targetX, targetZ, _, _) = Roads.SampleSidewalkPose(npc.WalkEdgeId, npc.WalkProgress, npc.WalkLateralOffset);
                        float dx = targetX - npc.X;
                        float dz = targetZ - npc.Z;
                        float dist = MathF.Sqrt(dx * dx + dz * dz);
                        if (dist > 0.25f)
                        {
                            // 平滑追踪人行道前导点（限制最大速度，丝毫不瞬间拉扯）
                            float trackSpeed = MathF.Min(speedMps * 1.15f, dist * 3.5f);
                            desiredVx = (dx / dist) * trackSpeed;
                            desiredVz = (dz / dist) * trackSpeed;
                        }
                    }
                }

                // 轻量 2D 社交距离分离力（触发半径 2.0m，覆盖步行与站立态，防止人群在超市门口或汇合点叠罗汉）
                float desSpeedSq = desiredVx * desiredVx + desiredVz * desiredVz;
                _spatial.QueryRadius(npc, 2.0f, _neighborBuf);
                int checkCount = Math.Min(6, _neighborBuf.Count);
                float steerX = 0f, steerZ = 0f;
                for (int s = 0; s < checkCount; s++)
                {
                    var other = _neighborBuf[s];
                    if (other.Id == npc.Id || !other.IsAlive || other.VehicleId != null
                        || other.ShelteredInId.HasValue || other.IsBoardedEvacAircraft || other.HasEscapedRegion)
                        continue;

                    float rx = npc.X - other.X;
                    float rz = npc.Z - other.Z;
                    float d2 = rx * rx + rz * rz;
                    if (d2 >= 4.0f) continue;

                    float d, nx, nz;
                    if (d2 <= 0.002f)
                    {
                        // 完全重合时按 ID 确定性微偏推开，杜绝除零死叠
                        float ang = ((npc.Id * 2.399963f) + (other.Id < npc.Id ? 0f : MathF.PI));
                        nx = MathF.Cos(ang);
                        nz = MathF.Sin(ang);
                        d = 0.05f;
                    }
                    else
                    {
                        d = MathF.Sqrt(d2);
                        nx = rx / d;
                        nz = rz / d;
                    }

                    float w = (2.0f - d) / 2.0f; // 线性平滑衰减
                    if (desSpeedSq > 0.04f)
                    {
                        // 行走时：径向分离 + 右手侧向礼让切向 (-nz, nx)，避免迎面顶牛
                        steerX += (nx * 0.65f - nz * 0.35f) * w;
                        steerZ += (nz * 0.65f + nx * 0.35f) * w;
                    }
                    else
                    {
                        // 站立聚集时：仅柔和纯径向散开成环形/队列
                        steerX += nx * w;
                        steerZ += nz * w;
                    }
                }
                if (steerX != 0f || steerZ != 0f)
                {
                    // 驻足态大幅收敛社交推力上限（0.55 m/s），彻底杜绝停靠圈人群互弹高频哆嗦
                    float pushGain = desSpeedSq > 0.04f ? 1.05f : 0.45f;
                    float px = steerX * pushGain;
                    float pz = steerZ * pushGain;
                    float pLen = MathF.Sqrt(px * px + pz * pz);
                    float maxPushSpeed = desSpeedSq > 0.04f ? 1.55f : 0.55f;
                    if (pLen > maxPushSpeed)
                    {
                        px = px / pLen * maxPushSpeed;
                        pz = pz / pLen * maxPushSpeed;
                    }
                    desiredVx += px;
                    desiredVz += pz;
                }

                // 速度低通阻尼滤波（物理惯性平滑，从根源消灭锯齿抖动）
                npc.VelX += (desiredVx - npc.VelX) * velLerp;
                npc.VelZ += (desiredVz - npc.VelZ) * velLerp;

                float curSpeed = MathF.Sqrt(npc.VelX * npc.VelX + npc.VelZ * npc.VelZ);
                if (curSpeed > 0.03f)
                {
                    float prevNpcX = npc.X;
                    float prevNpcZ = npc.Z;
                    float nextX = Math.Clamp(npc.X + npc.VelX * dtSec, -half * 0.96f, half * 0.96f);
                    float nextZ = Math.Clamp(npc.Z + npc.VelZ * dtSec, -half * 0.96f, half * 0.96f);

                    // 墙面法向缓冲保护：若原本不在建筑 1.6m 缓冲内，而社交挤压/惯性会将其挤向墙根，
                    // 则优先沿未侵入缓冲的单轴（人行道切向）滑开，严禁把排队人群硬按在建筑南/东墙根贴墙撞击！
                    bool wasOutsideBuffer = !Layout.IsInsideAnyBuilding(npc.X, npc.Z, padding: 1.6f);
                    if (wasOutsideBuffer && Layout.IsInsideAnyBuilding(nextX, nextZ, padding: 1.6f))
                    {
                        bool canSlideX = !Layout.IsInsideAnyBuilding(nextX, npc.Z, padding: 1.6f);
                        bool canSlideZ = !Layout.IsInsideAnyBuilding(npc.X, nextZ, padding: 1.6f);
                        if (canSlideX)
                            nextZ = npc.Z;
                        else if (canSlideZ)
                            nextX = npc.X;
                        else
                        {
                            nextX = npc.X;
                            nextZ = npc.Z;
                        }
                    }

                    var (pushedX, pushedZ) = Layout.PushOutOfBuildings(nextX, nextZ, radius: 1.15f);
                    float pdx = pushedX - nextX;
                    float pdz = pushedZ - nextZ;
                    float pushDistSq = pdx * pdx + pdz * pdz;
                    if (pushDistSq > 0.0001f)
                    {
                        // 核心根治：被建筑墙体推回时立刻剥离指向墙内的速度分量并柔和阻尼，彻底消除贴墙角高速哆嗦！
                        float pInv = 1f / MathF.Sqrt(pushDistSq);
                        float wnx = pdx * pInv;
                        float wnz = pdz * pInv;
                        float vnDot = npc.VelX * wnx + npc.VelZ * wnz;
                        if (vnDot < 0f)
                        {
                            npc.VelX -= wnx * vnDot;
                            npc.VelZ -= wnz * vnDot;
                        }
                        npc.VelX *= 0.40f;
                        npc.VelZ *= 0.40f;
                    }

                    if (!Layout.IsInDeepWater(pushedX, pushedZ))
                    {
                        npc.X = pushedX;
                        npc.Z = pushedZ;
                    }

                    // 只有真实行进意图速度超过阈值 AND 实际位移有进展时才平滑旋转朝向，原地推墙/微抖绝不抽搐转身！
                    float movedDx = npc.X - prevNpcX;
                    float movedDz = npc.Z - prevNpcZ;
                    float movedDist = MathF.Sqrt(movedDx * movedDx + movedDz * movedDz);
                    if (desSpeedSq > 0.25f && curSpeed > 0.60f && movedDist > 0.15f * dtSec)
                    {
                        float targetHx = npc.VelX / curSpeed;
                        float targetHz = npc.VelZ / curSpeed;
                        float hx = npc.HeadingX + (targetHx - npc.HeadingX) * headingLerp;
                        float hz = npc.HeadingZ + (targetHz - npc.HeadingZ) * headingLerp;
                        float hLen = MathF.Sqrt(hx * hx + hz * hz);
                        if (hLen > 0.001f)
                        {
                            npc.HeadingX = hx / hLen;
                            npc.HeadingZ = hz / hLen;
                        }
                    }
                }
            }

            npc.InSafeZone = npc.Z <= safeZoneZ;
            if (npc.InSafeZone && !_loggedFirstSafeArrival)
            {
                _loggedFirstSafeArrival = true;
                RecordTimelineStep("安全区", $"{npc.Occupation}{npc.Name}率先抵达北山避难高地");
            }

            // 城市抗灾资料馆自主研读：严格只读世界内 CivilizationRelicBank 已入库的真实传世遗物（彻底切断上帝战报通道！）
            if (npc.VehicleId == null && RelicBank != null && RelicBank.CatalogedCount > 0 &&
                (!npc.HasStudiedArchive ||
                 (!string.IsNullOrWhiteSpace(npc.RequestedStudyCaseCode) &&
                  !string.Equals(npc.RequestedStudyCaseCode, npc.StudiedArchiveCode, StringComparison.OrdinalIgnoreCase))))
            {
                TryStudyAtArchiveLibrary(npc);
            }

            if (SocialChaosLevel > 0.52f && npc.Panic > 0.72f && !npc.InSafeZone && _rng.NextDouble() < 0.0008 * SocialChaosLevel * dtSec)
            {
                npc.Health -= npc.ScaleIncomingDamage(0.25f);
                if (npc.Health <= 0f)
                {
                    npc.Health = 0f;
                    npc.CurrentAction = ActionType.Dead;
                    npc.CauseOfDeath = DeathCause.ChaosTrample;
                    npc.PushMemory(ElapsedSimHours, "在恐慌撤离踩踏中遇难", 1f);
                }
            }
        }

        float avgPanic = alive > 0 ? panicSum / alive : 0f;
        SocialChaosLevel = Math.Clamp(avgPanic * 0.65f + (looters / MathF.Max(1f, alive)) * 1.4f, 0f, 1f);
    }

    private bool TryHoldAtBuildingPoiStop(NPCAgent npc, string goalLabel, float goalX, float goalZ, float speedMps, out float vx, out float vz)
    {
        vx = 0f;
        vz = 0f;
        if (string.IsNullOrEmpty(goalLabel)) return false;
        bool isBuildingLandmark = goalLabel.Contains("超市", StringComparison.Ordinal)
            || goalLabel.Contains("医院", StringComparison.Ordinal)
            || goalLabel.Contains("资料馆", StringComparison.Ordinal)
            || goalLabel.Contains("药店", StringComparison.Ordinal)
            || goalLabel.Contains("工坊", StringComparison.Ordinal)
            || goalLabel.Contains("雷达", StringComparison.Ordinal)
            || goalLabel.Contains("变电", StringComparison.Ordinal)
            || goalLabel.Contains("广场", StringComparison.Ordinal);
        if (!isBuildingLandmark) return false;

        float dx = goalX - npc.X;
        float dz = goalZ - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);
        // 距门前停靠位 <= 16m 时平稳接管对齐至各自扇形工位并停驻（加迟滞死区：<=1.6m 或低速 <=2.6m 即稳稳站住，绝不来回折返哆嗦）
        if (dist > 16f) return false;
        float curSpdSq = npc.VelX * npc.VelX + npc.VelZ * npc.VelZ;
        if (dist <= 1.6f || (dist <= 2.6f && curSpdSq <= 0.25f)) return true;
        if (Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, goalX, goalZ, padding: 0.6f))
            return false;

        float arriveSpd = MathF.Min(speedMps, MathF.Max(0.8f, dist * 0.85f));
        vx = (dx / dist) * arriveSpd;
        vz = (dz / dist) * arriveSpd;
        return true;
    }

    private bool TryComputeWatchdogDirectStep(NPCAgent npc, float tx, float tz, float speedMps, out float vx, out float vz)
    {
        float dx = tx - npc.X;
        float dz = tz - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist <= 1.0f)
        {
            vx = 0f;
            vz = 0f;
            return false;
        }
        float dirX = dx / dist;
        float dirZ = dz / dist;

        // L1 看门狗同样严禁朝建筑墙面直线硬顶：被遮挡时优先探测 ±55°/±90°/±125° 绕角方向，全堵则退回路网
        if (dist > 2.5f && Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, tx, tz, padding: 0.6f))
        {
            float probeLen = MathF.Min(10f, dist);
            float[] angles = { 0.96f, -0.96f, 1.57f, -1.57f, 2.18f, -2.18f };
            bool found = false;
            for (int i = 0; i < angles.Length; i++)
            {
                float c = MathF.Cos(angles[i]);
                float s = MathF.Sin(angles[i]);
                float cx = dirX * c - dirZ * s;
                float cz = dirX * s + dirZ * c;
                float px = npc.X + cx * probeLen;
                float pz = npc.Z + cz * probeLen;
                if (!Layout.IsInsideAnyBuilding(px, pz, padding: 0.9f)
                    && !Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, px, pz, padding: 0.4f)
                    && !Layout.IsInDeepWater(px, pz))
                {
                    dirX = cx;
                    dirZ = cz;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                vx = 0f;
                vz = 0f;
                return false;
            }
        }

        float stepSpeed = MathF.Max(speedMps, 1.85f * npc.MoveSpeedMultiplier);
        vx = dirX * stepSpeed;
        vz = dirZ * stepSpeed;
        return true;
    }

    private bool TryGetNearestZombieEscape(float x, float z, out float escX, out float escZ)
    {
        escX = 0f;
        escZ = 0f;
        if (_aliveZombieIndices.Count == 0) return false;

        const float threatR2 = 16f * 16f;
        float nearestD2 = threatR2;
        float rx = 0f, rz = 0f;

        for (int i = 0; i < _aliveZombieIndices.Count; i++)
        {
            var zom = Agents[_aliveZombieIndices[i]];
            if (!zom.IsZombie) continue;
            float dx = x - zom.X;
            float dz = z - zom.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 < nearestD2 && d2 > 0.01f)
            {
                nearestD2 = d2;
                rx = dx;
                rz = dz;
            }
        }

        if (nearestD2 >= threatR2) return false;
        float d = MathF.Sqrt(nearestD2);
        escX = rx / d;
        escZ = rz / d;
        return true;
    }

    // 有明确目标时：65m 内若直线无建筑、无深水、非绕险高危区，直接平滑走过去不绕多余街角或卡死在路网边缘
    private bool TryComputeGoalDirectWalk(
        NPCAgent npc,
        float tx,
        float tz,
        int? targetNpcId,
        string goalLabel,
        float speedMps,
        out float vx,
        out float vz)
    {
        vx = 0f;
        vz = 0f;
        float dx = tx - npc.X;
        float dz = tz - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist > 65f) return false;

        float stopDist = targetNpcId.HasValue
            ? 6.0f
            : (goalLabel.Contains("停机坪", StringComparison.Ordinal) ? 6.0f : 2.5f);
        if (dist <= stopDist)
            return true;

        bool blocked = Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, tx, tz, padding: 1.25f);
        float dirX = dx / dist;
        float dirZ = dz / dist;

        if (blocked)
        {
            // 近距（<= 30m）擦到建筑侧角时：择优挑选“无遮挡且探测点离目标最近”的绕角切向平滑绕过墙角，
            // 严禁盲目丢回北侧远路或按固定数组顺序把人绕去背面！
            if (dist > 30f)
                return false;

            float probeLen = MathF.Min(11f, dist);
            float[] detourAngles = { 0.65f, -0.65f, 1.05f, -1.05f, 1.48f, -1.48f };
            bool detourSafeChk = npc.MovePlan is { Style: RouteStyle.DetourSafe };
            float bestScore = float.MaxValue;
            float bestDx = 0f, bestDz = 0f;
            for (int i = 0; i < detourAngles.Length; i++)
            {
                float c = MathF.Cos(detourAngles[i]);
                float s = MathF.Sin(detourAngles[i]);
                float cx = dirX * c - dirZ * s;
                float cz = dirX * s + dirZ * c;
                float px = npc.X + cx * probeLen;
                float pz = npc.Z + cz * probeLen;
                if (Layout.IsInsideAnyBuilding(px, pz, padding: 1.35f)
                    || Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, px, pz, padding: 0.9f)
                    || Layout.IsInDeepWater(px, pz))
                    continue;
                if (detourSafeChk && Grid.SampleHazardAt(px, pz) > 0.22f)
                    continue;

                float remDx = tx - px;
                float remDz = tz - pz;
                float remDist = MathF.Sqrt(remDx * remDx + remDz * remDz);
                // 优先选择绕角后能直视目标门前（无二次遮挡）的方向
                float sightPen = Layout.IsSegmentBlockedByBuilding(px, pz, tx, tz, padding: 0.9f) ? 14f : 0f;
                float score = remDist + sightPen;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestDx = cx;
                    bestDz = cz;
                }
            }
            if (bestScore >= float.MaxValue * 0.5f)
                return false;
            dirX = bestDx;
            dirZ = bestDz;
        }
        else
        {
            bool detourSafe = npc.MovePlan is { Style: RouteStyle.DetourSafe };
            int samples = dist > 32f ? 5 : 3;
            for (int i = 1; i <= samples; i++)
            {
                float t = i / (float)(samples + 1);
                float sx = npc.X + dx * t;
                float sz = npc.Z + dz * t;
                if (Layout.IsInDeepWater(sx, sz))
                    return false;
                if (detourSafe && Grid.SampleHazardAt(sx, sz) > 0.22f)
                    return false;
            }
        }

        float arriveSpd = dist < 4.5f ? MathF.Min(speedMps, MathF.Max(0.8f, dist * 0.85f)) : speedMps;
        vx = dirX * arriveSpd;
        vz = dirZ * arriveSpd;
        return true;
    }

    /// <summary>
    /// 若路网节点到目标门前的直线被建筑实体阻挡，附加 +95m 遮挡绕楼代价，强制 Dijkstra 绕至无遮挡的正门路口再切入，彻底杜绝撞背墙倒退。
    /// </summary>
    private float ComputeGoalTerminalPenalty(float nodeX, float nodeZ, float targetX, float targetZ) =>
        Layout.IsSegmentBlockedByBuilding(nodeX, nodeZ, targetX, targetZ, padding: 0.65f) ? 95f : 0f;

    /// <summary>
    /// 为有明确目标的步行市民从最近路段的双向有向边中直接挑选总路程（剩余边长 + Dijkstra 最短路）更短的那一条，
    /// 彻底杜绝双向边中点相等导致的 50% 概率反方向出发。
    /// </summary>
    private (int EdgeId, float Progress) FindBestStartWalkEdgeTowardGoal(float x, float z, float tx, float tz, bool avoidHazard)
    {
        var (fwdId, revId, fwdT) = Roads.FindNearestRoadEdgePair(
            x,
            z,
            allowOffRoad: true,
            isEdgeAllowed: avoidHazard ? eid => SampleEdgeFire(eid) <= 0.22f : null);
        if (fwdId < 0)
            return (FindSafeNearestWalkEdge(x, z), 0.25f);
        if (revId < 0)
            return (fwdId, Math.Clamp(fwdT, 0.02f, 0.98f));

        Func<int, float>? extraCost = avoidHazard ? eid => SampleEdgeFire(eid) * 260f : null;
        Func<float, float, float> termPen = (nx, nz) => ComputeGoalTerminalPenalty(nx, nz, tx, tz);
        var fe = Roads.Edges[fwdId];
        var re = Roads.Edges[revId];
        float fwdRem = (1f - fwdT) * fe.LengthMeters;
        float revT = 1f - fwdT;
        float revRem = (1f - revT) * re.LengthMeters;

        bool okFwd = Roads.TryComputeShortestPathToPoint(fe.ToNodeId, tx, tz, true, extraCost, false, out int fwdNext, out float fwdTail, termPen);
        bool okRev = Roads.TryComputeShortestPathToPoint(re.ToNodeId, tx, tz, true, extraCost, false, out int revNext, out float revTail, termPen);
        float fwdTotal = okFwd ? fwdRem + fwdTail : float.PositiveInfinity;
        float revTotal = okRev ? revRem + revTail : float.PositiveInfinity;

        bool pickRev = revTotal < fwdTotal;
        int chosenId = pickRev ? revId : fwdId;
        float chosenProg = Math.Clamp(pickRev ? revT : fwdT, 0.02f, 0.98f);
        float chosenRem = pickRev ? revRem : fwdRem;
        int chosenNext = pickRev ? revNext : fwdNext;

        // 防止死锁在路网边缘：若市民已在距目标最近的可达路口附近（rem <= 12m 且该路口无更近出边），返回 -1 直接走过去，绝不抓回旧边 prog=0.98！
        if (chosenNext < 0 && chosenRem <= 12.0f)
            return (-1, 0f);

        return (chosenId, chosenProg);
    }

    /// <summary>
    /// 换新目标时检查当前正在行走的边是否背离最短路：若原地掉头到反向边明显更短，立刻原地反转方向，绝不背着目标走完整条街。
    /// </summary>
    private void RedirectWalkEdgeTowardGoal(NPCAgent npc, float tx, float tz, bool avoidHazard)
    {
        if (npc.WalkEdgeId < 0 || npc.WalkEdgeId >= Roads.Edges.Count) return;
        var cur = Roads.Edges[npc.WalkEdgeId];
        int rev = FindReverseEdge(cur.FromNodeId, cur.ToNodeId);
        if (rev < 0) return;

        Func<int, float>? extraCost = avoidHazard ? eid => SampleEdgeFire(eid) * 260f : null;
        Func<float, float, float> termPen = (nx, nz) => ComputeGoalTerminalPenalty(nx, nz, tx, tz);
        float p = Math.Clamp(npc.WalkProgress, 0f, 1f);
        float fwdRem = (1f - p) * cur.LengthMeters;
        float revRem = p * Roads.Edges[rev].LengthMeters;

        bool okFwd = Roads.TryComputeShortestPathToPoint(cur.ToNodeId, tx, tz, true, extraCost, false, out _, out float fwdTail, termPen);
        bool okRev = Roads.TryComputeShortestPathToPoint(cur.FromNodeId, tx, tz, true, extraCost, false, out _, out float revTail, termPen);
        float fwdTotal = okFwd ? fwdRem + fwdTail : float.PositiveInfinity;
        float revTotal = okRev ? revRem + revTail : float.PositiveInfinity;

        if (revTotal + 2.0f < fwdTotal)
        {
            npc.WalkEdgeId = rev;
            npc.WalkProgress = 1f - p;
        }
    }

    private int FindSafeNearestWalkEdge(float x, float z)
    {
        int bestSafe = -1;
        float bestSafeD2 = float.MaxValue;
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            if (SampleEdgeFire(i) > 0.22f) continue;
            var e = Roads.Edges[i];
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            float mx = (na.X + nb.X) * 0.5f;
            float mz = (na.Z + nb.Z) * 0.5f;
            float d2 = (mx - x) * (mx - x) + (mz - z) * (mz - z);
            if (d2 < bestSafeD2)
            {
                bestSafeD2 = d2;
                bestSafe = i;
            }
        }
        return bestSafe >= 0 ? bestSafe : Roads.FindNearestEdgeId(x, z, allowOffRoad: true);
    }

    private int SelectNextWalkEdge(NPCAgent npc, int currentNode, int prevNode)
    {
        // 0. 优先严格执行 AI 自主规划的自由路线与目的地（MovePlan）
        if (npc.MovePlan is AutonomousMovePlan plan && plan.Mode != MoveMode.None)
        {
            bool preferSafe = plan.Style == RouteStyle.DetourSafe;
            if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive)
            {
                return PickEdgeTowardPoint(currentNode, prevNode, Agents[tid].X, Agents[tid].Z, avoidHazard: preferSafe);
            }
            else if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
            {
                return PickEdgeTowardPoint(currentNode, prevNode, plan.TargetX.Value, plan.TargetZ.Value, avoidHazard: preferSafe);
            }
            else if (plan.Mode == MoveMode.GotoLandmark && TryResolveLandmarkPoint(plan.Landmark, out float lx, out float lz))
            {
                if (plan.Landmark.Equals("supermarket", StringComparison.OrdinalIgnoreCase) && HasAbundantFood(npc))
                    return Roads.PickCruiseNextEdge(currentNode, prevNode, allowOffRoad: false, _rng);
                if (plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase))
                {
                    int evacE = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                    if (evacE >= 0) return evacE;
                }
                // 统一使用门前人行道分散停靠坐标，彻底消除“寻路去建筑中心、停靠判定在门前环”的来回打架！
                var (entryTx, entryTz) = ComputeDispersedLandmarkPoint(npc.Id, lx, lz, plan.Landmark);
                return PickEdgeTowardPoint(currentNode, prevNode, entryTx, entryTz, avoidHazard: preferSafe);
            }
            else if (plan.Mode == MoveMode.Evade)
            {
                // 动态评估四向出城口与已建防空洞安全度，绝不死板硬往北山跑！
                var (safeX, safeZ) = FindSafestEscapeTarget(npc.X, npc.Z);
                int e = PickEdgeTowardPoint(currentNode, prevNode, safeX, safeZ, avoidHazard: true);
                if (e >= 0) return e;
                return Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
            }
        }

        // 支持 AI 亲定的精细目的地意图：rally_crowd（KOL 主动巡游前往未站队散人最密集区演讲拉人！）
        if (npc.AiTargetIntent == "rally_crowd" || (npc.IsKol && npc.CurrentAction == ActionType.HelpOthers && RemainingCountdownHours > 3f))
        {
            float sumX = 0f, sumZ = 0f;
            int cnt = 0;
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.IsKol || a.FollowingKolId != null || a.InSafeZone) continue;
                sumX += a.X;
                sumZ += a.Z;
                cnt++;
            }
            if (cnt > 0)
            {
                return PickEdgeTowardPoint(currentNode, prevNode, sumX / cnt, sumZ / cnt);
            }
        }
        else if (npc.AiTargetIntent == "follow_kol" && npc.FollowingKolId is int fKid && fKid >= 0 && fKid < Agents.Count && Agents[fKid].IsAlive)
        {
            var leader = Agents[fKid];
            // 领袖开始北撤或已经抵达安全区时，跟随者优先沿北山通道同步突围，避免留在原地挨打！
            if (leader.InSafeZone || leader.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
            {
                int evacEdge = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                if (evacEdge >= 0) return evacEdge;
            }
            return PickEdgeTowardPoint(currentNode, prevNode, leader.X, leader.Z);
        }
        else if (TryResolveAgentDesiredDestination(npc, out float resolvedTx, out float resolvedTz, out _, out _, out bool resolvedNorth))
        {
            // 单一真实来源：全部 8 大地标及别名统一走 Dijkstra 最短路导航，返回 -1 表示当前路口已最优最近
            if (resolvedNorth)
            {
                int evacE = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                if (evacE >= 0) return evacE;
            }
            bool avoidHaz = npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger
                || npc.AiTargetIntent is "south_gate" or "east_suburb" or "west_suburb";
            return PickEdgeTowardPoint(currentNode, prevNode, resolvedTx, resolvedTz, avoidHazard: avoidHaz);
        }

        // 无明确目标的日常漫步巡游：保留禁止立即掉头与随机悠闲转圈演出
        return Roads.PickCruiseNextEdge(currentNode, prevNode, allowOffRoad: false, _rng);
    }

    private int PickEdgeTowardPoint(int currentNode, int prevNode, float tx, float tz, bool avoidHazard = false)
    {
        // 有明确目标时一律使用真实 Dijkstra 最短路（含建筑遮挡绕楼惩罚，不死禁 prevNode 回头，避免被逼兜大圈来回走）
        if (Roads.TryComputeShortestPathToPoint(
                currentNode,
                tx,
                tz,
                allowOffRoad: true,
                avoidHazard ? eid => SampleEdgeFire(eid) * 260f : null,
                skipBlockedForVehicle: false,
                out int spEdge,
                out _,
                terminalPenalty: (nx, nz) => ComputeGoalTerminalPenalty(nx, nz, tx, tz)))
        {
            return spEdge;
        }

        var outs = Roads.Nodes[currentNode].OutgoingEdgeIds;
        int bestEdge = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < outs.Count; i++)
        {
            var e = Roads.Edges[outs[i]];
            if (e.ToNodeId == prevNode && outs.Count > 1) continue;
            var nb = Roads.Nodes[e.ToNodeId];
            float dx = nb.X - tx;
            float dz = nb.Z - tz;
            float d2 = dx * dx + dz * dz;
            float hazardPenalty = avoidHazard ? SampleEdgeFire(e.Id) * 28000f : 0f;
            float score = d2 + hazardPenalty;
            if (score < bestScore) { bestScore = score; bestEdge = e.Id; }
        }
        return bestEdge;
    }

    private bool TryResolveLandmarkPoint(string landmark, out float x, out float z) =>
        Layout.TryResolveLandmarkPoint(landmark, out x, out z, Helipad.X, Helipad.Z, hasHelipad: true);

    /// <summary>
    /// 按 npc.Id 为前往同一建筑/地标的多位市民计算“门前人行道停靠环”分散落点：
    /// 1) 建筑类 POI（超市、医院、资料馆或落在建筑底座内的点）先外移至 AABB 外 >= 3.2m 的门前人行道入口；
    /// 2) 沿入口外法向做确定性双排扇形错开（半径 2.1m~4.4m，任意 12 个槽位两两间距 >= 1.6m，杜绝叠罗汉与贴墙根撞墙）；
    /// 3) 停机坪等开阔地标保持环形分散，全部结果均通过建筑外缓冲与深水区校验。
    /// </summary>
    public (float X, float Z) ComputeDispersedLandmarkPoint(int npcId, float baseX, float baseZ, string landmark)
    {
        bool isPad = string.Equals(landmark, "helipad", StringComparison.OrdinalIgnoreCase);
        bool isLibraryOrCenter = string.Equals(landmark, "library", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "center", StringComparison.OrdinalIgnoreCase);
        bool isBuildingPoi = !isPad && !isLibraryOrCenter && (
            string.Equals(landmark, "supermarket", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "hospital", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "pharmacy", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "drugstore", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "workshop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(landmark, "garage", StringComparison.OrdinalIgnoreCase)
            || Layout.IsInsideAnyBuilding(baseX, baseZ, padding: 1.5f));

        float half = Config.MapSizeMeters * 0.48f;
        int slot = Math.Abs(npcId) % 12;

        if (isBuildingPoi)
        {
            var (entryX, entryZ, outX, outZ) = Layout.ComputeBuildingSidewalkEntry(baseX, baseZ, minClearance: 4.2f);
            float baseAng = MathF.Atan2(outZ, outX);

            // 双排前向扇形分布（半径 2.1m / 4.4m）：落在距南墙 4.8m~8.6m 的宽敞人行道停靠环，绝不贴墙根
            float r;
            float offsetAng;
            if (slot < 4)
            {
                r = 2.1f;
                offsetAng = -1.20f + slot * 0.80f;
            }
            else
            {
                r = 4.4f;
                offsetAng = -1.33f + (slot - 4) * 0.38f;
            }

            float ang = baseAng + offsetAng;
            float cx = Math.Clamp(entryX + MathF.Cos(ang) * r, -half, half);
            float cz = Math.Clamp(entryZ + MathF.Sin(ang) * r, -half, half);
            if (Layout.IsInsideAnyBuilding(cx, cz, padding: 2.2f))
                (cx, cz) = Layout.PushOutOfBuildings(cx, cz, radius: 2.4f);
            if (Layout.IsInDeepWater(cx, cz))
                return (entryX, entryZ);
            return (cx, cz);
        }

        // 停机坪保持 4.5~10.5m；资料馆与中心广场保持光环外圈 11.4~15.8m（两两间距 >= 3.5m 且远离建筑墙体）
        float minR = isPad ? 4.5f : (isLibraryOrCenter ? 11.4f : 7.0f);
        float maxR = isPad ? 10.5f : (isLibraryOrCenter ? 15.8f : 16.5f);
        float goldenAngle = 2.39996323f; // ~137.508°
        float frac = (slot + 0.5f) / 12.0f;
        float rad = minR + (maxR - minR) * MathF.Sqrt(frac);
        float ga = slot * goldenAngle;

        float ox = Math.Clamp(baseX + MathF.Cos(ga) * rad, -half, half);
        float oz = Math.Clamp(baseZ + MathF.Sin(ga) * rad, -half, half);
        (ox, oz) = Layout.PushOutOfBuildings(ox, oz, radius: 2.2f);
        if (Layout.IsInDeepWater(ox, oz))
            return (baseX, baseZ);
        return (ox, oz);
    }

    private static NpcTaskKind InferCrisisTaskKind(CrisisStep step, NPCAgent actor)
    {
        string text = $"{step.GoalTitle}{step.VenueHint}";
        if (text.Contains("医", StringComparison.Ordinal) || text.Contains("药", StringComparison.Ordinal)
            || text.Contains("血清", StringComparison.Ordinal) || text.Contains("疫", StringComparison.Ordinal)
            || text.Contains("样本", StringComparison.Ordinal) || text.Contains("hospital", StringComparison.OrdinalIgnoreCase))
            return NpcTaskKind.Medical;
        if (step.RequiresDiplomacy || text.Contains("共识", StringComparison.Ordinal)
            || text.Contains("统筹", StringComparison.Ordinal) || text.Contains("谈判", StringComparison.Ordinal)
            || text.Contains("停火", StringComparison.Ordinal))
            return NpcTaskKind.Command;
        if (step.RequiresToolOrResearch || text.Contains("研制", StringComparison.Ordinal)
            || text.Contains("组装", StringComparison.Ordinal) || text.Contains("围堰", StringComparison.Ordinal)
            || text.Contains("抢修", StringComparison.Ordinal) || text.Contains("阻燃", StringComparison.Ordinal))
            return NpcTaskKind.Repair;
        if (text.Contains("排查", StringComparison.Ordinal) || text.Contains("破译", StringComparison.Ordinal)
            || text.Contains("解码", StringComparison.Ordinal) || text.Contains("核验", StringComparison.Ordinal)
            || text.Contains("勘测", StringComparison.Ordinal) || text.Contains("library", StringComparison.OrdinalIgnoreCase))
            return NpcTaskKind.Research;
        return actor.Role == AgentRole.Doctor ? NpcTaskKind.Medical
            : actor.Role == AgentRole.Engineer ? NpcTaskKind.Repair
            : actor.IsKol ? NpcTaskKind.Command
            : NpcTaskKind.Research;
    }

    /// <summary>
    /// 实时评估全城 5 方位（北/南/东/西/中）当前灾情强度，帮助独立 AI 灵活决策“往哪边逃离”或“在哪自建防空洞”
    /// </summary>
    public string BuildSectorHazardBrief()
    {
        float half = Config.MapSizeMeters * 0.5f;
        float SampleSector(float cx, float cz)
        {
            float sum = 0f;
            float peak = 0f;
            int cnt = 0;
            float span = half * 0.24f;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float px = Math.Clamp(cx + dx * span, -half * 0.92f, half * 0.92f);
                    float pz = Math.Clamp(cz + dz * span, -half * 0.92f, half * 0.92f);
                    float h = Grid.SampleHazardAt(px, pz);
                    sum += h;
                    if (h > peak) peak = h;
                    cnt++;
                }
            }
            return Math.Clamp(peak * 0.65f + (sum / Math.Max(1, cnt)) * 0.35f, 0f, 1f);
        }

        string Fmt(string dir, float h)
        {
            int pct = (int)MathF.Round(h * 100f);
            string tag = h >= 0.55f ? "高危" : (h >= 0.22f ? "中危" : "安全");
            return $"{dir}:{tag}{pct}%";
        }

        float hN = SampleSector(0f, -half * 0.68f);
        float hS = SampleSector(0f, half * 0.72f);
        float hE = SampleSector(half * 0.72f, Layout.UrbanCenterZ);
        float hW = SampleSector(-half * 0.72f, Layout.UrbanCenterZ);
        float hC = SampleSector(0f, Layout.UrbanCenterZ);
        string windSuffix = Grid.WindInitialized ? $" | 风场:{Grid.GetWindBrief()}" : string.Empty;
        return $"{Fmt("北", hN)} {Fmt("南", hS)} {Fmt("东", hE)} {Fmt("西", hW)} {Fmt("中", hC)}{windSuffix}";
    }

    /// <summary>
    /// 综合评估北/南/东/西四向逃生出口与全城完好有空位的自建掩体，返回当前真正风险最低的避险/逃离目标坐标
    /// </summary>
    public (float X, float Z) FindSafestEscapeTarget(float fromX, float fromZ)
    {
        float half = Config.MapSizeMeters * 0.5f;
        (float X, float Z, float BaseBias)[] exits =
        {
            (0f, -half * 0.86f, 0.0f),                   // 北山通道
            (0f, half * 0.88f, 0.03f),                   // 南城高速出口
            (half * 0.86f, Layout.UrbanCenterZ, 0.04f),  // 东郊公路出口
            (-half * 0.86f, Layout.UrbanCenterZ, 0.04f)  // 西郊乡道出口
        };

        float bestScore = float.MaxValue;
        float bestX = exits[0].X, bestZ = exits[0].Z;

        for (int i = 0; i < exits.Length; i++)
        {
            var ex = exits[i];
            float hEnd = Grid.SampleHazardAt(ex.X, ex.Z);
            float hMid = Grid.SampleHazardAt((fromX + ex.X) * 0.5f, (fromZ + ex.Z) * 0.5f);
            float distNorm = MathF.Sqrt((ex.X - fromX) * (ex.X - fromX) + (ex.Z - fromZ) * (ex.Z - fromZ)) / MathF.Max(100f, Config.MapSizeMeters);
            float score = hEnd * 2.6f + hMid * 1.1f + distNorm * 0.55f + ex.BaseBias;
            if (score < bestScore)
            {
                bestScore = score;
                bestX = ex.X;
                bestZ = ex.Z;
            }
        }

        // 若附近存在完好且仍有余位的自建防空洞/庇护所，且其当前防护后风险更低，亦可优先就近投奔避险
        for (int i = 0; i < BuiltShelters.Count; i++)
        {
            var sh = BuiltShelters[i];
            if (!sh.IsOperational || sh.OccupantCount >= sh.Capacity) continue;
            float distNorm = MathF.Sqrt((sh.X - fromX) * (sh.X - fromX) + (sh.Z - fromZ) * (sh.Z - fromZ)) / MathF.Max(100f, Config.MapSizeMeters);
            float rawH = Grid.SampleHazardAt(sh.X, sh.Z);
            float effectiveRisk = rawH * (1f - sh.ProtectionLevel * 0.80f) + distNorm * 0.45f;
            if (effectiveRisk < bestScore)
            {
                bestScore = effectiveRisk;
                bestX = sh.X;
                bestZ = sh.Z;
            }
        }

        return (bestX, bestZ);
    }

    /// <summary>
    /// 每步更新自建防空洞/地堡的真实承压损耗、内部驻守机制（人真正进入地堡内部，只有地堡耐久耗尽坍塌才撤出！）、
    /// 5 维物理减伤与公共储粮配给，以及停机坪直升机状态。
    /// </summary>
    private void StepSheltersAndRegionalEscape(float dtSec, float dtHours)
    {
        float half = Config.MapSizeMeters * 0.48f;

        // 1. 先清理本帧物理减伤缓存（注意：不再每帧清空 ShelteredInId！已进入完好地堡的人保持留在内部，仅当地堡耐久归零坍塌时才疏散出来！）
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            a.ActiveShelterFireMitigation = 0f;
            a.ActiveShelterBlastMitigation = 0f;
            a.ActiveShelterBioMitigation = 0f;
            a.ActiveShelterThermalMitigation = 0f;
            a.ActiveShelterZombieMitigation = 0f;
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft)
                a.ShelteredInId = null;
        }

        for (int s = 0; s < BuiltShelters.Count; s++)
        {
            var sh = BuiltShelters[s];
            sh.OccupantCount = 0;

            if (!sh.IsOperational)
            {
                EvacuateCollapsedShelterOccupants(sh, half);
                continue;
            }

            // 处于灾场中的地堡替里面的人扛下灾害，结构耐久真实磨损（无工具/人力维护会被打穿坍塌）
            float localFire = Grid.FireIntensity[Grid.ToCellIndex(sh.X, sh.Z)];
            float localAnom = Grid.AnomalyHazard[Grid.ToCellIndex(sh.X, sh.Z)];
            float stress = MathF.Max(localFire * (sh.Kind == ShelterKind.FirebreakFort ? 0.45f : 0.85f),
                                     localAnom * (sh.Kind == ShelterKind.Bunker ? 0.55f : 0.78f));
            if (stress > 0.18f)
            {
                sh.Integrity = MathF.Max(0f, sh.Integrity - stress * 0.0042f * dtSec);
                if (!sh.IsOperational)
                {
                    int evacuated = EvacuateCollapsedShelterOccupants(sh, half);
                    RecordTimelineStep("地堡垮塌", $"【{sh.Name}】耐久耗尽坍塌，内部 {evacuated} 名避难者被迫撤出");
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "skull_danger",
                        $"🏚️ 地堡垮塌：【{sh.Name}】结构耐久耗尽彻底坍塌，内部 {evacuated} 名避难者被迫撤出寻找新出路！",
                        sh.BuilderNpcId, sh.X, sh.Z);
                    Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                        NewsAlertSeverity.Warning,
                        $"🏚️ 防线失守：郊区地堡【{sh.Name}】耐久耗尽坍塌，{evacuated} 人被迫撤出！",
                        sh.X, sh.Z));
                    continue;
                }
            }

            float mFire = sh.GetMitigation(ShelterThreatChannel.Fire);
            float mBlast = sh.GetMitigation(ShelterThreatChannel.BlastKinetic);
            float mBio = sh.GetMitigation(ShelterThreatChannel.ToxicBio);
            float mTherm = sh.GetMitigation(ShelterThreatChannel.Thermal);
            float mZomb = sh.GetMitigation(ShelterThreatChannel.ZombieMelee);

            // 1A. 持续庇护已在堡内驻守的存活人员（只要地堡耐久未耗尽，人就稳待在内部空间里）
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.ShelteredInId != sh.Id) continue;
                if (sh.OccupantCount >= sh.Capacity)
                {
                    a.ShelteredInId = null;
                    continue;
                }
                ApplyInShelterProtectionAndFood(a, sh, mFire, mBlast, mBio, mTherm, mZomb);
            }

            // 1B. 吸纳新抵达地堡入口（<= 8.0m）且有意入堡避难的室外市民真正进入内部空间
            const float entryR2 = 8.0f * 8.0f;
            for (int i = 0; i < Agents.Count && sh.OccupantCount < sh.Capacity; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft || a.ShelteredInId != null) continue;
                float dx = a.X - sh.X;
                float dz = a.Z - sh.Z;
                if (dx * dx + dz * dz > entryR2) continue;

                bool wantsShelter = a.CurrentAction is ActionType.FortifyShelter or ActionType.Evacuate or ActionType.FleeDanger
                    || RemainingCountdownHours <= 0f
                    || (a.MovePlan is { Mode: MoveMode.GotoPoint, TargetX: float tx, TargetZ: float tz }
                        && ((tx - sh.X) * (tx - sh.X) + (tz - sh.Z) * (tz - sh.Z) <= 10f * 10f));
                if (!wantsShelter) continue;

                if (a.VehicleId is int vid && vid >= 0 && vid < Vehicles.Count)
                {
                    Vehicles[vid].PassengerIds.Remove(a.Id);
                    a.VehicleId = null;
                }
                a.ShelteredInId = sh.Id;
                a.X = sh.X;
                a.Z = sh.Z;
                a.VelX = 0f;
                a.VelZ = 0f;
                a.WalkEdgeId = -1;
                a.CurrentAction = ActionType.FortifyShelter;
                a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{sh.Name}】内部" };
                a.PushMemory(ElapsedSimHours, $"已进入郊区地堡【{sh.Name}】内部空间避险（耐久{sh.Integrity * 100:F0}%）", 0.92f);

                ApplyInShelterProtectionAndFood(a, sh, mFire, mBlast, mBio, mTherm, mZomb);
            }

            if (sh.OccupantCount > sh.PeakOccupants)
                sh.PeakOccupants = sh.OccupantCount;
        }

        // 2. 彻底取消四边自由跨线脱离，改为城郊固定停机坪 8 座应急直升机（唯一可彻底离城的特殊载具枢纽）
        StepEvacuationHelipad(dtSec, dtHours);

        int escapedNow = 0;
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsAlive && Agents[i].HasEscapedRegion) escapedNow++;
        EscapedRegionCount = escapedNow;
    }

    private static void ApplyInShelterProtectionAndFood(
        NPCAgent a, BuiltShelter sh,
        float mFire, float mBlast, float mBio, float mTherm, float mZomb)
    {
        a.X = sh.X;
        a.Z = sh.Z;
        a.ActiveShelterFireMitigation = mFire;
        a.ActiveShelterBlastMitigation = mBlast;
        a.ActiveShelterBioMitigation = mBio;
        a.ActiveShelterThermalMitigation = mTherm;
        a.ActiveShelterZombieMitigation = mZomb;
        sh.OccupantCount++;

        // 地堡公共应急储粮池：个人断粮时自动分发，耗尽后防空洞内同样会饿死！
        if (a.SuppliesDays < 0.70f && sh.StoredFoodDays >= 0.55f)
        {
            float give = MathF.Min(0.85f, sh.StoredFoodDays);
            sh.StoredFoodDays -= give;
            a.SuppliesDays += give;
        }
    }

    /// <summary>
    /// 地堡耐久耗尽坍塌时，将所有仍留在内部的存活避难者强制撤出至废墟外围，重新寻找新避难所或逃生出路
    /// </summary>
    private int EvacuateCollapsedShelterOccupants(BuiltShelter sh, float halfBound)
    {
        int count = 0;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (a.ShelteredInId != sh.Id) continue;

            a.ShelteredInId = null;
            if (!a.IsAlive) continue;

            float ang = count * 1.15f;
            float exitX = Math.Clamp(sh.X + MathF.Cos(ang) * 6.5f, -halfBound, halfBound);
            float exitZ = Math.Clamp(sh.Z + MathF.Sin(ang) * 6.5f, -halfBound, halfBound);
            (a.X, a.Z) = Layout.PushOutOfBuildings(exitX, exitZ, 1.0f);
            a.WalkEdgeId = -1;
            a.CurrentAction = ActionType.Evacuate;
            a.MovePlan = null;
            a.Panic = MathF.Min(1f, a.Panic + 0.35f);
            a.PushMemory(ElapsedSimHours, $"[地堡坍塌撤出] 【{sh.Name}】耐久耗尽坍塌，被迫离开地堡另寻生路！", 0.96f);
            count++;
        }
        return count;
    }

    /// <summary>
    /// 城郊固定停机坪应急直升机（8座 · 每局1架次）：
    /// - 必须有目的性地主动前往 helipad 才可加油检修与登机；
    /// - 防前期 1 人误飞：油满检毕后，仅在满员(8/8)或临爆(<=4h)/已灾爆/周边险情逼近时才启动 1.2h 预热倒计时；
    /// - 极端打击损毁时舱内乘客真实受伤并强制下机（不变成无敌掩体）；
    /// - 起飞成功标记全员 HasEscapedRegion = true，与跨代托付手记(entrusted_note)无缝联动。
    /// </summary>
    /// <summary>
    /// 有限库存城市超市实地补给逻辑：市民必须亲自抵达东区超市 24m 内才能按冷却领取限量口粮，
    /// 严格从 SupermarketStockDays 扣除，搬空后立即广播全城并同步给 AI（杜绝随地无限印粮！）
    /// </summary>
    private void StepSupermarketSupplies()
    {
        if (SupermarketStockDays <= 0.01f)
        {
            if (!SupermarketEmptyAnnounced && SupermarketInitialStockDays > 0f)
            {
                SupermarketEmptyAnnounced = true;
                SupermarketStockDays = 0f;
                TelemetryLogger?.LogSupermarketEmpty(ElapsedSimHours, RemainingCountdownHours);
                const string emptyMsg = "🛒 物资警报：东区超市货架已被彻底搬空，后续只能靠同伴共享、地堡公粮或争抢维持！";
                RecordTimelineStep("超市搬空", emptyMsg);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "hungry_cry", emptyMsg, -1, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, emptyMsg, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z));
            }
            return;
        }

        float sx = Layout.SupermarketPoint.X;
        float sz = Layout.SupermarketPoint.Z;
        // 放宽触发距离至 28m，确保位于门前人行道停靠环外侧扇形缓冲区的全部市民均可顺利领粮
        const float restockR2 = 28f * 28f;

        for (int i = 0; i < Agents.Count && SupermarketStockDays > 0.01f; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft || a.ShelteredInId.HasValue || a.VehicleId != null)
                continue;
            // 已有 >= 3.5 天（或已远超灾前剩余倒计时需求）口粮即视为充足，不再在超市门口反复领粮/扎堆分粮
            if (HasAbundantFood(a)) continue;

            float dx = a.X - sx;
            float dz = a.Z - sz;
            if (dx * dx + dz * dz > restockR2) continue;

            bool wantsSupplies = a.CurrentAction is ActionType.HoardSupplies or ActionType.LootSupplies
                || a.AiTargetIntent.Equals("supermarket", StringComparison.OrdinalIgnoreCase)
                || (a.MovePlan is { Mode: MoveMode.GotoLandmark } mp && mp.Landmark.Equals("supermarket", StringComparison.OrdinalIgnoreCase));
            if (!wantsSupplies) continue;

            // 单人冷却 0.6h 防瞬间搬空
            if (ElapsedSimHours - a.LastSupermarketRestockSimHour < 0.60f) continue;

            float targetCap = MathF.Min(MaxCarryFoodDays, AbundantFoodDaysThreshold + 0.3f);
            float take = MathF.Min(1.2f, MathF.Min(SupermarketStockDays, targetCap - a.SuppliesDays));
            if (take < 0.25f) continue;

            SupermarketStockDays = MathF.Max(0f, SupermarketStockDays - take);
            a.TriggerTaskPerformance(NpcTaskKind.Supply, 18.0f);
            a.SuppliesDays = MathF.Min(MaxCarryFoodDays, a.SuppliesDays + take);
            a.LastSupermarketRestockSimHour = ElapsedSimHours;
            a.PushMemory(ElapsedSimHours, $"在东区超市领到 {take:F1} 天口粮（超市余货 {SupermarketStockDays:F0} 天）", 0.78f);
            TelemetryLogger?.LogSupermarket(
                ElapsedSimHours, RemainingCountdownHours, a.Id, $"{a.Occupation}{a.Name}",
                take, SupermarketStockDays, SupermarketInitialStockDays);

            // 若属于 KOL 阵营且已囤足 3.2 天以上，顺手转交少量余粮给公粮仓（仍受超市总量守恒约束，且不会令满粮者长期赖在门口）
            if (a.SuppliesDays >= 3.2f)
            {
                float donate = MathF.Min(0.4f, SupermarketStockDays);
                if (donate >= 0.1f)
                {
                    if (a.IsKol)
                    {
                        SupermarketStockDays -= donate;
                        a.FactionSupplies += donate;
                    }
                    else if (a.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count && Agents[kid].IsAlive)
                    {
                        SupermarketStockDays -= donate;
                        Agents[kid].FactionSupplies += donate;
                    }
                }
            }

            if (SupermarketStockDays <= 0.01f && !SupermarketEmptyAnnounced && SupermarketInitialStockDays > 0f)
            {
                SupermarketEmptyAnnounced = true;
                SupermarketStockDays = 0f;
                TelemetryLogger?.LogSupermarketEmpty(ElapsedSimHours, RemainingCountdownHours);
                const string emptyMsg = "🛒 物资警报：东区超市货架已被彻底搬空，后续只能靠同伴共享、地堡公粮或争抢维持！";
                RecordTimelineStep("超市搬空", emptyMsg);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "hungry_cry", emptyMsg, -1, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, emptyMsg, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z));
                EmitStoryBuildingEvent(new StoryBuildingEvent(
                    StoryBuildingEventKind.SupermarketDepleted,
                    "supermarket",
                    "supermarket_depleted",
                    "东区超市物资已抢空，后续请靠共享或地堡公粮",
                    -1, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z,
                    Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z, IsHighPriority: false));
            }
        }
    }

    /// <summary>
    /// 建筑职能物理分离：
    /// - 东区超市（StepSupermarketSupplies）：仅负责限量口粮补给（充足即停）；
    /// - 市中心医院（StepAfflictionsAndAccidents）：仅负责止血、疗伤回血与心理安抚；
    /// - 抗灾资料馆（library）：实地翻阅公开线索简报（每 1.2h 冷却，仅读已公开 DiscoveredClues，绝不泄密隐藏答案）与借阅传世卷宗；
    /// - 中央广场（center）：多人公共集结安抚惊恐情绪（附近有存活同伴时生效，不发粮不回血）。
    /// </summary>
    private void StepBuildingRoleFunctions(float dtSec)
    {
        float libX = Layout.LibraryPoint.X;
        float libZ = Layout.LibraryPoint.Z;
        float sqX = Layout.CenterSquarePoint.X;
        float sqZ = Layout.CenterSquarePoint.Z;
        const float libR2 = 18f * 18f;
        const float sqR2 = 18f * 18f;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft || a.ShelteredInId.HasValue || a.VehicleId != null)
                continue;

            // 1) 抗灾资料馆/图书馆专属职能：灾前查阅已公开简报（严守 16 条线索上限与 1.2h 冷却）
            float ldx = a.X - libX;
            float ldz = a.Z - libZ;
            if (ldx * ldx + ldz * ldz <= libR2)
            {
                if (RemainingCountdownHours > 0f && CrisisPlan != null && CrisisPlan.DiscoveredClues.Count > 0 && a.KnownClues.Count < 16)
                {
                    float libCooldown = 1.2f * CrisisDurationMultiplier;
                    if (!_lastLibraryBriefSimHour.TryGetValue(a.Id, out float lastHr) || (ElapsedSimHours - lastHr) >= libCooldown)
                    {
                        string? unread = null;
                        for (int c = 0; c < CrisisPlan.DiscoveredClues.Count; c++)
                        {
                            string cand = CrisisPlan.DiscoveredClues[c];
                            if (!cand.StartsWith("[已证伪]", StringComparison.Ordinal) && !a.KnownClues.Contains(cand))
                            {
                                unread = cand;
                                break;
                            }
                        }
                        if (unread != null)
                        {
                            a.KnownClues.Add(unread);
                            _lastLibraryBriefSimHour[a.Id] = ElapsedSimHours;
                            a.TriggerTaskPerformance(NpcTaskKind.Research, 10.0f * CrisisDurationMultiplier);
                            a.PushMemory(ElapsedSimHours, $"在抗灾资料馆核对公开简报：{unread}", 0.80f);
                            if (Config.LiveBroadcastMode)
                                BroadcastOrganicClueToNearbyAndTeam(a, unread);
                        }
                    }
                }
            }

            // 2) 中央广场专属职能：多人公共集结互助降低恐慌（需身旁 24m 内有至少 1 位存活同伴，不发粮不回血）
            float sdx = a.X - sqX;
            float sdz = a.Z - sqZ;
            if (sdx * sdx + sdz * sdz <= sqR2 && a.Panic > 0.05f)
            {
                bool hasCompanion = false;
                for (int j = 0; j < Agents.Count; j++)
                {
                    if (j == i) continue;
                    var peer = Agents[j];
                    if (!peer.IsAlive || peer.HasEscapedRegion || peer.ShelteredInId.HasValue) continue;
                    float pdx = peer.X - a.X;
                    float pdz = peer.Z - a.Z;
                    if (pdx * pdx + pdz * pdz <= 24f * 24f) { hasCompanion = true; break; }
                }
                if (hasCompanion)
                    a.Panic = MathF.Max(0f, a.Panic - 0.008f * dtSec);
            }
        }
    }

    private void StepEvacuationHelipad(float dtSec, float dtHours)
    {
        if (!Helipad.IsOperational) return;

        // 0. 动态预警开放窗口：默认 T-5.0h 开放；若 T-6.5h 时危机综合进度仍 < 60%（全破希望渺茫），提前广播备降整备！
        float crisisProgress = CrisisPlan?.ComputeOverallProgressRatio() ?? 0f;
        bool crisisStillActive = RemainingCountdownHours > 0f && CrisisPlan != null && !CrisisPlan.IsFullySolved && !CrisisPlan.FinalDeploymentActive;
        if (!Helipad.FinalWindowAnnounced && EvacuationHelipad.IsWindowOpen(RemainingCountdownHours, crisisProgress))
        {
            Helipad.FinalWindowAnnounced = true;
            string reasonTag = RemainingCountdownHours <= 0f ? "灾难已爆发"
                : (RemainingCountdownHours <= EvacuationHelipad.BoardingWindowCountdownHours ? "最后5小时" : "危机进展偏低·提前预警");
            string openNotice = $"🚁 {reasonTag}：城郊停机坪开放自发整备与登机（仅{Helipad.Capacity}座，用储油泵加满油并检修后先到先得，去留全由AI自决）！";
            RecordTimelineStep("停机坪开放", openNotice);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "car_go", openNotice, -1, Helipad.X, Helipad.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, openNotice, Helipad.X, Helipad.Z));
            TelemetryLogger?.LogHelipad(
                ElapsedSimHours, RemainingCountdownHours, "window_open", -1, "系统",
                Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, reasonTag);
        }

        // 1. 仅清理舱内已意外阵亡的乘客（已彻底移除 KOL/专家硬踢下机禁令，去留完全由 AI 性格自决！）
        for (int b = Helipad.BoardedNpcIds.Count - 1; b >= 0; b--)
        {
            int bid = Helipad.BoardedNpcIds[b];
            if (bid < 0 || bid >= Agents.Count || !Agents[bid].IsAlive)
            {
                if (bid >= 0 && bid < Agents.Count) Agents[bid].IsBoardedEvacAircraft = false;
                Helipad.BoardedNpcIds.RemoveAt(b);
                string deadName = bid >= 0 && bid < Agents.Count ? $"{Agents[bid].Occupation}{Agents[bid].Name}" : $"#{bid}";
                TelemetryLogger?.LogHelipad(
                    ElapsedSimHours, RemainingCountdownHours, "disembark", bid, deadName,
                    Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, "乘客阵亡移出");
            }
        }

        // 2. 采样停机坪网格实时灾场：重灾/强冲击会中止起飞并损毁机身
        int cellIdx = Grid.ToCellIndex(Helipad.X, Helipad.Z);
        float fireAtPad = Grid.FireIntensity[cellIdx];
        float localHazard = Grid.SampleHazardAt(Helipad.X, Helipad.Z);

        if (localHazard >= 0.35f || fireAtPad >= 0.35f)
        {
            // 重灾覆盖下中止起飞并承受真实物理损毁
            Helipad.Integrity = MathF.Max(0f, Helipad.Integrity - (localHazard * 0.035f + fireAtPad * 0.030f) * dtSec);
            if (Helipad.Integrity <= 0f)
            {
                DestroyEvacAircraft("强灾重创损毁");
                return;
            }
        }

        // 3. 扫描停机坪 22m 内有目的性主动前往 helipad 的存活市民：执行增量加油检修与登机排队
        const float interactR2 = 22f * 22f;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsTrapped || a.IsShockFrozen || a.IsExposedOrExpelled) continue;

            float dx = a.X - Helipad.X;
            float dz = a.Z - Helipad.Z;
            if (dx * dx + dz * dz > interactR2) continue;

            bool explicitHelipadGoal =
                (a.MovePlan is { Mode: MoveMode.GotoLandmark } mp && mp.Landmark.Equals("helipad", StringComparison.OrdinalIgnoreCase))
                || a.AiTargetIntent.Equals("helipad", StringComparison.OrdinalIgnoreCase)
                || (a.MovePlan is { Mode: MoveMode.GotoPoint } gp && gp.TargetX.HasValue && gp.TargetZ.HasValue
                    && ((gp.TargetX.Value - Helipad.X) * (gp.TargetX.Value - Helipad.X) + (gp.TargetZ.Value - Helipad.Z) * (gp.TargetZ.Value - Helipad.Z) <= 28f * 28f))
                || (a.MovePlan is { Mode: MoveMode.GotoNpc, TargetNpcId: int tNpc } && tNpc >= 0 && tNpc < Agents.Count
                    && ((Agents[tNpc].X - Helipad.X) * (Agents[tNpc].X - Helipad.X) + (Agents[tNpc].Z - Helipad.Z) * (Agents[tNpc].Z - Helipad.Z) <= 24f * 24f));

            if (!explicitHelipadGoal) continue;

            // 3A. 增量加油与起飞前检修（支持多人协作累加，每人冷却 0.35h 防同帧刷满；必须先完成检修和加满油 100% 才允许任何人登机！）
            if (!Helipad.IsFuelAndCheckReady)
            {
                bool cooldownReady = !Helipad.LastRefuelSimHourByNpc.TryGetValue(a.Id, out float lastH) || (ElapsedSimHours - lastH >= 0.35f);
                if (cooldownReady)
                {
                    bool hasTechTool = a.EquippedTool != null && a.EquippedTool.Durability > 0.05f
                        && (a.EquippedTool.MobilityUtility >= 0.35f
                            || a.EquippedTool.Name.Contains("油", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("修", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("扳手", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("钳", StringComparison.Ordinal));
                    bool canInspect = EvacuationHelipad.CanInspectAircraft(a);

                    if (canInspect)
                    {
                        float prevFuel = Helipad.FuelPercent;
                        bool prevInsp = Helipad.IsInspected;
                        Helipad.FuelPercent = MathF.Min(100f, Helipad.FuelPercent + 35f);
                        Helipad.IsInspected = true;
                        Helipad.LastRefuelSimHourByNpc[a.Id] = ElapsedSimHours;
                        a.TriggerTaskPerformance(NpcTaskKind.Repair, 22.0f);
                        if (hasTechTool && a.EquippedTool != null)
                        {
                            a.EquippedTool.Durability = MathF.Max(0f, a.EquippedTool.Durability - 0.12f);
                            a.ToolSavesCount++;
                        }
                        string tag = $"{a.Occupation}{a.Name}";
                        if (!Helipad.Contributors.Contains(tag)) Helipad.Contributors.Add(tag);
                        a.PushMemory(ElapsedSimHours, $"用停机坪储油泵为直升机补油并完成检修（油量 {Helipad.FuelPercent:F0}%）", 0.94f);
                        if (Helipad.FuelPercent > prevFuel || !prevInsp)
                        {
                            PushWorldFeedEvent(
                                WorldFeedKind.Milestone,
                                "craft_idea",
                                $"⛽ 停机坪整备：{a.Occupation}{a.Name} 操作储油泵补油并完成检修（油量 {Helipad.FuelPercent:F0}% · 检修✓）！",
                                a.Id, Helipad.X, Helipad.Z);
                            TelemetryLogger?.LogHelipad(
                                ElapsedSimHours, RemainingCountdownHours, prevInsp ? "refuel" : "inspect", a.Id, $"{a.Occupation}{a.Name}",
                                Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count,
                                $"油量{prevFuel:F0}%→{Helipad.FuelPercent:F0}%");
                        }
                    }
                    else if (Helipad.FuelPercent < 100f || !Helipad.IsInspected)
                    {
                        float prevFuel = Helipad.FuelPercent;
                        // 储油泵加油不再扣除个人逃命口粮！普通市民亦可协作泵油，>=2 人满油后自动完成起飞前机械自检
                        Helipad.FuelPercent = MathF.Min(100f, Helipad.FuelPercent + 25f);
                        Helipad.LastRefuelSimHourByNpc[a.Id] = ElapsedSimHours;
                        a.TriggerTaskPerformance(NpcTaskKind.Repair, 22.0f);
                        string tag = $"{a.Occupation}{a.Name}";
                        if (!Helipad.Contributors.Contains(tag)) Helipad.Contributors.Add(tag);

                        bool selfCheckPassed = false;
                        if (!Helipad.IsInspected && Helipad.FuelPercent >= 100f && Helipad.Contributors.Count >= 2)
                        {
                            Helipad.IsInspected = true;
                            selfCheckPassed = true;
                        }

                        string checkTag = selfCheckPassed ? " · 合力检修✓" : string.Empty;
                        a.PushMemory(ElapsedSimHours, $"协助用储油泵为直升机加油整备（油量 {Helipad.FuelPercent:F0}%{checkTag}）", 0.88f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "craft_idea",
                            $"⛽ 协作整备：{a.Occupation}{a.Name} 用储油泵协助补油整备（油量 {Helipad.FuelPercent:F0}%{checkTag}）！",
                            a.Id, Helipad.X, Helipad.Z);
                        TelemetryLogger?.LogHelipad(
                            ElapsedSimHours, RemainingCountdownHours, selfCheckPassed ? "inspect" : "refuel", a.Id, $"{a.Occupation}{a.Name}",
                            Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count,
                            selfCheckPassed ? $"合力检修完成·油量{prevFuel:F0}%→{Helipad.FuelPercent:F0}%" : $"油量{prevFuel:F0}%→{Helipad.FuelPercent:F0}%");
                    }
                }
            }

            // 3B. 主动登机抢座：仅校验物理前置条件（检修完成且油满 100%、未流血、未满员 8 座），不再以代码硬禁止 KOL 或关键专家！
            if (!a.IsBoardedEvacAircraft && !a.IsBleeding && Helipad.BoardedNpcIds.Count < Helipad.Capacity)
            {
                if (!Helipad.IsFuelAndCheckReady)
                {
                    if (a.Memories.Count == 0 || !a.Memories[0].Summary.Contains("须先完成检修与加油", StringComparison.Ordinal))
                        a.PushMemory(ElapsedSimHours, $"停机坪直升机油量仅{Helipad.FuelPercent:F0}%{(Helipad.IsInspected ? "" : "且未检修")}，须先用储油泵加满油并检毕才能登机", 0.86f);
                    continue;
                }

                string roleNote = (crisisStillActive && (a.IsKol || a.CrisisContributionsCount > 0))
                    ? "（弃城离队引发关注）"
                    : string.Empty;

                // 若乘车抵达停机坪，先下车脱离载具并同步清理空车环路滑窗
                if (a.VehicleId is int vid && vid >= 0 && vid < Vehicles.Count)
                {
                    Vehicles[vid].PassengerIds.Remove(a.Id);
                    a.VehicleId = null;
                    if (Vehicles[vid].PassengerIds.Count == 0)
                        ClearVehicleNodeLoopHistory(vid);
                }
                a.IsBoardedEvacAircraft = true;
                a.ShelteredInId = null;
                a.X = Helipad.X;
                a.Z = Helipad.Z;
                a.VelX = 0f;
                a.VelZ = 0f;
                Helipad.BoardedNpcIds.Add(a.Id);

                a.PushMemory(ElapsedSimHours, $"已抢占城郊停机坪应急直升机座位（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）等待起飞！{roleNote}", 0.96f);
                PushWorldFeedEvent(
                    WorldFeedKind.Milestone,
                    "car_go",
                    $"🚁 登机就位：{a.Occupation}{a.Name} 抢到应急直升机座位（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）{roleNote}！",
                    a.Id, Helipad.X, Helipad.Z);
                TelemetryLogger?.LogHelipad(
                    ElapsedSimHours, RemainingCountdownHours, "board", a.Id, $"{a.Occupation}{a.Name}",
                    Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, roleNote);
            }
        }

        // 4. 状态流转：油满且检修完成 -> ReadyBoarding
        if (Helipad.State == EvacAircraftState.StandbyRefueling && Helipad.IsFuelAndCheckReady)
        {
            Helipad.State = EvacAircraftState.ReadyBoarding;
            RecordTimelineStep("停机坪就绪", $"应急直升机油量满格且检修完成（当前机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "salute_rally",
                $"🚁 整备就绪：城郊停机坪直升机已加满油并检修完成（剩 {Helipad.SeatsRemaining} 座），满员或临爆(<=4h)即刻起飞！",
                -1, Helipad.X, Helipad.Z);
        }

        // 5. 防前期 1 人误飞护栏：仅在「满员 8/8」或「临爆 <= 4.0h / 已灾爆 / 周边灾场抬头 >= 0.18 且舱内 >= 1 人」时才启动 1.2h 预热倒计时！
        if (Helipad.State == EvacAircraftState.ReadyBoarding && localHazard < 0.35f && Helipad.BoardedNpcIds.Count >= 1)
        {
            bool isFull = Helipad.BoardedNpcIds.Count >= Helipad.Capacity;
            bool isUrgentWindow = RemainingCountdownHours <= EvacuationHelipad.EarlyLaunchCountdownThresholdHours || localHazard >= 0.18f;
            if (isFull || isUrgentWindow)
            {
                Helipad.State = EvacAircraftState.WarmingUp;
                Helipad.WarmupElapsedHours = 0f;
                string triggerReason = isFull ? "已满载8人" : (RemainingCountdownHours <= 0f ? "灾难已爆发" : "临近爆发窗口");
                string warn = $"🚁 旋翼启动：{triggerReason}，应急直升机进入 {Helipad.WarmupRequiredHours:F1}h 起飞预热倒计时（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）！";
                RecordTimelineStep("引擎预热", warn);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "car_go", warn, -1, Helipad.X, Helipad.Z);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, warn, Helipad.X, Helipad.Z));
                TelemetryLogger?.LogHelipad(
                    ElapsedSimHours, RemainingCountdownHours, "warmup_start", -1, "系统",
                    Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, triggerReason);
            }
        }

        // 6. 引擎预热推进与正式起飞脱离（恶劣重灾 >= 0.35 时暂停起飞）
        if (Helipad.State == EvacAircraftState.WarmingUp && localHazard < 0.35f && fireAtPad < 0.35f)
        {
            float speedMul = Helipad.BoardedNpcIds.Count >= Helipad.Capacity ? 1.25f : 1.0f;
            Helipad.WarmupElapsedHours += dtHours * speedMul;

            if (Helipad.WarmupElapsedHours >= Helipad.WarmupRequiredHours)
            {
                ExecuteEvacAircraftDeparture();
            }
        }
    }

    /// <summary>
    /// 应急直升机正式升空脱离城市：舱内乘客标记 HasEscapedRegion = true，同步打通 entrusted_note 完整归档，停机坪永久清空
    /// </summary>
    private void ExecuteEvacAircraftDeparture()
    {
        // 若灾厄翼皇正在停机坪上空盘旋封锁制空权，强行起飞面临真实高坠机风险（65%）
        if (IsHelipadAirspaceBlockaded() && _rng.NextDouble() < 0.65)
        {
            DestroyEvacAircraft("强行起飞遭灾厄翼皇制空截击坠毁");
            return;
        }

        Helipad.State = EvacAircraftState.Departed;
        Helipad.DepartedNpcIds.Clear();

        var departedNames = new List<string>(Helipad.BoardedNpcIds.Count);
        for (int i = 0; i < Helipad.BoardedNpcIds.Count; i++)
        {
            int nid = Helipad.BoardedNpcIds[i];
            if (nid < 0 || nid >= Agents.Count) continue;
            var a = Agents[nid];
            if (!a.IsAlive) continue;

            a.IsBoardedEvacAircraft = false;
            a.HasEscapedRegion = true;
            a.EscapedDirectionLabel = "城郊停机坪·应急直升机";
            a.InSafeZone = true;
            a.VehicleId = null;
            a.VelX = 0f;
            a.VelZ = 0f;

            Helipad.DepartedNpcIds.Add(a.Id);
            departedNames.Add($"{a.Occupation}{a.Name}");
            a.PushMemory(ElapsedSimHours, "[乘机脱离] 随城郊应急直升机成功升空撤离受灾城市！", 0.99f);

            // 检查是否携带有留城者托付的手记（entrusted_note）：随乘机逃离者 100% 完好带出（终局直接完整入馆）
            for (int r = 0; r < CurrentRunCreatedRelics.Count; r++)
            {
                var relic = CurrentRunCreatedRelics[r];
                if (relic.CarrierType == RelicCarrierType.EntrustedNote && relic.EntrustedNpcId == a.Id)
                {
                    PushWorldFeedEvent(
                        WorldFeedKind.Milestone,
                        "salute_rally",
                        $"📜 火种带出：{a.Occupation}{a.Name} 携 {relic.AuthorRole}{relic.AuthorName} 托付手记乘直升机安全脱险，将完整入馆！",
                        a.Id, Helipad.X, Helipad.Z);
                }
            }
        }

        Helipad.BoardedNpcIds.Clear();

        string headline = $"🚁 应急直升机已搭载 {Helipad.DepartedNpcIds.Count} 人升空脱离受灾城市！停机坪永久清空（乘客：{string.Join("、", departedNames.Take(4))}{(departedNames.Count > 4 ? "等" : "")}）";
        RecordTimelineStep("乘机撤离", headline);
        PushWorldFeedEvent(WorldFeedKind.Alliance, "car_go", headline, -1, Helipad.X, Helipad.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, Helipad.X, Helipad.Z));
        TelemetryLogger?.LogHelipad(
            ElapsedSimHours, RemainingCountdownHours, "departed", -1, "系统",
            Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, 0, Helipad.DepartedNpcIds.Count,
            string.Join("、", departedNames.Take(8)));
    }

    /// <summary>
    /// 极端打击/强灾毁机迫降：停机坪直升机报废，舱内尚未起飞的乘客承受真实物理伤害并强制下机（绝不变无敌掩体！）
    /// </summary>
    public void DestroyEvacAircraft(string reason = "极端灾难冲击")
    {
        if (!Helipad.IsOperational) return;
        Helipad.State = EvacAircraftState.Destroyed;
        Helipad.Integrity = 0f;

        for (int i = 0; i < Helipad.BoardedNpcIds.Count; i++)
        {
            int nid = Helipad.BoardedNpcIds[i];
            if (nid < 0 || nid >= Agents.Count) continue;
            var a = Agents[nid];
            a.IsBoardedEvacAircraft = false;
            if (!a.IsAlive) continue;

            float dmg = a.ScaleIncomingDamage(0.35f);
            a.Health -= dmg;
            a.Panic = Math.Clamp(a.Panic + 0.40f, 0f, 1f);
            // 散落在停机坪外围避免叠在一点
            float ang = i * (MathF.PI * 2f / Math.Max(1, Helipad.BoardedNpcIds.Count));
            a.X = Helipad.X + MathF.Cos(ang) * 7f;
            a.Z = Helipad.Z + MathF.Sin(ang) * 7f;

            if (a.Health <= 0f)
            {
                a.Health = 0f;
                a.CurrentAction = ActionType.Dead;
                a.CauseOfDeath = DeathCause.Fire;
                a.PushMemory(ElapsedSimHours, $"在停机坪等待起飞时直升机遭{reason}毁机遇难！", 1.0f);
            }
            else
            {
                a.PushMemory(ElapsedSimHours, $"应急直升机起飞前遭{reason}报废，负伤被迫紧急下机求生！", 0.98f);
            }
        }

        int forcedOutCount = Helipad.BoardedNpcIds.Count;
        Helipad.BoardedNpcIds.Clear();
        string alert = $"💥 毁机报废：城郊停机坪应急直升机在起飞前遭{reason}损毁报废，舱内乘客负伤被迫下机！";
        RecordTimelineStep("毁机报废", alert);
        PushWorldFeedEvent(WorldFeedKind.Death, "skull_danger", alert, -1, Helipad.X, Helipad.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Critical, alert, Helipad.X, Helipad.Z));
        TelemetryLogger?.LogHelipad(
            ElapsedSimHours, RemainingCountdownHours, "destroyed", -1, "系统",
            Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, 0, Helipad.DepartedNpcIds.Count,
            $"{reason}(迫降下机{forcedOutCount}人)");
    }

    /// <summary>
    /// 执行 AI 自主发起的防空洞/抗灾庇护所建造、加固、公共存粮或入住指令（严格校验物资与工具门槛，绝不白嫖无敌！）
    /// </summary>
    public bool ApplyShelterAction(NPCAgent actor, ShelterActionOrder order)
    {
        if (!actor.IsAlive || actor.HasEscapedRegion || actor.IsTrapped || actor.IsExposedOrExpelled) return false;
        string act = (order.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(act) || act == "none") return false;

        if (act == "build")
        {
            // 若 24m 内已有完好掩体，自动转为协作加固扩容而非叠罗汉乱建
            BuiltShelter? nearby = FindNearestOperationalShelter(actor.X, actor.Z, maxDist: 24f);
            if (nearby != null)
                return ApplyShelterAction(actor, order with { ActionType = "reinforce", ShelterId = nearby.Id });

            if (BuiltShelters.Count(s => s.IsOperational) >= MaxBuiltShelters)
                return false;

            // 校验硬核建造代价（三选一：工具+少量口粮 / 自身充裕物资 / KOL 公共粮仓）
            bool hasUsableTool = actor.EquippedTool != null && actor.EquippedTool.Durability >= 0.25f;
            bool paid = false;
            float initialFoodStock = 0f;

            if (actor.IsKol && actor.FactionSupplies >= 2.5f)
            {
                actor.FactionSupplies -= 1.4f;
                initialFoodStock = 1.2f;
                if (hasUsableTool) actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.15f);
                paid = true;
            }
            else if (hasUsableTool && actor.SuppliesDays >= 1.10f)
            {
                actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.25f);
                actor.SuppliesDays -= 0.35f;
                initialFoodStock = actor.SuppliesDays >= 2.2f ? 0.6f : 0f;
                if (initialFoodStock > 0f) actor.SuppliesDays -= initialFoodStock;
                paid = true;
            }
            else if (actor.SuppliesDays >= 1.75f)
            {
                actor.SuppliesDays -= 0.85f;
                paid = true;
            }

            if (!paid)
            {
                actor.PushMemory(ElapsedSimHours, "想修建防空洞但缺乏足够物资储备或工具，需先搜集粮食/制作工具", 0.72f);
                return false;
            }

            bool isBuilder = actor.Role == AgentRole.Engineer
                || actor.Occupation.Contains("建筑", StringComparison.Ordinal)
                || actor.Occupation.Contains("工程", StringComparison.Ordinal)
                || actor.Occupation.Contains("工兵", StringComparison.Ordinal)
                || actor.Occupation.Contains("电工", StringComparison.Ordinal)
                || actor.Occupation.Contains("木匠", StringComparison.Ordinal)
                || actor.Occupation.Contains("钳工", StringComparison.Ordinal);

            // 严格将地堡选址于郊区/旷野空旷草地（远离道路 >= 6m、不穿建筑、不占停机坪、不叠已有地堡），绝不放在马路上！
            var (sx, sz) = Layout.FindNearestSuburbanOpenBunkerSite(actor.X, actor.Z, BuiltShelters);
            string cleanName = string.IsNullOrWhiteSpace(order.Name) ? $"{actor.Name}的{GetDefaultShelterName(order.Kind)}" : order.Name.Trim();
            if (cleanName.Length > 16) cleanName = cleanName[..16];

            float prot = 0.64f + (isBuilder ? 0.14f : 0f) + (hasUsableTool ? 0.08f : 0f);
            var shelter = new BuiltShelter
            {
                Id = BuiltShelters.Count,
                Name = cleanName,
                Kind = order.Kind,
                BuilderNpcId = actor.Id,
                BuilderName = actor.Name,
                BuilderOccupation = actor.Occupation,
                BuiltAtSimHour = ElapsedSimHours,
                X = sx,
                Z = sz,
                Radius = isBuilder ? 10f : 8.5f,
                Capacity = isBuilder ? 10 : 7,
                Integrity = 1.0f,
                ProtectionLevel = Math.Clamp(prot, 0.58f, 0.90f),
                StoredFoodDays = initialFoodStock
            };

            BuiltShelters.Add(shelter);
            actor.SheltersBuiltCount++;
            if (actor.VehicleId is int bvid && bvid >= 0 && bvid < Vehicles.Count)
            {
                Vehicles[bvid].PassengerIds.Remove(actor.Id);
                actor.VehicleId = null;
            }
            actor.CurrentAction = ActionType.FortifyShelter;
            actor.X = sx;
            actor.Z = sz;
            actor.VelX = 0f;
            actor.VelZ = 0f;
            actor.WalkEdgeId = -1;
            actor.TargetX = sx;
            actor.TargetZ = sz;
            actor.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{shelter.Name}】内部" };

            // 建造者直接进入地堡内部空间（人藏在地堡内而非站在外面，直到地堡耐久耗尽坍塌才撤出）
            actor.ShelteredInId = shelter.Id;
            actor.ActiveShelterFireMitigation = shelter.GetMitigation(ShelterThreatChannel.Fire);
            actor.ActiveShelterBlastMitigation = shelter.GetMitigation(ShelterThreatChannel.BlastKinetic);
            actor.ActiveShelterBioMitigation = shelter.GetMitigation(ShelterThreatChannel.ToxicBio);
            actor.ActiveShelterThermalMitigation = shelter.GetMitigation(ShelterThreatChannel.Thermal);
            actor.ActiveShelterZombieMitigation = shelter.GetMitigation(ShelterThreatChannel.ZombieMelee);
            shelter.OccupantCount = 1;
            shelter.PeakOccupants = 1;

            string msg = $"🏗️ 郊区地堡建成：{actor.Occupation}{actor.Name} 在郊区空地建成并进入【{shelter.Name}】({shelter.GetKindLabel()} · 容{shelter.Capacity}人 · 防护{shelter.ProtectionLevel * 100:F0}%)！";
            actor.PushMemory(ElapsedSimHours, msg, 0.96f);
            RecordTimelineStep("自建掩体", $"{actor.Occupation}{actor.Name}建成【{shelter.Name}】({shelter.GetKindLabel()})");
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", msg, actor.Id, sx, sz);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, msg, sx, sz));
            return true;
        }

        BuiltShelter? targetShelter = ResolveTargetShelter(actor, order.ShelterId);
        if (targetShelter == null || !targetShelter.IsOperational) return false;

        if (act == "reinforce")
        {
            bool hasTool = actor.EquippedTool != null && actor.EquippedTool.Durability >= 0.15f;
            if (hasTool)
                actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.15f);
            else if (actor.SuppliesDays >= 1.35f)
                actor.SuppliesDays -= 0.40f;
            else
                return false;

            targetShelter.Integrity = MathF.Min(1.0f, targetShelter.Integrity + 0.32f);
            targetShelter.ProtectionLevel = MathF.Min(0.92f, targetShelter.ProtectionLevel + 0.04f);
            targetShelter.Capacity = Math.Min(16, targetShelter.Capacity + 2);
            targetShelter.ReinforceCount++;
            actor.TriggerTaskPerformance(NpcTaskKind.Repair, 20.0f);

            string msg = $"🔧 加固掩体：{actor.Occupation}{actor.Name} 修缮加固了【{targetShelter.Name}】（耐久{targetShelter.Integrity * 100:F0}% · 容{targetShelter.Capacity}人）！";
            actor.PushMemory(ElapsedSimHours, msg, 0.88f);
            PushWorldFeedEvent(WorldFeedKind.Alliance, "craft_idea", msg, actor.Id, targetShelter.X, targetShelter.Z);
            return true;
        }

        if (act == "stock_food")
        {
            float req = order.FoodDays > 0.1f ? order.FoodDays : 1.0f;
            float maxGive = MathF.Max(0f, actor.SuppliesDays - 1.0f); // 严格遵守生存第一原则，给自己留足 1 天底线粮
            float give = MathF.Min(req, maxGive);
            if (give < 0.25f) return false;

            actor.SuppliesDays -= give;
            targetShelter.StoredFoodDays += give;
            actor.TriggerTaskPerformance(NpcTaskKind.Supply, 18.0f);
            actor.PushMemory(ElapsedSimHours, $"向【{targetShelter.Name}】公共粮仓存入 {give:F1} 天应急口粮", 0.84f);
            PushWorldFeedEvent(
                WorldFeedKind.Alliance,
                "ally_shake",
                $"🥫 掩体囤粮：{actor.Occupation}{actor.Name} 向【{targetShelter.Name}】存入 {give:F1}天口粮（现存{targetShelter.StoredFoodDays:F1}天）！",
                actor.Id, targetShelter.X, targetShelter.Z);
            return true;
        }

        if (act == "enter")
        {
            if (targetShelter.OccupantCount >= targetShelter.Capacity && actor.ShelteredInId != targetShelter.Id)
            {
                actor.PushMemory(ElapsedSimHours, $"【{targetShelter.Name}】地堡内部已满员({targetShelter.Capacity}/{targetShelter.Capacity})，需另寻其他掩体或新建", 0.80f);
                return false;
            }
            float dx = targetShelter.X - actor.X;
            float dz = targetShelter.Z - actor.Z;
            if (dx * dx + dz * dz <= 8.0f * 8.0f)
            {
                if (actor.VehicleId is int evid && evid >= 0 && evid < Vehicles.Count)
                {
                    Vehicles[evid].PassengerIds.Remove(actor.Id);
                    actor.VehicleId = null;
                }
                actor.ShelteredInId = targetShelter.Id;
                actor.X = targetShelter.X;
                actor.Z = targetShelter.Z;
                actor.VelX = 0f;
                actor.VelZ = 0f;
                actor.WalkEdgeId = -1;
                actor.CurrentAction = ActionType.FortifyShelter;
                actor.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{targetShelter.Name}】内部" };
            }
            else
            {
                actor.CurrentAction = ActionType.FortifyShelter;
                actor.MovePlan = new AutonomousMovePlan
                {
                    Mode = MoveMode.GotoPoint,
                    TargetX = targetShelter.X,
                    TargetZ = targetShelter.Z,
                    Style = RouteStyle.DetourSafe,
                    Reason = $"前往进入【{targetShelter.Name}】"
                };
            }
            actor.PushMemory(ElapsedSimHours, $"决定前往并进入郊区地堡【{targetShelter.Name}】({targetShelter.GetKindLabel()})内部避险", 0.85f);
            return true;
        }

        return false;
    }

    private BuiltShelter? FindNearestOperationalShelter(float x, float z, float maxDist)
    {
        float maxD2 = maxDist * maxDist;
        BuiltShelter? best = null;
        float bestD2 = maxD2;
        for (int i = 0; i < BuiltShelters.Count; i++)
        {
            var sh = BuiltShelters[i];
            if (!sh.IsOperational) continue;
            float d2 = (sh.X - x) * (sh.X - x) + (sh.Z - z) * (sh.Z - z);
            if (d2 <= bestD2) { bestD2 = d2; best = sh; }
        }
        return best;
    }

    private BuiltShelter? ResolveTargetShelter(NPCAgent actor, int? shelterId)
    {
        if (shelterId is int sid && sid >= 0 && sid < BuiltShelters.Count && BuiltShelters[sid].IsOperational)
            return BuiltShelters[sid];
        return FindNearestOperationalShelter(actor.X, actor.Z, maxDist: Config.MapSizeMeters);
    }

    private static string GetDefaultShelterName(ShelterKind kind) => kind switch
    {
        ShelterKind.BioHermetic   => "密闭隔离舱",
        ShelterKind.ThermalCamp   => "抗寒保暖营",
        ShelterKind.FirebreakFort => "防火防尸堡",
        _                         => "加固防空洞"
    };

    /// <summary>
    /// 判断处于安全区的 NPC 当前是否带有明确的新转移/外出路线（如去郊区地堡、下山救人、找同伴等），避免被旧安全区停留分支原地锁死
    /// </summary>
    private bool HasActiveMoveOutOfSpot(NPCAgent npc)
    {
        if (npc.MovePlan is not AutonomousMovePlan plan) return false;
        if (plan.Mode is MoveMode.Hold or MoveMode.None) return false;
        if (plan.Mode == MoveMode.GotoLandmark && plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase))
            return false;

        if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
        {
            float dx = plan.TargetX.Value - npc.X;
            float dz = plan.TargetZ.Value - npc.Z;
            return dx * dx + dz * dz > 5f * 5f;
        }

        if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive && !Agents[tid].HasEscapedRegion)
        {
            float dx = Agents[tid].X - npc.X;
            float dz = Agents[tid].Z - npc.Z;
            return dx * dx + dz * dz > 7f * 7f;
        }

        return plan.Mode is MoveMode.GotoLandmark or MoveMode.Evade;
    }

    /// <summary>
    /// 当 AI 自主选择抄近道（ShortcutOffroad）、处于无铺装路网的北山安全区/郊区、目标位于路网外围（如郊区地堡/遗物点），
    /// 或已靠近自由坐标/目标人物最后 38m 时，直接精准步行移动（DetourSafe 模式主动向低危险侧微偏绕险，自动避建筑）
    /// </summary>
    private bool TryComputeDirectAutonomousMove(NPCAgent npc, float speedMps, bool immediateDanger, out float vx, out float vz)
    {
        vx = 0f;
        vz = 0f;
        if (immediateDanger || npc.MovePlan is not AutonomousMovePlan plan) return false;

        float tx, tz;
        float stopDist;
        bool isPointOrNpcGoal = false;
        if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive && !Agents[tid].HasEscapedRegion)
        {
            tx = Agents[tid].X;
            tz = Agents[tid].Z;
            stopDist = 6.5f;
            isPointOrNpcGoal = true;
        }
        else if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
        {
            tx = plan.TargetX.Value;
            tz = plan.TargetZ.Value;
            stopDist = 4.0f;
            isPointOrNpcGoal = true;
        }
        else if (plan.Mode == MoveMode.GotoLandmark && TryResolveLandmarkPoint(plan.Landmark, out float lx, out float lz))
        {
            bool isHelipadGoal = plan.Landmark.Equals("helipad", StringComparison.OrdinalIgnoreCase);
            bool isRegionalExit = isHelipadGoal
                || plan.Landmark.Equals("south_gate", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("east_suburb", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("west_suburb", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase);
            if (plan.Style != RouteStyle.ShortcutOffroad && !isRegionalExit && !npc.InSafeZone)
                return false;
            (tx, tz) = ComputeDispersedLandmarkPoint(npc.Id, lx, lz, plan.Landmark);
            stopDist = isHelipadGoal ? 6.0f : (isRegionalExit ? 2.5f : 5.0f);
        }
        else
        {
            return false;
        }

        float dx = tx - npc.X;
        float dz = tz - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);

        // 若人在无路网覆盖的北山安全区、或目标坐标落在郊区/北山野地（Z <= WildernessStartZ 或路网外围）、
        // 或属于抄近道 / 距目标 <= 38m / 距郊区出口地标 <= 90m，直接接管平滑步进，彻底杜绝“研究出路线却原地卡死”！
        bool isExitGoal = plan.Mode == MoveMode.GotoLandmark && plan.Landmark is "helipad" or "south_gate" or "east_suburb" or "west_suburb" or "north_camp";
        bool offRoadZone = npc.InSafeZone
            || tz <= Layout.WildernessStartZ + 8f
            || MathF.Abs(tx) >= Layout.BeltwayRadiusX - 4f
            || MathF.Abs(tz - Layout.UrbanCenterZ) >= Layout.BeltwayRadiusZ - 4f;
        bool allowDirect = plan.Style == RouteStyle.ShortcutOffroad
            || dist <= 38f
            || (isExitGoal && dist <= 90f)
            || (offRoadZone && (isPointOrNpcGoal || npc.InSafeZone));
        if (!allowDirect) return false;

        if (dist <= stopDist)
        {
            vx = 0f;
            vz = 0f;
            return true;
        }

        float dirX = dx / dist;
        float dirZ = dz / dist;

        // 建筑遮挡绕行：若直线目标被建筑挡住（例如要找墙另一侧的同伴），非野地强制抄近道时优先退回路网走拐角；
        // 处于直步/抄近道状态时改探测左右 ±52° / ±86° 无遮挡切向绕过墙角，严禁朝墙面直线硬顶！
        if (dist > 3.0f && Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, tx, tz, padding: 0.6f))
        {
            if (plan.Style != RouteStyle.ShortcutOffroad && !offRoadZone && !isExitGoal)
                return false;

            float probeLen = MathF.Min(12f, dist);
            float[] detourAngles = { 0.91f, -0.91f, 1.50f, -1.50f };
            bool foundDetour = false;
            for (int i = 0; i < detourAngles.Length; i++)
            {
                float c = MathF.Cos(detourAngles[i]);
                float s = MathF.Sin(detourAngles[i]);
                float candX = dirX * c - dirZ * s;
                float candZ = dirX * s + dirZ * c;
                float px = npc.X + candX * probeLen;
                float pz = npc.Z + candZ * probeLen;
                if (!Layout.IsInsideAnyBuilding(px, pz, padding: 1.0f)
                    && !Layout.IsSegmentBlockedByBuilding(npc.X, npc.Z, px, pz, padding: 0.5f)
                    && !Layout.IsInDeepWater(px, pz))
                {
                    dirX = candX;
                    dirZ = candZ;
                    foundDetour = true;
                    break;
                }
            }
            if (!foundDetour)
                return false;
        }

        // 安全绕行（DetourSafe）下在直步前进前探测前向左右 ±38° 扇区危险度，若正前方危险偏高则自动偏转绕险
        if (plan.Style == RouteStyle.DetourSafe && dist > 10f)
        {
            float probeDist = MathF.Min(18f, dist * 0.7f);
            float hCenter = Grid.SampleHazardAt(npc.X + dirX * probeDist, npc.Z + dirZ * probeDist);
            if (hCenter > 0.10f)
            {
                const float cosA = 0.788f; // cos(38°)
                const float sinA = 0.616f; // sin(38°)
                float lx = dirX * cosA - dirZ * sinA;
                float lz = dirX * sinA + dirZ * cosA;
                float rx = dirX * cosA + dirZ * sinA;
                float rz = -dirX * sinA + dirZ * cosA;
                float hLeft = Grid.SampleHazardAt(npc.X + lx * probeDist, npc.Z + lz * probeDist);
                float hRight = Grid.SampleHazardAt(npc.X + rx * probeDist, npc.Z + rz * probeDist);
                if (hLeft < hCenter - 0.03f && hLeft <= hRight) { dirX = lx; dirZ = lz; }
                else if (hRight < hCenter - 0.03f) { dirX = rx; dirZ = rz; }
            }
        }

        float moveSpd = MathF.Max(1.85f, speedMps);
        vx = dirX * moveSpd;
        vz = dirZ * moveSpd;
        return true;
    }

    /// <summary>
    /// 面对面交流网（18m 半径）：
    /// 1) 交换彼此掌握的私有灾难碎片线索（仅当本局存在未解隐藏危机时）；
    /// 2) 面对面传授已内化的个人学习心得给非敌对同伴，在全城自发形成知识传播网！
    /// </summary>
    private void StepFaceToFaceExchanges(float dtSec)
    {
        _faceToFaceTimerSec += dtSec;
        if (_faceToFaceTimerSec < 2.5f) return;
        _faceToFaceTimerSec = 0f;

        // 灾爆后彻底停止交换仅用于灾前破局的危机线索，避免灾后仍在全城刷屏“线索互通”
        bool canExchangeClues = CrisisPlan != null && !CrisisPlan.IsFullySolved && RemainingCountdownHours > 0f;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.VehicleId != null) continue;

            bool hasClue = canExchangeClues && a.KnownClues.Count > 0;
            bool canTeachInsight = a.PersonalInsights.Count > 0
                                   && a.CurrentAction != ActionType.LootSupplies
                                   && (ElapsedSimHours - a.LastFaceTeachSimHour >= 1.2f);
            // 第一原则：先保证自己安全存活且无重伤/未受困，有余力且非极端利己者才顺路对 18m 内遇险同伴施救
            bool canOfferMutualAid = a.Health >= 0.58f && !a.IsBleeding && !a.IsTrapped && !a.IsShockFrozen
                                     && a.CurrentAction != ActionType.LootSupplies
                                     && (a.Traits.Altruism >= 0.42f || a.Role is AgentRole.Doctor or AgentRole.Police or AgentRole.CommunityLeader);
            if (!hasClue && !canTeachInsight && !canOfferMutualAid) continue;

            _spatial.QueryRadius(a, Config.LiveBroadcastMode ? 32f : 18f, _neighborBuf);
            bool exchangedClueThisNpc = false;
            bool taughtInsightThisNpc = false;
            bool helpedDistressedThisNpc = false;

            for (int j = 0; j < _neighborBuf.Count; j++)
            {
                var b = _neighborBuf[j];
                if (!b.IsAlive || b.Id == a.Id || b.VehicleId != null) continue;
                // 物理隔离：密封地堡内外不可隔墙塞粮或街头换线索（仅允许同处地堡内或同处室外互动）
                if (a.ShelteredInId != b.ShelteredInId) continue;

                // 1) 面对面交换危机碎片线索（每对市民冷却 >= 1.0h，直播紧凑模式缩短至 0.60h，容量 16 条）
                if (hasClue && !exchangedClueThisNpc)
                {
                    var pairKey = a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id);
                    if (_pairClueExchangeSimHour.TryGetValue(pairKey, out float lastExHour)
                        && ElapsedSimHours - lastExHour < 1.0f * CrisisDurationMultiplier)
                    {
                        continue;
                    }

                    string? newClue = null;
                    for (int c = 0; c < a.KnownClues.Count; c++)
                    {
                        if (!b.KnownClues.Contains(a.KnownClues[c]))
                        {
                            newClue = a.KnownClues[c];
                            break;
                        }
                    }
                    if (newClue != null)
                    {
                        b.KnownClues.Add(newClue);
                        if (b.KnownClues.Count > 16) b.KnownClues.RemoveAt(0);
                        _pairClueExchangeSimHour[pairKey] = ElapsedSimHours;
                        a.LastMetNpcId = b.Id; a.LastMetSimHour = ElapsedSimHours;
                        b.LastMetNpcId = a.Id; b.LastMetSimHour = ElapsedSimHours;
                        CrisisPlan!.TryAddPublicClue(newClue);
                        if (Config.LiveBroadcastMode)
                            BroadcastOrganicClueToNearbyAndTeam(b, newClue);

                        a.PushMemory(ElapsedSimHours, $"与 {b.Occupation}{b.Name} 街头会面，分享了关键灾难线索", 0.85f);
                        b.PushMemory(ElapsedSimHours, $"与 {a.Occupation}{a.Name} 会面得知线索：{newClue}", 0.90f);
                        NotifyPovArcEvent(a.Id, Narrative.ArcEventKind.ExchangeClue, $"与{b.Name}换线索", b.Id, b.Name, Narrative.PovBondKind.Partner, 2);
                        NotifyPovArcEvent(b.Id, Narrative.ArcEventKind.ExchangeClue, $"获{a.Name}共享线索", a.Id, a.Name, Narrative.PovBondKind.Partner, 2);
                        // 线索交换依然 100% 真实生效，但对底部广场播报做防刷屏节流，避免刷爆广场挤走 AI 真人对话与推举
                        if (_clueFeedBroadcastCount < 6 || ElapsedSimHours - _lastClueFeedSimHour >= 2.5f)
                        {
                            _clueFeedBroadcastCount++;
                            _lastClueFeedSimHour = ElapsedSimHours;
                            PushWorldFeedEvent(
                                WorldFeedKind.Alliance,
                                "ally_shake",
                                $"🔎 线索互通：{a.Occupation}{a.Name} 与 {b.Occupation}{b.Name} 会面交换了灾情线索！",
                                a.Id, a.X, a.Z);
                        }
                        exchangedClueThisNpc = true;
                    }
                }

                // 2) 面对面传授个人学习心得（排除正在暴力掠夺者）
                if (canTeachInsight && !taughtInsightThisNpc && b.CurrentAction != ActionType.LootSupplies)
                {
                    if (ApplyKnowledgeTeaching(a, b, customInsight: null, viaFaceToFace: true))
                    {
                        a.LastFaceTeachSimHour = ElapsedSimHours;
                        taughtInsightThisNpc = true;
                    }
                }

                // 3) 面对面余力施救：路遇流血、被困、惊恐僵直或极度缺粮同伴，在确保自身存活前提下施以援手！
                if (canOfferMutualAid && !helpedDistressedThisNpc && b.HasAnyDistress && b.CurrentAction != ActionType.LootSupplies)
                {
                    if (b.IsTrapped && ApplyNpcAidAction(a, new NpcAidOrder("rescue", b.Id, "街头合力拉出脱困")))
                        helpedDistressedThisNpc = true;
                    else if ((b.IsBleeding || b.InfectionState == HealthInfectionState.Infected)
                             && (a.Role == AgentRole.Doctor || a.ActiveMedicalProtection > 0.25f || a.Traits.Altruism >= 0.55f)
                             && ApplyNpcAidAction(a, new NpcAidOrder("heal", b.Id, "现场紧急包扎止血")))
                        helpedDistressedThisNpc = true;
                    else if (b.IsShockFrozen && ApplyNpcAidAction(a, new NpcAidOrder("calm", b.Id, "现场安抚稳心")))
                        helpedDistressedThisNpc = true;
                    else if (b.SuppliesDays < 0.75f && a.SuppliesDays >= 2.1f && a.Traits.Altruism >= 0.55f
                             && ApplyNpcAidAction(a, new NpcAidOrder("share_food", b.Id, "分出口粮应急")))
                        helpedDistressedThisNpc = true;
                }

                if ((!hasClue || exchangedClueThisNpc) && (!canTeachInsight || taughtInsightThisNpc) && (!canOfferMutualAid || helpedDistressedThisNpc))
                    break;
            }
        }
    }

    /// <summary>
    /// 持续伤病困境演化 + 真实突发意外（摔伤刮伤流血、废墟压困、急性惊恐僵直与医院自救）
    /// </summary>
    private void StepAfflictionsAndAccidents(float dtSec)
    {
        float hospX = Layout.HospitalPoint.X;
        float hospZ = Layout.HospitalPoint.Z;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive) continue;

            // 0. 医院/急救药房专属职能：身处 22m 内（非乘车/非掩体）负责药品止血、温和疗伤回血与心理安抚，绝不发口粮
            if (!a.HasEscapedRegion && !a.IsBoardedEvacAircraft && !a.ShelteredInId.HasValue && a.VehicleId == null)
            {
                float hDistX = a.X - hospX;
                float hDistZ = a.Z - hospZ;
                if (hDistX * hDistX + hDistZ * hDistZ <= 22f * 22f)
                {
                    if (a.Health < 0.90f)
                        a.Health = MathF.Min(0.90f, a.Health + 0.012f * dtSec);
                    if (a.Panic > 0.02f)
                        a.Panic = MathF.Max(0f, a.Panic - 0.020f * dtSec);
                }
            }

            // 1. 持续流血失血结算（未及时止血将流血致死！）
            if (a.IsBleeding)
            {
                // 自己坚持走到医院 22m 内可自行取医疗包止血
                float hdx = a.X - hospX;
                float hdz = a.Z - hospZ;
                if (hdx * hdx + hdz * hdz <= 22f * 22f)
                {
                    a.IsBleeding = false;
                    a.BleedingSeverity = 0f;
                    a.Health = MathF.Min(1f, a.Health + 0.16f);
                    a.PushMemory(ElapsedSimHours, "撑到市中心医院自行找到急救包完成止血包扎！", 0.90f);
                }
                else if (a.ActiveMedicalProtection >= 0.45f)
                {
                    // 持有自制医疗防护工具可应急自救止血
                    a.IsBleeding = false;
                    a.BleedingSeverity = 0f;
                    a.Health = MathF.Min(1f, a.Health + 0.12f);
                    a.PushMemory(ElapsedSimHours, $"紧急使用自制【{a.EquippedTool!.Name}】自行止血脱险！", 0.90f);
                }
                else
                {
                    float bleedDps = 0.008f + Math.Clamp(a.BleedingSeverity, 0.2f, 1.0f) * 0.011f;
                    a.Health -= a.ScaleIncomingDamage(bleedDps * dtSec);
                    a.Panic = Math.Clamp(a.Panic + 0.04f * dtSec, 0f, 1f);
                    if (a.Health <= 0f)
                    {
                        a.Health = 0f;
                        a.CurrentAction = ActionType.Dead;
                        a.CauseOfDeath = DeathCause.UntreatedBleeding;
                        a.PushMemory(ElapsedSimHours, "意外负伤后持续流血且未能获得及时救治，失血过多身亡", 1.0f);
                        continue;
                    }
                }
            }

            // 2. 废墟/障碍受困结算（无法独立行走并持续微掉血，久困后强韧或力量健壮者有概率自脱，老幼几乎必须等救）
            if (a.IsTrapped)
            {
                a.TrappedTimerSec += dtSec;
                a.Health -= a.ScaleIncomingDamage(0.0045f * dtSec);
                a.Panic = Math.Clamp(a.Panic + 0.05f * dtSec, 0f, 1f);
                if (a.Health <= 0f)
                {
                    a.Health = 0f;
                    a.CurrentAction = ActionType.Dead;
                    a.CauseOfDeath = DeathCause.DelayedRescue;
                    a.PushMemory(ElapsedSimHours, "被废墟重物压困迟迟无人施救，最终体力耗尽遇难", 1.0f);
                    continue;
                }
                bool canSelfEscape = a.PhysicalStrength >= 1.06f || (a.Traits.Resilience >= 0.72f && a.PhysicalStrength >= 0.88f);
                if (a.TrappedTimerSec > 75f && canSelfEscape && _rng.NextDouble() < 0.06 * a.PhysicalStrength * dtSec)
                {
                    a.IsTrapped = false;
                    a.TrappedTimerSec = 0f;
                    a.PushMemory(ElapsedSimHours, "耗尽全力独自推开碎石勉强爬出困境！", 0.88f);
                }
            }

            // 3. 急性创伤惊恐僵直倒计时
            if (a.IsShockFrozen)
            {
                a.ShockFrozenTimerSec -= dtSec;
                if (a.ShockFrozenTimerSec <= 0f)
                {
                    a.IsShockFrozen = false;
                    a.ShockFrozenTimerSec = 0f;
                }
            }
        }

        // 每 5.5 秒抽检一次突发意外事件（保持真实频率，不会满城全员同时流血）
        _afflictionTimerSec += dtSec;
        if (_afflictionTimerSec < 5.5f) return;
        _afflictionTimerSec = 0f;

        int bleedingCount = 0, trappedCount = 0;
        for (int i = 0; i < Agents.Count; i++)
        {
            if (Agents[i].IsAlive && Agents[i].IsBleeding) bleedingCount++;
            if (Agents[i].IsAlive && Agents[i].IsTrapped) trappedCount++;
        }

        int maxBleed = Math.Max(3, Agents.Count / 8);
        int maxTrap = Math.Max(2, Agents.Count / 16);

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.VehicleId != null) continue;

            float hazard = Grid.SampleHazardAt(a.X, a.Z);
            // A) 意外刮伤/摔伤流血：严格遵守物理因果——仅在无完好掩体遮蔽且处于灾害危险区、或正在惊慌奔逃移动时才可能负伤流血，
            // 彻底杜绝安静待在无灾防空洞内仅因低血量/饥饿就凭空“奔逃摔倒划破动脉”的反物理 Bug！
            if (!a.IsBleeding && bleedingCount < maxBleed)
            {
                bool exposedToHazard = hazard > 0.24f && !a.ShelteredInId.HasValue;
                bool movingFast = (a.VelX * a.VelX + a.VelZ * a.VelZ) > 0.35f;
                bool panicRunning = movingFast && a.Panic > 0.65f && a.CurrentAction is ActionType.FleeDanger or ActionType.Evacuate;
                bool risky = exposedToHazard || panicRunning;
                if (risky && _rng.NextDouble() < (exposedToHazard && a.Health < 0.78f ? 0.045 : 0.018))
                {
                    string cause = exposedToHazard ? "躲避险情时被飞溅玻璃/碎石划伤" : "惊慌奔逃中摔倒划破动脉";
                    InflictBleeding(a, severity: 0.45f + (float)_rng.NextDouble() * 0.40f, cause);
                    bleedingCount++;
                }
            }

            // B) 灾期高危区碎石压困
            if (!a.IsTrapped && trappedCount < maxTrap && RemainingCountdownHours <= 0f && hazard > 0.42f && a.Health < 0.85f && _rng.NextDouble() < 0.016)
            {
                InflictTrapped(a, "附近建筑物碎裂倒塌压住双腿");
                trappedCount++;
            }

            // C) 急性恐慌崩溃僵直
            if (!a.IsShockFrozen && !a.IsTrapped && a.Panic > 0.88f && a.Traits.Resilience < 0.48f && _rng.NextDouble() < 0.03)
            {
                a.IsShockFrozen = true;
                a.ShockFrozenTimerSec = 14f;
                a.PushMemory(ElapsedSimHours, "目睹惨烈灾情陷入急性惊恐僵直，急需同伴安抚拉一把！", 0.85f);
                PushWorldFeedEvent(
                    WorldFeedKind.Conflict,
                    "sos_help",
                    $"😱 崩溃僵直：{a.Occupation}{a.Name} 过度惊恐呆立原地，急需同伴安抚带离！",
                    a.Id, a.X, a.Z);
            }
        }
    }

    public void InflictBleeding(NPCAgent npc, float severity, string reason)
    {
        if (!npc.IsAlive || npc.IsBleeding) return;
        npc.IsBleeding = true;
        npc.BleedingSeverity = Math.Clamp(severity, 0.25f, 1.0f);
        npc.Panic = Math.Clamp(npc.Panic + 0.25f, 0f, 1f);
        npc.PushMemory(ElapsedSimHours, $"[意外流血] {reason}，伤口持续流血急需医生或急救包止血！", 0.94f);
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "medic_heart",
            $"🩸 意外流血：{npc.Occupation}{npc.Name} {reason}，持续掉血急需止血救治！",
            npc.Id, npc.X, npc.Z);
    }

    public void InflictTrapped(NPCAgent npc, string reason)
    {
        if (!npc.IsAlive || npc.IsTrapped) return;
        npc.IsTrapped = true;
        npc.TrappedTimerSec = 0f;
        npc.Panic = Math.Clamp(npc.Panic + 0.35f, 0f, 1f);
        npc.PushMemory(ElapsedSimHours, $"[压困求救] {reason}，动弹不得急需同伴拉出脱困！", 0.96f);
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "sos_help",
            $"🪨 受困求救：{npc.Occupation}{npc.Name} {reason}，动弹不得急需施救！",
            npc.Id, npc.X, npc.Z);
    }

    /// <summary>
    /// 统一互助施救与危难呼救落地入口（严格遵守「第一原则：先保自己活下去，余力之下再救更多人」！）
    /// </summary>
    public bool ApplyNpcAidAction(NPCAgent actor, NpcAidOrder order)
    {
        if (!actor.IsAlive) return false;
        string act = (order.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(act)) return false;

        // 1) 陷入危难时的主动呼救（beg_help）
        if (act is "beg_help" or "beg_food" or "sos")
        {
            if (ElapsedSimHours - actor.LastDistressCallSimHour < 0.8f) return false;
            actor.LastDistressCallSimHour = ElapsedSimHours;
            DistressCallsThisRun++;
            string need = actor.HasAnyDistress ? actor.GetCompactDistressTag() : "物资短缺求援";
            string note = string.IsNullOrWhiteSpace(order.Note) ? $"急需援助({need})" : order.Note.Trim();
            actor.PushMemory(ElapsedSimHours, $"向全城发出危难呼救：{note}", 0.88f);
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "sos_help",
                $"🆘 危难求助：{actor.Occupation}{actor.Name} [{need}] —「{note}」",
                actor.Id, actor.X, actor.Z);
            return true;
        }

        // 查找施救对象（若未填 targetId 但需要自救止血则支持自救）
        NPCAgent? target = (order.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive)
            ? Agents[tid]
            : null;

        if (act == "heal")
        {
            // 允许流血者靠医院/医疗工具自救，或有余力的同伴为伤员止血治疗
            if (target == null || target.Id == actor.Id)
            {
                if (!actor.IsBleeding && actor.InfectionState != HealthInfectionState.Infected) return false;
                if (actor.Role != AgentRole.Doctor && actor.ActiveMedicalProtection < 0.25f) return false;
                actor.IsBleeding = false;
                actor.BleedingSeverity = 0f;
                actor.Health = MathF.Min(1f, actor.Health + 0.18f);
                if (actor.InfectionState == HealthInfectionState.Infected)
                    actor.InfectionState = HealthInfectionState.Recovered;
                actor.PushMemory(ElapsedSimHours, "凭借医疗技能/药具成功完成自救止血！", 0.90f);
                return true;
            }

            // 第一原则保护：自己重伤濒危或被困时无法顾及他人
            if (actor.Health < 0.40f || actor.IsTrapped) return false;
            if (!target.IsBleeding && target.Health >= 0.88f && target.InfectionState != HealthInfectionState.Infected) return false;

            bool isMedic = actor.Role == AgentRole.Doctor || actor.ActiveMedicalProtection >= 0.30f;
            float healAmt = isMedic ? 0.32f : 0.18f;
            bool stoppedBleed = target.IsBleeding;
            bool curedInf = isMedic && target.InfectionState == HealthInfectionState.Infected;

            target.IsBleeding = false;
            target.BleedingSeverity = 0f;
            target.Health = MathF.Min(1.0f, target.Health + healAmt);
            if (curedInf) target.InfectionState = HealthInfectionState.Recovered;

            RecordAidBond(actor, target, stoppedBleed ? "紧急止血包扎" : (curedInf ? "给药压制感染" : "紧急包扎救治"), "medic_heart", "🩹 急救止血");
            return true;
        }

        if (target == null || target.Id == actor.Id) return false;

        if (act == "share_food")
        {
            // 严格遵守生存第一原则：先留够自己活命的口粮，绝不把自己饿死！
            float giveAmt = 0f;
            if (actor.IsKol && actor.FactionSupplies >= 2.0f)
            {
                giveAmt = 1.1f;
                actor.FactionSupplies -= giveAmt;
            }
            else if (actor.SuppliesDays >= 1.60f)
            {
                giveAmt = MathF.Min(1.05f, actor.SuppliesDays - 0.95f);
                actor.SuppliesDays -= giveAmt;
            }
            if (giveAmt <= 0.20f) return false;

            target.SuppliesDays += giveAmt;
            target.Panic = MathF.Max(0f, target.Panic - 0.18f);
            RecordAidBond(actor, target, $"分出 {giveAmt:F1} 天口粮救命", "ally_shake", "🍞 分粮互助");
            return true;
        }

        if (act == "rescue")
        {
            if (actor.Health < 0.45f || actor.IsTrapped || !target.IsTrapped) return false;
            target.IsTrapped = false;
            target.TrappedTimerSec = 0f;
            target.Health = MathF.Min(1f, target.Health + 0.08f);
            target.Panic = MathF.Max(0f, target.Panic - 0.22f);
            RecordAidBond(actor, target, "合力推开废墟拉出脱困", "salute_rally", "🛟 废墟施救");
            return true;
        }

        if (act == "calm")
        {
            if (actor.Health < 0.40f || (!target.IsShockFrozen && target.Panic < 0.60f)) return false;
            target.IsShockFrozen = false;
            target.ShockFrozenTimerSec = 0f;
            target.Panic = MathF.Max(0.15f, target.Panic - 0.40f);
            RecordAidBond(actor, target, "安抚稳住惊恐心神", "medic_heart", "💚 心理安抚");
            return true;
        }

        if (act == "share_tool")
        {
            if (actor.EquippedTool == null || actor.EquippedTool.Durability < 0.30f || target.EquippedTool != null) return false;
            target.EquippedTool = actor.EquippedTool.CloneForFollower();
            RecordAidBond(actor, target, $"共享防护工具【{actor.EquippedTool.Name}】", "craft_idea", "🛠️ 工具援手");
            return true;
        }

        return false;
    }

    private void RecordAidBond(NPCAgent helper, NPCAgent recipient, string actionDesc, string stickerId, string feedPrefix)
    {
        helper.TimesHelpedOthers++;
        recipient.TimesRescued++;
        recipient.LastSavedByNpcId = helper.Id;
        MutualAidSavesThisRun++;
        helper.TriggerTaskPerformance(
            actionDesc.Contains("包扎", StringComparison.Ordinal) || actionDesc.Contains("救治", StringComparison.Ordinal)
                ? NpcTaskKind.Medical
                : NpcTaskKind.Rescue,
            18.0f);

        helper.PushMemory(ElapsedSimHours, $"在保住自身前提下对 {recipient.Occupation}{recipient.Name} {actionDesc}", 0.88f);
        recipient.PushMemory(ElapsedSimHours, $"[救命之恩] 危难之际获 {helper.Occupation}{helper.Name} {actionDesc}，铭记于心！", 0.95f);
        NotifyPovArcEvent(helper.Id, Narrative.ArcEventKind.HelpOther, $"出手施救{recipient.Name}", recipient.Id, recipient.Name, Narrative.PovBondKind.Partner, 2);
        NotifyPovArcEvent(recipient.Id, Narrative.ArcEventKind.BeHelped, $"获{helper.Name}出手搭救", helper.Id, helper.Name, Narrative.PovBondKind.Benefactor, 3);

        if (MutualAidSavesThisRun <= 10)
            RecordTimelineStep("互助施救", $"{helper.Occupation}{helper.Name}对{recipient.Occupation}{recipient.Name}{actionDesc}");

        PushWorldFeedEvent(
            WorldFeedKind.Alliance,
            stickerId,
            $"{feedPrefix}：{helper.Occupation}{helper.Name} 为 {recipient.Occupation}{recipient.Name} {actionDesc}！",
            helper.Id, helper.X, helper.Z);
    }

    private void OnNpcActionChanged(NPCAgent npc)
    {
        if (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
        {
            if (npc.AiTargetIntent == "north_camp")
            {
                var camp = Layout.SafeZoneCamps[_rng.Next(Layout.SafeZoneCamps.Count)];
                npc.TargetX = camp.X + (float)(_rng.NextDouble() * 2 - 1) * 24f;
                npc.TargetZ = camp.Z - 4f - (float)_rng.NextDouble() * 16f;
            }
            else
            {
                var (sx, sz) = FindSafestEscapeTarget(npc.X, npc.Z);
                npc.TargetX = sx;
                npc.TargetZ = sz;
            }

            // 若当前人行道正好背离北山（向南走），允许在原地转身换到反向人行道边以立刻向北撤离
            if (npc.WalkEdgeId >= 0 && npc.WalkEdgeId < Roads.Edges.Count)
            {
                var curEdge = Roads.Edges[npc.WalkEdgeId];
                var na = Roads.Nodes[curEdge.FromNodeId];
                var nb = Roads.Nodes[curEdge.ToNodeId];
                if (nb.Z > na.Z + 10f)
                {
                    int rev = FindReverseEdge(curEdge.FromNodeId, curEdge.ToNodeId);
                    if (rev >= 0)
                    {
                        npc.WalkEdgeId = rev;
                        npc.WalkProgress = 1f - npc.WalkProgress;
                    }
                }
            }
        }
        else if (npc.CurrentAction is ActionType.HoardSupplies or ActionType.LootSupplies && !HasAbundantFood(npc))
        {
            (npc.TargetX, npc.TargetZ) = ComputeDispersedLandmarkPoint(npc.Id, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z, "supermarket");
        }

        // 只要存在明确目标（8 大地标 / 寻人 / 坐标 / 撤离），立刻检测当前边是否背离最短路，背离则原地掉头径直前往
        if (TryResolveAgentDesiredDestination(npc, out float gTx, out float gTz, out _, out _, out _))
        {
            bool avoidHaz = npc.MovePlan is { Style: RouteStyle.DetourSafe }
                || npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger
                || npc.AiTargetIntent is "south_gate" or "east_suburb" or "west_suburb";
            RedirectWalkEdgeTowardGoal(npc, gTx, gTz, avoidHaz);
        }
    }

    private int FindReverseEdge(int fromNode, int toNode)
    {
        var outs = Roads.Nodes[toNode].OutgoingEdgeIds;
        for (int i = 0; i < outs.Count; i++)
        {
            if (Roads.Edges[outs[i]].ToNodeId == fromNode)
                return outs[i];
        }
        return -1;
    }

    /// <summary>
    /// 开放式自制武器/工具的实时物理抗灾结算：不限制任何工具名，按 5 维物理效果在世界中真实生效！
    /// </summary>
    private void StepCraftedTools(float dtSec)
    {
        float half = Config.MapSizeMeters * 0.48f;
        int res = Grid.Resolution;

        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            var tool = npc.EquippedTool;
            if (!npc.IsAlive || tool == null) continue;

            // 阵营现场传授蓝图：当持有抗灾工具的 KOL 途中遇到空手的新入伙追随者（28m 内），免费配发一件防灾装备！
            if (npc.IsKol && tool.Durability > 0.35f)
            {
                _spatial.QueryRadius(npc, 28f, _neighborBuf);
                for (int ni = 0; ni < _neighborBuf.Count; ni++)
                {
                    var f = _neighborBuf[ni];
                    if (!f.IsAlive || f.FollowingKolId != npc.Id || f.EquippedTool != null) continue;
                    f.EquippedTool = tool.CloneForFollower();
                    f.PushMemory(ElapsedSimHours, $"与领袖 {npc.Name} 汇合，领到阵营自制装备【{tool.Name}】", 0.82f);
                    break;
                }
            }

            bool usedThisStep = false;

            // 1. 灭火阻燃效应：扑灭自身及周边 1 格烈火与浓烟，开辟安全防火通道
            if (tool.FireSuppression > 0.25f)
            {
                int cIdx = Grid.ToCellIndex(npc.X, npc.Z);
                if (Grid.FireIntensity[cIdx] > 0.14f || Grid.SmokeDensity[cIdx] > 0.35f)
                {
                    int cx = cIdx % res;
                    int cz = cIdx / res;
                    float power = tool.FireSuppression * 0.24f * dtSec;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx, nz = cz + dz;
                            if (nx < 0 || nx >= res || nz < 0 || nz >= res) continue;
                            int nIdx = nz * res + nx;
                            Grid.FireIntensity[nIdx] = MathF.Max(0f, Grid.FireIntensity[nIdx] - power);
                            Grid.SmokeDensity[nIdx] = MathF.Max(0f, Grid.SmokeDensity[nIdx] - power * 1.1f);
                        }
                    }
                    usedThisStep = true;
                }
            }

            // 2. 医疗防毒效应：在真实受伤（<0.88）、体内感染、或暴露于毒雾/异变场时主动防护并消耗耐久，满血无灾时不空烧工具！
            if (tool.MedicalProtection > 0.25f)
            {
                int mCell = Grid.ToCellIndex(npc.X, npc.Z);
                float localToxic = MathF.Max(Grid.AnomalyHazard[mCell], MathF.Max(Grid.PathogenDensity[mCell], Grid.SmokeDensity[mCell] * 0.7f));
                if (npc.Health < 0.88f)
                {
                    npc.Health = MathF.Min(1.0f, npc.Health + tool.MedicalProtection * 0.032f * dtSec);
                    usedThisStep = true;
                }
                else if (localToxic > 0.16f)
                {
                    // 在毒雾/孢子/粉尘中满血持续过滤空气，真实计入防护生效
                    usedThisStep = true;
                }
                if (npc.InfectionState == HealthInfectionState.Infected && _rng.NextDouble() < 0.05f * tool.MedicalProtection * dtSec)
                {
                    npc.InfectionState = HealthInfectionState.Recovered;
                    npc.PushMemory(ElapsedSimHours, $"依靠自制的【{tool.Name}】成功压制体内感染康复！", 0.90f);
                    usedThisStep = true;
                }
            }

            // 3. 武装防卫效应：遭遇近身丧尸主动反击击退甚至反杀（11.5m 警戒阻击半径）！
            if (tool.CombatPower > 0.25f && _aliveZombieIndices.Count > 0)
            {
                const float fightR2 = 11.5f * 11.5f;
                for (int zi = 0; zi < _aliveZombieIndices.Count; zi++)
                {
                    var z = Agents[_aliveZombieIndices[zi]];
                    if (!z.IsZombie) continue;
                    float dx = z.X - npc.X;
                    float dz = z.Z - npc.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > fightR2) continue;

                    float d = MathF.Max(0.1f, MathF.Sqrt(d2));
                    float pushX = dx / d;
                    float pushZ = dz / d;
                    (z.X, z.Z) = Layout.PushOutOfBuildings(
                        Math.Clamp(z.X + pushX * 7.5f, -half, half),
                        Math.Clamp(z.Z + pushZ * 7.5f, -half, half), radius: 0.7f);

                    if (_rng.NextDouble() < 0.45f * tool.CombatPower)
                    {
                        z.IsZombie = false;
                        z.Health = 0f;
                        z.CurrentAction = ActionType.Dead;
                        z.CauseOfDeath = DeathCause.ChaosTrample;
                        npc.PushMemory(ElapsedSimHours, $"挥舞自制武器【{tool.Name}】果断反杀近身丧尸！", 0.92f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Conflict,
                            "angry_fight",
                            $"⚔️ 激战：{npc.Occupation}{npc.Name} 挥舞自制【{tool.Name}】反杀近身丧尸！",
                            npc.Id, npc.X, npc.Z);
                    }
                    usedThisStep = true;
                    break;
                }
            }

            // 4. 加油/机动效应：遇到附近 18m 内没油抛锚的逃生车辆，现场应急加油重启！
            if (tool.MobilityUtility > 0.30f && npc.VehicleId == null)
            {
                for (int vIdx = 0; vIdx < Vehicles.Count; vIdx++)
                {
                    var v = Vehicles[vIdx];
                    if (!v.OutOfFuel || v.IsDestroyed) continue;
                    float d2 = (v.X - npc.X) * (v.X - npc.X) + (v.Z - npc.Z) * (v.Z - npc.Z);
                    if (d2 <= 324f)
                    {
                        v.Fuel = v.MaxFuel * (0.35f + 0.30f * tool.MobilityUtility);
                        v.OutOfFuel = false;
                        v.IsAbandoned = false;
                        v.StuckSeconds = 0f;
                        npc.PushMemory(ElapsedSimHours, $"用自制的【{tool.Name}】给抛锚逃生车现场加油重启！", 0.90f);
                        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                            NewsAlertSeverity.Info,
                            $"⛽ 现场抢修：{npc.Occupation} {npc.Name} 用【{tool.Name}】给抛锚车辆补油重启，恢复车队突围！",
                            v.X, v.Z));
                        tool.Durability -= 0.40f;
                        usedThisStep = true;
                        break;
                    }
                }
            }

            if (usedThisStep)
            {
                // 按物理持续时间损耗耐久（0.0045/s ≈ 222 秒可持续工作，对应约 14.8 模拟小时而非 40 秒化灰），
                // 并以每累积 ~1 秒有效防护计 1 次有效使用（避免 20Hz 物理步刷出失真的“效800次”）
                tool.UseAccumSec += dtSec;
                if (tool.UsesCount == 0 || tool.UseAccumSec >= 1.0f)
                {
                    int inc = tool.UsesCount == 0 ? 1 : Math.Max(1, (int)tool.UseAccumSec);
                    tool.UseAccumSec = MathF.Max(0f, tool.UseAccumSec - inc);
                    tool.UsesCount += inc;
                    npc.ToolSavesCount += inc;
                    Kols.RecordToolSave();
                }

                tool.Durability -= 0.0045f * dtSec;
                if (tool.Durability <= 0f)
                {
                    npc.PushMemory(ElapsedSimHours, $"自制工具【{tool.Name}】经过长时间抗灾消耗已彻底损耗报废", 0.65f);
                    npc.EquippedTool = null;
                }
            }
        }
    }

    /// <summary>
    /// 开局挂载 CivilizationRelicBank 后，将前世未入库的最多 12 件物理遗物实体化到地图废墟原坐标，供新世代考古发掘
    /// </summary>
    public void LoadWorldRelicsFromBank()
    {
        ActiveWorldRelics.Clear();
        _relicAwakeningTracker.Reset();
        if (RelicBank == null) return;
        var worldRelics = RelicBank.PrepareWorldRelicsForNewGeneration();
        ActiveWorldRelics.AddRange(worldRelics);
    }

    /// <summary>
    /// 检查某 NPC 当前在物理世界中所能使用的合法留痕载体列表（严格物理前置条件校验）
    /// </summary>
    public List<RelicCarrierType> GetAvailableLegacyCarriers(NPCAgent npc)
    {
        var list = new List<RelicCarrierType>(4);
        if (!npc.IsAlive || npc.HasEscapedRegion || npc.HasCreatedRelicThisRun) return list;

        // 1. 原址刻字 / 随身遗物：零门槛，任何地点、重伤濒死均可立即刻录
        list.Add(RelicCarrierType.SiteInscription);

        // 2. 掩体密封盒 / 深层刻石：需身处自建防空洞/地下掩体或加固建筑（FortifyShelter）内
        bool inShelter = (npc.ShelteredInId is int shId && shId >= 0 && shId < BuiltShelters.Count && BuiltShelters[shId].IsOperational)
                         || npc.CurrentAction == ActionType.FortifyShelter;
        if (inShelter)
            list.Add(RelicCarrierType.ShelterCapsule);

        // 3. 循环无线电信标：需位于北山高地、通讯/资料馆枢纽附近，或持有电子/工程类工具或相关职业
        float dxLib = npc.X - Layout.LibraryPoint.X;
        float dzLib = npc.Z - Layout.LibraryPoint.Z;
        bool nearHighlandOrStation = npc.InSafeZone || npc.Z <= Layout.SafeZoneZ + 40f || (dxLib * dxLib + dzLib * dzLib <= 55f * 55f);
        bool hasRadioSkillOrTool = npc.Role == AgentRole.Engineer
            || npc.Occupation.Contains("通信", StringComparison.Ordinal)
            || npc.Occupation.Contains("电", StringComparison.Ordinal)
            || npc.Occupation.Contains("工程", StringComparison.Ordinal)
            || (npc.EquippedTool != null && (npc.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                                             || npc.EquippedTool.Name.Contains("信标", StringComparison.Ordinal)
                                             || npc.EquippedTool.Name.Contains("干扰", StringComparison.Ordinal)
                                             || npc.EquippedTool.MobilityUtility >= 0.45f));
        if (nearHighlandOrStation || hasRadioSkillOrTool)
            list.Add(RelicCarrierType.RadioBeacon);

        // 4. 托付手记 / 遗言：需身边 15m 内有其他存活 NPC
        if (FindBestEntrustTarget(npc, preferredTargetId: null) != null)
            list.Add(RelicCarrierType.EntrustedNote);

        return list;
    }

    private NPCAgent? FindBestEntrustTarget(NPCAgent npc, int? preferredTargetId)
    {
        const float maxR2 = 15f * 15f;
        if (preferredTargetId is int pid && pid >= 0 && pid < Agents.Count && pid != npc.Id)
        {
            var pref = Agents[pid];
            if (pref.IsAlive && !pref.HasEscapedRegion)
            {
                float dx = pref.X - npc.X;
                float dz = pref.Z - npc.Z;
                if (dx * dx + dz * dz <= maxR2) return pref;
            }
        }

        NPCAgent? best = null;
        float bestScore = float.MinValue;
        for (int i = 0; i < Agents.Count; i++)
        {
            var other = Agents[i];
            if (!other.IsAlive || other.HasEscapedRegion || other.Id == npc.Id) continue;
            float dx = other.X - npc.X;
            float dz = other.Z - npc.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 > maxR2) continue;

            // 优先倾向已登机即将乘机逃离、正在逃离、驾车或血量更健康的同伴
            float score = other.Health * 100f
                        + (other.IsBoardedEvacAircraft ? 120f : 0f)
                        + (other.VehicleId != null ? 60f : 0f)
                        + (other.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger ? 40f : 0f)
                        - MathF.Sqrt(d2);
            if (score > bestScore)
            {
                bestScore = score;
                best = other;
            }
        }
        return best;
    }

    /// <summary>
    /// 执行 NPC 自主发起的物理留痕行动：严格校验 4 类载体前置条件并施加真实机会成本（暂停移动 + 消耗体力/口粮）
    /// </summary>
    public bool ApplyNpcLegacyAction(NPCAgent npc, LegacyActionOrder order)
    {
        if (!npc.IsAlive || npc.HasEscapedRegion || npc.HasCreatedRelicThisRun) return false;
        if (string.IsNullOrWhiteSpace(order.Message)) return false;

        var available = GetAvailableLegacyCarriers(npc);
        if (!available.Contains(order.CarrierType)) return false;

        NPCAgent? trustee = null;
        if (order.CarrierType == RelicCarrierType.EntrustedNote)
        {
            trustee = FindBestEntrustTarget(npc, order.EntrustTargetNpcId);
            if (trustee == null) return false;
        }

        string msg = order.Message.Trim();
        if (msg.Length > 120) msg = msg[..120];

        // 真实机会成本：执行留痕期间暂停移动逃生 + 消耗体力/健康与口粮（密封盒耗时最长，原址刻字最短）
        float lockSec = order.CarrierType switch
        {
            RelicCarrierType.ShelterCapsule => 10.0f,
            RelicCarrierType.RadioBeacon => 7.0f,
            RelicCarrierType.EntrustedNote => 4.0f,
            _ => 3.0f
        };
        float healthCost = order.CarrierType switch
        {
            RelicCarrierType.ShelterCapsule => 0.08f,
            RelicCarrierType.RadioBeacon => 0.06f,
            RelicCarrierType.EntrustedNote => 0.03f,
            _ => 0.04f
        };
        float foodCost = lockSec * 0.015f;

        npc.LegacyActionLockTimer = MathF.Max(npc.LegacyActionLockTimer, lockSec);
        npc.Health = MathF.Max(0.05f, npc.Health - healthCost);
        npc.SuppliesDays = MathF.Max(0f, npc.SuppliesDays - foodCost);
        npc.HasCreatedRelicThisRun = true;

        string relicId = $"R{GenerationNumber}_{CurrentRunCreatedRelics.Count + 1}";
        var relic = new CivilizationRelic
        {
            Id = relicId,
            OriginGeneration = GenerationNumber,
            OriginDisasterTitle = GetDisasterSummary(),
            AuthorName = npc.Name,
            AuthorRole = npc.Occupation,
            CarrierType = order.CarrierType,
            X = trustee != null ? trustee.X : npc.X,
            Z = trustee != null ? trustee.Z : npc.Z,
            RawMessage = msg,
            RenderedMessage = msg,
            Integrity = 1.0f,
            CreatedAtSimHour = ElapsedSimHours,
            AgeGenerations = 0,
            IsCatalogedInArchive = false,
            DiscoveredByCurrentGen = true,
            EntrustedNpcId = trustee?.Id,
            CreatedInCurrentRun = true
        };

        CurrentRunCreatedRelics.Add(relic);
        ActiveWorldRelics.Add(relic);

        string carrierLabel = relic.GetCarrierLabel();
        if (trustee != null)
        {
            npc.PushMemory(ElapsedSimHours, $"将亲笔遗言托付给 {trustee.Occupation}{trustee.Name} 带出灾区", 0.96f);
            trustee.PushMemory(ElapsedSimHours, $"郑重接过 {npc.Occupation}{npc.Name} 托付的手记：「{(msg.Length > 36 ? msg[..36] + "…" : msg)}」", 0.96f);
            RecordTimelineStep("文明火种", $"{npc.Occupation}{npc.Name}将手记托付给{trustee.Occupation}{trustee.Name}");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "medic_heart",
                $"🕯️ 托付火种：{npc.Occupation}{npc.Name} 将遗言手记郑重托付给 {trustee.Occupation}{trustee.Name}！",
                npc.Id, npc.X, npc.Z);
        }
        else
        {
            npc.PushMemory(ElapsedSimHours, $"在绝境中以【{carrierLabel}】封存人类记录（暂停移动{lockSec:F0}s）", 0.96f);
            RecordTimelineStep("文明火种", $"{npc.Occupation}{npc.Name}以【{carrierLabel}】封存末日留痕");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "craft_idea",
                $"🕯️ 末日留痕：{npc.Occupation}{npc.Name} 停下脚步以【{carrierLabel}】刻录存在与警示！",
                npc.Id, npc.X, npc.Z);
        }

        return true;
    }

    /// <summary>
    /// 采样物理遗物所处网格的四维灾场峰值（火热、毒蚀、电磁、动能/塌陷） + 新世代 NPC 实地考古发掘与送馆归档
    /// </summary>
    private void StepRelicExposureAndDiscovery(float dtSec)
    {
        if (ActiveWorldRelics.Count == 0 && CurrentRunCreatedRelics.Count == 0) return;
        _relicStepTimerSec += dtSec;
        if (_relicStepTimerSec < 1.0f) return;
        _relicStepTimerSec = 0f;

        // 1. 识别本局活跃灾难的物理维度特征（用于将 AnomalyHazard 精准映射到热/毒/EMP/动能塌陷）
        string disSummary = GetDisasterSummary();
        bool hasEmpFeature = disSummary.Contains("EMP", StringComparison.OrdinalIgnoreCase)
                          || disSummary.Contains("雷暴", StringComparison.Ordinal)
                          || disSummary.Contains("电磁", StringComparison.Ordinal)
                          || disSummary.Contains("外星", StringComparison.Ordinal)
                          || disSummary.Contains("轨道", StringComparison.Ordinal)
                          || disSummary.Contains("磁", StringComparison.Ordinal);
        bool hasKineticFeature = disSummary.Contains("塌陷", StringComparison.Ordinal)
                              || disSummary.Contains("地裂", StringComparison.Ordinal)
                              || disSummary.Contains("地震", StringComparison.Ordinal)
                              || disSummary.Contains("轰炸", StringComparison.Ordinal)
                              || disSummary.Contains("战争", StringComparison.Ordinal)
                              || disSummary.Contains("熔岩", StringComparison.Ordinal)
                              || disSummary.Contains("陨石", StringComparison.Ordinal)
                              || disSummary.Contains("裂渊", StringComparison.Ordinal)
                              || disSummary.Contains("陷城", StringComparison.Ordinal);
        bool hasHeatFeature = disSummary.Contains("火", StringComparison.Ordinal)
                           || disSummary.Contains("熔", StringComparison.Ordinal)
                           || disSummary.Contains("热", StringComparison.Ordinal)
                           || disSummary.Contains("焚", StringComparison.Ordinal);

        // 2. 持续追踪本世新创建遗物的四维物理受灾峰值 & 托付手记受托人位置
        for (int i = 0; i < CurrentRunCreatedRelics.Count; i++)
        {
            var r = CurrentRunCreatedRelics[i];
            if (r.CarrierType == RelicCarrierType.EntrustedNote && r.EntrustedNpcId is int eid && eid >= 0 && eid < Agents.Count)
            {
                var trustee = Agents[eid];
                if (trustee.IsAlive || trustee.HasEscapedRegion)
                {
                    r.X = trustee.X;
                    r.Z = trustee.Z;
                    continue; // 受托人仍存活并随身护送，尚未掉落受灾
                }
                if (!r.EntrustedCarrierDropped)
                {
                    r.EntrustedCarrierDropped = true;
                    r.X = trustee.X;
                    r.Z = trustee.Z;
                }
            }

            int idx = Grid.ToCellIndex(r.X, r.Z);
            float fire = Grid.FireIntensity[idx];
            float pathogen = Grid.PathogenDensity[idx];
            float anomaly = Grid.AnomalyHazard[idx];

            float heat = MathF.Max(fire, hasHeatFeature ? anomaly : anomaly * 0.25f);
            float tox = MathF.Max(pathogen, (!hasEmpFeature && !hasKineticFeature && !hasHeatFeature) ? anomaly : anomaly * 0.45f);
            float emp = hasEmpFeature ? anomaly : 0f;
            float kin = hasKineticFeature ? MathF.Max(anomaly, fire * 0.45f) : (fire > 0.75f ? fire * 0.35f : 0f);

            r.Exposure.RecordSample(heat, tox, emp, kin);
        }

        // 3. 跨世代实地考古发掘：新世代存活 NPC 经过前世遗留的未发掘物理遗物 18m 内（或电台信标 55m 内）触发发掘
        for (int rIdx = 0; rIdx < ActiveWorldRelics.Count; rIdx++)
        {
            var relic = ActiveWorldRelics[rIdx];
            if (relic.CreatedInCurrentRun || relic.IsCatalogedInArchive) continue;

            float detectR = relic.CarrierType == RelicCarrierType.RadioBeacon && relic.IsReadable ? 55f : 18f;
            float detectR2 = detectR * detectR;

            for (int aIdx = 0; aIdx < Agents.Count; aIdx++)
            {
                var npc = Agents[aIdx];
                if (!npc.IsAlive || npc.HasEscapedRegion || npc.VehicleId != null) continue;
                if (npc.DiscoveredRelicIds.Contains(relic.Id)) continue;

                float dx = npc.X - relic.X;
                float dz = npc.Z - relic.Z;
                if (dx * dx + dz * dz > detectR2) continue;

                // 无线电信标远距截获（>18m）需位于高地或具备电子/工程工具/专业
                if (relic.CarrierType == RelicCarrierType.RadioBeacon && dx * dx + dz * dz > 18f * 18f)
                {
                    bool canReceiveRadio = npc.InSafeZone
                        || npc.Role == AgentRole.Engineer
                        || npc.Occupation.Contains("通信", StringComparison.Ordinal)
                        || npc.Occupation.Contains("电", StringComparison.Ordinal)
                        || (npc.EquippedTool != null && (npc.EquippedTool.Name.Contains("电", StringComparison.Ordinal) || npc.EquippedTool.MobilityUtility >= 0.4f));
                    if (!canReceiveRadio) continue;
                }

                npc.DiscoveredRelicIds.Add(relic.Id);
                bool firstTimeThisGen = !relic.DiscoveredByCurrentGen;
                relic.DiscoveredByCurrentGen = true;

                // 严格隔离：前世考古遗物只写入个人记忆（绝不写入 CrisisPlan.DiscoveredClues 或 KnownClues！）
                if (relic.IsReadable)
                {
                    string excerpt = relic.RenderedMessage.Length > 52 ? relic.RenderedMessage[..52] + "…" : relic.RenderedMessage;
                    npc.PushMemory(
                        ElapsedSimHours,
                        $"[考古发掘·第{relic.OriginGeneration}世{relic.GetCarrierLabel()}] 发现{relic.AuthorRole}{relic.AuthorName}遗言({relic.Integrity * 100f:F0}%)：「{excerpt}」",
                        0.95f);
                    if (!npc.CarriedRelicIdsForArchive.Contains(relic.Id))
                        npc.CarriedRelicIdsForArchive.Add(relic.Id);

                    if (firstTimeThisGen)
                    {
                        RecordTimelineStep("考古发掘", $"{npc.Occupation}{npc.Name}发掘出第{relic.OriginGeneration}世【{relic.GetCarrierLabel()}】({relic.Integrity * 100f:F0}%)");
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "craft_idea",
                            $"🏺 跨世考古：{npc.Occupation}{npc.Name} 发现第{relic.OriginGeneration}世 {relic.AuthorName} 留下的【{relic.GetCarrierLabel()}】({relic.Integrity * 100f:F0}%)！",
                            npc.Id, relic.X, relic.Z);
                        if (_relicAwakeningTracker.TryCreateBanner(relic, npc, _relicGuard, out var awakenBanner))
                        {
                            TelemetryLogger?.LogRelicAwakened(ElapsedSimHours, RemainingCountdownHours, awakenBanner);
                            OnRelicAwakened?.Invoke(awakenBanner);
                        }
                    }
                }
                else
                {
                    string remnant = string.IsNullOrWhiteSpace(relic.DestructionNote)
                        ? "一处已被灾难彻底抹平的无字残骸，读不出任何信息"
                        : relic.DestructionNote;
                    npc.PushMemory(
                        ElapsedSimHours,
                        $"[考古残骸·第{relic.OriginGeneration}世] 发现{remnant}",
                        0.82f);

                    if (firstTimeThisGen)
                    {
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "skeptic_eye",
                            $"🪦 无字残骸：{npc.Occupation}{npc.Name} 在废墟中发现第{relic.OriginGeneration}世彻底损毁的遗物残骸（{remnant}）",
                            npc.Id, relic.X, relic.Z);
                    }
                }
            }
        }

        // 4. 若携带了实地发掘出的可读前世遗物的 NPC 亲自走进城市资料馆（28m 内），将其正式归档入库供后续世代查阅！
        if (RelicBank != null)
        {
            for (int aIdx = 0; aIdx < Agents.Count; aIdx++)
            {
                var npc = Agents[aIdx];
                if (!npc.IsAlive || npc.CarriedRelicIdsForArchive.Count == 0) continue;
                float dx = npc.X - Layout.LibraryPoint.X;
                float dz = npc.Z - Layout.LibraryPoint.Z;
                if (dx * dx + dz * dz > 28f * 28f) continue;

                for (int c = npc.CarriedRelicIdsForArchive.Count - 1; c >= 0; c--)
                {
                    string rid = npc.CarriedRelicIdsForArchive[c];
                    if (RelicBank.TryCatalogDiscoveredRelic(rid))
                    {
                        npc.PushMemory(ElapsedSimHours, $"将发掘到的前世遗物[{rid}]正式送入城市资料馆归档留存", 0.94f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "salute_rally",
                            $"📜 遗物入馆：{npc.Occupation}{npc.Name} 将发掘到的前世遗物[{rid}]正式归档入城市资料馆！",
                            npc.Id, Layout.LibraryPoint.X, Layout.LibraryPoint.Z);
                    }
                    npc.CarriedRelicIdsForArchive.RemoveAt(c);
                }
            }
        }
    }

    /// <summary>
    /// 按 AI 自选遗物编号（或最新入库遗物）在城市资料馆借阅世界内真实传世记录（彻底切断上帝战报通道！）
    /// </summary>
    public bool TryStudyAtArchiveLibrary(NPCAgent npc, bool bypassDistanceCheck = false)
    {
        if (RelicBank == null || RelicBank.CatalogedCount == 0 || !npc.IsAlive) return false;
        if (!bypassDistanceCheck)
        {
            float dx = npc.X - Layout.LibraryPoint.X;
            float dz = npc.Z - Layout.LibraryPoint.Z;
            bool explicitlyHeadingLibrary = npc.AiTargetIntent == "library"
                || (npc.MovePlan is { Mode: MoveMode.GotoLandmark } mp && mp.Landmark.Equals("library", StringComparison.OrdinalIgnoreCase));
            float radius = explicitlyHeadingLibrary ? 42f : 26f;
            if (dx * dx + dz * dz > radius * radius) return false;
        }

        string requestedCode = npc.RequestedStudyCaseCode;
        if (!RelicBank.TryBorrowCatalogedRelic(requestedCode, out string code, out string title, out string brief))
            return false;

        npc.HasStudiedArchive = true;
        npc.StudiedArchiveCode = code;
        npc.StudiedArchiveTitle = title;
        npc.StudiedArchiveBrief = brief;
        npc.PendingArchiveDigestText = brief;
        npc.RequestedStudyCaseCode = string.Empty;
        npc.ArchiveStudyCount++;
        npc.ArchiveStudyPendingAiDigest = true;
        npc.TriggerTaskPerformance(NpcTaskKind.Research, 24.0f * CrisisDurationMultiplier);
        ArchiveStudiesThisRun++;

        // 仅在记忆栏写极简借阅记录，绝不把整卷原文复制进 Memories 防止二次撑大上下文！
        npc.PushMemory(ElapsedSimHours, $"在城市资料馆翻阅前世传世遗物[{code}]《{title}》准备消化心得", 0.92f);
        RecordTimelineStep("资料馆学习", $"{npc.Occupation}{npc.Name}借阅前世遗物[{code}]《{title}》");
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"📚 进馆研读：{npc.Occupation}{npc.Name} 查阅前世真实遗物[{code}]《{title}》",
            npc.Id, Layout.LibraryPoint.X, Layout.LibraryPoint.Z);

        if (ArchiveStudiesThisRun <= 6)
        {
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Info,
                $"📚 资料馆研读：{npc.Occupation} {npc.Name} 正在研读前世传世记录 [{code}]《{title}》！",
                Layout.LibraryPoint.X, Layout.LibraryPoint.Z));
        }
        return true;
    }

    /// <summary>
    /// 将 AI 读完某卷资料后提炼出的「个人学习心得」正式内化，并立刻清空 PendingArchiveDigestText 卸卷释放上下文！
    /// </summary>
    public bool ApplyNpcStudyInsight(NPCAgent npc, string? insight)
    {
        if (!npc.IsAlive) return false;

        string sourceCode = string.IsNullOrWhiteSpace(npc.StudiedArchiveCode) ? "馆藏" : npc.StudiedArchiveCode;
        // 无论是否产出新心得，只要经历过本次消化思考就立即卸下原卷正文，确保 O(1) 上下文绝不滞留膨胀！
        npc.PendingArchiveDigestText = string.Empty;
        npc.ArchiveStudyPendingAiDigest = false;

        if (string.IsNullOrWhiteSpace(insight)) return false;
        string clean = insight.Trim();
        if (clean.Length > 36) clean = clean[..36];

        // 洁净过滤：阻断将个人即时私事独白（如“我快饿死了得去找XX求粮”）当成可传授的公共抗灾心得复读污染全城
        if (IsEphemeralPersonalStatusText(clean))
            return false;

        if (!npc.PushPersonalInsight(clean, replaceIfSimilar: true)) return false;

        npc.PushMemory(ElapsedSimHours, $"[学习心得·{sourceCode}] {clean}", 0.94f);
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"💡 研读心得：{npc.Occupation}{npc.Name} 消化[{sourceCode}]悟出：「{clean}」",
            npc.Id, npc.X, npc.Z);
        return true;
    }

    /// <summary>
    /// 识别明显属于第一人称瞬时个人私事状态（缺粮求援/个人路线吐槽）的文本，防止被误当作客观规律全城复读传授
    /// </summary>
    public static bool IsEphemeralPersonalStatusText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string[] personalMarkers =
        {
            "我快饿死", "我只有", "我粮", "粮仅", "得去", "我得", "我先去", "我要去",
            "找谁求粮", "求粮", "我撑不住", "先去超市"
        };
        for (int i = 0; i < personalMarkers.Length; i++)
            if (text.Contains(personalMarkers[i], StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 知识传授网络：老师将自己消化出的抗灾学习心得传授给另一位同伴（支持 AI 主动 teachNpcId 指定或街头 18m 面对面自动传授）
    /// </summary>
    public bool ApplyKnowledgeTeaching(NPCAgent teacher, NPCAgent student, string? customInsight = null, bool viaFaceToFace = false)
    {
        if (!teacher.IsAlive || !student.IsAlive || teacher.Id == student.Id) return false;

        string rawInsight = !string.IsNullOrWhiteSpace(customInsight)
            ? customInsight.Trim()
            : (teacher.PersonalInsights.Count > 0 ? teacher.PersonalInsights[0] : string.Empty);
        if (string.IsNullOrWhiteSpace(rawInsight) || IsEphemeralPersonalStatusText(rawInsight)) return false;

        if (rawInsight.Length > 36) rawInsight = rawInsight[..36];

        // 街头擦肩自动面授节制规则（防止前世单句旧模因病毒式洗脑全城并强行挤掉他人的新心得）：
        // 1) 不强行顶掉已满 2/2 槽位学员的现有心得（仅 AI 主动点名 teachNpcId 或学员亲赴资料馆时才允许 FIFO 覆写新陈代谢）；
        // 2) 同一相似模因在本轮通过街头擦肩自动传授最多扩散 6 次（AI 主动点名 teachNpcId 不受此限）。
        int matchedMemeIdx = -1;
        if (viaFaceToFace)
        {
            if (student.PersonalInsights.Count >= 2)
                return false;

            for (int m = 0; m < _faceTeachMemeCounts.Count; m++)
            {
                if (NPCAgent.AreInsightsTooSimilar(_faceTeachMemeCounts[m].Text, rawInsight))
                {
                    matchedMemeIdx = m;
                    if (_faceTeachMemeCounts[m].Count >= 6)
                        return false;
                    break;
                }
            }
        }

        // 若学员尚未掌握相似心得，正式录入其 PersonalInsights（硬上限 2 条；满 2 条时主动传授按 FIFO 顶掉最旧一条）
        if (!student.PushPersonalInsight(rawInsight, replaceIfSimilar: false))
            return false;

        if (viaFaceToFace)
        {
            if (matchedMemeIdx >= 0)
                _faceTeachMemeCounts[matchedMemeIdx] = (_faceTeachMemeCounts[matchedMemeIdx].Text, _faceTeachMemeCounts[matchedMemeIdx].Count + 1);
            else
                _faceTeachMemeCounts.Add((rawInsight, 1));
        }

        teacher.TimesTaughtOthers++;
        KnowledgeTeachingsThisRun++;

        string modeTag = viaFaceToFace ? "街头面授" : "主动传授";
        teacher.PushMemory(ElapsedSimHours, $"向 {student.Occupation}{student.Name} {modeTag}了抗灾心得", 0.84f);
        student.PushMemory(ElapsedSimHours, $"向 {teacher.Occupation}{teacher.Name} 学到心得：「{rawInsight}」", 0.92f);

        if (KnowledgeTeachingsThisRun <= 8)
            RecordTimelineStep("知识传授", $"{teacher.Occupation}{teacher.Name}向{student.Occupation}{student.Name}传授心得「{rawInsight}」");

        // 街头自动面授播报适度节流防刷屏；AI 主动点名传授每次必播
        if (!viaFaceToFace || _teachFeedBroadcastCount < 4 || ElapsedSimHours - _lastTeachFeedSimHour >= 2.0f)
        {
            if (viaFaceToFace)
            {
                _teachFeedBroadcastCount++;
                _lastTeachFeedSimHour = ElapsedSimHours;
            }
            PushWorldFeedEvent(
                WorldFeedKind.Alliance,
                "craft_idea",
                $"🎓 知识传授：{teacher.Occupation}{teacher.Name} 向 {student.Occupation}{student.Name} 传授心得：「{rawInsight}」",
                teacher.Id, teacher.X, teacher.Z);
        }
        return true;
    }

    /// <summary>
    /// 挂载外部 TorchLineageBank 后重新对齐本局 POV 主角与跨局代数（开局 0.0s 前调用）
    /// </summary>
    public void InitializePovTorch()
    {
        Torch.InitializeForRun(this, Config.PovArchetype, TorchBank);
    }

    private void TryFinalizeArchive()
    {
        if (LastArchiveOutcome != null || LastGenerationMetric != null || LastRelicSettlement != null) return;
        var report = GenerateReport();
        if (ArchiveLibrary != null)
            LastArchiveOutcome = ArchiveLibrary.TryArchiveRun(report, TimelineLog);
        if (LineageStore != null)
            LastGenerationMetric = LineageStore.RecordCompletedRun(this, report);
        if (RelicBank != null)
            LastRelicSettlement = RelicBank.SettleCompletedRun(
                GenerationNumber,
                GetDisasterSummary(),
                Agents,
                CurrentRunCreatedRelics,
                Config.Seed);
        if (TorchBank != null && Torch.RequestedArchetype != Narrative.ProtagonistArchetype.None)
        {
            bool hasSurvivingRelic = CurrentRunCreatedRelics.Count > 0 || ActiveWorldRelics.Any(r => r.IsCatalogedInArchive);
            Torch.SettleCompletedRun(this, TorchBank, hasSurvivingRelic);
        }
    }

    /// <summary>
    /// 实时检测全城新增遇难与尸变：100% 零遗漏播报精确死因与地点至底部广场和 AI 感知通道
    /// </summary>
    private void DetectAndBroadcastDeaths()
    {
        for (int i = 0; i < Agents.Count && i < _wasAlive.Length; i++)
        {
            var a = Agents[i];
            if (_wasAlive[i] && !a.IsAlive)
            {
                _wasAlive[i] = false;
                string loc = a.InSafeZone ? "北山安全区" : "城区";
                string factionTag = a.IsKol
                    ? $"[👑{KolSystem.GetKolDoctrineTitle(a)}领袖]"
                    : (a.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count ? $"[{Agents[kid].Name}阵营]" : string.Empty);

                if (a.IsZombie)
                {
                    PushWorldFeedEvent(
                        WorldFeedKind.Death,
                        "skull_danger",
                        $"🧟 尸变：{a.Occupation}{a.Name}{factionTag} 在{loc}被咬转化为丧尸，威胁周边！",
                        a.Id, a.X, a.Z);
                }
                else
                {
                    string causeLabel = a.CauseOfDeath == DeathCause.DynamicAnomaly && !string.IsNullOrWhiteSpace(a.CustomDeathCauseLabel)
                        ? a.CustomDeathCauseLabel
                        : SurvivalReport.GetDeathCauseLabel(a.CauseOfDeath);
                    PushWorldFeedEvent(
                        WorldFeedKind.Death,
                        "skull_danger",
                        $"☠️ 遇难：{a.Occupation}{a.Name}{factionTag} 在{loc}因【{causeLabel}】身亡！",
                        a.Id, a.X, a.Z);
                }

                // 局内火种传承：现役 POV 主角阵亡立即触发物理就近移交并落盘 JSONL 黑匣子
                if (Torch.TryHandleAgentDeath(this, a, out var relay) && relay != null)
                {
                    TelemetryLogger?.LogTorchRelay(ElapsedSimHours, RemainingCountdownHours, relay);
                    PushWorldFeedEvent(
                        WorldFeedKind.Milestone,
                        "salute_rally",
                        $"🔥 火种相传：第{relay.FromGeneration}代 {relay.FromNpcName}（{relay.DeathCauseLabel}）→ 第{relay.ToGeneration}代 {relay.ToNpcName}（{relay.RelayReason}，继承{relay.InheritedClueCount}条线索）",
                        relay.ToNpcId, relay.ToX, relay.ToZ);
                    OnTorchRelayed?.Invoke(relay);
                }
            }
        }
    }

    /// <summary>
    /// 真实抢粮冲突结算：当选择 LootSupplies 的掠夺者近身遇到携带余粮的非同阵营/非盟友市民时爆发资源争斗
    /// </summary>
    private void StepLootConflicts(float dtSec)
    {
        _lootConflictTimerSec += dtSec;
        if (_lootConflictTimerSec < 4.5f) return;
        _lootConflictTimerSec = 0f;

        for (int i = 0; i < Agents.Count; i++)
        {
            var looter = Agents[i];
            // 物理随身负重上限：单人随身口粮已达 12 天（背包已满）时不再反复疯狂白嫖抢粮
            if (!looter.IsAlive || looter.CurrentAction != ActionType.LootSupplies || looter.VehicleId != null || looter.SuppliesDays >= 12.0f) continue;

            _spatial.QueryRadius(looter, 12f, _neighborBuf);
            for (int j = 0; j < _neighborBuf.Count; j++)
            {
                var victim = _neighborBuf[j];
                if (!victim.IsAlive || victim.Id == looter.Id || victim.VehicleId != null || victim.SuppliesDays < 1.0f) continue;

                // 不抢同阵营或盟友
                if (looter.FollowingKolId != null && looter.FollowingKolId == victim.FollowingKolId) continue;
                if (looter.IsKol && victim.FollowingKolId == looter.Id) continue;
                if (victim.IsKol && looter.FollowingKolId == victim.Id) continue;

                // 若受害者持有强近战防卫武器，或自身体格明显比掠夺者强壮，可能成功击退掠夺者！
                float strAdvantage = victim.PhysicalStrength - looter.PhysicalStrength;
                bool repelledByWeapon = victim.EquippedTool != null && victim.EquippedTool.CombatPower >= 0.45f && _rng.NextDouble() < 0.60;
                bool repelledByStrength = !repelledByWeapon && strAdvantage >= 0.18f && _rng.NextDouble() < Math.Clamp(0.28 + strAdvantage * 0.75, 0.20, 0.62);

                if (repelledByWeapon)
                {
                    looter.Health = MathF.Max(0.15f, looter.Health - looter.ScaleIncomingDamage(0.12f));
                    looter.PushMemory(ElapsedSimHours, $"试图强抢 {victim.Name} 口粮，被对方【{victim.EquippedTool!.Name}】打退！", 0.85f);
                    victim.PushMemory(ElapsedSimHours, $"用自制【{victim.EquippedTool.Name}】击退了企图抢粮的 {looter.Name}！", 0.88f);
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "angry_fight",
                        $"⚔️ 抢粮反击：{looter.Occupation}{looter.Name} 试图强抢 {victim.Name}，被对方【{victim.EquippedTool.Name}】击退！",
                        victim.Id, victim.X, victim.Z);
                }
                else if (repelledByStrength)
                {
                    looter.Health = MathF.Max(0.15f, looter.Health - looter.ScaleIncomingDamage(0.08f));
                    looter.PushMemory(ElapsedSimHours, $"试图强抢体格强壮的 {victim.Name} 口粮，反被推倒击退！", 0.84f);
                    victim.PushMemory(ElapsedSimHours, $"凭借体格优势徒手推开了企图抢粮的 {looter.Name}！", 0.86f);
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "angry_fight",
                        $"⚔️ 徒手击退：{victim.Occupation}{victim.Name}({victim.GetDemographicShortTag()}) 凭体格优势推开了抢粮的 {looter.Name}！",
                        victim.Id, victim.X, victim.Z);
                }
                else
                {
                    float stolen = MathF.Min(0.65f, victim.SuppliesDays * 0.40f);
                    victim.SuppliesDays = MathF.Max(0f, victim.SuppliesDays - stolen);
                    looter.SuppliesDays += stolen;
                    victim.Panic = Math.Clamp(victim.Panic + 0.25f, 0f, 1f);
                    victim.Health = MathF.Max(0.10f, victim.Health - victim.ScaleIncomingDamage(0.08f));
                    looter.PushMemory(ElapsedSimHours, $"趁乱从 {victim.Occupation}{victim.Name} 手中强抢了 {stolen:F1} 天口粮！", 0.86f);
                    victim.PushMemory(ElapsedSimHours, $"遭 {looter.Occupation}{looter.Name} 趁乱暴力抢走 {stolen:F1} 天口粮！", 0.90f);
                    NotifyPovArcEvent(looter.Id, Narrative.ArcEventKind.LootFood, $"强抢{victim.Name}口粮", victim.Id, victim.Name, Narrative.PovBondKind.Rival, 2);
                    NotifyPovArcEvent(victim.Id, Narrative.ArcEventKind.BeLooted, $"遭{looter.Name}抢走口粮", looter.Id, looter.Name, Narrative.PovBondKind.Rival, 3);
                    if (_rng.NextDouble() < 0.45 && !victim.IsBleeding)
                        InflictBleeding(victim, 0.45f, $"遭 {looter.Name} 暴力抢粮推搡割伤");
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "knife_betray",
                        $"⚔️ 抢粮冲突：{looter.Occupation}{looter.Name} 暴力抢走 {victim.Occupation}{victim.Name} {stolen:F1}天口粮！",
                        looter.Id, looter.X, looter.Z);
                }
                break;
            }
        }
    }

    private void EnforceZombieBuildingCollision()
    {
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsZombie) continue;
            (a.X, a.Z) = Layout.PushOutOfBuildings(a.X, a.Z, radius: 0.7f);
        }
    }

    public SurvivalReport GenerateReport()
    {
        string disasterSummary = Disasters.Count > 0
            ? string.Join(" + ", Disasters.Select(d => d.Name))
            : "未知灾难";

        return SurvivalReportGenerator.Build(
            Config.Seed,
            EndState,
            disasterSummary,
            ElapsedSimHours,
            Agents,
            Roads,
            Kols,
            _tickCount > 0 ? _totalTickMs / _tickCount : 0,
            CrisisPlan,
            BuiltShelters,
            totalAiDecisions: TotalAiDecisionsCount,
            preDisasterThoughtBudget: PreDisasterThoughtBudget,
            preDisasterThoughtsCompleted: PreDisasterThoughtsCompleted,
            crisisEvalCalls: CrisisEvalCallsCount,
            crisisEvalSkipped: CrisisEvalSkippedCount,
            saboteurRevealLines: BuildSaboteurEndgameRevealLines());
    }

    // ==================== 第二期：「暗流」隐藏破坏者（内奸）核心引擎 ====================

    private void SeedHiddenSaboteurs()
    {
        if (Config.SaboteurMode == SaboteurMode.Off || Agents.Count < 6) return;

        var sRng = new Random(Config.Seed ^ 0x5A807E3);
        int targetCount = Config.SaboteurMode == SaboteurMode.FixedTwo
            ? 2
            : (sRng.NextDouble() < 0.50 ? 1 : 2);
        targetCount = Math.Min(targetCount, Math.Max(1, Agents.Count / 6));

        var adults = new List<NPCAgent>(Agents.Count);
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsAlive && Agents[i].Age >= 18)
                adults.Add(Agents[i]);
        if (adults.Count == 0) return;

        SaboteurMotive[] motives =
        {
            SaboteurMotive.DoomsdayAcceleration,
            SaboteurMotive.SelfishMonopoly,
            SaboteurMotive.ParanoidDenier
        };

        int assigned = 0;
        int guard = 0;
        while (assigned < targetCount && adults.Count > 0 && guard++ < 64)
        {
            int pickIdx = sRng.Next(adults.Count);
            var candidate = adults[pickIdx];
            adults.RemoveAt(pickIdx);
            if (candidate.IsSaboteur) continue;

            candidate.HiddenMotive = motives[sRng.Next(motives.Length)];
            assigned++;
        }
    }

    private void PushSabotagePublicHint(string hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return;
        string clean = hint.Length > 54 ? hint[..54] : hint;
        RecentSabotageAlertHints.Insert(0, clean);
        if (RecentSabotageAlertHints.Count > 4)
            RecentSabotageAlertHints.RemoveAt(RecentSabotageAlertHints.Count - 1);
    }

    /// <summary>
    /// 偏执否认派（ParanoidDenier）在 T <= 0 灾爆并亲眼目睹真实灾场后触发认知崩塌：
    /// 自动解除破坏执念，转为求生或忏悔留痕，不再执行任何 sabotageAction。
    /// </summary>
    public void CheckParanoidDenierAwakening()
    {
        if (RemainingCountdownHours > 0f) return;
        float postBurstHours = MathF.Max(0f, ElapsedSimHours - Config.CountdownHours);
        bool hasCasualties = AliveCount < Agents.Count;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HiddenMotive != SaboteurMotive.ParanoidDenier || a.ParanoidAwakenedAfterBurst) continue;
            float localHaz = Grid.SampleHazardAt(a.X, a.Z);
            if (localHaz >= 0.08f || hasCasualties || postBurstHours >= 0.25f)
            {
                a.ParanoidAwakenedAfterBurst = true;
                a.PushMemory(ElapsedSimHours, "[认知崩塌] 亲眼目睹灾难真实爆发，彻底粉碎了阴谋论执念！决定停止一切破坏，全力自救或留下忏悔遗言。", 0.99f);
            }
        }
    }

    /// <summary>
    /// 防 35B 笨蛋内奸当众自爆检测：若内奸在公开喊话 speech 中直接泄露身份或破坏意图，
    /// 判定为口误暴露，向 22m 内在场存活同伴写入明确异常目击记忆。
    /// </summary>
    public bool CheckSaboteurSpeechLeak(NPCAgent actor, string? speech)
    {
        if (!actor.IsSaboteur || actor.IsExposedOrExpelled || !actor.IsAlive) return false;
        if (!SaboteurHelper.ContainsSlipOfTongueConfession(speech)) return false;

        int witnesses = 0;
        const float r2 = 22f * 22f;
        for (int i = 0; i < Agents.Count; i++)
        {
            var peer = Agents[i];
            if (!peer.IsAlive || peer.HasEscapedRegion || peer.Id == actor.Id) continue;
            float dx = peer.X - actor.X;
            float dz = peer.Z - actor.Z;
            if (dx * dx + dz * dz <= r2)
            {
                peer.PushMemory(ElapsedSimHours, $"[异常口误目击] 亲耳听到 {actor.Occupation}{actor.Name} 语无伦次暴露蓄意破坏意图，高度可疑！", 0.96f);
                witnesses++;
            }
        }

        actor.SabotageActionsWitnessed += Math.Max(1, witnesses);
        string leakAlert = witnesses > 0
            ? $"⚠️ 现场异动：有 {witnesses} 位在场市民听到附近有人言语露馅流露破坏意图，请核对可疑言行！"
            : "⚠️ 广场异动：有人发言异常露骨流露破坏倾向，引发市民警觉！";
        PushSabotagePublicHint(leakAlert);
        return true;
    }

    /// <summary>
    /// 执行隐藏破坏者的真实物理破坏动作（5 种手段）：
    /// - 严格权限硬校验：普通市民（HiddenMotive == None）幻觉填出时静默忽略；
    /// - 严格冷却 >= 2.0h；ParanoidDenier 灾爆觉醒后禁止继续破坏；
    /// - sabotage_progress 仅作用于当前进行中未完成步（倒退 10%~15%）或最终物理部署（延后 0.6~1.0h），绝不倒退已完成 100% 步骤！
    /// </summary>
    public bool ApplySabotageAction(NPCAgent actor, SabotageActionOrder order)
        => ApplySabotageAction(actor, order, out _);

    public bool ApplySabotageAction(NPCAgent actor, SabotageActionOrder order, out string rejectedReason)
    {
        rejectedReason = string.Empty;
        if (!actor.IsSaboteur) { rejectedReason = "not_saboteur"; return false; }
        if (actor.IsExposedOrExpelled) { rejectedReason = "exposed_or_expelled"; return false; }
        if (!actor.IsAlive || actor.HasEscapedRegion) { rejectedReason = "inactive_actor"; return false; }
        if (actor.ParanoidAwakenedAfterBurst) { rejectedReason = "paranoid_awakened"; return false; }
        if (order.Kind == SabotageKind.None) { rejectedReason = "kind_none"; return false; }
        if (ElapsedSimHours - actor.LastSabotageSimHour < SaboteurHelper.SabotageCooldownHours)
        {
            rejectedReason = "cooldown";
            return false;
        }

        string targetSummary = string.Empty;
        string publicTrace = string.Empty;
        float witnessRadius = 22f;
        string clearWitnessAct = string.Empty;
        string vagueWitnessAct = string.Empty;

        switch (order.Kind)
        {
            case SabotageKind.PoisonClue:
            {
                if (RemainingCountdownHours <= 0f || CrisisPlan == null || CrisisPlan.IsFullySolved)
                {
                    rejectedReason = "crisis_inactive";
                    return false;
                }
                if (actor.PoisonCluesPlanted >= SaboteurHelper.MaxPoisonCluesPerSaboteur)
                {
                    rejectedReason = "poison_limit";
                    return false;
                }
                if (actor.KnownClues.Count == 0 && !actor.LastMetNpcId.HasValue && actor.AiDecisionCount < 1)
                {
                    rejectedReason = "no_intel_yet";
                    return false;
                }

                // 若模型显式输出了包含自爆/违禁词的假线索，直接拦截拒绝；仅当留空时兜底生成安全局部误导观察
                if (!string.IsNullOrWhiteSpace(order.FakeClue) && !SaboteurHelper.IsSafeFakeClue(order.FakeClue))
                {
                    rejectedReason = "unsafe_fake_clue";
                    return false;
                }
                string fakeText = !string.IsNullOrWhiteSpace(order.FakeClue)
                    ? order.FakeClue.Trim()
                    : $"局部异象误导：城郊旧监测点读数回落，有人称只需单向断水即可自愈({GetDisasterSummary()})";
                if (!CrisisPlan.TryAddPoisonedPublicClue(fakeText, actor.Id, ElapsedSimHours))
                {
                    rejectedReason = "clue_pool_rejected";
                    return false;
                }

                actor.PoisonCluesPlanted++;
                targetSummary = $"假线索「{(fakeText.Length > 22 ? fakeText[..22] : fakeText)}」";
                publicTrace = $"🔎 公开线索：{actor.Occupation}{actor.Name} 散播了一条待核实观察「{fakeText}」";
                clearWitnessAct = $"目击 {actor.Occupation}{actor.Name} 私下刻意散播与实测不符的可疑消息";
                vagueWitnessAct = $"留意到附近一名{actor.Occupation}正急于散播未经核实的怪异说法";
                break;
            }
            case SabotageKind.SabotageProgress:
            {
                if (RemainingCountdownHours <= 0f || CrisisPlan == null || (CrisisPlan.IsFullySolved && !CrisisPlan.FinalDeploymentActive))
                {
                    rejectedReason = "crisis_inactive";
                    return false;
                }

                if (CrisisPlan.FinalDeploymentActive)
                {
                    float delay = MathF.Round(0.60f + (float)_rng.NextDouble() * 0.40f, 2);
                    float beforeRemain = MathF.Max(0f, CrisisPlan.FinalDeploymentRequiredHours - CrisisPlan.FinalDeploymentElapsedHours);
                    CrisisPlan.FinalDeploymentRequiredHours = MathF.Min(CrisisPlan.FinalDeploymentRequiredHours + delay, 8.0f);
                    float afterRemain = MathF.Max(0f, CrisisPlan.FinalDeploymentRequiredHours - CrisisPlan.FinalDeploymentElapsedHours);
                    targetSummary = $"最终部署剩余({beforeRemain:F1}h→{afterRemain:F1}h)";
                    publicTrace = $"⚠️ 异常警报：最终物理部署关键中继节点疑似遭人为干扰，部署延后 {delay:F1}h！请核查现场目击！";
                }
                else
                {
                    // 严禁倒退已完成 100%（IsSolved == true）的步骤，仅作用于当前进行中的未完成步（ProgressPercent >= 25）
                    CrisisStep? activeTarget = null;
                    for (int s = 0; s < CrisisPlan.Steps.Count; s++)
                    {
                        var st = CrisisPlan.Steps[s];
                        if (st.IsSolved || st.ProgressPercent < 25) continue;
                        if (activeTarget == null || st.ProgressPercent > activeTarget.ProgressPercent)
                            activeTarget = st;
                    }
                    if (activeTarget == null)
                    {
                        rejectedReason = "no_active_step_ge25";
                        return false;
                    }

                    int drop = _rng.Next(10, 16); // 10% ~ 15%
                    int before = activeTarget.ProgressPercent;
                    activeTarget.ProgressPercent = Math.Max(0, before - drop);
                    targetSummary = $"第{activeTarget.StepIndex}步({before}%→{activeTarget.ProgressPercent}%)";
                    publicTrace = $"⚠️ 异常警报：第{activeTarget.StepIndex}步【{activeTarget.GoalTitle}】实测数据遭人为破坏，进度倒退至 {activeTarget.ProgressPercent}%！疑似有内鬼！";
                }

                clearWitnessAct = $"亲眼见到 {actor.Occupation}{actor.Name} 在核心仪器旁动手脚，随即破局进度骤降！";
                vagueWitnessAct = $"见到一名{actor.Occupation}刚才在仪器与图纸旁鬼祟徘徊，随后进度突然倒退";
                break;
            }
            case SabotageKind.DamageTool:
            {
                NPCAgent? victim = null;
                if (order.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && tid != actor.Id)
                {
                    var cand = Agents[tid];
                    if (cand.IsAlive && !cand.HasEscapedRegion && cand.EquippedTool != null)
                    {
                        float d2 = (cand.X - actor.X) * (cand.X - actor.X) + (cand.Z - actor.Z) * (cand.Z - actor.Z);
                        if (d2 <= 18f * 18f) victim = cand;
                    }
                }
                if (victim == null)
                {
                    float bestD2 = 18f * 18f;
                    for (int i = 0; i < Agents.Count; i++)
                    {
                        var cand = Agents[i];
                        if (!cand.IsAlive || cand.HasEscapedRegion || cand.Id == actor.Id || cand.EquippedTool == null) continue;
                        float d2 = (cand.X - actor.X) * (cand.X - actor.X) + (cand.Z - actor.Z) * (cand.Z - actor.Z);
                        if (d2 <= bestD2) { bestD2 = d2; victim = cand; }
                    }
                }
                if (victim == null || victim.EquippedTool == null)
                {
                    rejectedReason = "no_victim_within_18m";
                    return false;
                }

                string toolName = victim.EquippedTool.Name;
                if (actor.HiddenMotive == SaboteurMotive.SelfishMonopoly && actor.EquippedTool == null)
                {
                    actor.EquippedTool = victim.EquippedTool;
                    victim.EquippedTool = null;
                    targetSummary = $"夺取 {victim.Name} 的【{toolName}】";
                    victim.PushMemory(ElapsedSimHours, $"[装备被盗] 我的【{toolName}】在混乱中遭身边人暗中夺走！怀疑附近活动者！", 0.95f);
                }
                else
                {
                    float dmg = 0.45f + (float)_rng.NextDouble() * 0.40f;
                    victim.EquippedTool.Durability = MathF.Max(0f, victim.EquippedTool.Durability - dmg);
                    bool destroyed = victim.EquippedTool.Durability <= 0.01f;
                    if (destroyed) victim.EquippedTool = null;
                    targetSummary = destroyed ? $"砸毁 {victim.Name} 的【{toolName}】" : $"破坏 {victim.Name} 的【{toolName}】(-{dmg * 100f:F0}%)";
                    victim.PushMemory(ElapsedSimHours, $"[装备遭暗毁] 我的【{toolName}】疑似遭人蓄意破坏{(destroyed ? "彻底报废" : "耐久骤降")}！", 0.95f);
                }

                witnessRadius = 20f;
                publicTrace = $"⚠️ 异常警报：{victim.Occupation}{victim.Name} 的关键装备【{toolName}】疑似遭人暗中破坏！";
                clearWitnessAct = $"目击 {actor.Occupation}{actor.Name} 贴近 {victim.Name} 动手脚后，其【{toolName}】立即损毁！";
                vagueWitnessAct = $"见到一名{actor.Occupation}刚才反常靠近 {victim.Name}，随后其装备就出了故障";
                break;
            }
            case SabotageKind.SabotageHelipad:
            {
                if (!Helipad.IsOperational) { rejectedReason = "helipad_not_operational"; return false; }
                float d2 = (actor.X - Helipad.X) * (actor.X - Helipad.X) + (actor.Z - Helipad.Z) * (actor.Z - Helipad.Z);
                if (d2 > 24f * 24f) { rejectedReason = "too_far_from_helipad"; return false; }

                float fuelDrop = MathF.Round(20f + (float)_rng.NextDouble() * 10f, 0);
                float prevFuel = Helipad.FuelPercent;
                bool prevInsp = Helipad.IsInspected;
                Helipad.FuelPercent = MathF.Max(5f, Helipad.FuelPercent - fuelDrop);
                if (prevInsp)
                    Helipad.IsInspected = false;
                if (Helipad.State is EvacAircraftState.ReadyBoarding or EvacAircraftState.WarmingUp)
                {
                    Helipad.State = EvacAircraftState.StandbyRefueling;
                    Helipad.WarmupElapsedHours = 0f;
                }

                witnessRadius = 28f;
                targetSummary = $"停机坪油量{prevFuel:F0}%→{Helipad.FuelPercent:F0}%{(prevInsp ? "·检修被撤" : "")}";
                publicTrace = $"⚠️ 停机坪警报：应急直升机油量异常骤降至 {Helipad.FuelPercent:F0}%{(prevInsp ? "且检修状态遭破坏" : "")}，疑似人为渗漏破坏！";
                clearWitnessAct = $"亲眼目击 {actor.Occupation}{actor.Name} 在停机坪油泵与旋翼旁暗中做手脚，油量瞬间暴跌！";
                vagueWitnessAct = $"看到一名{actor.Occupation}刚才独自鬼祟离开停机坪油泵，随即油表骤降";
                TelemetryLogger?.LogHelipad(
                    ElapsedSimHours, RemainingCountdownHours, "sabotaged", actor.Id, $"{actor.Occupation}{actor.Name}",
                    Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, targetSummary);
                break;
            }
            case SabotageKind.IgniteDistraction:
            {
                if (actor.InSafeZone || actor.Z <= Layout.SafeZoneZ) { rejectedReason = "in_safe_zone"; return false; }
                Grid.IgniteSpot(actor.X, actor.Z, radiusCells: 1, peakIntensity: 0.78f, minFuel: 0.65f);
                witnessRadius = 24f;
                targetSummary = $"坐标({actor.X:F0},{actor.Z:F0})纵火";
                publicTrace = $"🔥 突发火情：城区({actor.X:F0},{actor.Z:F0})突现不明人工起火点，周边人员被迫避险灭火！";
                clearWitnessAct = $"亲眼目击 {actor.Occupation}{actor.Name} 在起火点旁纵火后迅速撤离！";
                vagueWitnessAct = $"看到一名{actor.Occupation}在不明起火点附近异常徘徊，随后窜起浓烟";
                break;
            }
            default:
                rejectedReason = "unsupported_kind";
                return false;
        }

        // 目击结算（22~28m 半径内无他人则完美隐身 Witnessed = false；近距 <=10m 或已被目击过直指姓名，远距保留模糊职业证词以维持合理悬疑）
        int witnessCount = 0;
        float wr2 = witnessRadius * witnessRadius;
        for (int i = 0; i < Agents.Count; i++)
        {
            var w = Agents[i];
            if (!w.IsAlive || w.HasEscapedRegion || w.Id == actor.Id) continue;
            float dx = w.X - actor.X;
            float dz = w.Z - actor.Z;
            float d2 = dx * dx + dz * dz;
            bool isSpecialWatch = order.Kind == SabotageKind.IgniteDistraction
                && (w.Role == AgentRole.Police || w.Occupation.Contains("消防", StringComparison.Ordinal))
                && d2 <= (witnessRadius + 14f) * (witnessRadius + 14f);
            if (d2 > wr2 && !isSpecialWatch) continue;

            witnessCount++;
            bool clearSight = d2 <= 10f * 10f || actor.SabotageActionsWitnessed >= 1 || order.Kind == SabotageKind.SabotageHelipad;
            string note = clearSight ? $"[异常目击] {clearWitnessAct}" : $"[模糊目击] {vagueWitnessAct}";
            w.PushMemory(ElapsedSimHours, note, clearSight ? 0.95f : 0.84f);
            if (clearSight)
                NotifyPovArcEvent(w.Id, Narrative.ArcEventKind.WitnessSabotage, $"目击{actor.Name}破坏", actor.Id, actor.Name, Narrative.PovBondKind.Rival, 3);
        }

        bool witnessed = witnessCount > 0;
        actor.LastSabotageSimHour = ElapsedSimHours;
        actor.SabotageActionsExecuted++;
        if (witnessed) actor.SabotageActionsWitnessed++;

        string motiveLabel = SaboteurHelper.GetMotiveLabel(actor.HiddenMotive);
        string kindLabel = SaboteurHelper.GetKindLabel(order.Kind);
        SabotageHistory.Add(new SabotageEventRecord(
            ElapsedSimHours,
            actor.Id,
            $"{actor.Occupation}{actor.Name}",
            order.Kind,
            targetSummary,
            publicTrace,
            witnessed,
            witnessCount));

        actor.PushMemory(ElapsedSimHours, $"[暗中行动] 已执行{kindLabel}({targetSummary})，{(witnessed ? $"现场有{witnessCount}人可能察觉" : "无人目击完美隐身")}", 0.90f);

        if (order.Kind != SabotageKind.PoisonClue)
        {
            PushSabotagePublicHint(publicTrace);
            RecordTimelineStep("暗流异常", publicTrace);
            PushWorldFeedEvent(WorldFeedKind.Conflict, "skull_danger", publicTrace, -1, actor.X, actor.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, publicTrace, actor.X, actor.Z));
        }

        TelemetryLogger?.LogSabotage(
            ElapsedSimHours, RemainingCountdownHours, actor.Id, $"{actor.Occupation}{actor.Name}",
            motiveLabel, order.Kind.ToString(), targetSummary, witnessed, witnessCount, order.Reason);
        return true;
    }

    /// <summary>
    /// 社区公开质询与公决驱逐：
    /// - 正式 KOL（追随者 >= 2）折算 2 票，普通市民折算 1 票；
    /// - 严防内奸混成 KOL 一票独裁乱踢专家：必须总票数 >= 3 且至少有 2 位不同存活市民参与指控才触发驱逐！
    /// - 驱逐生效瞬间执行物理清场：逐出 KOL 阵营/卸任、逐出地堡与停机坪机舱至地面、没收工具、证伪假线索并永久禁入地堡与停机坪。
    /// </summary>
    public bool ApplyPublicAccusation(NPCAgent accuser, int targetNpcId, string? reason)
    {
        if (!accuser.IsAlive || accuser.HasEscapedRegion || accuser.IsExposedOrExpelled) return false;
        if (targetNpcId < 0 || targetNpcId >= Agents.Count || targetNpcId == accuser.Id) return false;
        var target = Agents[targetNpcId];
        if (!target.IsAlive || target.HasEscapedRegion || target.IsExposedOrExpelled) return false;

        if (ElapsedSimHours - accuser.LastAccuseSimHour < SaboteurHelper.AccuseCooldownHours)
            return false;
        if (!target.AccusedByNpcIds.Add(accuser.Id))
            return false;

        accuser.LastAccuseSimHour = ElapsedSimHours;
        int voteWeight = (accuser.IsKol && accuser.FollowerCount >= 2)
            ? SaboteurHelper.KolAccuseVoteWeight
            : 1;
        target.AccuseVoteWeightsByNpc[accuser.Id] = voteWeight;

        int totalVotes = 0;
        int aliveAccusers = 0;
        foreach (var kv in target.AccuseVoteWeightsByNpc)
        {
            if (kv.Key >= 0 && kv.Key < Agents.Count && Agents[kv.Key].IsAlive)
            {
                totalVotes += kv.Value;
                aliveAccusers++;
            }
        }
        target.SuspicionScore = totalVotes;

        string cleanReason = string.IsNullOrWhiteSpace(reason) ? "行迹异常疑似蓄意破坏" : reason.Trim();
        if (cleanReason.Length > 28) cleanReason = cleanReason[..28];

        bool shouldExpel = totalVotes >= SaboteurHelper.ExpulsionVoteThreshold && aliveAccusers >= 2;
        bool wasRealSaboteur = target.IsSaboteur;

        string accuseMsg = $"⚠️ 公开质询：{accuser.Occupation}{accuser.Name}{(voteWeight >= 2 ? "[KOL·2票]" : "")} 质疑 {target.Occupation}{target.Name}：「{cleanReason}」（累计 {totalVotes}/{SaboteurHelper.ExpulsionVoteThreshold} 票）";
        PushWorldFeedEvent(WorldFeedKind.Conflict, "angry_fight", accuseMsg, accuser.Id, target.X, target.Z);
        target.PushMemory(ElapsedSimHours, $"[遭公开质询] {accuser.Occupation}{accuser.Name} 质疑我：「{cleanReason}」（{totalVotes}票）", 0.94f);
        NotifyPovArcEvent(target.Id, Narrative.ArcEventKind.BeAccused, $"遭{accuser.Name}公开质疑", accuser.Id, accuser.Name, Narrative.PovBondKind.Rival, 2);

        AccusationHistory.Add(new AccusationRecord(
            ElapsedSimHours,
            accuser.Id,
            $"{accuser.Occupation}{accuser.Name}",
            target.Id,
            $"{target.Occupation}{target.Name}",
            cleanReason,
            totalVotes,
            shouldExpel,
            wasRealSaboteur));

        TelemetryLogger?.LogAccusation(
            ElapsedSimHours, RemainingCountdownHours, accuser.Id, $"{accuser.Occupation}{accuser.Name}",
            target.Id, $"{target.Occupation}{target.Name}", voteWeight, totalVotes, wasRealSaboteur, cleanReason);

        if (shouldExpel)
            ExecuteCommunityExpulsion(target, accuser, totalVotes);

        return true;
    }

    private void ExecuteCommunityExpulsion(NPCAgent target, NPCAgent leadAccuser, int totalVotes)
    {
        target.IsExposedOrExpelled = true;
        if (!target.IsSaboteur)
            NotifyPovArcEvent(target.Id, Narrative.ArcEventKind.ExpelledWrongly, $"遭{leadAccuser.Name}误判逐出", leadAccuser.Id, leadAccuser.Name, Narrative.PovBondKind.Rival, 4);

        // 1. 逐出 KOL 阵营；若本人是 KOL 则强制卸任解散阵营
        if (target.IsKol)
        {
            target.IsKol = false;
            target.FollowerCount = 0;
            target.AlliedKolId = null;
            for (int i = 0; i < Agents.Count; i++)
            {
                if (Agents[i].FollowingKolId == target.Id)
                    Agents[i].FollowingKolId = null;
                if (Agents[i].AlliedKolId == target.Id)
                    Agents[i].AlliedKolId = null;
            }
        }
        else if (target.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count)
        {
            Agents[kid].FollowerCount = Math.Max(0, Agents[kid].FollowerCount - 1);
            target.FollowingKolId = null;
        }

        // 2. 物理清出防空洞/地堡至地面
        float halfBound = Config.MapSizeMeters * 0.5f - 4f;
        bool removedFromShelter = false;
        if (target.ShelteredInId is int shId && shId >= 0 && shId < BuiltShelters.Count)
        {
            var sh = BuiltShelters[shId];
            sh.OccupantCount = Math.Max(0, sh.OccupantCount - 1);
            target.ShelteredInId = null;
            target.X = Math.Clamp(sh.X + 6f, -halfBound, halfBound);
            target.Z = Math.Clamp(sh.Z + 6f, -halfBound, halfBound);
            removedFromShelter = true;
        }

        // 3. 物理清出停机坪直升机机舱至地面
        bool removedFromHelipad = false;
        if (target.IsBoardedEvacAircraft || Helipad.BoardedNpcIds.Contains(target.Id))
        {
            Helipad.BoardedNpcIds.Remove(target.Id);
            target.IsBoardedEvacAircraft = false;
            target.X = Math.Clamp(Helipad.X + 8f, -halfBound, halfBound);
            target.Z = Math.Clamp(Helipad.Z + 8f, -halfBound, halfBound);
            removedFromHelipad = true;
            TelemetryLogger?.LogHelipad(
                ElapsedSimHours, RemainingCountdownHours, "disembark", target.Id, $"{target.Occupation}{target.Name}",
                Helipad.FuelPercent, Helipad.IsInspected, Helipad.State, Helipad.BoardedNpcIds.Count, Helipad.DepartedNpcIds.Count, "社区公决驱逐清舱");
        }

        // 4. 没收自制工具（若主导指控者空手则转交公用）
        bool toolConfiscated = false;
        if (target.EquippedTool != null)
        {
            if (leadAccuser.IsAlive && leadAccuser.EquippedTool == null)
                leadAccuser.EquippedTool = target.EquippedTool;
            target.EquippedTool = null;
            toolConfiscated = true;
        }

        // 5. 证伪该人此前投放的全部假线索
        int cluesDiscredited = CrisisPlan?.DiscreditPoisonedCluesByAuthor(target.Id) ?? 0;

        string clearTag = (removedFromShelter ? "·清出地堡" : "") + (removedFromHelipad ? "·清出机舱" : "") + (toolConfiscated ? "·没收工具" : "") + (cluesDiscredited > 0 ? $"·证伪{cluesDiscredited}条线索" : "");
        string expelMsg = $"🚫 社区公决驱逐：{target.Occupation}{target.Name} 获 {totalVotes} 票指控被驱逐出社区（禁入地堡与停机坪{clearTag}）！";
        RecordTimelineStep("公决驱逐", expelMsg);
        PushSabotagePublicHint(expelMsg);
        PushWorldFeedEvent(WorldFeedKind.Conflict, "skull_danger", expelMsg, target.Id, target.X, target.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, expelMsg, target.X, target.Z));
        target.PushMemory(ElapsedSimHours, "[被社区驱逐] 遭多人公决驱逐，失去地堡与停机坪资格及工具，只能独自求生。", 1.0f);

        TelemetryLogger?.LogExpulsion(
            ElapsedSimHours, RemainingCountdownHours, target.Id, $"{target.Occupation}{target.Name}",
            target.IsSaboteur, SaboteurHelper.GetMotiveLabel(target.HiddenMotive), totalVotes,
            removedFromShelter, removedFromHelipad, toolConfiscated, cluesDiscredited);
    }

    /// <summary>
    /// 终局专用：生成「🕵️ 暗流真相揭晓」完整复盘文本行（包含内奸身份/动机/破坏链/结局与误冤枉记录）
    /// </summary>
    public List<string> BuildSaboteurEndgameRevealLines()
    {
        var lines = new List<string>(16);
        var saboteurs = Agents.Where(a => a.IsSaboteur).ToList();
        var innocentsExpelled = Agents.Where(a => !a.IsSaboteur && a.IsExposedOrExpelled).ToList();

        if (Config.SaboteurMode == SaboteurMode.Off && saboteurs.Count == 0 && AccusationHistory.Count == 0)
            return lines;

        if (saboteurs.Count == 0)
        {
            lines.Add("本局未激活隐藏破坏者。");
        }
        else
        {
            for (int i = 0; i < saboteurs.Count; i++)
            {
                var s = saboteurs[i];
                string outcome = s.HasEscapedRegion
                    ? "🚁 乘机脱身"
                    : (s.IsAlive ? "存活至终局" : $"☠️ 遇难({SurvivalReport.GetAgentDeathCauseLabel(s)})");
                string expTag = s.IsExposedOrExpelled ? "已被公决驱逐" : "全程未暴露";
                string awakeTag = s.ParanoidAwakenedAfterBurst ? " · 灾爆后目睹实灾觉醒停手" : string.Empty;
                lines.Add($"  • 真凶 {s.Occupation}{s.Name}【{SaboteurHelper.GetMotiveLabel(s.HiddenMotive)}】：破坏 {s.SabotageActionsExecuted} 次(目击{s.SabotageActionsWitnessed}次) · {expTag}{awakeTag} · 结局：{outcome}");
            }
        }

        if (innocentsExpelled.Count > 0)
        {
            string names = string.Join("、", innocentsExpelled.Select(a => $"{a.Occupation}{a.Name}"));
            lines.Add($"  ⚠️ 误判冤枉记录：共 {innocentsExpelled.Count} 位清白市民遭误驱逐（{names}）！");
        }

        if (SabotageHistory.Count > 0)
        {
            lines.Add($"  — 暗流破坏事件链（共 {SabotageHistory.Count} 起）—");
            for (int i = 0; i < Math.Min(8, SabotageHistory.Count); i++)
            {
                var ev = SabotageHistory[i];
                string wit = ev.Witnessed ? $"被{ev.WitnessCount}人目击" : "无人目击(完美隐身)";
                lines.Add($"    [{ev.SimHour:F1}h] {ev.ActorName} 执行「{SaboteurHelper.GetKindLabel(ev.Kind)}」({ev.TargetSummary}) · {wit}");
            }
        }

        if (AccusationHistory.Count > 0)
        {
            lines.Add($"  — 社区质询与公决记录（共 {AccusationHistory.Count} 次）—");
            for (int i = 0; i < Math.Min(6, AccusationHistory.Count); i++)
            {
                var ac = AccusationHistory[i];
                string tag = ac.Expelled
                    ? (ac.TargetWasRealSaboteur ? "🎯驱逐真凶" : "❌误逐好人")
                    : $"累计{ac.SupportVotes}票";
                lines.Add($"    [{ac.SimHour:F1}h] {ac.AccuserName} 质询 {ac.TargetName}「{ac.Reason}」({tag})");
            }
        }

        return lines;
    }
}
