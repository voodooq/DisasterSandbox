using Core.Simulation.Agents;

namespace Core.Simulation.Broadcast;

public enum DirectorShotKind : byte
{
    OverviewBreath = 0, // 全景呼吸镜头（305m~338m，默认 322m）
    HelipadFocus = 1,   // 停机坪中景（115m~145m，默认 132m）
    NpcFollowMid = 2,   // 活跃人物中景跟拍（115m~145m，默认 122m）
    NpcCloseup = 3,     // 高光事件/破坏/质询/发言特写（95m~105m，默认 100m）
    KaijuFocus = 4,     // 怪兽专属镜头（165m~190m，26° FOV 下 50m 巨兽占屏 57%~66%）
    OnsetCinematic = 5  // 全灾种统一登场/满破拦截强锁运镜（S 级优先级）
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
    public const float ManualYieldDurationSec = 25.0f;
    public const float OverviewIntervalSec = 60.0f;
    public const float VoteWindowSec = 30.0f;
    public const int VoteThreshold = 3;

    private readonly Dictionary<int, float> _npcLastFocusedSec = new();
    private readonly Dictionary<string, (ViewerCameraVoteTopic Topic, float TimeSec)> _viewerVotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _narrativeFocusWeights = new();

    private float _clockSec;
    private float _manualYieldUntilSec = -99f;
    private float _lastOverviewSec = -20f;
    private float _shotElapsedSec;
    private float _shotPlannedHoldSec = 12f;
    private DirectorShotCommand? _currentShot;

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
        _viewerVotes.Clear();
        _narrativeFocusWeights.Clear();
        _clockSec = 0f;
        _manualYieldUntilSec = -99f;
        _lastOverviewSec = -20f;
        _shotElapsedSec = 0f;
        _shotPlannedHoldSec = 12f;
        _currentShot = null;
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
    }

    /// <summary>
    /// 立即解除手动接管退让，让自动导播在下一帧恢复平滑切镜
    /// </summary>
    public void ResumeImmediately()
    {
        _manualYieldUntilSec = -99f;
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
        if (!isCataclysm && evt.Tier != BroadcastEventTier.A_Drama) return false;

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

        ApplyShot(cmd);
        return true;
    }

    /// <summary>
    /// 响应全灾种统一登场/满破拦截演出管线（S 级强锁运镜，严格兼容怪兽 175m~190m 标尺）
    /// </summary>
    public bool TriggerOnsetCinematicShot(Disasters.DisasterOnsetPlan plan)
    {
        if (plan == null) return false;
        // 即使主播先前在平移，也仅在 S 级演出期间短暂强锁（结束后自动恢复）
        float zoom = plan.Family == Disasters.DisasterOnsetFamily.KaijuInvasion
            ? Math.Clamp(plan.ZoomMeters, MiniatureBattlefieldConfig.KaijuZoomMinMeters, MiniatureBattlefieldConfig.KaijuZoomMaxMeters)
            : plan.ZoomMeters;
        float endZoom = MathF.Max(140f, zoom * 0.90f);
        if (plan.Family == Disasters.DisasterOnsetFamily.KaijuInvasion)
            endZoom = Math.Clamp(endZoom, MiniatureBattlefieldConfig.KaijuZoomMinMeters, MiniatureBattlefieldConfig.KaijuZoomMaxMeters);

        var cmd = new DirectorShotCommand(
            DirectorShotKind.OnsetCinematic,
            -1,
            plan.FocusX,
            plan.FocusZ,
            zoom,
            plan.PitchRad,
            HoldDurationSec: plan.DurationSec + 0.5f,
            ReasonLabel: plan.IsMitigated ? "拦截逆转" : "灾变登场",
            OrbitSpeedRadPerSec: 0f,
            EndZoomDistanceMeters: endZoom,
            EndPitchRad: MathF.Max(0.38f, plan.PitchRad - 0.06f));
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

        if (IsYieldedToManual) return false;
        if (wasYielded)
            _shotElapsedSec = MathF.Max(_shotElapsedSec, _shotPlannedHoldSec); // 退让期一结束立刻无缝切向新镜头
        else
            _shotElapsedSec += dtSec;
        if (_currentShot != null && _shotElapsedSec < MathF.Max(MinNonUrgentHoldSec, _shotPlannedHoldSec))
            return false;

        // 1. 优先响应满 3 票的观众民意切镜投票（已过最短停留锁，绝不抢 S/P0 镜头）
        if (TryPickWinningVoteShot(engine, out var voteShot))
        {
            ApplyShot(voteShot!);
            newShot = voteShot;
            return true;
        }

        // 2. 每隔 60s 插入 1 次 26° 长焦全景呼吸镜（305m~338m 俯瞰全城火海/雪原与车流）
        if ((_clockSec - _lastOverviewSec) >= OverviewIntervalSec)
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

        // 3. 若停机坪已开放且正在登机/预热，切至停机坪中景（115m~145m）
        float crisisProg = engine.CrisisPlan?.ComputeOverallProgressRatio() ?? 0f;
        if (engine.Helipad.IsOperational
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
        if (km != null && km.IsActive && _currentShot?.Kind != DirectorShotKind.KaijuFocus)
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

    private void ApplyShot(DirectorShotCommand cmd)
    {
        _currentShot = cmd;
        _shotElapsedSec = 0f;
        _shotPlannedHoldSec = cmd.HoldDurationSec;
        if (cmd.TargetNpcId >= 0)
            _npcLastFocusedSec[cmd.TargetNpcId] = _clockSec;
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
        var agents = engine.Agents;
        var lib = engine.Layout.LibraryPoint;

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.HasEscapedRegion) continue;
            if (_npcLastFocusedSec.TryGetValue(a.Id, out float lastSec) && (_clockSec - lastSec) < SameNpcCooldownSec)
                continue;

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

            if (score > bestScore)
            {
                bestScore = score;
                best = a;
            }
        }

        // 兜底选取当前存活者
        if (best == null && preferredSpeakerNpcId >= 0 && preferredSpeakerNpcId < agents.Count && agents[preferredSpeakerNpcId].IsAlive)
            return agents[preferredSpeakerNpcId];

        return best;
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
