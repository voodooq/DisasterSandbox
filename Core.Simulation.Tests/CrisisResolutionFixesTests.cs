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
/// 危机解谜全链路 4 大硬 Bug 修复与调度并发回归测试：
/// 1) 解除线性死锁：前两步可并行/乱序推进，不因第 1 步未破而卡死第 2 步；
/// 2) 解除僵化职业绑定：按真实线索依据 + 物理可执行性评审，不搞唯职业名一刀切；
/// 3) 拦截非解谜日常求生发言误入裁判 + 灾爆后彻底关闭灾前裁判与灾前线索交换；
/// 4) 彻底切断裁判元评语与普通求生独白反向污染公共线索池；
/// 5) 灾前“获取情报即思考”高优插队唤醒 + 完整传入全部保密线索 + 可配置多并发（MaxInFlightRequests = 2）。
/// </summary>
public sealed class CrisisResolutionFixesTests
{
    private static CrisisSolutionPlan BuildThreeStepNanoPlan() => new()
    {
        Title = "噬硅纳米载波阻断案",
        SecretRootCause = "城郊信号塔异常0.3MHz载波驱动噬硅纳米体增殖，需定位发射源并构建电子干扰阻断。",
        DisasterType = "噬硅纳米灰暴",
        GeneratedByLlm = true,
        Steps = new List<CrisisStep>
        {
            new()
            {
                StepIndex = 1,
                GoalTitle = "排查城郊信号塔发射源",
                SecretMethodSummary = "勘查城郊废弃信号塔灼蚀铁门并定位载波发射器",
                SuggestedProfessions = "通信工程师",
                VenueHint = "any",
                RequiresCollaboration = false,
                RequiresToolOrResearch = false,
                RequiresDiplomacy = false,
                UnlockClueOnComplete = "城郊废弃信号塔地下机房存在持续输出0.3MHz的异常载波源"
            },
            new()
            {
                StepIndex = 2,
                GoalTitle = "研制0.3MHz电子干扰阻断装置",
                SecretMethodSummary = "利用0.3MHz载波漂移特性组装电子干扰装置阻断纳米体增殖",
                SuggestedProfessions = "电网工程师",
                VenueHint = "center",
                RequiresCollaboration = true,
                RequiresToolOrResearch = true,
                RequiresDiplomacy = false,
                UnlockClueOnComplete = "实测0.3MHz反向电子干扰波可使噬硅纳米体瞬间失活"
            },
            new()
            {
                StepIndex = 3,
                GoalTitle = "全城协同部署干扰与中和覆盖",
                SecretMethodSummary = "联合各方在中心广场与城郊同步启动干扰发射器完成全城阻断",
                SuggestedProfessions = "协调代表",
                VenueHint = "center",
                RequiresCollaboration = true,
                RequiresToolOrResearch = false,
                RequiresDiplomacy = true,
                UnlockClueOnComplete = "全城反向载波覆盖生效，噬硅纳米灰暴被彻底中和！"
            }
        },
        InitialClues = new List<InitialCrisisClue>
        {
            new("工", "城郊废弃信号塔铁门有诡异灼蚀痕迹，疑似强电磁发射源"),
            new("记", "实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖"),
            new("退", "民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号")
        }
    };

    [Fact]
    public void CrisisPlan_AllowsOutOfOrderStep2Progress_WithoutStep1Solved()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4101, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        // 1. 第 1 步未破时，GetEvaluableSteps 同时开放第 1、2 步（不锁死第 2 步）
        var evalSteps = plan.GetEvaluableSteps();
        Assert.Contains(evalSteps, s => s.StepIndex == 1);
        Assert.Contains(evalSteps, s => s.StepIndex == 2);
        Assert.DoesNotContain(evalSteps, s => s.StepIndex == 3);

        // 2. 退伍工兵（非写死的“电网工程师”）依据 0.3MHz 线索直接攻克第 2 步
        var actor = new NPCAgent { Id = engine.Agents[0].Id, Name = "朱思远", Occupation = "退伍工兵" };
        actor.KnownClues.Add("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        actor.KnownClues.Add("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");

        var detEval = LLMScheduler.EvaluateCrisisAttemptDeterministically(
            evalSteps,
            actor,
            "依据0.3MHz载波频率特性组装电子干扰装置阻断纳米体增殖",
            hasPartner: true);

        Assert.Equal(2, detEval.MatchedStepIndex);
        Assert.True(detEval.Advanced);

        bool completed = engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz电子干扰阻断装置", detEval);
        Assert.True(completed || plan.Steps[1].ProgressPercent >= 40);
        Assert.Equal(0, plan.Steps[0].ProgressPercent); // 未错误累加到第 1 步

        // 若第 2 步攻克，第 3 步也应进入可评估列表
        if (!plan.Steps[1].IsSolved)
        {
            engine.ApplyCrisisAttemptEvaluation(
                actor,
                "完成0.3MHz电子干扰阻断装置验证",
                new CrisisEvaluationResult(true, true, 100, "成功攻克干扰装置", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));
        }

        Assert.True(plan.Steps[1].IsSolved);
        Assert.False(plan.Steps[0].IsSolved);
        Assert.Equal(1, plan.SolvedStepCount);
        Assert.Contains(plan.GetEvaluableSteps(), s => s.StepIndex == 3);
    }

