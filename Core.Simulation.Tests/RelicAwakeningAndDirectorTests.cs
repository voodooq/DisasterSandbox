using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.5.0-p4 火种传承 2.0（跨代考古唤醒特写）与 AutoDirector P0 补强确定性单元测试。
/// </summary>
public sealed class RelicAwakeningAndDirectorTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    private static CivilizationRelic MakeRelic(string id, int gen = 3, string msg = "北山掩体水阀可用") => new()
    {
        Id = id,
        OriginGeneration = gen,
        CarrierType = RelicCarrierType.ShelterCapsule,
        AuthorName = "周工",
        AuthorRole = "工程师",
        RawMessage = msg,
        RenderedMessage = msg,
        Integrity = 0.92f,
        X = 12f,
        Z = -18f
    };

    [Fact]
    public void RelicAwakeningTracker_CreatesBanner_AndDeduplicatesSameRelicId()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7401, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var tracker = new RelicAwakeningTracker();
        var guard = new BroadcastContentGuard();
        var relic = MakeRelic("relic-gen3-01", gen: 3, msg: "守住东区变电塔与北山通道");
        var npc = engine.Agents[0];

        Assert.True(tracker.TryCreateBanner(relic, npc, guard, out var banner));
        Assert.Equal("relic-gen3-01", banner.RelicId);
        Assert.Equal(3, banner.SourceGeneration);
        Assert.Equal("掩体密封盒", banner.CarrierLabel);
        Assert.Equal(5.0f, banner.DisplayDurationSec);
        Assert.Equal(npc.Id, banner.DiscovererNpcId);
        Assert.Equal(1, tracker.AwakenedCount);

        // 同一 RelicId 单局严禁二次触发
        Assert.False(tracker.TryCreateBanner(relic, engine.Agents[1], guard, out _));
        Assert.Equal(1, tracker.AwakenedCount);

        tracker.Reset();
        Assert.True(tracker.TryCreateBanner(relic, npc, guard, out _));
    }

    [Fact]
    public void RelicAwakeningTracker_SanitizesSensitiveText_AndClampsLength()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7402, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var tracker = new RelicAwakeningTracker();
        var guard = new BroadcastContentGuard();
        string raw = "警告严禁赌博与下注请立即联系vx并且这里是一段非常非常非常非常非常非常非常非常非常非常非常非常非常长的考古遗物残卷记录内容";
        var relic = MakeRelic("relic-dirty-01", gen: 2, msg: raw);

        Assert.True(tracker.TryCreateBanner(relic, engine.Agents[0], guard, out var banner));
        Assert.DoesNotContain("赌博", banner.SummaryText);
        Assert.DoesNotContain("下注", banner.SummaryText);
        Assert.DoesNotContain("vx", banner.SummaryText, StringComparison.OrdinalIgnoreCase);
        Assert.True(banner.SummaryText.Length <= RelicAwakeningTracker.MaxSummaryChars);
        Assert.True(guard.BlockedOutputCount >= 1);
    }

    [Fact]
    public void SimulationEngine_EmitsRelicAwakenedEvent_OnlyOncePerRelic()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7403, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents.First(a => a.IsAlive && a.VehicleId == null);
        var relic = MakeRelic("relic-world-01", gen: 4, msg: "避难所坐标在北山坡");
        relic.X = npc.X + 2f;
        relic.Z = npc.Z + 2f;
        relic.DiscoveredByCurrentGen = false;
        engine.ActiveWorldRelics.Add(relic);

        var emitted = new List<RelicAwakeningBanner>();
        engine.OnRelicAwakened += b => emitted.Add(b);

        // 连续推进多帧，同一遗物仅触发 1 次唤醒事件
        for (int i = 0; i < 10; i++)
            engine.Step(0.1f);

        Assert.Single(emitted);
        Assert.Equal("relic-world-01", emitted[0].RelicId);
        Assert.Equal(4, emitted[0].SourceGeneration);
        Assert.True(relic.DiscoveredByCurrentGen);
    }

    [Fact]
    public void AutoDirector_RelicAwakening_Submits5sP1HighlightShot()
    {
        var director = new AutoDirector();
        var banner = new RelicAwakeningBanner("relic-shot-1", 5, "无线电信标", 2, "工程师陈明", "注意磁暴", 10f, 15f, 5.0f);

        Assert.True(director.TriggerRelicAwakeningShot(banner));
        Assert.NotNull(director.FocusScheduler.Current);
        Assert.Equal(DirectorFocusPriority.P1_Highlight, director.FocusScheduler.Current!.Priority);
        Assert.Equal(5.0f, director.FocusScheduler.Current.HoldDurationSec);
        Assert.Equal(2, director.FocusScheduler.Current.TargetNpcId);
    }

    [Fact]
    public void AutoDirector_SaboteurExposure_UpgradesToP0_PreemptsP3_AndDoesNotInterruptP0()
    {
        var director = new AutoDirector();
        // 先放置 P3 巡游
        director.FocusScheduler.Submit(new DirectorFocusRequest(
            DirectorFocusPriority.P3_Ambient, "shot:ov", -1, 0, 0, 6.0f, "巡游"), out _);

        var sabEvt = new BroadcastEvent(
            BroadcastEventTier.A_Drama, 92, "sabotage_drama", "内鬼破坏暴露", 3, 20f, 20f, true, 1.0f);
        Assert.True(director.TriggerPriorityEventShot(sabEvt));
        Assert.Equal(DirectorFocusPriority.P0_Emergency, director.FocusScheduler.Current!.Priority);

        // 正在播放 P0 时，另一条内奸曝光 P0 不得强行打断
        var sabEvt2 = new BroadcastEvent(
            BroadcastEventTier.A_Drama, 95, "saboteur_exposed", "公决驱逐", 4, 30f, 30f, true, 2.0f);
        Assert.False(director.TriggerPriorityEventShot(sabEvt2));
        Assert.Equal(3, director.FocusScheduler.Current.TargetNpcId);
    }

    [Fact]
    public void AutoDirector_CrisisFinalStep_UpgradesToP0_AndPreemptsP2InMinHoldWindow()
    {
        var director = new AutoDirector();
        director.FocusScheduler.Submit(new DirectorFocusRequest(
            DirectorFocusPriority.P2_Progression, "npc:1", 1, 0, 0, 4.5f, "任务"), out _);

        // 即使处于 4.5s 保护窗内，危机最后一步化解也应以 P0 立即抢占
        var finalEvt = new BroadcastEvent(
            BroadcastEventTier.B_Milestone, 98, "crisis_final_step", "最后一步化解", 5, 12f, -8f, true, 1.0f);
        Assert.True(director.TriggerPriorityEventShot(finalEvt));
        Assert.Equal(DirectorFocusPriority.P0_Emergency, director.FocusScheduler.Current!.Priority);
        Assert.Equal(5, director.FocusScheduler.Current.TargetNpcId);
    }

    [Fact]
    public void AutoDirector_ManualYield_BlocksP0AndRelicShots()
    {
        var director = new AutoDirector();
        director.NotifyManualPanStarted();
        Assert.True(director.IsYieldedToManual);

        var finalEvt = new BroadcastEvent(
            BroadcastEventTier.B_Milestone, 98, "crisis_final_step", "最后一步化解", 5, 12f, -8f, true, 1.0f);
        var banner = new RelicAwakeningBanner("relic-yield-1", 2, "托付手记", 1, "林医生", "保住档案", 5f, 5f, 5.0f);

        Assert.False(director.TriggerPriorityEventShot(finalEvt));
        Assert.False(director.TriggerRelicAwakeningShot(banner));
    }

    [Fact]
    public void CoreRedlines_PromptSha256AndCsv41Columns_RemainLocked()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(LockedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(utf8)));
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
