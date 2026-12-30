using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class StreamingAndCrisisTests
{
    private sealed class SseStubHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _responder;
        public List<string> CapturedBodies { get; } = new();

        public SseStubHandler(Func<string, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            CapturedBodies.Add(body);
            return _responder(body);
        }
    }

    private static HttpResponseMessage BuildSseResponse(params string[] contentChunks)
    {
        var sb = new StringBuilder();
        foreach (string chunk in contentChunks)
        {
            string dataJson = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = chunk } } }
            });
            sb.Append("data: ").AppendLine(dataJson);
            sb.AppendLine();
        }
        sb.AppendLine("data: [DONE]");

        var content = new StringContent(sb.ToString(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task DualTrackLLMClient_DecideSingleStreamingAsync_ParsesSseChunksAndFiresPartialCallbacks()
    {
        var handler = new SseStubHandler(_ => BuildSseResponse(
            "{\"id\":2,\"persona\":\"冷静严谨的医生\",",
            "\"monologue\":\"异常血样需立刻找",
            "通信工程师核对\",",
            "\"speech\":\"工程师在哪？我有医院关键线索！\",",
            "\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"craft_idea\",",
            "\"movePlan\":{\"mode\":\"goto_npc\",\"targetNpcId\":5,\"style\":\"shortcut_offroad\",\"reason\":\"找专家会面\"},",
            "\"shareClue\":\"西区医院出现神秘高热样本\",",
            "\"crisisAction\":{\"approach\":\"在医院化验并联合工程师比对异常读数\",\"partnerNpcId\":5}}"
        ));

        using var client = new DualTrackLLMClient(messageHandler: handler);
        var npc = new NPCAgent { Id = 2, Name = "林超", Occupation = "急诊科医生" };
        npc.KnownClues.Add("西区医院出现神秘高热样本");

        var partialMonologues = new List<string>();
        var partialSpeeches = new List<string>();

        var dir = await client.DecideSingleStreamingAsync(
            npc,
            "未知致命瘟疫",
            currentSimHour: 2.0f,
            LLMTrack.LocalHighFreq,
            spatialContext: new { myPos = new[] { 10, 20 }, myZone = "城区" },
            crisisBoard: new { solvedSteps = "0/3" },
            activeKolIntel: null,
            recentChats: null,
            recentEvents: null,
            sceneImageBase64: null,
            remainingCountdownHours: 25f,
            unaffiliatedCount: 49,
            maxKols: 5,
            archiveCatalogHint: null,
            onStreamPartial: (_, mono, sp) =>
            {
                if (!string.IsNullOrEmpty(mono)) partialMonologues.Add(mono);
                if (!string.IsNullOrEmpty(sp)) partialSpeeches.Add(sp);
            });

        Assert.NotNull(dir);
        Assert.Contains("\"stream\":true", handler.CapturedBodies[0]);
        Assert.NotEmpty(partialMonologues);
        Assert.NotEmpty(partialSpeeches);
        Assert.Equal("工程师在哪？我有医院关键线索！", dir!.SpeechBubble);
        Assert.Equal(ActionType.HelpOthers, dir.ChosenAction);
        Assert.NotNull(dir.MovePlan);
        Assert.Equal(MoveMode.GotoNpc, dir.MovePlan!.Mode);
        Assert.Equal(5, dir.MovePlan.TargetNpcId);
        Assert.Equal(RouteStyle.ShortcutOffroad, dir.MovePlan.Style);
        Assert.Equal("西区医院出现神秘高热样本", dir.SharedClue);
        Assert.NotNull(dir.CrisisAction);
        Assert.Equal(5, dir.CrisisAction!.PartnerNpcId);
    }

    [Fact]
    public async Task DualTrackLLMClient_GenerateCrisisPlanAndEvaluateAttempt_WorksEndToEnd()
    {
        int call = 0;
        var handler = new SseStubHandler(_ =>
        {
            call++;
            string inner = call == 1
                ? """
                  {"title":"误判防空频段外交停火案","secretRootCause":"敌方雷达误将城区识别为武装据点",
                   "steps":[
                     {"stepIndex":1,"goalTitle":"破译加密警告频段","secretMethod":"通信维修工查明频段","suggestedJobs":"通信维修工","venue":"library","needCollab":false,"needTool":false,"needDiplomacy":false,"unlockClue":"需搭建民用中立应答器"},
                     {"stepIndex":2,"goalTitle":"组装中立应答装置","secretMethod":"工程人员研制信号发射器","suggestedJobs":"通信维修工","venue":"center","needCollab":true,"needTool":true,"needDiplomacy":false,"unlockClue":"需跨派系联合外交停火"},
                     {"stepIndex":3,"goalTitle":"发起外交和平谈判","secretMethod":"KOL联合签署中立停火电文","suggestedJobs":"记者","venue":"center","needCollab":true,"needTool":false,"needDiplomacy":true,"unlockClue":"轰炸取消"}
                   ],
                   "initialClues":[
                     {"jobKeyword":"通","clue":"无线电台收到重复加密识别码"},
                     {"jobKeyword":"记","clue":"外部频道质疑本城存在重武装"}
                   ]}
                  """
                : """{"advanced":true,"stepCompleted":true,"progressDelta":100,"feedback":"精准破译了防空频段","unlockedClue":"需尽快组装民用中立识别应答器"}""";

            string resp = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = inner } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        });

        using var client = new DualTrackLLMClient(messageHandler: handler);
        var plan = await client.GenerateCrisisPlanAsync("战争与城区轰炸", new[] { "通信维修工", "财经记者", "急诊科医生" }, seed: 999);
        Assert.NotNull(plan);
        Assert.True(plan!.GeneratedByLlm);
        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal(2, plan.InitialClues.Count);

        var eval = await client.EvaluateCrisisAttemptAsync(
            plan,
            plan.Steps[0],
            new NPCAgent { Id = 0, Name = "周工", Occupation = "通信维修工" },
            "在资料馆比对无线电加密识别码",
            "区域:中心资料馆");

        Assert.NotNull(eval);
        Assert.True(eval!.StepCompleted);
        Assert.Equal(100, eval.ProgressDelta);
    }

    [Fact]
    public void SimulationEngine_AutonomousMovePlan_AndFaceToFaceClueExchange_Work()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 701, maxKols: 5);
        var engine = new SimulationEngine(cfg, new PlagueDisasterModule());
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("未知致命瘟疫", engine.Agents, 701);
        engine.InstallCrisisPlan(plan);

        // NPC 0 自主选择抄近道前往自由坐标 (80, 40)
        var explorer = engine.Agents[0];
        explorer.VehicleId = null;
        explorer.X = 10f;
        explorer.Z = 40f;
        engine.ApplyAiActionDecision(explorer, ActionType.HelpOthers, null, new AutonomousMovePlan
        {
            Mode = MoveMode.GotoPoint,
            TargetX = 80f,
            TargetZ = 40f,
            Style = RouteStyle.ShortcutOffroad,
            Reason = "抄近道探查东侧异常"
        });

        float startX = explorer.X;
        for (int i = 0; i < 20; i++) engine.Step(0.1f);
        Assert.True(explorer.X > startX + 2.0f, "抄近道自由坐标移动应推动 NPC 朝目标 X=80 前进");

        // NPC 1 持有私有线索，主动找 NPC 2 面对面碰头后自动互通线索
        var holder = engine.Agents[1];
        var receiver = engine.Agents[2];
        holder.VehicleId = null;
        receiver.VehicleId = null;
        holder.KnownClues.Clear();
        receiver.KnownClues.Clear();
        holder.KnownClues.Add("医院冷链存在异常泄露");
        holder.X = 20f; holder.Z = 20f;
        receiver.X = 26f; receiver.Z = 22f;

        for (int i = 0; i < 6; i++) engine.Step(0.5f);

        Assert.Contains("医院冷链存在异常泄露", receiver.KnownClues);
        Assert.Contains("医院冷链存在异常泄露", plan.DiscoveredClues);
    }

    [Fact]
    public void SimulationEngine_CompletingAllCrisisSteps_TriggersDisasterAvertedVictory()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 702, maxKols: 5);
        var engine = new SimulationEngine(cfg, new WarBombingModule());
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("战争与城区轰炸", engine.Agents, 702);
        engine.InstallCrisisPlan(plan);

        var h0 = engine.Agents[0];
        var h1 = engine.Agents[1];
        var h2 = engine.Agents[2];
        h0.EquippedTool = new CraftedTool { Name = "民用中立应答器", MobilityUtility = 0.8f };
        h1.EquippedTool = new CraftedTool { Name = "频谱探测仪", BlastShielding = 0.6f };
        h2.EquippedTool = new CraftedTool { Name = "备用电源箱", MobilityUtility = 0.6f };
        h0.IsKol = true;
        h0.FollowerCount = 3;
        h1.FollowingKolId = h0.Id;
        h2.FollowingKolId = h0.Id;
        h0.X = 0f; h0.Z = 0f;
        h1.X = 5f; h1.Z = 0f;
        h2.X = 10f; h2.Z = 0f;
        // 预先公开本局初始有效线索，满足每步 >40% 线索发掘前置门槛
        foreach (var cl in plan.InitialClues)
            if (!cl.IsNoise)
                plan.TryAddPublicClue(cl.ClueText);
        string[] distinctStepActions =
        {
            "核查异常源头数据与仪表读数",
            "研制对症物理阻断与防护装备",
            "统筹社区队伍开展协同封控部署",
            "复核次生节点确保分流渠道畅通",
            "完成多点联调验证并交付终局执行"
        };
        for (int s = 0; s < plan.Steps.Count; s++)
        {
            // 具备线索、现场实体装备与跨人协作及 KOL 统一领队门槛：多人接力推进并触发最终物理部署倒计时
            NPCAgent[] team = { h0, h1, h2, h0, h1 };
            string stepAction = distinctStepActions[s % distinctStepActions.Length];
            bool done = false;
            for (int r = 0; r < team.Length && !done; r++)
            {
                done = engine.ApplyCrisisAttemptEvaluation(
                    team[r],
                    $"{stepAction}（接力环节{r + 1}）",
                    new CrisisEvaluationResult(true, true, 100, $"第{s + 1}步推进{r + 1}", null, MatchedStepIndex: s + 1));
            }
            Assert.True(done);
        }

        // 最后一步方案敲定后必须进入真实物理部署倒计时，绝不 0 秒瞬间获胜！
        Assert.True(plan.FinalDeploymentActive);
        Assert.Equal(SimulationEndState.Running, engine.EndState);

        // 推进模拟时钟完成物理部署倒计时 -> 宣告灾前化解大捷！
        for (int t = 0; t < 80 && !engine.IsCompleted; t++)
            engine.Step(0.5f, simHoursPerSec: 0.4f);

        Assert.True(plan.IsFullySolved);
        Assert.Equal(SimulationEndState.DisasterAvertedVictory, engine.EndState);
        Assert.True(engine.IsCompleted);

        var report = engine.GenerateReport();
        Assert.Equal(SimulationEndState.DisasterAvertedVictory, report.EndState);
        Assert.Equal(plan.TotalStepCount, report.CrisisSolvedSteps);
        Assert.NotEmpty(report.CrisisSecretRevealLines);
    }

    [Fact]
    public async Task LLMScheduler_StreamingSingleMode_DispatchesOneNpcAtATime()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 703, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.InstallCrisisPlan(CrisisSolutionPlan.CreateRandomizedFallback("城市特大火灾", engine.Agents, 703));

        var handler = new SseStubHandler(_ => BuildSseResponse(
            "{\"id\":0,\"monologue\":\"先去中心广场看看\",\"speech\":\"大家冷静，先核实隐患！\",",
            "\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"salute_rally\",",
            "\"movePlan\":{\"mode\":\"goto_landmark\",\"landmark\":\"library\",\"style\":\"road_orderly\"}}"
        ));

        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxBatchWaitSeconds = 0.1
        })
        {
            Mode = LLMRunMode.LocalOllama,
            UseStreamingSingleMode = true
        };
        scheduler.ResetForNewSimulation(engine);

        int streamUpdates = 0;
        scheduler.OnStreamThinkingUpdated += _ => streamUpdates++;

        scheduler.RequestPlayerFocusedNpc(0, "单人流式测试", forceBypassCooldown: true);
        scheduler.Tick(engine, "城市特大火灾", 0.1f);

        for (int w = 0; w < 25 && engine.Agents[0].AiDecisionCount == 0; w++)
        {
            await Task.Delay(25);
            scheduler.Tick(engine, "城市特大火灾", 0.05f);
        }

        Assert.Equal(1, engine.Agents[0].AiDecisionCount);
        Assert.True(streamUpdates >= 2, "流式单人推理应触发至少开始与完成回调");
        Assert.NotNull(engine.Agents[0].MovePlan);
        Assert.Equal(MoveMode.GotoLandmark, engine.Agents[0].MovePlan!.Mode);
        Assert.Contains("\"stream\":true", handler.CapturedBodies[0]);
    }

    [Fact]
    public void LLMScheduler_TargetedVisionGate_SkipsRoutineTurns_AndTriggersForEvidenceOrLocalRoi()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 704, maxKols: 5);
        var engine = new SimulationEngine(cfg, new WarBombingModule());
        engine.InstallCrisisPlan(CrisisSolutionPlan.CreateRandomizedFallback("战争与城区轰炸", engine.Agents, 704));

        using var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        // 1. 普通市民无碎片线索、远离研究场所、无火情无工具 -> 应返回 None（0 图片极速纯文本）
        var routineNpc = engine.Agents.First(a => a.KnownClues.Count == 0 && a.Role == AgentRole.Civilian);
        routineNpc.X = 180f;
        routineNpc.Z = 180f;
        routineNpc.EquippedTool = null;
        Assert.Equal(TargetedVisionKind.None, scheduler.DetermineTargetedVisionNeed(engine, routineNpc));

        // 2. 持有危机碎片线索的 NPC -> 应精准触发神秘视觉物证图分析
        var clueHolder = engine.Agents.First(a => a.KnownClues.Count > 0);
        Assert.Equal(TargetedVisionKind.CrisisEvidenceArtifact, scheduler.DetermineTargetedVisionNeed(engine, clueHolder));

        // 3. 持有自制特殊物品的普通市民（无线索） -> 应触发 224×224 局部特写 ROI
        routineNpc.EquippedTool = new CraftedTool { Name = "频谱干扰盾", BlastShielding = 0.8f };
        Assert.Equal(TargetedVisionKind.LocalHazardOrItemRoi, scheduler.DetermineTargetedVisionNeed(engine, routineNpc));
    }
}
