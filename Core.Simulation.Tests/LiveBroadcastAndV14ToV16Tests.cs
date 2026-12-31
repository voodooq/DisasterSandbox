using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Core.Simulation.Narrative;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// v1.3.1 → v1.6 终局执行方案核心护栏单元测试：
/// 合规双闸门、成本治理分级降级、15s 断流诚实监控与 Checkpoint、L1 默认关闭与敏感窗锁定、
/// broadcast_safe 安全灾种池、深渊触手兽改名、只读叙事导演、高光打标与故事卡、遥测成本字段与 Prompt SHA-256 锁。
/// </summary>
public sealed class LiveBroadcastAndV14ToV16Tests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void BroadcastContentGuard_SanitizesText_BlocksUnsafeDisasters_AndSupportsKillSwitch()
    {
        var guard = new BroadcastContentGuard();
        string cleaned = guard.SanitizeBroadcastText("快来押注 https://spam.example 赌博");
        Assert.DoesNotContain("押注", cleaned);
        Assert.DoesNotContain("赌博", cleaned);
        Assert.DoesNotContain("https://spam.example", cleaned);
        Assert.True(guard.BlockedOutputCount >= 1);

        Assert.False(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("核弹袭击与核辐射尘埃"));
        Assert.False(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("丧尸病毒爆发围城"));
        Assert.False(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("国家全面战争与城区轰炸"));
        Assert.False(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("高致死变异病毒瘟疫"));
        Assert.True(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("极寒白化暴风雪"));
        Assert.True(BroadcastContentGuard.IsBroadcastSafeDisasterTitle("怪兽入侵·深渊触手兽"));

        guard.TriggerKillSwitch("模拟合规告警");
        Assert.True(guard.KillSwitchTriggered);
        var alerts = guard.DrainPendingAlerts();
        Assert.Single(alerts);
        Assert.Equal("kill_switch", alerts[0].Code);
        guard.ResetKillSwitch();
        Assert.False(guard.KillSwitchTriggered);
    }

    [Fact]
    public void BroadcastSafePreset_NeverEmitsUnsafeHighRiskThemes_AndSquidleRenamed()
    {
        var spec = KaijuArchetypeSpec.Get(KaijuArchetypeId.SubterraneanWorm);
        Assert.Equal("深渊触手兽", spec.DisplayName);
        Assert.Equal("触手兽", spec.ShortTag);

        Assert.Equal(DisasterCategoryPreset.BroadcastSafe, RandomDisasterFactory.ParseCategoryFromEnv("broadcast_safe"));
        for (int seed = 100; seed < 140; seed++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSetByCategory(
                seed, DisasterIntensityPreset.HighRiskApocalypse, DisasterCategoryPreset.BroadcastSafe);
            Assert.NotEmpty(mods);
            foreach (var m in mods)
            {
                Assert.True(BroadcastContentGuard.IsBroadcastSafeDisasterTitle(m.Name),
                    $"broadcast_safe 抽到了不安全灾种: {m.Name}");
            }
        }
    }

    [Fact]
    public void CostGovernor_EnforcesDegradeLevels_P0MinuteCap_TtsBudget_AndAudienceScaling()
    {
        var gov = new LLMCostGovernor
        {
            DailyBudgetUsd = 1.0,
            DailyTtsBudgetUsd = 0.2,
            InputCostPer1kTokensUsd = 0.10,
            OutputCostPer1kTokensUsd = 0.20,
            MaxP0GiftCallsPerMinute = 2
        };

        Assert.Equal(CostDegradeLevel.Normal, gov.CurrentLevel);
        Assert.True(gov.TryAcquireP0GiftQuota(10.0));
        Assert.True(gov.TryAcquireP0GiftQuota(20.0));
        Assert.False(gov.TryAcquireP0GiftQuota(30.0)); // 第 3 次超每分钟上限
        Assert.True(gov.TryAcquireP0GiftQuota(71.0));  // 超过 60s 窗口恢复

        Assert.True(gov.TryConsumeTtsBudget(0.15));
        Assert.False(gov.TryConsumeTtsBudget(0.10)); // 超日 TTS 上限

        // 消费至 >= 70% -> L1 -> >= 88% -> L2 -> >= 100% -> L3
        gov.RecordLlmUsage(inputTokens: 5000, outputTokens: 1200); // $0.74
        Assert.Equal(CostDegradeLevel.L1_ThrottleNonCritical, gov.CurrentLevel);
        double offPeakInterval = gov.ComputeEffectiveThoughtIntervalSec(5.0, activeViewers: 1, isOffPeakHour: true);
        Assert.True(offPeakInterval > 10.0);

        gov.RecordLlmUsage(inputTokens: 1000, outputTokens: 300); // +$0.16 => $0.90
        Assert.Equal(CostDegradeLevel.L2_LightweightSocial, gov.CurrentLevel);
        Assert.True(gov.ShouldDispatchCall(isCrisisCoreOrJudge: false, out bool light));
        Assert.True(light);

        gov.RecordLlmUsage(inputTokens: 1000, outputTokens: 500); // +$0.20 => $1.10
        Assert.Equal(CostDegradeLevel.L3_CoreCrisisOnly, gov.CurrentLevel);
        Assert.False(gov.ShouldDispatchCall(isCrisisCoreOrJudge: false, out _));
        Assert.True(gov.ShouldDispatchCall(isCrisisCoreOrJudge: true, out _));
    }

    [Fact]
    public void LiveHealthMonitor_Detects15sOutage_AndSavesLoadsCheckpoint()
    {
        var mon = new LiveHealthMonitor { OutageThresholdSec = 15.0 };
        mon.Reset(0.0);
        mon.Tick(10.0, hasPendingStreamRequest: true);
        Assert.False(mon.IsStreamOutage);
        mon.Tick(16.0, hasPendingStreamRequest: true);
        Assert.True(mon.IsStreamOutage);
        Assert.Contains("绝不伪造台词", mon.HonestOutageBanner);
        mon.NotifyFirstTokenOrSuccess(17.0);
        Assert.False(mon.IsStreamOutage);

        string tmpPath = Path.Combine(Path.GetTempPath(), $"sb_ckpt_{Guid.NewGuid():N}.json");
        try
        {
            var ckpt = new SimulationCheckpoint("run_test", DateTimeOffset.UtcNow, 42, 3, 24, "极寒白化暴风雪", 5.2f, 22.8f, 24, 1, 6, 40f, 55f, false);
            Assert.True(LiveHealthMonitor.SaveCheckpoint(tmpPath, ckpt));
            var loaded = LiveHealthMonitor.LoadCheckpoint(tmpPath);
            Assert.NotNull(loaded);
            Assert.Equal("run_test", loaded!.RunId);
            Assert.Equal(1, loaded.CrisisSolvedSteps);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void LivePkEngine_DefaultsL1Off_LocksInSensitiveWindow_AndPersistsCrossRunLeaderboard()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 5101, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var pk = new LivePkEngine();
        pk.ResetForNewRun();

        // 默认冷启动关闭 L1 有界环境事件
        Assert.False(pk.EnableL1EnvironmentalEvents);
        var denied = pk.SubmitGift(engine, "v1", "测试", LiveSide.Red, LiveGiftTier.High);
        Assert.False(denied.Accepted);
        Assert.Equal("l1_disabled", denied.Code);

        // 开阀后收官敏感窗口（T <= 2.0h）锁定 L1
        pk.EnableL1EnvironmentalEvents = true;
        engine.Step(dtSec: 0.1f, simHoursPerSec: 270f); // 推至 T <= 2.0h
        Assert.True(LivePkEngine.IsInL1SensitiveLockWindow(engine));
        var locked = pk.SubmitGift(engine, "v1", "测试", LiveSide.Red, LiveGiftTier.High);
        Assert.False(locked.Accepted);
        Assert.Equal("l1_locked_window", locked.Code);

        // 免费局间投票与跨局神探榜持久化
        Assert.True(pk.SubmitIntermissionVote("u1", "kaiju"));
        Assert.True(pk.SubmitIntermissionVote("u2", "kaiju"));
        Assert.True(pk.SubmitIntermissionVote("u3", "natural"));
        Assert.Equal("kaiju", pk.ResolveWinningIntermissionOption());

        pk.RecordCrossRunDetectiveHit("慧眼A", 2);
        pk.RecordCrossRunDetectiveHit("慧眼B", 5);
        string lbPath = Path.Combine(Path.GetTempPath(), $"sb_lb_{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(pk.SaveDetectiveLeaderboard(lbPath));
            var pk2 = new LivePkEngine();
            Assert.True(pk2.LoadDetectiveLeaderboard(lbPath));
            var top = pk2.GetCrossRunDetectiveLeaderboard(2);
            Assert.Equal("慧眼B", top[0].MaskedNickname);
            Assert.Equal(5, top[0].Score);
        }
        finally
        {
            if (File.Exists(lbPath)) File.Delete(lbPath);
        }
    }

    [Fact]
    public void NarrativeDirector_HighlightTagger_AndTelemetryCostMetrics_WorkWithoutMutatingSimulation()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 5202, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.Agents[0].CrisisContributionsCount = 2;
        engine.Agents[1].IsKol = true;
        engine.Agents[1].FollowerCount = 3;
        engine.Agents[2].VeteranLessons.Add("前世在极寒局提前备好保温营");
        float origX = engine.Agents[0].X;

        var director = new NarrativeDirector();
        var pool = director.RefreshFocusPool(engine);
        Assert.InRange(pool.Count, 1, NarrativeDirector.MaxFocusPoolSize);
        Assert.True(director.GetTopCallouts().Count <= NarrativeDirector.MaxSimultaneousCallouts);
        Assert.Equal(origX, engine.Agents[0].X); // 只读原则：零修改物理坐标

        director.RecordDecisionTrace(engine, engine.Agents[0], "排查异常", "南门", "持有线索");
        director.RecordCausality(1.5f, "crisis", "步骤1", "+25%", "现场协同验证");
        Assert.Single(director.DecisionTraces);
        Assert.Single(director.CausalityLedger);

        var cards = HighlightTagger.BuildStoryCards(engine, 3);
        Assert.Equal(3, cards.Count);

        var sweep = HighlightTagger.SummarizeSweep(new[]
        {
            (SimulationEndState.DisasterAvertedVictory, 100.0, 12.0, false, 0),
            (SimulationEndState.SurvivorsVictory, 62.5, 18.0, true, 3),
            (SimulationEndState.SurvivorsVictory, 25.0, 21.0, true, 4),
            (SimulationEndState.DisasterVictory, 0.0, 30.0, false, 0)
        });
        Assert.Equal(4, sweep.TotalRuns);
        Assert.Equal(1, sweep.GrandVictoryCount);
        Assert.Equal(1, sweep.SurvivedVictoryCount);
        Assert.Equal(1, sweep.HardVictoryCount);
        Assert.Equal(1, sweep.ExtinctionCount);
        Assert.Equal(3.5, sweep.AvgSabotagePerSaboteurRun);

        // 遥测复现与成本字段（保持 41 列 CSV 零破坏）
        string tmpDir = Path.Combine(Path.GetTempPath(), $"sb_tel_{Guid.NewGuid():N}");
        try
        {
            var logger = new RunTelemetryLogger(tmpDir, "test-model", "Cloud")
            {
                PromptSha256 = LockedStaticPromptSha256
            };
            logger.BeginRun(engine, "test-model", "Cloud", "测试灾害");
            logger.LogLlmDone(0.5f, 27.5f, new LlmCallTelemetry(0, "甲", 0.5, 1.5, 2.0, false, false, true, false, true, null, 1200, 180, 900, 1), 0.23f, 0.05f);
            logger.LogLlmDone(1.0f, 27.0f, new LlmCallTelemetry(1, "乙", 0.8, 3.2, 4.0, false, false, true, false, false, null, 1000, 150, 500, 0), 0.23f, 0.10f);
            Assert.True(logger.FinalizeRun(engine, manualAbort: false));

            string[] csvLines = File.ReadAllLines(logger.SummaryCsvPath, Encoding.UTF8);
            Assert.Equal(41, csvLines[0].Split(',').Length);

            string lastJsonl = File.ReadLines(logger.JsonlPath, Encoding.UTF8).Last();
            using var doc = JsonDocument.Parse(lastJsonl);
            var root = doc.RootElement;
            Assert.Equal("run_end", root.GetProperty("event").GetString());
            Assert.Equal(LockedStaticPromptSha256, root.GetProperty("promptSha256").GetString());
            Assert.Equal(2200, root.GetProperty("inputTokensTotal").GetInt64());
            Assert.Equal(330, root.GetProperty("outputTokensTotal").GetInt64());
            Assert.Equal(1400, root.GetProperty("cachedTokensTotal").GetInt64());
            Assert.Equal(4.0, root.GetProperty("p95LatencySec").GetDouble());

            var clips = HighlightTagger.TagHighlightsFromJsonl(logger.JsonlPath);
            Assert.Contains(clips, c => c.EventType == "run_end");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void SseUsageExtraction_SupportsOpenAiIncludeUsageFinalChunk_AndDeepSeekCacheHit()
    {
        string sse = string.Join("\n", new[]
        {
            "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"\\\"speech\\\":\\\"你好\\\"}\"}}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1250,\"completion_tokens\":88,\"prompt_tokens_details\":{\"cached_tokens\":1024}}}",
            "data: [DONE]"
        });
        var stats = new DualTrackLLMClient.SseUsageStats();
        string text = DualTrackLLMClient.ParseSseRawText(sse, 0, null, stats);
        Assert.Contains("你好", text);
        Assert.Equal(1250, stats.InputTokens);
        Assert.Equal(88, stats.OutputTokens);
        Assert.Equal(1024, stats.CachedTokens);

        var dsStats = new DualTrackLLMClient.SseUsageStats();
        Assert.True(DualTrackLLMClient.TryExtractUsageFromJson(
            "{\"usage\":{\"prompt_tokens\":900,\"completion_tokens\":60,\"prompt_cache_hit_tokens\":768}}",
            dsStats));
        Assert.Equal(768, dsStats.CachedTokens);
    }

    [Fact]
    public void CloudApiKeyRing_SupportsLightweightModelOverride_ForCostDegradeL2()
    {
        var ring = new CloudApiKeyRing(
            "https://integrate.api.nvidia.com/v1",
            new[] { "sk-key-1", "sk-key-2" },
            new[] { "primary-120b", "lightweight-8b" });

        Assert.Equal("primary-120b", ring.ActiveModel);
        Assert.Equal("lightweight-8b", ring.LightweightModel);
        var normalLease = ring.AcquireNextSlot();
        Assert.NotNull(normalLease);
        Assert.Equal("primary-120b", normalLease!.Model);

        var lightLease = ring.AcquireNextSlot(modelOverride: ring.LightweightModel);
        Assert.NotNull(lightLease);
        Assert.Equal("lightweight-8b", lightLease!.Model);
    }

    [Fact]
    public void AutoDirector_AppliesNarrativeFocusPoolWeights_WithoutMutatingSimulation()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 5303, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        foreach (var a in engine.Agents)
        {
            a.VisualPose = Core.Simulation.Agents.NpcVisualPose.Working;
            a.TaskWorkAnimTimerSec = 5f;
        }
        var target = engine.Agents[7];
        var director = new Core.Simulation.Broadcast.AutoDirector();
        director.UpdateNarrativeFocusPool(new Dictionary<int, int> { [target.Id] = 80 });
        Assert.True(director.Tick(engine, 70f, preferredSpeakerNpcId: -1, out _)); // 触发首轮全景后推进
        director.ResumeImmediately();
        Assert.True(director.Tick(engine, 20f, preferredSpeakerNpcId: -1, out var shot));
        Assert.NotNull(shot);
        Assert.Equal(target.Id, shot!.TargetNpcId);
    }

    [Fact]
    public void AutoDirector_DoesNotGetStuckOnHelipadDuringReadyBoarding()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 5404, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.Helipad.State = Core.Simulation.World.EvacAircraftState.ReadyBoarding;
        engine.Helipad.FuelPercent = 100f;
        engine.Helipad.IsInspected = true;
        engine.Helipad.BoardedNpcIds.Add(engine.Agents[0].Id);

        var director = new Core.Simulation.Broadcast.AutoDirector();
        Assert.True(director.Tick(engine, 1f, preferredSpeakerNpcId: -1, out var firstShot));
        Assert.Equal(Core.Simulation.Broadcast.DirectorShotKind.HelipadFocus, firstShot!.Kind);

        // 驻留 12s 到期后必须离开停机坪切给城里其他市民，严禁死锁！
        Assert.True(director.Tick(engine, 13f, preferredSpeakerNpcId: -1, out var secondShot));
        Assert.NotEqual(Core.Simulation.Broadcast.DirectorShotKind.HelipadFocus, secondShot!.Kind);
    }

    [Fact]
    public void SimulationEngine_EndsImmediatelyWhenOnlyEscapedSurvivorsRemain()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 5505, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        engine.Agents[0].HasEscapedRegion = true;
        for (int i = 1; i < engine.Agents.Count; i++)
            engine.Agents[i].Health = 0f;

        engine.Step(dtSec: 0.05f, simHoursPerSec: 0f);
        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.SurvivorsVictory, engine.EndState);
        Assert.Equal(1, engine.AliveCount);
    }

    [Fact]
    public void AutoDirector_TriggerHeliTakeoffShot_SetsHeliTakeoffKindAndPullbackZoom()
    {
        var director = new Core.Simulation.Broadcast.AutoDirector();
        Assert.True(director.TriggerHeliTakeoffShot(90f, -90f));
        Assert.NotNull(director.CurrentShot);
        Assert.Equal(Core.Simulation.Broadcast.DirectorShotKind.HeliTakeoff, director.CurrentShot!.Kind);
        Assert.True(director.CurrentShot.EndZoomDistanceMeters > director.CurrentShot.ZoomDistanceMeters);
        Assert.True(director.CurrentShot.HoldDurationSec >= 9.0f);
    }

    [Fact]
    public void AutoDirector_OnsetOpensWideThenCutsToNpcCloseup()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 5606, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var director = new Core.Simulation.Broadcast.AutoDirector();
        var plan = DisasterOnsetRouter.BuildPlan(DisasterOnsetCinematicState.OnsetStrike, engine.Disasters, engine.Layout);

        Assert.True(director.TriggerOnsetCinematicShot(plan));
        Assert.Equal(Core.Simulation.Broadcast.DirectorShotKind.OnsetCinematic, director.CurrentShot!.Kind);
        Assert.True(director.CurrentShot.ZoomDistanceMeters >= 345f);
        Assert.True(director.CurrentShot.EndZoomDistanceMeters < director.CurrentShot.ZoomDistanceMeters);

        // 广角演出结束必须跳过全景/停机坪，立即切向目击 NPC 特写
        Assert.True(director.Tick(engine, 12f, preferredSpeakerNpcId: engine.Agents[3].Id, out var followShot));
        Assert.NotNull(followShot);
        Assert.Equal(Core.Simulation.Broadcast.DirectorShotKind.NpcCloseup, followShot!.Kind);
    }

    [Fact]
    public void CitizensFleeInstinctivelyWhenKaijuIsClose_EvenIfHoldingAtSupermarket()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 5707, maxKols: 3);
        var km = new KaijuInvasionModule(seed: 5707, forcedArchetype: KaijuArchetypeId.BreathTitan);
        var engine = new SimulationEngine(cfg, km);

        // 触发灾爆使巨兽登场，并把 0 号市民与巨蜥摆到 35m 贴脸距离
        engine.Step(dtSec: 0.1f, simHoursPerSec: 300f);
        Assert.True(km.IsActive);
        var k = km.Kaijus[0];
        var npc = engine.Agents[0];
        npc.X = k.X + 32f;
        npc.Z = k.Z;
        npc.CurrentAction = Core.Simulation.Agents.ActionType.HoardSupplies;
        npc.MovePlan = new Core.Simulation.Crises.AutonomousMovePlan
        {
            Mode = Core.Simulation.Crises.MoveMode.Hold,
            Reason = "原计划留守"
        };
        float startDist = MathF.Sqrt((npc.X - k.X) * (npc.X - k.X) + (npc.Z - k.Z) * (npc.Z - k.Z));

        for (int i = 0; i < 15; i++)
            engine.Step(dtSec: 0.1f, simHoursPerSec: 0f);

        float endDist = MathF.Sqrt((npc.X - k.X) * (npc.X - k.X) + (npc.Z - k.Z) * (npc.Z - k.Z));
        Assert.True(endDist > startDist + 1.5f, $"贴脸巨兽后市民应本能远离逃跑 (start={startDist:F1}m, end={endDist:F1}m)");
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_Sha256StillLocked()
    {
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal(LockedStaticPromptSha256, sha);
    }
}