    [Fact]
    public void CrisisFilter_BlocksNonResolutionSurvivalActions_AndBlocksPostIgniteEvaluation()
    {
        // 1. 日常求生发言必须被拦截，不得送入灾前危机裁判
        Assert.False(CrisisSolutionPlan.IsPlausibleCrisisAttempt("申请进入资料馆地下防空洞避难", ActionType.FortifyShelter));
        Assert.False(CrisisSolutionPlan.IsPlausibleCrisisAttempt("给大家分发湿布口罩和三天存粮", ActionType.HelpOthers));
        Assert.False(CrisisSolutionPlan.IsPlausibleCrisisAttempt("去超市抢盐和囤粮准备跑路", ActionType.LootSupplies));
        Assert.False(CrisisSolutionPlan.IsPlausibleCrisisAttempt("带人撤向西区急救站和北山安全区", ActionType.Evacuate));

        // 2. 真正的危机破解/溯源/机理/外交尝试必须放行
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("前往城郊废弃信号塔排查0.3MHz异常载波源头", ActionType.HelpOthers));
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("组装0.3MHz电子干扰装置阻断纳米体增殖", ActionType.HelpOthers));
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("联合各派通过中立电台发起停火外交谈判", ActionType.HelpOthers));

        // 3. 灾爆后（RemainingCountdownHours <= 0）彻底关闭灾前危机裁判，且不再交换灾前线索
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 8, seed: 4102, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        // 推进至灾爆后
        while (engine.RemainingCountdownHours > 0f)
            engine.Step(1.0f, simHoursPerSec: 10f);

        Assert.True(engine.RemainingCountdownHours <= 0f);

        var actor = engine.Agents[0];
        bool applied = engine.ApplyCrisisAttemptEvaluation(
            actor,
            "组装0.3MHz电子干扰阻断装置",
            new CrisisEvaluationResult(true, true, 100, "灾后不应生效", "不应写入", MatchedStepIndex: 2));
        Assert.False(applied);
        Assert.Equal(0, plan.SolvedStepCount);
        Assert.Empty(plan.AttemptHistory);

        // 灾爆后两人紧挨着也不再触发灾前线索交换
        var a = engine.Agents[0];
        var b = engine.Agents[1];
        a.KnownClues.Clear();
        b.KnownClues.Clear();
        a.KnownClues.Add("城郊废弃信号塔存在0.3MHz载波源");
        a.X = 10f; a.Z = 10f;
        b.X = 12f; b.Z = 10f;
        a.VehicleId = null; b.VehicleId = null;

        for (int i = 0; i < 6; i++)
            engine.Step(0.5f, simHoursPerSec: 0.2f);

        Assert.Empty(b.KnownClues);
    }

    [Fact]
    public void CrisisCluePool_RejectsJudgeMetaCommentary_AndSurvivalChatter_AllowsCleanFacts()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 8, seed: 4103, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        // 1. 裁判内部元评语（直接复现第 8 轮实机污染案例）必须被彻底拦截
        string judgeMetaLeak = "已知线索中'城郊废弃信号塔铁门焊死+灼蚀痕迹'正是当前步骤最佳切入点，但actor未利用";
        Assert.False(CrisisSolutionPlan.IsCleanCrisisClue(judgeMetaLeak));
        Assert.False(plan.TryAddPublicClue(judgeMetaLeak));

        // 2. 普通求生独白（复现第 8 轮实机案例）必须被拦截
        string survivalChatter = "急救站张国强有粮，三人同行走西路";
        Assert.False(CrisisSolutionPlan.IsCleanCrisisClue(survivalChatter));
        Assert.False(plan.TryAddPublicClue(survivalChatter));

        // 3. 评审失败（Advanced=false）即使带了看似正常的文本也不得写入线索池
        var actor = engine.Agents[0];
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "随便试试排查信号",
            new CrisisEvaluationResult(false, false, 0, "未命中关键特征", "城郊信号塔存在异常强电磁脉冲", MatchedStepIndex: 1));
        Assert.DoesNotContain(plan.DiscoveredClues, c => c.Contains("异常强电磁脉冲"));

        // 4. 评审真正推进/攻克后的客观物理事实必须正常入池
        string cleanFact = "实测0.3MHz反向电子干扰波可使噬硅纳米体失活";
        Assert.True(CrisisSolutionPlan.IsCleanCrisisClue(cleanFact));
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "组装0.3MHz电子干扰装置",
            new CrisisEvaluationResult(true, true, 100, "突破成功", cleanFact, MatchedStepIndex: 2));
        Assert.Contains(cleanFact, plan.DiscoveredClues);
    }

    [Fact]
    public async Task LLMScheduler_ClueWakeup_FullCluesInjection_AndParallel2InFlightWork()
    {
        // 1. 验证 TriggerGate 配置 MaxInFlightRequests = 2 时支持同时放行 2 路并发请求
        var gate = new TriggerGate(new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 2,
            MaxRequestsPerSecond = 6,
            CooldownP1Seconds = 5.0
        });
        Assert.True(gate.Enqueue(0, TriggerPriority.P1_KeyRole, "并发测试A", 1.0));
        Assert.True(gate.Enqueue(1, TriggerPriority.P1_KeyRole, "并发测试B", 1.0));
        Assert.True(gate.Enqueue(2, TriggerPriority.P1_KeyRole, "并发测试C", 1.0));

        var batch1 = new List<TriggerRequest>();
        var batch2 = new List<TriggerRequest>();
        var batch3 = new List<TriggerRequest>();
        Assert.True(gate.TryDequeueBatch(1.0, batch1));
        Assert.True(gate.TryDequeueBatch(1.0, batch2));
        Assert.False(gate.TryDequeueBatch(1.0, batch3)); // 第 3 路受 MaxInFlightRequests=2 拦截
        Assert.Equal(2, gate.InFlightCount);
        gate.NotifyRequestCompleted();
        Assert.True(gate.TryDequeueBatch(1.1, batch3));

        // 2. 验证 NPC 持有 5 条保密线索时，全部 5 条完整传入 LLM 上下文（不再截断 3 条）
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 6, seed: 4104, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        var holder = engine.Agents[0];
        holder.AiDecisionCount = 1; // 已经完成过早期第 1 次思考
        holder.LastThoughtClueCount = 0;
        holder.KnownClues.Clear();
        holder.KnownClues.Add("线索A-信号塔铁门灼蚀");
        holder.KnownClues.Add("线索B-0.3MHz载波增殖");
        holder.KnownClues.Add("线索C-金属离子失活");
        holder.KnownClues.Add("线索D-地下机房强电磁");
        holder.KnownClues.Add("线索E-反向载波阻断");

        // 其余 NPC 标记已觉醒，确保“获取情报即思考”能精准高优唤醒 holder
        for (int i = 1; i < engine.Agents.Count; i++)
            engine.Agents[i].AiDecisionCount = 1;

        var handler = new CaptureUserPromptHandler();
        var client = new DualTrackLLMClient(
            new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock-35b", Timeout = TimeSpan.FromSeconds(5) },
            new LLMTrackEndpoint(),
            handler);

        using var scheduler = new LLMScheduler(
            client,
            new TriggerGateOptions { MinBatchSize = 1, MaxBatchSize = 1, MaxInFlightRequests = 2, MaxRequestsPerSecond = 6 })
        {
            Mode = LLMRunMode.LocalOllama,
            UseStreamingSingleMode = true,
            EnableVision = false
        };

        // 推进 1.5 秒触发 ScanPureAiRoundRobin -> “获取情报即思考”立即高优唤醒 holder
        scheduler.Tick(engine, "噬硅纳米灰暴", 1.5f);
        for (int w = 0; w < 30 && string.IsNullOrEmpty(handler.LastRequestBody); w++)
            await Task.Delay(20);

        Assert.Contains("线索A-信号塔铁门灼蚀", handler.LastRequestBody);
        Assert.Contains("线索E-反向载波阻断", handler.LastRequestBody);
    }

    private sealed class CaptureUserPromptHandler : HttpMessageHandler
    {
        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\\\"monologue\\\":\\\"综合五条线索分析载波源\\\",\\\"speech\\\":\\\"发现0.3MHz载波规律！\\\",\\\"chosenAction\\\":\\\"HelpOthers\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"craft_idea\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"hold\\\",\\\"style\\\":\\\"road_orderly\\\",\\\"reason\\\":\\\"研判线索\\\"}}\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
