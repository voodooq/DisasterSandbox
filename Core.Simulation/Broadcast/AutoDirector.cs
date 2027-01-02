using Core.Simulation.Agents;

namespace Core.Simulation.Broadcast;

public enum DirectorShotKind : byte
{
    OverviewBreath = 0, // 全景呼吸镜头（305m~338m，默认 322m）
    HelipadFocus = 1,   // 停机坪中景（115m~145m，默认 132m）
    NpcFollowMid = 2,   // 活跃人物中景跟拍（115m~145m，默认 122m）
    NpcCloseup = 3,     // 高光事件/破坏/质询/发言特写（95m~105m，默认 100m）
    KaijuFocus = 4,     // 怪兽专属镜头（165m~190m，26° FOV 下 50m 巨兽占屏 57%~66%）
    OnsetCinematic = 5, // 全灾种统一登场/满破拦截强锁运镜（S 级优先级）
    HeliTakeoff = 6,    // 直升机起飞离场追踪镜头（城市上空从近到远宏景拉升）
    TorchRelay = 7      // 薪火移交专属镜头（1.2s 定格前任阵亡点 + 2.3s 推向新继承者）
}

public enum ViewerCameraVoteTopic : byte
{
    Helipad = 7,   // 口令 7：看停机坪
    Leader = 8,    // 口令 8：看领袖
    Suspect = 9    // 口令 9：看焦点嫌疑人
}

public sealed record DirectorShotCommand(
    DirectorShotKind Kind,
    int TargetNpcId,
    float TargetX,
    float TargetZ,
    float ZoomDistanceMeters,
    float PitchRad,
    float HoldDurationSec,
    string ReasonLabel,
    float OrbitSpeedRadPerSec = 0f,
    float EndZoomDistanceMeters = 0f,
    float EndPitchRad = 0f);

/// <summary>
/// P2 26° 长焦自动导播状态机（严格引用 MiniatureBattlefieldConfig 单一数据源）：
/// - 标尺：特写 95–105m、中景 115–145m、全景 305–338m；
/// - 防鬼畜：非紧急镜头最短停留 10s，同一 NPC 45s 内不重复锁定，主播手动拖拽退让 25s；
/// - 民意切镜投票（7/8/9）：30s 窗口去重（每观众 ID 仅计 1 票），严禁与 P0 打赏/S 级灾爆抢镜。
/// </summary>
public sealed class AutoDirector
{
    public const float MinNonUrgentHoldSec = 10.0f;
    public const float SameNpcCooldownSec = 45.0f;
    public const float HelipadCooldownSec = 42.0f;
    public const float ManualYieldDurationSec = 25.0f;
    public const float OverviewIntervalSec = 60.0f;
    public const float VoteWindowSec = 30.0f;
    public const int VoteThreshold = 3;
    public const float PovBoardingHoldSec = 4.0f;
    public const float HelipadBriefCutawaySec = 4.0f;
    public const float HelipadAmbientCheckIntervalSec = 40.0f;
    public const float AntiStallTimeoutSec = 12.0f;
    public const float AntiStallDisplacementMeters = 0.5f;
    public const float AntiStallCooldownSec = 20.0f;

    private readonly Dictionary<int, float> _npcLastFocusedSec = new();
    private readonly Dictionary<int, float> _antiStallCooldownUntilSec = new();
    private readonly Dictionary<string, (ViewerCameraVoteTopic Topic, float TimeSec)> _viewerVotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _narrativeFocusWeights = new();
    private readonly DirectorFocusScheduler _focusScheduler = new();

    public DirectorFocusScheduler FocusScheduler => _focusScheduler;

    private float _clockSec;
    private float _manualYieldUntilSec = -99f;
    private float _lastOverviewSec = -20f;
    private float _lastHelipadFocusSec = -99f;
    private bool _pendingPostOnsetNpcFocus;
    private float _shotElapsedSec;
    private float _shotPlannedHoldSec = 12f;
    private bool _currentShotUsesExactHold;
    private DirectorShotCommand? _currentShot;
    private float _relayDeathX;
    private float _relayDeathZ;
    private int _relayHeirNpcId = -1;

    // POV 主角登机让镜与机坪关键节点短暂回切状态（绝不永久修改 POV_ARCHETYPE，Reset 完整清零）
    private int _povBoardedNpcId = -1;
    private bool _povBoardedYieldActive;
    private bool _povBoardedBannerPending;
    private int _lastObservedBoardedCount;
    private bool _povBoardedLaunchCutawayDone;
    private bool _povSpeechCutawayPending;
    private float _lastHelipadCheckClockSec = -99f;
    private bool _currentShotIsBriefHelipadCutaway;

    // 通用防静止切镜兜底状态（>12s 位移 <0.5m 且无新发言/危机推进时自动切走）
    private int _lastTrackedNpcId = -1;
    private float _lastTrackedX;
    private float _lastTrackedZ;
    private float _stallAccumSec;
    private int _lastObservedCrisisSteps;

    public bool IsPovBoardedYielded => _povBoardedYieldActive;
    public bool IsPovBoardedHoldActive => _povBoardedNpcId >= 0 && !_povBoardedYieldActive;
    public int LastStallCoordinatedNpcId { get; private set; } = -1;

    public bool ConsumePovBoardedYieldNotice()
    {
        if (!_povBoardedBannerPending) return false;
        _povBoardedBannerPending = false;
        return true;
    }

    /// <summary>
    /// 通知导播某位 NPC 发表了新台词（重置防静止计时；若为已登机让镜的 POV 主角则排队一次 4s 机坪回切）。
    /// </summary>
    public void NotifyNpcSpoke(int npcId)
    {
        if (npcId < 0) return;
        if (npcId == _lastTrackedNpcId)
            _stallAccumSec = 0f;
        if (_povBoardedYieldActive && npcId == _povBoardedNpcId)
            _povSpeechCutawayPending = true;
    }

    /// <summary>
    /// POV 主角跟拍锁定模式（开启 POV 时默认开启，可按 F4 或 UI 随时切换为自由导播）
    /// </summary>
    public bool PovFollowMode { get; set; }
    public float TorchRelayElapsedSec => _currentShot?.Kind == DirectorShotKind.TorchRelay ? _shotElapsedSec : 0f;
    public (float X, float Z) TorchRelayDeathPoint => (_relayDeathX, _relayDeathZ);
    public int TorchRelayHeirNpcId => _relayHeirNpcId;

    public DirectorShotCommand? CurrentShot => _currentShot;
    public bool IsYieldedToManual => _clockSec < _manualYieldUntilSec;
    public float ManualYieldRemainingSec => MathF.Max(0f, _manualYieldUntilSec - _clockSec);
    public float ShotRemainingSec => _currentShot == null ? 0f : MathF.Max(0f, _shotPlannedHoldSec - _shotElapsedSec);
    public float ShotProgressRatio => _currentShot == null || _shotPlannedHoldSec <= 0.01f
        ? 0f
        : Math.Clamp(_shotElapsedSec / _shotPlannedHoldSec, 0f, 1f);

