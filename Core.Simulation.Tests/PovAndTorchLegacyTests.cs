using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Core.Simulation.Narrative;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 可选性格主角 POV 视角与死亡局内/跨局火种传承（Torch Legacy）专项回归测试：
/// 覆盖 6 大原型映射、<=28m 物理就近传承、防传死人/驱逐者/假线索、跨局续代与断代重置、
/// #角1~#角6 白名单投票、静态 Prompt SHA-256 锁与 runs_summary.csv 严格 41 列。
/// </summary>
public sealed class PovAndTorchLegacyTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void SixArchetypes_MapDeterministicallyToTraitsAndVoiceStyle()
    {
        Assert.Equal(6, ProtagonistArchetypeSpec.SixPresets.Length);

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 18, seed: 4201, maxKols: 4, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.SelflessMedic;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        Assert.True(engine.Torch.IsActive);
        var medic = engine.Agents[engine.Torch.CurrentBearerNpcId];
        Assert.True(medic.IsPovProtagonist);
        Assert.Equal(ProtagonistArchetype.SelflessMedic, medic.PovArchetype);
        Assert.True(medic.Traits.Altruism >= 0.82f);
        Assert.Equal("急诊科医生", medic.Occupation);
        Assert.Equal(medic.TorchVoiceStyle, DualTrackLLMClient.BuildNpcVoiceStyle(medic));

        Assert.Equal(ProtagonistArchetype.ShrewdHoarder, ProtagonistArchetypeSpec.ParseFromEnv("hoarder"));
        Assert.Equal(ProtagonistArchetype.ParanoidWhistleblower, ProtagonistArchetypeSpec.ParseFromEnv("whistleblower"));
        Assert.Equal(ProtagonistArchetype.VeteranElder, ProtagonistArchetypeSpec.ParseFromEnv("elder"));
        Assert.Equal(ProtagonistArchetype.RecklessYouth, ProtagonistArchetypeSpec.ParseFromEnv("youth"));
        Assert.Equal(ProtagonistArchetype.PragmaticEngineer, ProtagonistArchetypeSpec.FromVoteSlot(2));
        Assert.Equal(ProtagonistArchetype.None, ProtagonistArchetypeSpec.FromVoteSlot(9));

        // 核验精明囤粮客与多疑吹哨人核心属性区间
        var hoarder = ProtagonistArchetypeSpec.Get(ProtagonistArchetype.ShrewdHoarder)!;
        var whistle = ProtagonistArchetypeSpec.Get(ProtagonistArchetype.ParanoidWhistleblower)!;
        var elder = ProtagonistArchetypeSpec.Get(ProtagonistArchetype.VeteranElder)!;
        var youth = ProtagonistArchetypeSpec.Get(ProtagonistArchetype.RecklessYouth)!;
        Assert.True(hoarder.Altruism <= 0.22f);
        Assert.True(whistle.Skepticism >= 0.80f);
        Assert.True(elder.MinAge >= 58 && elder.MaxAge <= 68);
        Assert.True(youth.MinAge >= 15 && youth.MaxAge <= 17);
    }

    [Fact]
    public void DeathRelay_PicksWithin28mWitness_SkipsDeadExpelled_AndFiltersFakeClues()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 4202, maxKols: 4, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.PragmaticEngineer;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var bearer = engine.Agents[engine.Torch.CurrentBearerNpcId];
        bearer.X = 100f;
        bearer.Z = 100f;
        bearer.KnownClues.Clear();
        bearer.KnownClues.Add("北侧泵房阀门压力异常");
        bearer.KnownClues.Add("[已证伪] 虚假的河堤爆破谣言");
        bearer.KnownClues.Add("应急发电机缺少备用保险丝");
        bearer.KnownClues.Add("假线索：地下室藏有解药");
        bearer.KnownClues.Add("变压器油温突破阈值");
        bearer.KnownClues.Add("高台停机坪储油仅35%");
        bearer.PushMemory(1.2f, "亲眼看见泵房冒黑烟，快找工具断电", 0.95f);

        // 构造候选人：更近但已死、更近但被驱逐、18m 内合规目击者、120m 外远路人
        var others = engine.Agents.Where(a => a.Id != bearer.Id).Take(3).ToList();
        var deadNear = others[0];
        deadNear.X = 101f; deadNear.Z = 100f;
        deadNear.Health = 0f;

        var expelledNear = others[1];
        expelledNear.X = 102f; expelledNear.Z = 100f;
        expelledNear.IsExposedOrExpelled = true;

        var validWitness = others[2];
        validWitness.X = 118f; validWitness.Z = 100f;
        validWitness.HiddenMotive = SaboteurMotive.None;

        foreach (var far in engine.Agents.Where(a => a.Id != bearer.Id && !others.Contains(a)))
        {
            far.X = 320f;
            far.Z = 320f;
        }

        // 模拟现役主角死亡并触发传火
        bearer.Health = 0f;
        bearer.CauseOfDeath = DeathCause.Fire;
        bool relayed = engine.Torch.TryHandleAgentDeath(engine, bearer, out var record);

        Assert.True(relayed);
        Assert.NotNull(record);
        Assert.Equal(validWitness.Id, record!.ToNpcId);
        Assert.Equal(2, record.ToGeneration);
        Assert.Equal("28m现场目击继承", record.RelayReason);
        Assert.False(bearer.IsPovProtagonist);
        Assert.True(validWitness.IsPovProtagonist);
        Assert.Equal(2, validWitness.TorchGeneration);
        Assert.Equal(TorchLineageManager.MaxInheritedCluesPerRelay, record.InheritedClueCount);
        Assert.DoesNotContain(validWitness.KnownClues, c => c.Contains("[已证伪]") || c.Contains("假线索"));
        Assert.True(validWitness.KnownClues.Count <= TorchLineageManager.MaxCluesPerNpc);
    }

    [Fact]
    public void CrossRunBank_ResetsOnExtinctionWithoutRelic_AndPersistsOnSurvivalOrRelic()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ds_torch_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string bankPath = Path.Combine(tempDir, "TorchLineageBank.json");

            // 1) 幸存局：代数从 1 递增保存为 2
            var bank1 = TorchLineageBank.LoadOrCreate(bankPath);
            var cfg1 = WorldScaleConfig.CreatePureAiTown(12, seed: 4301, maxKols: 3);
            cfg1.PovArchetype = ProtagonistArchetype.VeteranElder;
            var eng1 = new SimulationEngine(cfg1, new FireDisasterModule()) { TorchBank = bank1 };
            eng1.InitializePovTorch();
            eng1.Agents[eng1.Torch.CurrentBearerNpcId].PushMemory(0.5f, "北山高地风向稳，先护送老人", 0.9f);
            eng1.Torch.SettleCompletedRun(eng1, bank1, hasSurvivingRelic: false);

            var reloadedAfterSurvival = TorchLineageBank.LoadOrCreate(bankPath);
            Assert.Equal(2, reloadedAfterSurvival.NextGeneration);
            Assert.NotEmpty(reloadedAfterSurvival.LastCarriedLesson);

            // 2) 全灭但有物理遗物载体：依然延续递增到 3
            var cfg2 = WorldScaleConfig.CreatePureAiTown(12, seed: 4302, maxKols: 3);
            cfg2.PovArchetype = ProtagonistArchetype.VeteranElder;
            var eng2 = new SimulationEngine(cfg2, new FireDisasterModule()) { TorchBank = reloadedAfterSurvival };
            eng2.InitializePovTorch();
            eng2.Agents[eng2.Torch.CurrentBearerNpcId].Health = 0f;
            eng2.Torch.SettleCompletedRun(eng2, reloadedAfterSurvival, hasSurvivingRelic: true);

            var reloadedAfterRelic = TorchLineageBank.LoadOrCreate(bankPath);
            Assert.Equal(3, reloadedAfterRelic.NextGeneration);

            // 3) 全灭且无物理遗物载体：断代归档并重置为第 1 代重启
            var cfg3 = WorldScaleConfig.CreatePureAiTown(12, seed: 4303, maxKols: 3);
            cfg3.PovArchetype = ProtagonistArchetype.VeteranElder;
            var eng3 = new SimulationEngine(cfg3, new FireDisasterModule()) { TorchBank = reloadedAfterRelic };
            eng3.InitializePovTorch();
            eng3.Agents[eng3.Torch.CurrentBearerNpcId].Health = 0f;
            eng3.Torch.SettleCompletedRun(eng3, reloadedAfterRelic, hasSurvivingRelic: false);

            var reloadedAfterExtinction = TorchLineageBank.LoadOrCreate(bankPath);
            Assert.Equal(1, reloadedAfterExtinction.NextGeneration);
            Assert.Single(reloadedAfterExtinction.ExtinctionHistory);
            Assert.Equal(string.Empty, reloadedAfterExtinction.LastCarriedLesson);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LivePkEngine_PovArchetypeVotes_WhitelistAndResolution()
    {
        Assert.Equal(LiveCommandKind.VotePovArchetype, LivePkEngine.ParseCommand("#角1").Kind);
        Assert.Equal(1, LivePkEngine.ParseCommand("#角1").SlotOrCamNumber);
        Assert.Equal(LiveCommandKind.VotePovArchetype, LivePkEngine.ParseCommand("#角6").Kind);
        Assert.Equal(LiveCommandKind.VotePovArchetype, LivePkEngine.ParseCommand("p3").Kind);
        Assert.Equal(3, LivePkEngine.ParseCommand("p3").SlotOrCamNumber);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("#角0").Kind);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("#角7").Kind);
        Assert.Equal(LiveCommandKind.Invalid, LivePkEngine.ParseCommand("p9").Kind);

        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 4401, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var pk = new LivePkEngine();
        var director = new AutoDirector();

        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "v1", "观众甲", "#角4").Accepted);
        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "v2", "观众乙", "p4").Accepted);
        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "v3", "观众丙", "#角2").Accepted);
        Assert.Equal(ProtagonistArchetype.ParanoidWhistleblower, pk.ResolveWinningPovArchetype(ProtagonistArchetype.None));

        // 改票去重：v1 改投 #角2 后变为 2 票 vs 1 票
        pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "v1", "观众甲", "#角2");
        Assert.Equal(ProtagonistArchetype.PragmaticEngineer, pk.ResolveWinningPovArchetype(ProtagonistArchetype.None));

        pk.ClearPovArchetypeVotes();
        Assert.Equal(ProtagonistArchetype.SelflessMedic, pk.ResolveWinningPovArchetype(ProtagonistArchetype.SelflessMedic));
    }

    [Fact]
    public void AutoDirector_TorchRelayShotAndPovToggle_WorkCleanly()
    {
        var director = new AutoDirector();
        Assert.False(director.PovFollowMode);
        Assert.True(director.TogglePovFollowMode());
        Assert.True(director.PovFollowMode);

        bool triggered = director.TriggerTorchRelayShot(10f, 20f, heirNpcId: 5, heirX: 25f, heirZ: 30f);
        Assert.True(triggered);
        Assert.Equal(DirectorShotKind.TorchRelay, director.CurrentShot?.Kind);
        Assert.Equal(3.5f, director.CurrentShot?.HoldDurationSec);
        Assert.Equal((10f, 20f), director.TorchRelayDeathPoint);
        Assert.Equal(5, director.TorchRelayHeirNpcId);
    }

    [Fact]
    public void ArcState_LowAltruismReversal_AndBetrayalTrustDrop_ClampedZeroToHundred()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5101, maxKols: 3);
        cfg.PovArchetype = ProtagonistArchetype.ShrewdHoarder;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var hoarder = engine.Agents[engine.Torch.CurrentBearerNpcId];
        Assert.True(hoarder.Traits.Altruism < 0.35f);
        Assert.Equal(ArcStage.Arrival, engine.Torch.Arc.Stage);

        // 精明囤粮客（低利他）首次出手救人 -> 触发高权反转与心境蜕变
        Assert.True(engine.Torch.Arc.RecordEvent(ArcEventKind.HelpOther, 1.5f, "路边扶起伤员", out var revBeat));
        Assert.True(revBeat.IsReversal);
        Assert.Equal(ArcStage.TurningPoint, engine.Torch.Arc.Stage);
        Assert.Contains("打破私心", revBeat.Summary);

        // 连续遭受抢劫与冤枉逐出 -> 信任骤降且严格钳制在 0~100
        for (int i = 0; i < 6; i++)
            engine.Torch.Arc.RecordEvent(ArcEventKind.BeLooted, 2f + i * 0.5f, "遭抢粮", out _);
        engine.Torch.Arc.RecordEvent(ArcEventKind.ExpelledWrongly, 6f, "被误判逐出", out _);

        Assert.InRange(engine.Torch.Arc.Resolve, 0, 100);
        Assert.InRange(engine.Torch.Arc.Empathy, 0, 100);
        Assert.InRange(engine.Torch.Arc.TrustInCity, 0, 100);
        Assert.Equal(0, engine.Torch.Arc.TrustInCity);
        Assert.True(engine.Torch.Arc.Beats.Count <= ProtagonistArcState.MaxBeatsPerGeneration);
    }

    [Fact]
    public void BondTracker_ReturnsAtMostThreeEntries_WithRealSourceEventIds()
    {
        var tracker = new PovBondTracker();
        tracker.RecordInteraction(PovBondKind.Benefactor, 1, "林医生", 3, sourceEventId: 11);
        tracker.RecordInteraction(PovBondKind.Partner, 2, "陈工", 4, sourceEventId: 12);
        tracker.RecordInteraction(PovBondKind.Rival, 3, "王强", 5, sourceEventId: 13);
        tracker.RecordInteraction(PovBondKind.Partner, 4, "小赵", 2, sourceEventId: 14);

        var top = tracker.GetTopBonds(5);
        Assert.Equal(3, top.Count);
        Assert.Contains(top, b => b.Kind == PovBondKind.Benefactor && b.TargetName == "林医生" && b.SourceEventId == 11);
        Assert.Contains(top, b => b.Kind == PovBondKind.Partner && b.TargetName == "陈工" && b.SourceEventId == 12);
        Assert.Contains(top, b => b.Kind == PovBondKind.Rival && b.TargetName == "王强" && b.SourceEventId == 13);
    }

    [Fact]
    public void BiographyBuilder_ProducesDeterministicArcTitleAndThreeLineSummary()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5201, maxKols: 3);
        cfg.PovArchetype = ProtagonistArchetype.ShrewdHoarder;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var hoarder = engine.Agents[engine.Torch.CurrentBearerNpcId];
        var arc = new ProtagonistArcState();
        arc.InitializeFromAgent(hoarder, ProtagonistArchetype.ShrewdHoarder);
        arc.RecordEvent(ArcEventKind.HelpOther, 3.2f, "帮老街坊止血", out var helpBeat);

        var bonds = new List<PovBondEntry> { new(PovBondKind.Benefactor, 2, "林医生", 3, helpBeat.EventId) };
        var bio = PovBiographyBuilder.Build(hoarder, arc, generation: 1, survived: true, relayed: false, "无", bonds);

        Assert.Equal("打破私心的囤粮客", bio.ArcTitle);
        Assert.StartsWith("开局：", bio.OpeningLine);
        Assert.StartsWith("转折：", bio.TurningLine);
        Assert.StartsWith("终局：", bio.EndingLine);
        Assert.Contains(helpBeat.EventId, bio.EvidenceEventIds);

        // 精简 arcContext <= 55 字（以非转义中文 JSON 校验真实长度，零 Prompt 膨胀）
        var ctxObj = PovBiographyBuilder.BuildArcContextForPrompt(arc, new PovBondTracker());
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        string ctxJson = System.Text.Json.JsonSerializer.Serialize(ctxObj, opts);
        Assert.True(ctxJson.Length <= 55, $"arcContext 真实长度超 55 字: {ctxJson} ({ctxJson.Length})");
    }

    [Fact]
    public void LivePkEngine_DestinyGuess_VotesAutoLocksAndNeverMutatesPhysics()
    {
        Assert.Equal(LiveCommandKind.DestinyAlive, LivePkEngine.ParseCommand("#活").Kind);
        Assert.Equal(LiveCommandKind.DestinyRelay, LivePkEngine.ParseCommand("#传火").Kind);

        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 5301, maxKols: 3);
        cfg.PovArchetype = ProtagonistArchetype.SelflessMedic;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var bearer = engine.Agents[engine.Torch.CurrentBearerNpcId];
        float hpBefore = bearer.Health;
        float foodBefore = bearer.SuppliesDays;
        float countdownBefore = engine.RemainingCountdownHours;

        var pk = new LivePkEngine();
        var director = new AutoDirector();
        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "a1", "观众1", "#活").Accepted);
        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "a2", "观众2", "#传火").Accepted);
        Assert.True(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "a3", "观众3", "#传火").Accepted);

        // 严守纯 L0：不得改动任何模拟物理数值
        Assert.Equal(hpBefore, bearer.Health);
        Assert.Equal(foodBefore, bearer.SuppliesDays);
        Assert.Equal(countdownBefore, engine.RemainingCountdownHours);

        var snap = pk.BuildHudSnapshot();
        Assert.True(snap.DestinyGuessActive);
        Assert.Equal(1, snap.DestinyAliveVotes);
        Assert.Equal(2, snap.DestinyRelayVotes);

        // 传火发生后自动封盘并判定 #传火 胜
        bearer.Health = 0f;
        bearer.CauseOfDeath = DeathCause.Fire;
        Assert.True(engine.Torch.TryHandleAgentDeath(engine, bearer, out _));
        pk.CheckAndApplyDestinyLock(engine);
        Assert.True(pk.BuildHudSnapshot().DestinyLocked);
        Assert.False(pk.SubmitFreeCommand(engine, director, Array.Empty<BroadcastSuspectSlot>(), "a4", "观众4", "#活").Accepted);
        string winLabel = pk.ResolveDestinyWinner(engine);
        Assert.Contains("#传火 胜", winLabel);
        Assert.Contains("67%", winLabel);
    }

    [Fact]
    public void HighlightTagger_ProducesOrderedBiographyReelForPovJsonl()
    {
        string tempJsonl = Path.Combine(Path.GetTempPath(), $"ds_bio_hl_{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllLines(tempJsonl, new[]
            {
                "{\"ts\":\"2026-12-31T10:00:00Z\",\"simHour\":0.0,\"event\":\"run_start\",\"runId\":\"r1\",\"povArchetype\":\"hoarder\"}",
                "{\"ts\":\"2026-12-31T10:01:00Z\",\"simHour\":2.4,\"event\":\"pov_arc_beat\",\"stage\":\"TurningPoint\",\"isReversal\":true,\"summary\":\"打破私心首次救人\"}",
                "{\"ts\":\"2026-12-31T10:02:00Z\",\"simHour\":5.1,\"event\":\"torch_relay\",\"fromNpcName\":\"张强\",\"toNpcName\":\"林雪\"}",
                "{\"ts\":\"2026-12-31T10:03:00Z\",\"simHour\":12.0,\"event\":\"run_end\",\"endReason\":\"SurvivorsVictory\"}"
            }, Encoding.UTF8);

            var clips = HighlightTagger.TagHighlightsFromJsonl(tempJsonl, "r1");
            var reel = clips.Where(c => c.BiographyReel).OrderBy(c => c.StorySequenceOrder).ToList();
            Assert.Equal(4, reel.Count);
            Assert.Equal(new[] { "pov_opening", "pov_turning_point", "torch_relay", "pov_finale" }, reel.Select(r => r.EventType).ToArray());
            Assert.Equal(new[] { 1, 2, 3, 4 }, reel.Select(r => r.StorySequenceOrder).ToArray());
        }
        finally
        {
            if (File.Exists(tempJsonl)) File.Delete(tempJsonl);
        }
    }

    [Fact]
    public void StaticPromptSha256_AndSummaryCsv41Columns_StayStrictlyLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
