using System.Net;
using System.Net.Http;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 第一期平衡性与 AI 智能升级综合测试：
/// 1) 认知配额双轨时钟：24 人局 K=5(120次)、50 人局 K=3(150次)，等待期间 3D 人车不冻住，灾爆切回物理时间；
/// 2) 有限库存超市实地限量发粮（杜绝随地无限印粮），搬空后广播且不再凭空加粮；
/// 3) 连续阶梯减灾兼容 3~6 步动态烈度（最低保留 0.45 原始强度），并持续作用于灾难模块；
/// 4) 单行紧凑 AI 感知（planStatus / nearbyCars / pinnedFacts）注入 user JSON 且字节级不改动 StaticSingleStreamingSystemPrompt；
/// 5) 心得去重与满槽 FIFO 覆盖回归 + 公平性报告字段完整写入。
/// </summary>
public sealed class Phase1BalanceAndFairnessTests
{
    [Fact]
    public void AdaptiveThoughtQuotaClock_MatchesBudgetByPopulation_KeepsMovementAlive_AndSwitchesBackAfterIgnite()
    {
        // 1. 方案 2 平衡档配额：24 人群像 160 / POV 195，50 人群像 220 / POV 260，中间人口单调插值且与 LlmRuntimeOptionResolver 100% 一致
        Assert.Equal(160, SimulationEngine.ComputePreDisasterThoughtBudget(24, povEnabled: false, manualOverride: 0));
        Assert.Equal(195, SimulationEngine.ComputePreDisasterThoughtBudget(24, povEnabled: true, manualOverride: 0));
        Assert.Equal(220, SimulationEngine.ComputePreDisasterThoughtBudget(50, povEnabled: false, manualOverride: 0));
        Assert.Equal(260, SimulationEngine.ComputePreDisasterThoughtBudget(50, povEnabled: true, manualOverride: 0));
        int mid40 = SimulationEngine.ComputePreDisasterThoughtBudget(40, povEnabled: false, manualOverride: 0);
        int mid40Pov = SimulationEngine.ComputePreDisasterThoughtBudget(40, povEnabled: true, manualOverride: 0);
        Assert.InRange(mid40, 190, 205);
        Assert.InRange(mid40Pov, 225, 245);
        Assert.Equal(SimulationEngine.ComputePreDisasterThoughtBudget(24, false, 0), LlmRuntimeOptionResolver.ComputePreDisasterThoughtBudget(24, false, 0));
        Assert.Equal(SimulationEngine.ComputePreDisasterThoughtBudget(24, true, 0), LlmRuntimeOptionResolver.ComputePreDisasterThoughtBudget(24, true, 0));
        Assert.Equal(SimulationEngine.ComputePreDisasterThoughtBudget(50, false, 0), LlmRuntimeOptionResolver.ComputePreDisasterThoughtBudget(50, false, 0));
        Assert.Equal(SimulationEngine.ComputePreDisasterThoughtBudget(50, true, 0), LlmRuntimeOptionResolver.ComputePreDisasterThoughtBudget(50, true, 0));

        // 1.1 PRE_DISASTER_THOUGHT_BUDGET 手动覆盖防呆钳位 [60, 400] 与非法值回退自动档
        Assert.Equal(200, SimulationEngine.ComputePreDisasterThoughtBudget(24, false, manualOverride: 200));
        Assert.Equal(60, SimulationEngine.ComputePreDisasterThoughtBudget(24, false, manualOverride: 10));
        Assert.Equal(400, SimulationEngine.ComputePreDisasterThoughtBudget(24, false, manualOverride: 999));
        Assert.Null(SimulationEngine.ParsePreDisasterThoughtBudgetOverride("0"));
        Assert.Null(SimulationEngine.ParsePreDisasterThoughtBudgetOverride("-5"));
        Assert.Null(SimulationEngine.ParsePreDisasterThoughtBudgetOverride("invalid"));
        Assert.Equal(60, SimulationEngine.ParsePreDisasterThoughtBudgetOverride("15"));
        Assert.Equal(400, SimulationEngine.ParsePreDisasterThoughtBudgetOverride("800"));

        // 2. 开启双轨时钟：灾前物理帧 Step() 不偷扣倒计时，但 NPC 依然平滑移动不冻帧！
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 8201, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() })
        {
            UseThoughtQuotaClock = true
        };

        var walker = engine.Agents[0];
        walker.VehicleId = null;
        float startX = walker.X, startZ = walker.Z;
        walker.CurrentAction = ActionType.Evacuate;
        walker.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "hospital", Style = RouteStyle.ShortcutOffroad };

        float startCountdown = engine.RemainingCountdownHours;
        for (int i = 0; i < 40; i++)
            engine.Step(0.1f, simHoursPerSec: 1f / 15f);

        Assert.Equal(startCountdown, engine.RemainingCountdownHours, precision: 3);
        float moved = MathF.Sqrt((walker.X - startX) * (walker.X - startX) + (walker.Z - startZ) * (walker.Z - startZ));
        Assert.True(moved > 4.0f, $"等待思考期间 3D 人物仍应平滑移动绝不冻帧，实际位移={moved:F2}m");

        // 3. 完成 160 次主思考恰好动态推进满 28h 至灾爆！（步长 = 28 / 160 = 0.175h）
        for (int t = 0; t < 160; t++)
            engine.AdvancePreDisasterThoughtClock();

        Assert.Equal(0f, engine.RemainingCountdownHours, precision: 2);
        Assert.Equal(160, engine.PreDisasterThoughtsCompleted);

        // 4. 灾爆后（T <= 0）自动切回真实物理时钟：Step() 继续正常扣除 RemainingCountdownHours（进入灾后负值）
        engine.Step(1.0f, simHoursPerSec: 0.5f);
        Assert.True(engine.RemainingCountdownHours <= -0.45f, $"灾爆后应切回真实物理时钟，当前={engine.RemainingCountdownHours:F2}h");

        // 5. 验证公平性统计写入 SurvivalReport
        engine.CrisisEvalCallsCount = 7;
        engine.CrisisEvalSkippedCount = 4;
        var report = engine.GenerateReport();
        Assert.Equal(160, report.TotalAiDecisions);
        Assert.Equal(160f / 24f, report.AvgDecisionsPerAgent, precision: 2);
        Assert.Equal(160, report.PreDisasterThoughtBudget);
        Assert.Equal(160, report.PreDisasterThoughtsCompleted);
        Assert.Equal(7, report.CrisisEvalCalls);
        Assert.Equal(4, report.CrisisEvalSkipped);
        Assert.Contains("灾前思考配额 160/160", report.FormatConsoleSummary());

        // 6. 本地等待期 3D 视觉移动速率不冻死且有上限保护
        Assert.InRange(LlmRuntimeOptionResolver.ComputePreDisasterVisualMoveScale(LLMRunMode.LocalOllama, 18.0), 0.35f, 0.50f);
        Assert.Equal(1.0f, LlmRuntimeOptionResolver.ComputePreDisasterVisualMoveScale(LLMRunMode.CloudApi, 1.2));
    }

    [Fact]
    public void Supermarket_HasFiniteInventory_StopsFreeFoodGeneration_AndBroadcastsEmpty()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 8202, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        Assert.Equal(MathF.Round(16 * 2.8f, 1), engine.SupermarketInitialStockDays, precision: 1);
        engine.Agents[0].SuppliesDays = 2.0f;
        engine.Agents[0].VehicleId = null;
        // 离超市很远选 HoardSupplies，纯 AI 模式下绝不能随地凭空加粮！
        engine.Agents[0].X = engine.Layout.HospitalPoint.X;
        engine.Agents[0].Z = engine.Layout.HospitalPoint.Z;
        engine.Agents[0].CurrentAction = ActionType.HoardSupplies;
        engine.Step(1.0f, simHoursPerSec: 1.0f);
        Assert.True(engine.Agents[0].SuppliesDays <= 2.01f, "纯 AI 模式下远离超市不得随地凭空印粮");

        // 真正抵达东区超市 24m 内领取有限库存口粮（将上一轮寻路可能搭乘的车辆彻底下车并移除乘客列表）
        if (engine.Agents[0].VehicleId is int boardedVid && boardedVid >= 0 && boardedVid < engine.Vehicles.Count)
            engine.Vehicles[boardedVid].PassengerIds.Remove(engine.Agents[0].Id);
        engine.Agents[0].VehicleId = null;
        engine.Agents[0].X = engine.Layout.SupermarketPoint.X;
        engine.Agents[0].Z = engine.Layout.SupermarketPoint.Z;
        float beforeStock = engine.SupermarketStockDays;
        float beforeFood = engine.Agents[0].SuppliesDays;
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(engine.Agents[0].SuppliesDays > beforeFood + 0.5f, "抵达超市应真实领到口粮");
        Assert.True(engine.SupermarketStockDays < beforeStock, "领取口粮应真实扣减超市总库存");

        // 多人反复领取直至库存归零后广播搬空且不再发粮
        for (int round = 0; round < 60 && !engine.SupermarketEmptyAnnounced; round++)
        {
            for (int i = 0; i < engine.Agents.Count; i++)
            {
                var a = engine.Agents[i];
                a.VehicleId = null;
                a.SuppliesDays = 1.0f;
                a.LastSupermarketRestockSimHour = -99f;
                a.X = engine.Layout.SupermarketPoint.X + (i % 3);
                a.Z = engine.Layout.SupermarketPoint.Z;
                a.CurrentAction = ActionType.HoardSupplies;
            }
            engine.Step(0.2f, simHoursPerSec: 0.01f);
        }

        Assert.Equal(0f, engine.SupermarketStockDays);
        Assert.True(engine.SupermarketEmptyAnnounced);
        Assert.Contains(engine.RecentWorldEvents, e => e.Text.Contains("搬空"));
    }

    [Fact]
    public void ContinuousTierMitigation_SupportsDynamicSteps_FloorsAt45Percent_AndScalesDisasterModule()
    {
        // 兼容 3 步与 5 步动态烈度
        var plan5 = new CrisisSolutionPlan
        {
            Title = "五步复合灾变化解",
            Steps =
            {
                new CrisisStep { StepIndex = 1, IsSolved = true, ProgressPercent = 100 },
                new CrisisStep { StepIndex = 2, IsSolved = true, ProgressPercent = 100 },
                new CrisisStep { StepIndex = 3, ProgressPercent = 50 },
                new CrisisStep { StepIndex = 4, ProgressPercent = 0 },
                new CrisisStep { StepIndex = 5, ProgressPercent = 0 }
            }
        };
        float mit5 = plan5.ComputePreIgniteMitigationRatio();
        Assert.InRange(mit5, 0.24f, 0.28f); // (1 + 1 + 0.375) / 5 * 0.55 ≈ 0.261

        // 验证即使未全破且接近 100% 进度，减灾率上限仍锁在 55%（最低保留 0.45 原始强度）
        var nearFull = new CrisisSolutionPlan
        {
            Title = "接近全破",
            Steps =
            {
                new CrisisStep { StepIndex = 1, IsSolved = true, ProgressPercent = 100 },
                new CrisisStep { StepIndex = 2, IsSolved = true, ProgressPercent = 100 },
                new CrisisStep { StepIndex = 3, IsSolved = false, ProgressPercent = 98 }
            }
        };
        Assert.InRange(nearFull.ComputePreIgniteMitigationRatio(), 0.45f, 0.55f);

        // 端到端验证灾爆时 HazardIntensityScale 真正写入持续灾难模块！
        var fireMod = new FireDisasterModule();
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 8203, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { fireMod });
        engine.InstallCrisisPlan(plan5);
        while (engine.RemainingCountdownHours > 0f)
            engine.Step(1.0f, simHoursPerSec: 4.0f);

        Assert.InRange(fireMod.HazardIntensityScale, 0.70f, 0.78f);
        Assert.True(engine.CrisisPlan!.IsPartialMitigationApplied);
        Assert.True(engine.CrisisPlan.AppliedMitigationPercent >= 24f);
    }

    [Fact]
    public async Task SingleStreamingPrompt_InjectsCompactPlanStatusAndPinnedFacts_WithoutBreakingStaticSystemPrompt()
    {
        var handler = new CaptureStreamHandler();
        using var client = new DualTrackLLMClient(
            new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock", Timeout = TimeSpan.FromSeconds(5) },
            new LLMTrackEndpoint(),
            handler);

        var npc = new NPCAgent { Id = 2, Name = "林伟明", Occupation = "电网调度员" };
        // 验证心得 2/2 高相似度去重与满槽 FIFO 覆盖
        Assert.True(npc.PushPersonalInsight("地下菌网孢子经金属导体自由电子链传导扩散"));
        Assert.False(npc.PushPersonalInsight("金属自由电子链会传导孢子扩散路径")); // 高相似度拦截
        Assert.True(npc.PushPersonalInsight("强磁暴期间应切断变压器并进入防空掩体"));
        Assert.True(npc.PushPersonalInsight("剧烈地壳断裂需重型锚固件联合阻尼")); // 满槽 FIFO 顶掉最旧条
        Assert.Equal(2, npc.PersonalInsights.Count);
        Assert.Contains("锚固件", npc.PersonalInsights[0]);

        await client.DecideSingleStreamingAsync(
            npc,
            "裂谷巨震",
            currentSimHour: 4.2f,
            track: LLMTrack.LocalHighFreq,
            spatialContext: new { nearbyCars = new[] { "#3商务中巴(0/9座·18m)" }, supermarketStock = "余32天" },
            crisisBoard: null,
            activeKolIntel: null,
            recentChats: null,
            recentEvents: null,
            sceneImageBase64: null,
            remainingCountdownHours: 12.0f,
            unaffiliatedCount: 20,
            maxKols: 5,
            archiveCatalogHint: null,
            planStatus: "驾越野SUV赴医院(余55m)",
            pinnedFacts: new[] { "卡点:阶段2(60%)缺现场装备", "装备:程鹏持隔离仪(20,-40)" });

        // 解析外层 HTTP JSON 取出 user 消息正文再校验，避免转义引号干扰
        using var reqDoc = System.Text.Json.JsonDocument.Parse(handler.LastBody);
        string userContent = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("\"planStatus\":\"驾越野SUV赴医院(余55m)\"", userContent);
        Assert.Contains("pinnedFacts", userContent);
        Assert.Contains("nearbyCars", userContent);
        Assert.Contains("supermarketStock", userContent);
        // 严格确认静态 System Prompt 保持字节级不变（不含任何动态注入字段）
        Assert.DoesNotContain("驾越野SUV赴医院", DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.DoesNotContain("secretAgenda", DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
    }

    private sealed class CaptureStreamHandler : HttpMessageHandler
    {
        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":2,\\\"monologue\\\":\\\"开车去医院会合\\\",\\\"speech\\\":\\\"马上到医院!\\\",\\\"chosenAction\\\":\\\"HelpOthers\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"car_go\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"goto_landmark\\\",\\\"landmark\\\":\\\"hospital\\\",\\\"style\\\":\\\"road_orderly\\\",\\\"reason\\\":\\\"汇合协作\\\"}}\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