    public void Reset()
    {
        _npcLastFocusedSec.Clear();
        _antiStallCooldownUntilSec.Clear();
        _viewerVotes.Clear();
        _narrativeFocusWeights.Clear();
        _focusScheduler.Reset();
        _clockSec = 0f;
        _manualYieldUntilSec = -99f;
        _lastOverviewSec = -20f;
        _lastHelipadFocusSec = -99f;
        _pendingPostOnsetNpcFocus = false;
        _relayHeirNpcId = -1;
        _shotElapsedSec = 0f;
        _shotPlannedHoldSec = 12f;
        _currentShotUsesExactHold = false;
        _currentShot = null;
        _povBoardedNpcId = -1;
        _povBoardedYieldActive = false;
        _povBoardedBannerPending = false;
        _lastObservedBoardedCount = 0;
        _povBoardedLaunchCutawayDone = false;
        _povSpeechCutawayPending = false;
        _lastHelipadCheckClockSec = -99f;
        _currentShotIsBriefHelipadCutaway = false;
        _lastTrackedNpcId = -1;
        _lastTrackedX = 0f;
        _lastTrackedZ = 0f;
        _stallAccumSec = 0f;
        _lastObservedCrisisSteps = 0;
        LastStallCoordinatedNpcId = -1;
    }

    /// <summary>
    /// 接收只读 NarrativeDirector 产出的 3~5 名动态焦点主角池权重，仅引导镜头选人（绝不改动调度公平性或物理数值）
    /// </summary>
    public void UpdateNarrativeFocusPool(IReadOnlyDictionary<int, int>? npcWeights)
    {
        _narrativeFocusWeights.Clear();
        if (npcWeights == null || npcWeights.Count == 0) return;
        foreach (var kv in npcWeights)
            if (kv.Key >= 0 && kv.Value > 0)
                _narrativeFocusWeights[kv.Key] = kv.Value;
    }

    public void NotifyManualPanStarted()
    {
        _manualYieldUntilSec = _clockSec + ManualYieldDurationSec;
        _focusScheduler.NotifyManualPanStarted();
    }

    /// <summary>
    /// 立即解除手动接管退让，让自动导播在下一帧恢复平滑切镜
    /// </summary>
    public void ResumeImmediately()
    {
        _manualYieldUntilSec = -99f;
        _focusScheduler.ResumeImmediately();
        _shotElapsedSec = MathF.Max(_shotElapsedSec, _shotPlannedHoldSec);
    }

    /// <summary>
    /// 登记观众切镜投票（7=停机坪 / 8=领袖 / 9=嫌疑人），30s 窗口内每个观众 ID 严格去重仅计 1 票
    /// </summary>
    public bool RecordViewerCameraVote(string viewerId, ViewerCameraVoteTopic topic)
    {
        if (string.IsNullOrWhiteSpace(viewerId)) return false;
        PruneExpiredVotes();
        _viewerVotes[viewerId.Trim()] = (topic, _clockSec);
        return true;
    }

    public int GetVoteCount(ViewerCameraVoteTopic topic)
    {
        PruneExpiredVotes();
        int count = 0;
        foreach (var kv in _viewerVotes.Values)
            if (kv.Topic == topic) count++;
        return count;
    }

    /// <summary>
    /// 响应 S 级灾爆/起飞/终局 或 A 级破坏/驱逐/打赏互动，强制切入高光镜头
    /// </summary>
    public bool TriggerPriorityEventShot(BroadcastEvent evt)
    {
        if (IsYieldedToManual) return false;
        bool isCataclysm = evt.Tier == BroadcastEventTier.S_Cataclysm;
        bool isSaboteurP0 = IsSaboteurExposureCategory(evt.CategoryKey);
        bool isFinalStepP0 = IsCrisisFinalStepCategory(evt.CategoryKey);
        if (!isCataclysm && evt.Tier != BroadcastEventTier.A_Drama && !isSaboteurP0 && !isFinalStepP0) return false;

        bool isKaijuEvent = evt.CategoryKey.StartsWith("kaiju_", StringComparison.OrdinalIgnoreCase);
        var cmd = isKaijuEvent
            ? new DirectorShotCommand(
                DirectorShotKind.KaijuFocus,
                -1,
                evt.WorldX,
                evt.WorldZ,
                MiniatureBattlefieldConfig.KaijuZoomDefaultMeters,
                0.56f,
                HoldDurationSec: 11.5f,
                ReasonLabel: "巨兽入侵高光",
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: MiniatureBattlefieldConfig.KaijuZoomMinMeters + 4f)
            : isCataclysm
                ? new DirectorShotCommand(
                    DirectorShotKind.OverviewBreath,
                    evt.PrimaryNpcId,
                    evt.WorldX,
                    evt.WorldZ,
                    336.0f,
                    MiniatureBattlefieldConfig.CameraPitchOverview,
                    HoldDurationSec: 9.0f,
                    ReasonLabel: evt.FormattedHeadline,
                    OrbitSpeedRadPerSec: 0f,
                    EndZoomDistanceMeters: 298.0f)
                : new DirectorShotCommand(
                    DirectorShotKind.NpcCloseup,
                    evt.PrimaryNpcId,
                    evt.WorldX,
                    evt.WorldZ,
                    MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters,
                    MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                    HoldDurationSec: 10.5f,
                    ReasonLabel: "高光特写",
                    OrbitSpeedRadPerSec: 0f,
                    EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
                    EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);

        // AutoDirector 2.0：灾变爆发/怪兽/内奸曝光/终局最后一步升级 P0_Emergency；通过四级调度器防抽搐保护
        bool isPovEvt = evt.CategoryKey.StartsWith("pov_", StringComparison.OrdinalIgnoreCase);
        var reqPrio = (isCataclysm || isKaijuEvent || isSaboteurP0 || isFinalStepP0)
            ? DirectorFocusPriority.P0_Emergency
            : DirectorFocusPriority.P1_Highlight;
        string targetKey = evt.PrimaryNpcId >= 0 ? $"npc:{evt.PrimaryNpcId}" : $"evt:{evt.CategoryKey}";
        var focusReq = new DirectorFocusRequest(
            reqPrio,
            targetKey,
            evt.PrimaryNpcId,
            evt.WorldX,
            evt.WorldZ,
            cmd.HoldDurationSec,
            cmd.ReasonLabel,
            IsPovProtagonist: isPovEvt,
            ShotKind: cmd.Kind,
            ZoomMeters: cmd.ZoomDistanceMeters,
            EndZoomMeters: cmd.EndZoomDistanceMeters,
            PitchRad: cmd.PitchRad,
            EndPitchRad: cmd.EndPitchRad);

        // 若调度器因保护窗/P0不互打断/冷却暂缓，则入队等待而不强制抽搐切镜
        if (!_focusScheduler.Submit(focusReq, out bool switchedNow) || !switchedNow)
            return false;

        ApplyShot(cmd, syncScheduler: false);
        return true;
    }

