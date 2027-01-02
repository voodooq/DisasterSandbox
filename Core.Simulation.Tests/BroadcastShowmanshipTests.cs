using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.5.0-p1 直播节目感三件套确定性单元测试：
/// 覆盖 BroadcastStatusSnapshot 三段氛围/双目标切换、RunRecapBuilder 结局/MVP/Top3去重与合规清洗、
/// 以及 DirectorFocusScheduler 四级优先级、保护窗防抖、P0不互打断、15s冷却（含POV豁免）与25s人工让权。
/// </summary>
public sealed class BroadcastShowmanshipTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void BroadcastStatusSnapshot_ResolvesThreeMoodStages_AndFormatsTime()
    {
        Assert.Equal(BroadcastMoodStage.Calm, BroadcastStatusSnapshot.ResolveMoodStage(18.5f));
        Assert.Equal(BroadcastMoodStage.Calm, BroadcastStatusSnapshot.ResolveMoodStage(8.01f));
        Assert.Equal(BroadcastMoodStage.Tension, BroadcastStatusSnapshot.ResolveMoodStage(8.0f));
        Assert.Equal(BroadcastMoodStage.Tension, BroadcastStatusSnapshot.ResolveMoodStage(0.5f));
        Assert.Equal(BroadcastMoodStage.Climax, BroadcastStatusSnapshot.ResolveMoodStage(0f));
        Assert.Equal(BroadcastMoodStage.Climax, BroadcastStatusSnapshot.ResolveMoodStage(-3.2f));

        Assert.Equal("T-28:00", BroadcastStatusSnapshot.FormatTimeStatus(28f));
        Assert.Equal("T-07:30", BroadcastStatusSnapshot.FormatTimeStatus(7.5f));
        Assert.Equal("灾变进行中", BroadcastStatusSnapshot.FormatTimeStatus(0f));
        Assert.Equal("灾变进行中", BroadcastStatusSnapshot.FormatTimeStatus(-1.2f));
    }

    [Fact]
    public void BroadcastStatusSnapshot_SwitchesFromPuzzleToHelipadEvacuation()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(16, seed: 5101, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var puzzleSnap = engine.GetBroadcastStatusSnapshot("测试火灾");
        Assert.False(puzzleSnap.IsEvacuationPhase);
        Assert.Equal(BroadcastMoodStage.Calm, puzzleSnap.MoodStage);
        Assert.StartsWith("解谜 ", puzzleSnap.ObjectiveText);
        Assert.Equal(16, puzzleSnap.TotalPopulation);

        engine.Helipad.State = EvacAircraftState.ReadyBoarding;
        engine.Helipad.DepartedNpcIds.Add(engine.Agents[0].Id);
        var evacSnap = engine.GetBroadcastStatusSnapshot("测试火灾");
        Assert.True(evacSnap.IsEvacuationPhase);
        Assert.Equal("撤离 1/8", evacSnap.ObjectiveText);
    }

    [Fact]
    public void RunRecapBuilder_MapsAllThreeEndStates_AndBuildsRelicSummary()
    {
        Assert.Equal(("化解危机", true), RunRecapBuilder.ResolveOutcome(SimulationEndState.DisasterAvertedVictory, 12));
        Assert.Equal(("撤离幸存", false), RunRecapBuilder.ResolveOutcome(SimulationEndState.SurvivorsVictory, 5));
        Assert.Equal(("文明覆灭", false), RunRecapBuilder.ResolveOutcome(SimulationEndState.DisasterVictory, 0));
        Assert.Equal(("文明覆灭", false), RunRecapBuilder.ResolveOutcome(SimulationEndState.SurvivorsVictory, 0));

        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5102, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.CurrentRunCreatedRelics.Add(new CivilizationRelic
        {
            CarrierType = RelicCarrierType.ShelterCapsule,
            RawMessage = "守住北山掩体"
        });
        engine.CurrentRunCreatedRelics.Add(new CivilizationRelic
        {
            CarrierType = RelicCarrierType.EntrustedNote,
            RawMessage = "带出数据记录"
        });

        var recap = RunRecapBuilder.Build(engine, realDurationMinutes: 4.5f);
        Assert.Equal(2, recap.NewRelicsCount);
        Assert.Contains("掩体密封盒×1", recap.RelicSummaryText);
        Assert.Contains("托付手记×1", recap.RelicSummaryText);
        Assert.Equal(4.5f, recap.RealDurationMinutes, 2);
    }

    [Fact]
    public void RunRecapBuilder_SelectsMvpByDeterministicPriority()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5103, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var aPuzzle = engine.Agents[0];
        var aAid = engine.Agents[1];
        var aPad = engine.Agents[2];

        aPuzzle.CrisisContributionsCount = 1;
        aAid.CrisisContributionsCount = 0;
        aPad.CrisisContributionsCount = 0;

        var aidMap = new Dictionary<int, int> { [aAid.Id] = 5 };
        var padMap = new Dictionary<int, int> { [aPad.Id] = 10 };

        // 解谜步数 > 救治/施救 > 停机坪抢修 > 存活时长
        var recap1 = RunRecapBuilder.Build(engine, aidCountsOverride: aidMap, helipadCountsOverride: padMap);
        Assert.Equal(aPuzzle.Id, recap1.Mvp?.NpcId);

        aPuzzle.CrisisContributionsCount = 0;
        var recap2 = RunRecapBuilder.Build(engine, aidCountsOverride: aidMap, helipadCountsOverride: padMap);
        Assert.Equal(aAid.Id, recap2.Mvp?.NpcId);

        var recap3 = RunRecapBuilder.Build(engine, aidCountsOverride: new Dictionary<int, int>(), helipadCountsOverride: padMap);
        Assert.Equal(aPad.Id, recap3.Mvp?.NpcId);
    }

    [Fact]
    public void RunRecapBuilder_DeduplicatesTop3TurningPoints_AndSanitizesWithGuard()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5104, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var bus = new BroadcastEventBus();
        var guard = new BroadcastContentGuard();

        bus.Publish(new BroadcastEvent(BroadcastEventTier.S_Cataclysm, 100, "cataclysm", "灾难降临 严禁赌博", -1, 0, 0, true, 1f));
        bus.Publish(new BroadcastEvent(BroadcastEventTier.A_Drama, 90, "sabotage", "内鬼蓄意破坏 别加vx", 0, 1, 1, true, 2f));
        bus.Publish(new BroadcastEvent(BroadcastEventTier.A_Drama, 90, "sabotage", "内鬼蓄意破坏 别加vx", 0, 1, 1, true, 3f));
        bus.Publish(new BroadcastEvent(BroadcastEventTier.B_Milestone, 85, "milestone", "关键难题突破 3/6", 1, 2, 2, false, 4f));
        bus.Publish(new BroadcastEvent(BroadcastEventTier.B_Milestone, 70, "death", "市民遇难", 2, 3, 3, false, 5f));

        var recap = RunRecapBuilder.Build(engine, eventBus: bus, guard: guard);
        Assert.Equal(3, recap.TurningPoints.Count);
        // 敏感词均须经过 BroadcastContentGuard 脱敏
        foreach (var tp in recap.TurningPoints)
        {
            Assert.DoesNotContain("赌博", tp.Summary);
            Assert.DoesNotContain("vx", tp.Summary, StringComparison.OrdinalIgnoreCase);
        }
        Assert.True(guard.BlockedOutputCount >= 2);
    }

    [Fact]
    public void DirectorFocusScheduler_P0PreemptsP2AndP3_ButNotAnotherP0()
    {
        var sched = new DirectorFocusScheduler();
        var p3 = new DirectorFocusRequest(DirectorFocusPriority.P3_Ambient, "ov:1", -1, 0, 0, 6.0f, "巡游");
        var p0a = new DirectorFocusRequest(DirectorFocusPriority.P0_Emergency, "evt:a", -1, 10, 10, 7.0f, "灾爆");
        var p0b = new DirectorFocusRequest(DirectorFocusPriority.P0_Emergency, "evt:b", -1, 20, 20, 7.0f, "起飞");

        Assert.True(sched.Submit(p3, out bool s1) && s1);
        Assert.False(sched.Tick(1.0f, out _)); // 仍在 4.5s 保护窗内

        // P0 可以打断保护窗内的 P3
        Assert.True(sched.Submit(p0a, out bool s2) && s2);
        Assert.Equal("evt:a", sched.Current?.TargetKey);

        // P0 之间绝不互相打断，p0b 必须排队等待
        Assert.True(sched.Submit(p0b, out bool s3));
        Assert.False(s3);
        Assert.Equal("evt:a", sched.Current?.TargetKey);
        Assert.Equal(1, sched.PendingCount);

        // 等 7.0s 后 p0a 锁镜结束，自动切入 p0b
        Assert.True(sched.Tick(7.1f, out var next));
        Assert.Equal("evt:b", next?.TargetKey);
    }

    [Fact]
    public void DirectorFocusScheduler_EnforcesMinHoldWindow_AndBlocksLowPriorityPreemption()
    {
        var sched = new DirectorFocusScheduler();
        var p2 = new DirectorFocusRequest(DirectorFocusPriority.P2_Progression, "npc:1", 1, 0, 0, 4.5f, "任务");
        var p1 = new DirectorFocusRequest(DirectorFocusPriority.P1_Highlight, "npc:2", 2, 5, 5, 5.5f, "施救");
        var p3 = new DirectorFocusRequest(DirectorFocusPriority.P3_Ambient, "ov:2", -1, 0, 0, 6.0f, "巡游");

        Assert.True(sched.Submit(p2, out bool s1) && s1);
        sched.Tick(2.0f, out _); // 仍在 4.5s 保护窗内

        // 保护窗内 P1 与 P3 均不得打断 P2
        Assert.True(sched.Submit(p1, out bool s2));
        Assert.False(s2);
        Assert.True(sched.Submit(p3, out bool s3));
        Assert.False(s3);
        Assert.Equal("npc:1", sched.Current?.TargetKey);

        // 过 4.5s 后队列按优先级先弹出 P1（而不是 P3）
        Assert.True(sched.Tick(2.6f, out var next));
        Assert.Equal("npc:2", next?.TargetKey);
    }

    [Fact]
    public void DirectorFocusScheduler_Applies15sCooldown_WithPovExemption()
    {
        var sched = new DirectorFocusScheduler();
        var npc = new DirectorFocusRequest(DirectorFocusPriority.P2_Progression, "npc:9", 9, 0, 0, 4.5f, "普通市民");
        var pov = new DirectorFocusRequest(DirectorFocusPriority.P2_Progression, "npc:0", 0, 0, 0, 4.5f, "火种主角", IsPovProtagonist: true);

        Assert.True(sched.Submit(npc, out bool s1) && s1);
        sched.Tick(5.0f, out _); // 已过 4.5s 锁镜，但未满 15s 同目标冷却

        Assert.False(sched.Submit(npc, out bool s2));
        Assert.False(s2);

        // POV 主角豁免 15s 同目标冷却，可连续锁定
        Assert.True(sched.Submit(pov, out bool s3) && s3);
        sched.Tick(5.0f, out _);
        Assert.True(sched.Submit(pov, out bool s4) && s4);

        // 再过 10.5s 后（总计 >15s），npc:9 冷却结束允许再次聚焦
        sched.Tick(10.5f, out _);
        Assert.True(sched.Submit(npc, out bool s5) && s5);
    }

    [Fact]
    public void DirectorFocusScheduler_Respects25sManualYield_WithoutStealingCamera()
    {
        var sched = new DirectorFocusScheduler();
        sched.NotifyManualPanStarted();
        Assert.True(sched.IsYieldedToManual);

        var p0 = new DirectorFocusRequest(DirectorFocusPriority.P0_Emergency, "evt:boom", -1, 10, 10, 7.0f, "灾爆");
        Assert.True(sched.Submit(p0, out bool switchedNow));
        Assert.False(switchedNow);
        Assert.Equal(1, sched.PendingCount);
        Assert.Null(sched.Current);

        // 24s 内始终不抢镜
        Assert.False(sched.Tick(24.0f, out _));
        Assert.True(sched.IsYieldedToManual);
        Assert.Null(sched.Current);

        // 满 25s 退让结束，自动弹出队列中 P0 恢复导播
        Assert.True(sched.Tick(1.2f, out var resumed));
        Assert.False(sched.IsYieldedToManual);
        Assert.Equal("evt:boom", resumed?.TargetKey);
    }

    [Fact]
    public void CoreRedlines_PromptSha256AndCsv41Columns_RemainLocked()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(LockedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(utf8)));
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
