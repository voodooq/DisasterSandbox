using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 2026-12-30 NVIDIA NIM 24人Ⅳ级局黑匣子回归测试：
/// 1. 灾爆后物理时钟钳制（60s 现实时间严格落在 0.8h–1.8h，杜绝 13.6s 飙 4.08h）；
/// 2. 内奸 sabotageAction 容错别名解析、强引导 secretAgenda 与 saboteur_turn 诊断埋点；
/// 3. 海啸/水灾蓝图与噪点关键词隔离（禁串台燃气/阻燃/防火）及跨步复读硬拦截；
/// 4. StaticSingleStreamingSystemPrompt 字节级 SHA-256 锁定。
/// </summary>
public sealed class NimRunBugfixTests
{
    private const string LockedStaticPromptSha256 = "FD59E1AB42E1A8D0BBF7DD30E17988FD941FE74AE1417EE2A4E3FC33BE92761D";

    [Fact]
    public void PostDisasterClock_IsClampedTo0Point8To1Point8HoursPerRealMinute()
    {
        float hpsDefault = LlmRuntimeOptionResolver.ComputePostDisasterSimHoursPerSec();
        float hpsTooFast = LlmRuntimeOptionResolver.ComputePostDisasterSimHoursPerSec(requestedHoursPerMin: 18.0f);
        float hpsTooSlow = LlmRuntimeOptionResolver.ComputePostDisasterSimHoursPerSec(requestedHoursPerMin: 0.2f);

        Assert.InRange(hpsDefault * 60f, 0.8f, 1.8f);
        Assert.InRange(hpsTooFast * 60f, 0.8f, 1.8f);
        Assert.InRange(hpsTooSlow * 60f, 0.8f, 1.8f);

        // 模拟真实灾爆后跑满 60s（20Hz × 1200 步）确认时间推进严格在 0.8h–1.8h 区间内
        var cfg = new WorldScaleConfig
        {
            Preset = WorldPreset.SmallTown,
            Seed = 303,
            MapSizeMeters = 580f,
            PopulationCount = 24,
            VehicleCount = 12,
            SpatialBucketSize = 20f,
            GridResolution = 24,
            NavigationResolution = 96,
            CountdownHours = 0f,
            PostDisasterHours = 10f,
            MaxKols = 5,
            PureAiMode = true,
            IntensityPreset = DisasterIntensityPreset.HighRiskApocalypse,
            SaboteurMode = SaboteurMode.Off
        };
        var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { new FireDisasterModule() });
        engine.UseThoughtQuotaClock = true;
        float startSimHour = engine.ElapsedSimHours;

        for (int i = 0; i < 1200; i++)
            engine.Step(1f / 20f, simHoursPerSec: hpsDefault);