    public static bool IsSaboteurExposureCategory(string? categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey)) return false;
        string k = categoryKey.Trim();
        return k.Equals("sabotage_drama", StringComparison.OrdinalIgnoreCase)
            || k.Equals("sabotage", StringComparison.OrdinalIgnoreCase)
            || k.Equals("saboteur_exposed", StringComparison.OrdinalIgnoreCase)
            || k.Equals("accusation", StringComparison.OrdinalIgnoreCase)
            || k.Equals("expulsion", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("sabotage_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("accusation_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("expulsion_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCrisisFinalStepCategory(string? categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey)) return false;
        string k = categoryKey.Trim();
        return k.Equals("crisis_final_step", StringComparison.OrdinalIgnoreCase)
            || k.Equals("crisis_solved", StringComparison.OrdinalIgnoreCase)
            || k.Equals("final_step", StringComparison.OrdinalIgnoreCase)
            || k.Equals("milestone_final", StringComparison.OrdinalIgnoreCase)
            || k.Contains("final_step", StringComparison.OrdinalIgnoreCase)
            || k.Contains("crisis_final", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 响应跨代实体遗物唤醒：向调度器提交 5.0s P1_Highlight 近景特写（严格遵守 4.5s 保护窗与 25s 人工拖拽让权）。
    /// </summary>
    public bool TriggerRelicAwakeningShot(RelicAwakeningBanner banner)
    {
        if (banner == null || IsYieldedToManual) return false;
        float holdSec = banner.DisplayDurationSec > 0.5f ? banner.DisplayDurationSec : 5.0f;
        var req = new DirectorFocusRequest(
            DirectorFocusPriority.P1_Highlight,
            $"relic:{banner.RelicId}",
            banner.DiscovererNpcId,
            banner.WorldX,
            banner.WorldZ,
            holdSec,
            $"第{banner.SourceGeneration}代遗物唤醒",
            IsPovProtagonist: false,
            ShotKind: DirectorShotKind.NpcCloseup,
            ZoomMeters: MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters,
            EndZoomMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
            PitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchStart,
            EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);

        if (!_focusScheduler.Submit(req, out bool switchedNow) || !switchedNow)
            return false;

        var cmd = new DirectorShotCommand(
            DirectorShotKind.NpcCloseup,
            banner.DiscovererNpcId,
            banner.WorldX,
            banner.WorldZ,
            MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters,
            MiniatureBattlefieldConfig.SoloPortraitPitchStart,
            HoldDurationSec: holdSec,
            ReasonLabel: $"第{banner.SourceGeneration}代遗物唤醒",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
            EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
        ApplyShot(cmd, syncScheduler: false);
        return true;
    }

    /// <summary>
    /// 触发 3.5s 专属「薪火移交」镜头：前 1.2s 定格前任阵亡点，后 2.3s 平滑推进至新继承者
    /// </summary>
    public bool TriggerTorchRelayShot(float prevX, float prevZ, int heirNpcId, float heirX, float heirZ)
    {
        _relayDeathX = prevX;
        _relayDeathZ = prevZ;
        _relayHeirNpcId = heirNpcId;
        var cmd = new DirectorShotCommand(
            DirectorShotKind.TorchRelay,
            heirNpcId,
            heirX,
            heirZ,
            ZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters + 16f,
            PitchRad: 0.62f,
            HoldDurationSec: 3.5f,
            ReasonLabel: "薪火移交",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
            EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
        ApplyShot(cmd);
        return true;
    }

    public bool TogglePovFollowMode()
    {
        PovFollowMode = !PovFollowMode;
        if (PovFollowMode)
            _shotElapsedSec = MathF.Max(_shotElapsedSec, _shotPlannedHoldSec);
        return PovFollowMode;
    }

    /// <summary>
    /// 响应观众免费 #看 弹幕的低优先级聚焦请求（P3_Ambient，绝不抢占 P0/P1/P2 或人工接管窗，严格遵循 15s 同目标冷却）。
    /// </summary>
    public bool RequestViewerLowPriorityFocus(int npcId, string npcName, float x, float z)
    {
        if (npcId < 0 || IsYieldedToManual) return false;
        var req = new DirectorFocusRequest(
            DirectorFocusPriority.P3_Ambient,
            $"viewer_npc:{npcId}",
            npcId,
            x,
            z,
            DirectorFocusScheduler.P3HoldSec,
            string.IsNullOrWhiteSpace(npcName) ? $"关注市民#{npcId}" : $"观众关注·{npcName}",
            IsPovProtagonist: false,
            ShotKind: DirectorShotKind.NpcCloseup,
            ZoomMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
            EndZoomMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters * 1.06f,
            PitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchStart,
            EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
        bool accepted = _focusScheduler.Submit(req, out bool switchedNow);
        if (switchedNow)
        {
            ApplyShot(new DirectorShotCommand(
                DirectorShotKind.NpcCloseup,
                npcId,
                x,
                z,
                MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
                MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                HoldDurationSec: DirectorFocusScheduler.P3HoldSec,
                ReasonLabel: req.ReasonLabel,
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters * 1.06f,
                EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd));
        }
        return accepted;
    }

    /// <summary>
    /// 响应方案 B 剧情建筑临时高光镜头（断电全景 / 工坊锻造推近 / 雷达锁定前兆方向），结束后自动平滑回归
    /// </summary>
    public bool TriggerStoryCueShot(float x, float z, float zoomMeters, float holdDurationSec, string reasonLabel)
    {
        if (IsYieldedToManual) return false;
        var cmd = new DirectorShotCommand(
            DirectorShotKind.OverviewBreath,
            -1,
            x,
            z,
            Math.Clamp(zoomMeters, 110f, 360f),
            0.56f,
            HoldDurationSec: Math.Clamp(holdDurationSec, 2.0f, 4.0f),
            ReasonLabel: reasonLabel,
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: Math.Clamp(zoomMeters * 0.94f, 105f, 340f));
        ApplyShot(cmd);
        return true;
    }

    /// <summary>
    /// 响应直升机满员/启航起飞（S 级强锁 9.5s 跟踪飞越城市上空并由近及远拉升广角）
    /// </summary>
    public bool TriggerHeliTakeoffShot(float padX, float padZ)
    {
        var cmd = new DirectorShotCommand(
            DirectorShotKind.HeliTakeoff,
            -1,
            padX,
            padZ,
            ZoomDistanceMeters: 118.0f,
            PitchRad: 0.64f,
            HoldDurationSec: 9.5f,
            ReasonLabel: "直升机升空离城",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: 228.0f,
            EndPitchRad: 0.48f);
        ApplyShot(cmd);
        return true;
    }

    /// <summary>
    /// 响应全灾种统一登场/满破拦截演出管线（S 级强锁运镜）：
    /// - 怪兽入侵维持 165m~190m 专属标尺（确保 50m 巨兽完整入画不切头切脚）；
    /// - 其余自然/科技/复合灾难先切超广角全城全景（345m~395m）看清整体态势，
    ///   并在演出结束瞬间无缝切入撞击帧目击/受灾 NPC 特写！
    /// </summary>
    public bool TriggerOnsetCinematicShot(Disasters.DisasterOnsetPlan plan)
    {
        if (plan == null) return false;
        bool isKaiju = plan.Family == Disasters.DisasterOnsetFamily.KaijuInvasion;
        float zoom = isKaiju
            ? Math.Clamp(plan.ZoomMeters, MiniatureBattlefieldConfig.KaijuZoomMinMeters, MiniatureBattlefieldConfig.KaijuZoomMaxMeters)
            : Math.Clamp(MathF.Max(plan.ZoomMeters + 100f, 360.0f), 345.0f, 395.0f);
        float endZoom = isKaiju
            ? Math.Clamp(MathF.Max(140f, zoom * 0.90f), MiniatureBattlefieldConfig.KaijuZoomMinMeters, MiniatureBattlefieldConfig.KaijuZoomMaxMeters)
            : Math.Clamp(MathF.Max(plan.ZoomMeters, 245.0f), 220.0f, 310.0f);
        float fx = isKaiju ? plan.FocusX : plan.FocusX * 0.42f;
        float fz = isKaiju ? plan.FocusZ : plan.FocusZ * 0.42f;
        float pitch = isKaiju ? plan.PitchRad : MathF.Min(plan.PitchRad, 0.52f);
        float holdSec = isKaiju ? plan.DurationSec + 0.5f : MathF.Max(plan.DurationSec + 1.0f, 6.2f);

        _pendingPostOnsetNpcFocus = true;
        var cmd = new DirectorShotCommand(
            DirectorShotKind.OnsetCinematic,
            -1,
            fx,
            fz,
            zoom,
            pitch,
            HoldDurationSec: holdSec,
            ReasonLabel: plan.IsMitigated ? "拦截逆转·全景" : "灾变全局·广角",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: endZoom,
            EndPitchRad: MathF.Max(0.40f, pitch - 0.05f));
        ApplyShot(cmd);
        return true;
    }

    /// <summary>
    /// 每帧推进自动导播计时；仅当驻留到期且未被主播接管时选定下一镜头并返回 true
    /// </summary>
    public bool Tick(SimulationEngine engine, float dtSec, int preferredSpeakerNpcId, out DirectorShotCommand? newShot)
    {
        newShot = null;
        bool wasYielded = IsYieldedToManual;
        _clockSec += dtSec;

        if (_focusScheduler.Tick(dtSec, out var queuedFocus) && queuedFocus != null && !IsYieldedToManual)
        {
            var qCmd = new DirectorShotCommand(
                queuedFocus.ShotKind,
                queuedFocus.TargetNpcId,
                queuedFocus.WorldX,
                queuedFocus.WorldZ,
                queuedFocus.ZoomMeters > 10f ? queuedFocus.ZoomMeters : MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters,
                queuedFocus.PitchRad > 0.05f ? queuedFocus.PitchRad : MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                HoldDurationSec: queuedFocus.HoldDurationSec,
                ReasonLabel: queuedFocus.ReasonLabel,
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: queuedFocus.EndZoomMeters > 10f ? queuedFocus.EndZoomMeters : MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
                EndPitchRad: queuedFocus.EndPitchRad > 0.05f ? queuedFocus.EndPitchRad : MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
            ApplyShot(qCmd, syncScheduler: false);
            newShot = qCmd;
            return true;
        }

        if (IsYieldedToManual) return false;
        if (wasYielded)
            _shotElapsedSec = MathF.Max(_shotElapsedSec, _shotPlannedHoldSec); // 退让期一结束立刻无缝切向新镜头
        else
            _shotElapsedSec += dtSec;

        // 0.5 POV 主角登机状态机（先给 4.0s 登机特写，到期自动让镜回城内未登机活跃市民；关键节点仅短暂 4.0s 回切）
        if (TryHandlePovBoardingAndCutaways(engine, dtSec, out var povCutShot, out bool forceExitYieldNow))
        {
            newShot = povCutShot;
            return true;
        }

        // 0.8 通用防静止切镜兜底（非人工接管、非 P0 危机、非 4s 短暂机坪特写）
        bool forceAntiStallSwitch = CheckAntiStallTimeout(engine, dtSec);

        float requiredHold = _currentShotUsesExactHold
            ? _shotPlannedHoldSec
            : MathF.Max(MinNonUrgentHoldSec, _shotPlannedHoldSec);
        if (!forceExitYieldNow && !forceAntiStallSwitch && _currentShot != null && _shotElapsedSec < requiredHold)
            return false;

        // 1. 优先响应满 3 票的观众民意切镜投票（已过最短停留锁，绝不抢 S/P0 镜头；触发防静止切镜时也可优先响应民意切离）
        if (TryPickWinningVoteShot(engine, out var voteShot))
        {
            ApplyShot(voteShot!);
            newShot = voteShot;
            return true;
        }

        // 1.5 刚看完灾难广角全局演出 -> 立即直切目击/受灾 NPC 特写（跳过全景/停机坪抢镜！）
        bool forcePostOnsetNpc = _pendingPostOnsetNpcFocus;
        if (forcePostOnsetNpc)
        {
            _pendingPostOnsetNpcFocus = false;
            _lastOverviewSec = _clockSec; // 刚看过全局广角，重置 60s 全景间隔防连播两次全景
        }

        // 1.8 POV 主角锁定跟拍：已登机让镜或处于防静止冷却期时自动让权给城内群像（绝不永久关闭 POV_ARCHETYPE）
        if (PovFollowMode
            && !_povBoardedYieldActive
            && engine.Torch.IsActive
            && engine.Torch.CurrentBearerNpcId >= 0
            && engine.Torch.CurrentBearerNpcId < engine.Agents.Count)
        {
            var pov = engine.Agents[engine.Torch.CurrentBearerNpcId];
            if (pov.IsAlive && !pov.HasEscapedRegion && !pov.IsBoardedEvacAircraft && !IsOnAntiStallCooldown(pov.Id))
            {
                var povShot = new DirectorShotCommand(
                    DirectorShotKind.NpcCloseup,
                    pov.Id,
                    pov.X,
                    pov.Z,
                    MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters + 8f,
                    MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                    HoldDurationSec: 12.0f,
                    ReasonLabel: $"🔥 第{pov.TorchGeneration}代火种",
                    OrbitSpeedRadPerSec: 0f,
                    EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters + 4f,
                    EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
                ApplyShot(povShot);
                newShot = povShot;
                return true;
            }
        }

        // 2. 每隔 60s 插入 1 次 26° 长焦全景呼吸镜（305m~338m 俯瞰全城火海/雪原与车流）
        if (!forcePostOnsetNpc && !forceExitYieldNow && !forceAntiStallSwitch && (_clockSec - _lastOverviewSec) >= OverviewIntervalSec)
        {
            _lastOverviewSec = _clockSec;
            var ov = new DirectorShotCommand(
                DirectorShotKind.OverviewBreath,
                -1,
                0f,
                engine.Layout.UrbanCenterZ,
                336.0f,
                MiniatureBattlefieldConfig.CameraPitchOverview,
                HoldDurationSec: 11.0f,
                ReasonLabel: "全城沙盘全景",
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: 292.0f);
            ApplyShot(ov);
            newShot = ov;
            return true;
        }

        // 3. 若停机坪已开放且正在登机/预热，受冷却节流（42s）切至停机坪中景（POV 已登机让镜后由 4s 关键节点接管，禁止 12s 常驻抢镜）
        float crisisProg = engine.CrisisPlan?.ComputeOverallProgressRatio() ?? 0f;
        if (!forcePostOnsetNpc
            && !forceExitYieldNow
            && !forceAntiStallSwitch
            && !_povBoardedYieldActive
            && _currentShot?.Kind != DirectorShotKind.HelipadFocus
            && (_clockSec - _lastHelipadFocusSec) >= HelipadCooldownSec
            && engine.Helipad.IsOperational
            && (engine.Helipad.State is Core.Simulation.World.EvacAircraftState.WarmingUp or Core.Simulation.World.EvacAircraftState.ReadyBoarding
                || (Core.Simulation.World.EvacuationHelipad.IsWindowOpen(engine.RemainingCountdownHours, crisisProg) && engine.Helipad.BoardedNpcIds.Count > 0)))
        {
            var padShot = new DirectorShotCommand(
                DirectorShotKind.HelipadFocus,
                -1,
                engine.Helipad.X,
                engine.Helipad.Z,
                138.0f,
                MiniatureBattlefieldConfig.CameraPitchCloseup,
                HoldDurationSec: 12.0f,
                ReasonLabel: "城郊停机坪抢座",
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: 106.0f);
            ApplyShot(padShot);
            newShot = padShot;
            return true;
        }

        // 3.5 怪兽入侵活跃期：定期切入 165m~190m 怪兽专属长焦广角（完整框住 50m 巨兽头脚！）
        var km = engine.ActiveKaijuModule;
        if (!forcePostOnsetNpc && km != null && km.IsActive && _currentShot?.Kind != DirectorShotKind.KaijuFocus)
        {
            var activeKaiju = km.Kaijus.FirstOrDefault(k => !k.HasCompletedRetreat);
            if (activeKaiju != null)
            {
                var kShot = new DirectorShotCommand(
                    DirectorShotKind.KaijuFocus,
                    -1,
                    activeKaiju.X,
                    activeKaiju.Z,
                    MiniatureBattlefieldConfig.KaijuZoomDefaultMeters,
                    0.56f,
                    HoldDurationSec: 12.0f,
                    ReasonLabel: $"巨兽 · {activeKaiju.Spec.ShortTag}",
                    OrbitSpeedRadPerSec: 0f,
                    EndZoomDistanceMeters: MiniatureBattlefieldConfig.KaijuZoomMinMeters + 4f);
                ApplyShot(kShot);
                newShot = kShot;
                return true;
            }
        }

        // 4. 挑选最佳人物跟拍（避开 45s 冷却期内重复锁定同人；统一采用无眩晕电影滑轨单人特写！）
        NPCAgent? chosen = PickBestNarrativeNpc(engine, preferredSpeakerNpcId);
        if (chosen != null)
        {
            bool isWorking = chosen.VisualPose == NpcVisualPose.Working || chosen.TaskWorkAnimTimerSec > 0f;
            bool isCelebrating = chosen.VisualPose is NpcVisualPose.Cheering or NpcVisualPose.Celebrating || chosen.CelebrationAnimTimerSec > 0f;
            bool isDriving = chosen.VehicleId != null;
            bool isActing = isWorking || isCelebrating || isDriving
                || chosen.VisualPose == NpcVisualPose.Chatting
                || chosen.EquippedTool != null
                || chosen.Id == preferredSpeakerNpcId;
            bool isCloseup = isActing || chosen.SuspicionScore >= 2 || chosen.IsKol;
            float startZoom = isCloseup
                ? MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters
                : MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters + 8.0f;
            float endZoom = isCloseup
                ? MiniatureBattlefieldConfig.SoloPortraitZoomMeters
                : MiniatureBattlefieldConfig.SoloPortraitZoomMeters + 8.0f;
            string label = isCelebrating
                ? (chosen.IsGrandCelebration ? "全城大捷欢庆" : "线索突破欢呼")
                : isWorking
                    ? FormatTaskReasonLabel(chosen.ActiveTaskKind)
                    : isDriving
                        ? "驾车赴任"
                        : chosen.IsKol
                            ? "领袖特写"
                            : (chosen.SuspicionScore > 0 ? "质询特写" : (isActing ? "互动特写" : "单人特写"));
            var npcShot = new DirectorShotCommand(
                DirectorShotKind.NpcCloseup,
                chosen.Id,
                chosen.X,
                chosen.Z,
                startZoom,
                MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                HoldDurationSec: 14.0f,
                ReasonLabel: label,
                OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: endZoom,
                EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
            ApplyShot(npcShot);
            newShot = npcShot;
            return true;
        }

        // 5. 兜底全景
        var fallback = new DirectorShotCommand(
            DirectorShotKind.OverviewBreath,
            -1,
            0f,
            engine.Layout.UrbanCenterZ,
            336.0f,
            MiniatureBattlefieldConfig.CameraPitchOverview,
            HoldDurationSec: 12.0f,
            ReasonLabel: "全城巡游",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: 298.0f);
        ApplyShot(fallback);
        newShot = fallback;
        return true;
    }

    private bool IsCurrentPriorityP0() =>
        _currentShot?.Kind is DirectorShotKind.OnsetCinematic or DirectorShotKind.HeliTakeoff or DirectorShotKind.KaijuFocus
        || _focusScheduler.Current?.Priority == DirectorFocusPriority.P0_Emergency;

    private bool IsOnAntiStallCooldown(int npcId) =>
        _antiStallCooldownUntilSec.TryGetValue(npcId, out float untilSec) && _clockSec < untilSec;

    private bool TryHandlePovBoardingAndCutaways(
        SimulationEngine engine,
        float dtSec,
        out DirectorShotCommand? shot,
        out bool forceExitYieldNow)
    {
        shot = null;
        forceExitYieldNow = false;

        int bearerId = engine.Torch.IsActive ? engine.Torch.CurrentBearerNpcId : -1;
        NPCAgent? pov = (bearerId >= 0 && bearerId < engine.Agents.Count) ? engine.Agents[bearerId] : null;
        if (pov == null || !pov.IsAlive || pov.HasEscapedRegion || !pov.IsBoardedEvacAircraft)
        {
            _povBoardedNpcId = -1;
            _povBoardedYieldActive = false;
            _povBoardedBannerPending = false;
            _povBoardedLaunchCutawayDone = false;
            _povSpeechCutawayPending = false;
            return false;
        }

        int curBoarded = engine.Helipad.BoardedNpcIds.Count;
        // 首次进入已登机待飞：立即给予 4.0s 登机特写（不抢占 P0 紧急镜）
        if (_povBoardedNpcId != pov.Id)
        {
            _povBoardedNpcId = pov.Id;
            _povBoardedYieldActive = false;
            _povBoardedLaunchCutawayDone = false;
            _povSpeechCutawayPending = false;
            _lastObservedBoardedCount = curBoarded;
            _lastHelipadCheckClockSec = _clockSec;

            if (!IsCurrentPriorityP0())
            {
                shot = BuildBriefHelipadShot(engine, pov.Id, PovBoardingHoldSec, "主角登机待飞", DirectorFocusPriority.P1_Highlight);
                ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
                return true;
            }
            return false;
        }

        // 4.0s 登机特写到期 -> 自动解除常驻锁定并通知顶部播报，立即切回城内未登机活跃居民
        if (!_povBoardedYieldActive)
        {
            if (_currentShotIsBriefHelipadCutaway && _shotElapsedSec >= PovBoardingHoldSec)
            {
                _povBoardedYieldActive = true;
                _povBoardedBannerPending = true;
                _lastHelipadCheckClockSec = _clockSec;
                _lastObservedBoardedCount = curBoarded;
                _shotElapsedSec = _shotPlannedHoldSec;
                forceExitYieldNow = true;
                return false;
            }
            if (!_currentShotIsBriefHelipadCutaway && !IsCurrentPriorityP0())
            {
                shot = BuildBriefHelipadShot(engine, pov.Id, PovBoardingHoldSec, "主角登机待飞", DirectorFocusPriority.P1_Highlight);
                ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
                return true;
            }
            return false;
        }

        // 已让镜回城内后：若当前正在播放 4s 短暂回切且已到期，立刻放行回城内主线
        if (_currentShotIsBriefHelipadCutaway && _shotElapsedSec >= _shotPlannedHoldSec)
        {
            _shotElapsedSec = _shotPlannedHoldSec;
            forceExitYieldNow = true;
            return false;
        }

        // 仍在回切或正在播放 P0 紧急危机镜头时绝不抢镜
        if (_currentShotIsBriefHelipadCutaway || IsCurrentPriorityP0())
            return false;

        // 关键节点 1：机坪登机人数增加（如 4/8 -> 5/8）
        if (curBoarded > _lastObservedBoardedCount && engine.Helipad.State != Core.Simulation.World.EvacAircraftState.Departed)
        {
            _lastObservedBoardedCount = curBoarded;
            _lastHelipadCheckClockSec = _clockSec;
            shot = BuildBriefHelipadShot(engine, -1, HelipadBriefCutawaySec, "机坪登机进度", DirectorFocusPriority.P2_Progression);
            ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
            return true;
        }
        _lastObservedBoardedCount = curBoarded;

        // 关键节点 2：已登机主角发表新台词（不抢占 P0/P1 高光）
        bool isP1Active = _focusScheduler.Current?.Priority == DirectorFocusPriority.P1_Highlight && _focusScheduler.CurrentElapsedSec < _focusScheduler.CurrentPlannedHoldSec;
        if (_povSpeechCutawayPending && !isP1Active)
        {
            _povSpeechCutawayPending = false;
            _lastHelipadCheckClockSec = _clockSec;
            shot = BuildBriefHelipadShot(engine, pov.Id, HelipadBriefCutawaySec, "机坪主角发言", DirectorFocusPriority.P2_Progression);
            ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
            return true;
        }

        // 关键节点 3：倒计时进入起飞临近阶段（仅触发一次 4s 对比回切）
        if (!_povBoardedLaunchCutawayDone
            && !isP1Active
            && engine.RemainingCountdownHours <= Core.Simulation.World.EvacuationHelipad.EarlyLaunchCountdownThresholdHours
            && engine.RemainingCountdownHours > 0f
            && engine.Helipad.State != Core.Simulation.World.EvacAircraftState.Departed)
        {
            _povBoardedLaunchCutawayDone = true;
            _lastHelipadCheckClockSec = _clockSec;
            shot = BuildBriefHelipadShot(engine, -1, HelipadBriefCutawaySec, "机坪临近起飞", DirectorFocusPriority.P2_Progression);
            ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
            return true;
        }

        // 关键节点 4：间隔 >= 40s 的低优先级 P3_Ambient 巡检回切（绝不抢占城内 P0/P1/P2）
        var curPrio = _focusScheduler.Current?.Priority ?? DirectorFocusPriority.P3_Ambient;
        if ((_clockSec - _lastHelipadCheckClockSec) >= HelipadAmbientCheckIntervalSec
            && curPrio >= DirectorFocusPriority.P3_Ambient
            && engine.Helipad.State != Core.Simulation.World.EvacAircraftState.Departed)
        {
            _lastHelipadCheckClockSec = _clockSec;
            shot = BuildBriefHelipadShot(engine, -1, HelipadBriefCutawaySec, "机坪巡检回切", DirectorFocusPriority.P3_Ambient);
            ApplyShot(shot, syncScheduler: false, exactHold: true, isBriefHelipadCutaway: true);
            return true;
        }

        return false;
    }

    private static DirectorShotCommand BuildBriefHelipadShot(
        SimulationEngine engine,
        int targetNpcId,
        float durationSec,
        string reasonLabel,
        DirectorFocusPriority _) =>
        new(
            DirectorShotKind.HelipadFocus,
            targetNpcId,
            engine.Helipad.X,
            engine.Helipad.Z,
            132.0f,
            MiniatureBattlefieldConfig.CameraPitchCloseup,
            HoldDurationSec: durationSec,
            ReasonLabel: reasonLabel,
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: 112.0f);

    private bool CheckAntiStallTimeout(SimulationEngine engine, float dtSec)
    {
        if (_currentShot == null || _currentShot.TargetNpcId < 0 || _currentShot.TargetNpcId >= engine.Agents.Count)
        {
            _lastTrackedNpcId = -1;
            _stallAccumSec = 0f;
            return false;
        }
        if (_currentShotIsBriefHelipadCutaway || IsCurrentPriorityP0())
        {
            _stallAccumSec = 0f;
            return false;
        }

        int npcId = _currentShot.TargetNpcId;
        var npc = engine.Agents[npcId];
        int resolvedSteps = engine.CrisisPlan?.Steps.Count(s => s.IsSolved) ?? 0;

        if (_lastTrackedNpcId != npcId)
        {
            _lastTrackedNpcId = npcId;
            _lastTrackedX = npc.X;
            _lastTrackedZ = npc.Z;
            _stallAccumSec = 0f;
            _lastObservedCrisisSteps = resolvedSteps;
            return false;
        }

        float dx = npc.X - _lastTrackedX;
        float dz = npc.Z - _lastTrackedZ;
        float disp = MathF.Sqrt(dx * dx + dz * dz);
        bool hasProgress = resolvedSteps > _lastObservedCrisisSteps
            || npc.TaskWorkAnimTimerSec > 0f
            || npc.CelebrationAnimTimerSec > 0f
            || npc.VisualPose is NpcVisualPose.Working or NpcVisualPose.Cheering or NpcVisualPose.Celebrating;
        _lastObservedCrisisSteps = resolvedSteps;

        if (disp >= AntiStallDisplacementMeters || hasProgress)
        {
            _lastTrackedX = npc.X;
            _lastTrackedZ = npc.Z;
            _stallAccumSec = 0f;
            return false;
        }

        _stallAccumSec += MathF.Max(0f, dtSec);
        if (_stallAccumSec > AntiStallTimeoutSec)
        {
            _antiStallCooldownUntilSec[npcId] = _clockSec + AntiStallCooldownSec;
            _npcLastFocusedSec[npcId] = _clockSec;
            LastStallCoordinatedNpcId = npcId;
            _lastTrackedNpcId = -1;
            _stallAccumSec = 0f;
            _shotElapsedSec = _shotPlannedHoldSec;
            return true;
        }

        return false;
    }

    private void ApplyShot(DirectorShotCommand cmd, bool syncScheduler = true, bool exactHold = false, bool isBriefHelipadCutaway = false)
    {
        _currentShot = cmd;
        _shotElapsedSec = 0f;
        _shotPlannedHoldSec = cmd.HoldDurationSec;
        _currentShotUsesExactHold = exactHold;
        _currentShotIsBriefHelipadCutaway = isBriefHelipadCutaway;
        if (cmd.TargetNpcId >= 0)
        {
            _npcLastFocusedSec[cmd.TargetNpcId] = _clockSec;
            // 仅在真正切换到另一名目标时重置防静止计时，避免同一静止 POV 每 12s 重选时清零计时导致兜底失效
            if (!isBriefHelipadCutaway && cmd.TargetNpcId != _lastTrackedNpcId)
            {
                _lastTrackedNpcId = cmd.TargetNpcId;
                _lastTrackedX = cmd.TargetX;
                _lastTrackedZ = cmd.TargetZ;
                _stallAccumSec = 0f;
            }
        }
        else if (!isBriefHelipadCutaway)
        {
            _lastTrackedNpcId = -1;
            _stallAccumSec = 0f;
        }
        if (cmd.Kind == DirectorShotKind.HelipadFocus)
            _lastHelipadFocusSec = _clockSec;

        if (syncScheduler)
        {
            var prio = cmd.Kind switch
            {
                DirectorShotKind.OnsetCinematic or DirectorShotKind.HeliTakeoff or DirectorShotKind.KaijuFocus => DirectorFocusPriority.P0_Emergency,
                DirectorShotKind.TorchRelay or DirectorShotKind.HelipadFocus => DirectorFocusPriority.P1_Highlight,
                DirectorShotKind.OverviewBreath => DirectorFocusPriority.P3_Ambient,
                _ => DirectorFocusPriority.P2_Progression
            };
            bool isPov = cmd.ReasonLabel.Contains("火种", StringComparison.Ordinal);
            string targetKey = cmd.TargetNpcId >= 0 ? $"npc:{cmd.TargetNpcId}" : $"shot:{cmd.Kind}";
            _focusScheduler.Submit(new DirectorFocusRequest(
                prio,
                targetKey,
                cmd.TargetNpcId,
                cmd.TargetX,
                cmd.TargetZ,
                cmd.HoldDurationSec,
                cmd.ReasonLabel,
                IsPovProtagonist: isPov,
                ShotKind: cmd.Kind,
                ZoomMeters: cmd.ZoomDistanceMeters,
                EndZoomMeters: cmd.EndZoomDistanceMeters,
                PitchRad: cmd.PitchRad,
                EndPitchRad: cmd.EndPitchRad), out _);
        }
    }

    private void PruneExpiredVotes()
    {
        if (_viewerVotes.Count == 0) return;
        List<string>? expired = null;
        foreach (var kv in _viewerVotes)
        {
            if ((_clockSec - kv.Value.TimeSec) > VoteWindowSec)
            {
                expired ??= new List<string>(4);
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
            for (int i = 0; i < expired.Count; i++)
                _viewerVotes.Remove(expired[i]);
    }

    private bool TryPickWinningVoteShot(SimulationEngine engine, out DirectorShotCommand? shot)
    {
        shot = null;
        PruneExpiredVotes();
        if (_viewerVotes.Count < VoteThreshold) return false;

        int helipadVotes = 0, leaderVotes = 0, suspectVotes = 0;
        foreach (var v in _viewerVotes.Values)
        {
            switch (v.Topic)
            {
                case ViewerCameraVoteTopic.Helipad: helipadVotes++; break;
                case ViewerCameraVoteTopic.Leader: leaderVotes++; break;
                case ViewerCameraVoteTopic.Suspect: suspectVotes++; break;
            }
        }

        ViewerCameraVoteTopic? winner = null;
        int best = VoteThreshold - 1;
        if (helipadVotes > best) { best = helipadVotes; winner = ViewerCameraVoteTopic.Helipad; }
        if (leaderVotes > best) { best = leaderVotes; winner = ViewerCameraVoteTopic.Leader; }
        if (suspectVotes > best) { winner = ViewerCameraVoteTopic.Suspect; }
        if (!winner.HasValue) return false;

        _viewerVotes.Clear();
        if (winner.Value == ViewerCameraVoteTopic.Helipad)
        {
            shot = new DirectorShotCommand(
                DirectorShotKind.HelipadFocus, -1, engine.Helipad.X, engine.Helipad.Z,
                132.0f, MiniatureBattlefieldConfig.CameraPitchCloseup, 12.0f, "观众点播·停机坪");
            return true;
        }
        if (winner.Value == ViewerCameraVoteTopic.Leader)
        {
            var kol = engine.Agents.FirstOrDefault(a => a.IsAlive && !a.HasEscapedRegion && a.IsKol);
            if (kol != null)
            {
                shot = new DirectorShotCommand(
                    DirectorShotKind.NpcCloseup, kol.Id, kol.X, kol.Z,
                    MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters, MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                    12.0f, "观众点播·领袖", OrbitSpeedRadPerSec: 0f,
                    EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
                    EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
                return true;
            }
        }
        var suspect = engine.Agents
            .Where(a => a.IsAlive && !a.HasEscapedRegion && (a.SuspicionScore > 0 || a.AiDecisionCount > 0))
            .OrderByDescending(a => a.SuspicionScore * 100 + a.AiDecisionCount)
            .FirstOrDefault();
        if (suspect != null)
        {
            shot = new DirectorShotCommand(
                DirectorShotKind.NpcCloseup, suspect.Id, suspect.X, suspect.Z,
                MiniatureBattlefieldConfig.SoloPortraitStartZoomMeters, MiniatureBattlefieldConfig.SoloPortraitPitchStart,
                12.0f, "观众点播·焦点", OrbitSpeedRadPerSec: 0f,
                EndZoomDistanceMeters: MiniatureBattlefieldConfig.SoloPortraitZoomMeters,
                EndPitchRad: MiniatureBattlefieldConfig.SoloPortraitPitchEnd);
            return true;
        }
        return false;
    }

    private static string FormatTaskReasonLabel(NpcTaskKind kind) => kind switch
    {
        NpcTaskKind.Medical  => "执行·医疗作业",
        NpcTaskKind.Research => "执行·资料排查",
        NpcTaskKind.Repair   => "执行·工程检修",
        NpcTaskKind.Supply   => "执行·补给筹粮",
        NpcTaskKind.Command  => "执行·统筹协调",
        NpcTaskKind.Rescue   => "执行·现场救援",
        _                    => "执行任务中"
    };

    private NPCAgent? PickBestNarrativeNpc(SimulationEngine engine, int preferredSpeakerNpcId)
    {
        NPCAgent? best = null;
        float bestScore = float.MinValue;
        NPCAgent? fallbackUnboarded = null;
        float fallbackScore = float.MinValue;
        var agents = engine.Agents;
        var lib = engine.Layout.LibraryPoint;

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.HasEscapedRegion) continue;
            if (_povBoardedYieldActive && a.IsBoardedEvacAircraft) continue;
            bool onStallCd = IsOnAntiStallCooldown(a.Id);
            bool onNpcCd = _npcLastFocusedSec.TryGetValue(a.Id, out float lastSec) && (_clockSec - lastSec) < SameNpcCooldownSec;

            float speedSq = a.VelX * a.VelX + a.VelZ * a.VelZ;
            bool isWorking = a.VisualPose == NpcVisualPose.Working || a.TaskWorkAnimTimerSec > 0f;
            bool isCelebrating = a.VisualPose is NpcVisualPose.Cheering or NpcVisualPose.Celebrating || a.CelebrationAnimTimerSec > 0f;
            bool isDriving = a.VehicleId != null;
            bool isMovingOnFoot = speedSq > 0.36f && !isDriving;
            float ldx = a.X - lib.X;
            float ldz = a.Z - lib.Z;
            bool stuckInsideLibrary = !a.ShelteredInId.HasValue && (ldx * ldx + ldz * ldz) < 8.5f * 8.5f;

            float score = 10f;
            // 强优先：正在执行可见任务的市民、欢呼庆典者、乘车赶往任务点者与在室外移动的市民！
            if (isWorking) score += 48f;
            if (isCelebrating) score += 36f;
            if (isDriving) score += 28f;
            if (isMovingOnFoot) score += 18f;

            if (a.Id == preferredSpeakerNpcId) score += 26f;
            if (_narrativeFocusWeights.TryGetValue(a.Id, out int arcWeight))
                score += Math.Clamp(arcWeight * 0.45f, 8f, 34f);
            if (a.IsKol) score += 18f;
            if (a.SuspicionScore > 0) score += 16f + a.SuspicionScore * 6f;
            if (a.EquippedTool != null) score += 14f;
            if (a.KnownClues.Count >= 2) score += 8f;
            if (a.SurvivedGenerations > 0) score += 6f;
            if (a.HasAnyDistress) score += 10f;

            // 强回避：躲在地堡里看不到人、贴死/卡在资料馆白墙内、或原地发呆未执行任务的 NPC！
            if (a.ShelteredInId.HasValue || a.IsBoardedEvacAircraft) score -= 45f;
            if (stuckInsideLibrary) score -= 50f;
            if (!isWorking && !isCelebrating && !isDriving && !isMovingOnFoot && a.VisualPose == NpcVisualPose.Normal)
                score -= 24f;

            if (!a.IsBoardedEvacAircraft && !onStallCd && score > fallbackScore)
            {
                fallbackScore = score;
                fallbackUnboarded = a;
            }
            if (onStallCd || onNpcCd)
                continue;

            if (score > bestScore)
            {
                bestScore = score;
                best = a;
            }
        }

        if (best != null) return best;
        if (fallbackUnboarded != null) return fallbackUnboarded;

        // 兜底选取当前存活且未在防静止冷却/已让镜登机排除外的市民
        if (preferredSpeakerNpcId >= 0 && preferredSpeakerNpcId < agents.Count)
        {
            var pref = agents[preferredSpeakerNpcId];
            if (pref.IsAlive && !pref.HasEscapedRegion && !(_povBoardedYieldActive && pref.IsBoardedEvacAircraft))
                return pref;
        }

        return null;
    }

    /// <summary>
    /// 评估从焦点 (targetX, targetY+1.8, targetZ) 沿 (yaw, pitch, dist) 望向相机时是否被建筑或资料馆穹顶遮挡
    /// </summary>
    public static float ComputeOcclusionScore(
        Core.Simulation.World.CityLayout layout,
        float targetX,
        float targetZ,
        float targetY,
        float yawRad,
        float pitchRad,
        float distanceMeters)
    {
        float sinP = MathF.Sin(pitchRad);
        float cosP = MathF.Cos(pitchRad);
        float camX = targetX + distanceMeters * sinP * MathF.Sin(yawRad);
        float camY = targetY + distanceMeters * cosP;
        float camZ = targetZ + distanceMeters * sinP * MathF.Cos(yawRad);
        float eyeY = targetY + 1.8f;

        var buildings = layout.Buildings;
        float score = 0f;
        const int samples = 10;
        for (int s = 1; s <= samples; s++)
        {
            float t = 0.04f + (s / (float)samples) * 0.72f;
            float sx = targetX + (camX - targetX) * t;
            float sy = eyeY + (camY - eyeY) * t;
            float sz = targetZ + (camZ - targetZ) * t;

            // 检测资料馆穹顶遮挡（高约 14m，半径 12.5m）
            float ldx = sx - layout.LibraryPoint.X;
            float ldz = sz - layout.LibraryPoint.Z;
            if (ldx * ldx + ldz * ldz < 12.5f * 12.5f)
            {
                float libTop = layout.SampleTerrainHeight(layout.LibraryPoint.X, layout.LibraryPoint.Z) + 14.5f;
                if (sy < libTop)
                    score += (libTop - sy) * 1.4f + 6f;
            }

            // 检测全城建筑遮挡（稍微外扩 2.2m，避免贴墙半遮脸）
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (MathF.Abs(sx - b.CenterX) > b.HalfWidth + 2.2f) continue;
                if (MathF.Abs(sz - b.CenterZ) > b.HalfDepth + 2.2f) continue;

                float roofHeight = b.Kind switch
                {
                    Core.Simulation.World.BuildingKind.Skyscraper => b.Scale * 3.0f,
                    Core.Simulation.World.BuildingKind.Commercial => b.Scale * 1.55f,
                    _ => b.Scale * 1.05f
                };
                float roofY = b.BaseY + roofHeight;
                if (sy < roofY)
                    score += (roofY - sy) * (1.25f - t * 0.5f) + 8f;
            }
        }
        return score;
    }

    /// <summary>
    /// 自动挑选零遮挡（或遮挡最轻）的最佳拍摄方位角与俯仰角；窄巷四面合围时自动抬高俯视视角越过楼顶
    /// </summary>
    public static (float ClearYawRad, float ClearPitchRad, float Score) ComputeOptimalClearView(
        Core.Simulation.World.CityLayout layout,
        float targetX,
        float targetZ,
        float targetY,
        float preferredYawRad,
        float distanceMeters,
        float basePitchRad)
    {
        float curScore = ComputeOcclusionScore(layout, targetX, targetZ, targetY, preferredYawRad, basePitchRad, distanceMeters);
        if (curScore <= 0.01f)
            return (preferredYawRad, basePitchRad, 0f);

        float bestYaw = preferredYawRad;
        float bestPitch = basePitchRad;
        float bestCost = curScore;

        // 俯角候选（越小越偏向正顶俯瞰越过摩天楼！依次尝试常规 -> 较高 -> 高空避楼）
        float[] pitches = { basePitchRad, MathF.Min(basePitchRad, 0.56f), MathF.Min(basePitchRad, 0.44f), 0.34f };
        for (int p = 0; p < pitches.Length; p++)
        {
            float pitch = pitches[p];
            float pitchPenalty = p * 14f;
            for (int k = 0; k < 12; k++)
            {
                // 优先尝试离当前朝向最近的对称偏角（±30°, ±60°, ...）
                float offsetDeg = k == 0 ? 0f : ((k % 2 == 1 ? 1 : -1) * ((k + 1) / 2) * 30f);
                float candYaw = preferredYawRad + offsetDeg * (MathF.PI / 180f);
                float occ = ComputeOcclusionScore(layout, targetX, targetZ, targetY, candYaw, pitch, distanceMeters);
                float cost = occ + pitchPenalty + MathF.Abs(offsetDeg) * 0.08f;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestYaw = candYaw;
                    bestPitch = pitch;
                }
                if (occ <= 0.01f && p == 0 && MathF.Abs(offsetDeg) <= 90f)
                    return (bestYaw, bestPitch, 0f);
            }
            if (bestCost < pitchPenalty + 16f)
                break;
        }
        return (bestYaw, bestPitch, bestCost);
    }
}