        float advanced = engine.ElapsedSimHours - startSimHour;
        Assert.InRange(advanced, 0.8f, 1.8f);
    }

    [Fact]
    public async Task SabotageAction_AliasParsing_AndSaboteurTurnTelemetry_WorkCleanly()
    {
        // 验证 type->action, fakeClue->clue, targetNpcId->targetId, reason->note 别名及大小写/连字符容错
        const string payloadJson =
            "{\"id\":0,\"monologue\":\"先伪装误导一下\",\"speech\":\"我去再核对一下东郊监测读数\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"skeptic_eye\",\"movePlan\":{\"mode\":\"hold\",\"reason\":\"观察\"},\"sabotageAction\":{\"action\":\"Poison-Clue\",\"targetId\":2,\"clue\":\"东郊水位仪显示潮峰已退散疑为虚惊\",\"note\":\"制造误判拖延封闸\"}}";

        var handler = new StubSseHandler(payloadJson);
        var cloudEp = new LLMTrackEndpoint
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeys = new[] { "nvapi-test-key" },
            Model = "nvidia/nemotron-3.5-super-vl-120b-a12b",
            Timeout = TimeSpan.FromSeconds(5)
        };
        using var client = new DualTrackLLMClient(cloud: cloudEp, messageHandler: handler, delayAsyncProvider: (_, _) => Task.CompletedTask);

        var actor = new NPCAgent { Id = 0, Name = "测试员", Occupation = "汽修师傅" };
        var dir = await client.DecideSingleStreamingAsync(actor, "超级海啸倒灌", 1.0f, LLMTrack.CloudHighQuality, new { ok = true }, null, null, null, null, null, 25f, 24, 5, null);
        Assert.NotNull(dir);
        Assert.True(dir!.SabotageOrder.HasValue);
        var sabOrder = dir.SabotageOrder.Value;
        Assert.Equal(SabotageKind.PoisonClue, sabOrder.Kind);
        Assert.Equal(2, sabOrder.TargetNpcId);
        Assert.Equal("东郊水位仪显示潮峰已退散疑为虚惊", sabOrder.FakeClue);
        Assert.Equal("制造误判拖延封闸", sabOrder.Reason);

        // 验证 secretAgenda 强引导不再含“暂隐忍或真心悔改”软化词
        actor.HiddenMotive = SaboteurMotive.DoomsdayAcceleration;
        string agendaJson = JsonSerializer.Serialize(SaboteurHelper.BuildPrivateSecretAgenda(actor, 3.0f, 25.0f, hasActiveStepOrDeployment: true));
        Assert.DoesNotContain("暂隐忍或真心悔改", agendaJson, StringComparison.Ordinal);
        Assert.Contains("poison_clue", agendaJson, StringComparison.Ordinal);
        Assert.Contains("sabotage_progress", agendaJson, StringComparison.Ordinal);

        // 验证 saboteur_turn 诊断事件与拒因落盘
        string tmpDir = Path.Combine(Path.GetTempPath(), $"sandbox_sab_diag_{Guid.NewGuid():N}");
        try
        {
            var logger = new RunTelemetryLogger(tmpDir, "nemotron-test", "Cloud");
            var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 404, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, SaboteurMode.FixedTwo);
            var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { new FireDisasterModule() }) { TelemetryLogger = logger };
            logger.BeginRun(engine, disasterTitle: "测试灾");

            var sab = engine.Agents.First(a => a.IsSaboteur);
            bool ok = engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageHelipad, null, "", "远距试探"), out string rej);
            Assert.False(ok);
            Assert.Equal("too_far_from_helipad", rej);
            logger.LogSaboteurTurn(engine.ElapsedSimHours, engine.RemainingCountdownHours, sab.Id, sab.Name, true, "SabotageHelipad", ok, rej);
            logger.FinalizeRun(engine, manualAbort: false);

            string jsonl = File.ReadAllText(logger.JsonlPath, Encoding.UTF8);
            Assert.Contains("\"event\":\"saboteur_turn\"", jsonl, StringComparison.Ordinal);
            Assert.Contains("\"rejectedReason\":\"too_far_from_helipad\"", jsonl, StringComparison.Ordinal);
            Assert.Contains("\"saboteurTurnsEmitted\":1", jsonl, StringComparison.Ordinal);
            Assert.Contains("\"saboteurTurnsRejected\":1", jsonl, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void TsunamiBlueprint_DoesNotLeakGasFireTerms_AndBlocksCrossStepRepeat()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 505, maxKols: 5, DisasterIntensityPreset.AbyssTier4, SaboteurMode.Off);
        var tsunami = new ProceduralDisasterModule(new DynamicDisasterProfile
        {
            Name = "超级海啸倒灌",
            CoverageRatio = 0.90f,
            KineticShock = 0.85f,
            ThermalExtreme = 0.70f,
            SupplySpoilage = 0.65f,
            FireHeat = 0.0f
        }, seed: 505);
        var engine = new SimulationEngine(cfg, disasters: new IDisasterModule[] { tsunami });

        var spec = CrisisComplexityCalculator.Evaluate(engine.Disasters);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("超级海啸倒灌", engine.Agents, seed: 505);
        plan.EnsureSpecCompliance(spec, engine.Agents, seed: 505);
        engine.InstallCrisisPlan(plan);

        // 所有步骤目标、方法与噪点严禁串台到燃气/阻燃/防火模板！
        string allText = string.Join(" | ", plan.Steps.Select(s => $"{s.GoalTitle} {s.SecretMethodSummary} {s.UnlockClueOnComplete}"))
                         + " | " + string.Join(" | ", plan.InitialClues.Select(c => c.ClueText));
        Assert.DoesNotContain("燃气", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("阻燃", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("防火隔离带", allText, StringComparison.Ordinal);
        Assert.Contains("防波堤", allText, StringComparison.Ordinal);

        // 模拟步 1 已采纳“联合专家核验防波堤监测数据定位主闸口”，之后切到步 2~5 复读同一话术必须被引擎硬拦截！
        var a1 = engine.Agents[0];
        var a2 = engine.Agents[1];
        string step1Approach = "联合工程师核验防波堤沿岸水位计与主闸口数据锁定倒灌点";
        Assert.True(engine.ApplyCrisisAttemptEvaluation(a1, step1Approach, new CrisisEvaluationResult(true, false, 18, "有效推进防波堤排查", null, 1)) || plan.Steps[0].ProgressPercent > 0);
        Assert.True(plan.AcceptedApproachesByStep.ContainsKey(1));

        // 强制将步 1 标为完成以进入步 2 测试跨步复读拦截
        plan.Steps[0].ProgressPercent = 100;
        plan.Steps[0].IsSolved = true;

        Assert.True(plan.IsCrossStepRepeatedApproach(2, "联合工程师核验防波堤沿岸水位计与主闸口数据锁定倒灌位置", out int prevStep));
        Assert.Equal(1, prevStep);

        int beforeStep2 = plan.Steps[1].ProgressPercent;
        engine.ApplyCrisisAttemptEvaluation(a2, "联合工程师核验防波堤沿岸水位计与主闸口数据锁定倒灌位置", new CrisisEvaluationResult(true, false, 18, "放水测试", null, 2));
        Assert.Equal(beforeStep2, plan.Steps[1].ProgressPercent);
        Assert.Contains("跨步复读拦截", plan.AttemptHistory[0].Feedback, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_Sha256RemainsLocked()
    {
        string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal(LockedStaticPromptSha256, actual);
    }

    private sealed class StubSseHandler(string jsonContent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string line = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = jsonContent } } } });
            string sse = $"data: {line}\n\ndata: [DONE]\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(resp);
        }
    }
}
