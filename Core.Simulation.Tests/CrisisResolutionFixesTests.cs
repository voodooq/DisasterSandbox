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

        // 2. 退伍工兵（非写死的“电网工程师”）依据 0.3MHz 线索接力攻克第 2 步（单次受物理上限封顶，需多轮接力验证！）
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

        // 第 1 次接力：受单次物理上限（Ⅰ级 50%）封顶，不能 1 句话瞬秒 100%
        engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz电子干扰阻断装置", detEval);
        Assert.Equal(50, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);
        Assert.Equal(0, plan.Steps[0].ProgressPercent); // 未错误累加到第 1 步

        // 第 2 次接力验证推至 100% 攻克第 2 步
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "完成0.3MHz电子干扰阻断装置验证",
            new CrisisEvaluationResult(true, true, 100, "成功攻克干扰装置", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));

        Assert.True(plan.Steps[1].IsSolved);
        Assert.False(plan.Steps[0].IsSolved);
        Assert.Equal(1, plan.SolvedStepCount);
        // 第 3 步为汇总最终落地执行步骤，物理上需等第 1、2 步均查明后才开放，防止未定位源头就提前封堵
        Assert.DoesNotContain(plan.GetEvaluableSteps(), s => s.StepIndex == 3);

        // 2 轮接力补齐第 1 步后，第 3 步立即开放
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "勘查城郊废弃信号塔灼蚀铁门定位载波发射器",
            new CrisisEvaluationResult(true, true, 100, "初步定位信号源", null, MatchedStepIndex: 1));
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "核实城郊废弃信号塔地下机房载波坐标",
            new CrisisEvaluationResult(true, true, 100, "已精准定位信号源", plan.Steps[0].UnlockClueOnComplete, MatchedStepIndex: 1));
        Assert.Contains(plan.GetEvaluableSteps(), s => s.StepIndex == 3);
    }

    [Fact]
    public void JudgeNegationGuard_AndDisasterAvertedLineageStats_WorkCorrectly()
    {
        // 1. 裁判评语自相矛盾护栏：含“尚未/未能/未比对”等否定词不得放水判 stepCompleted=true
        Assert.True(DualTrackLLMClient.ContainsUnfinishedNegation("碳酸锂阻断膜封住孢子通道，但尚未比对排水图锁定渗水主巢"));
        Assert.False(DualTrackLLMClient.ContainsUnfinishedNegation("成功比对排水图并精准锁定B7防空段渗水主巢！"));

        // 2. 灾前化解局（DisasterAvertedVictory）应单独归因“协作破局”，老兵文案不再误写“撑过灾期”，且老兵传承上限 70%
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 20, seed: 4105, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        var actor = engine.Agents[0];
        // 每步经 2 轮接力攻克
        engine.ApplyCrisisAttemptEvaluation(actor, "勘查信号塔定位源头1", new CrisisEvaluationResult(true, true, 100, "推进1", null, 1));
        engine.ApplyCrisisAttemptEvaluation(actor, "勘查信号塔定位源头2", new CrisisEvaluationResult(true, true, 100, "攻克1", null, 1));
        engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz干扰装置1", new CrisisEvaluationResult(true, true, 100, "推进2", null, 2));
        engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz干扰装置2", new CrisisEvaluationResult(true, true, 100, "攻克2", null, 2));
        // 第 3 步推满 100% 后启动最终物理部署倒计时（不再 0 秒瞬间获胜！）
        engine.ApplyCrisisAttemptEvaluation(actor, "全城同步部署干扰覆盖1", new CrisisEvaluationResult(true, true, 100, "推进3", null, 3));
        engine.ApplyCrisisAttemptEvaluation(actor, "全城同步部署干扰覆盖2", new CrisisEvaluationResult(true, true, 100, "启动部署", null, 3));
        Assert.True(plan.FinalDeploymentActive);
        Assert.Equal(SimulationEndState.Running, engine.EndState);

        // 推进模拟时间完成物理部署倒计时 -> 触发灾前化解大捷
        for (int i = 0; i < 40 && !engine.IsCompleted; i++)
            engine.Step(0.5f, simHoursPerSec: 0.25f);

        Assert.Equal(SimulationEndState.DisasterAvertedVictory, engine.EndState);

        string tempPath = Path.Combine(Path.GetTempPath(), $"lineage_averted_{Guid.NewGuid():N}.json");
        try
        {
            var store = Core.Simulation.Analytics.SurvivorLineageStore.LoadOrCreate(tempPath);
            var report = engine.GenerateReport();
            var metric = store.RecordCompletedRun(engine, report);

            Assert.True(metric.WasDisasterAverted);
            Assert.Contains("协作破局", metric.WinningMethodNote);
            Assert.DoesNotContain("单打独斗", metric.WinningMethodNote);
            Assert.True(store.ActiveVeteranCount <= 14, $"20人局老兵上限应<=14(70%)以保留新人，实际={store.ActiveVeteranCount}");
            var vet = store.GetActiveVeteransSnapshot()[0];
            Assert.Contains("灾前协作破局", vet.CarryoverMemories[0]);
            Assert.DoesNotContain("撑过灾期", vet.CarryoverMemories[0]);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void CrisisComplexityTiers_ScaleStepsCluesAndNoise_AndPartialProgressMitigatesInitialHazard()
    {
        // 1. 验证 4 档灾难物理烈度自动映射
        var t1Mod = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "局部毒雾", CoverageRatio = 0.45f, ToxicBio = 0.7f }, 1);
        var t2Mod = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "广域风暴", CoverageRatio = 0.65f, KineticShock = 0.9f }, 2);
        var t3Mod = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "全城烈焰", CoverageRatio = 0.80f, FireHeat = 1.0f }, 3);
        var t4ModA = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "灭世熔岩", CoverageRatio = 0.90f, FireHeat = 1.0f, KineticShock = 0.9f }, 4);
        var t4ModB = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "灭世毒渊", CoverageRatio = 0.88f, ToxicBio = 1.0f, EmpDisrupt = 0.9f }, 5);

        var s1 = CrisisComplexityCalculator.Evaluate(new IDisasterModule[] { t1Mod });
        var s2 = CrisisComplexityCalculator.Evaluate(new IDisasterModule[] { t2Mod });
        var s3 = CrisisComplexityCalculator.Evaluate(new IDisasterModule[] { t3Mod });
        var s3Comp = CrisisComplexityCalculator.Evaluate(new IDisasterModule[] { t1Mod, t2Mod });
        var s4 = CrisisComplexityCalculator.Evaluate(new IDisasterModule[] { t4ModA, t4ModB });

        Assert.Equal(CrisisComplexityTier.Tier1_LocalAnomaly, s1.Tier);
        Assert.Equal(3, s1.StepCount);
        Assert.Equal(8, s1.InitialClueCount);

        Assert.Equal(CrisisComplexityTier.Tier2_RegionalCrisis, s2.Tier);
        Assert.Equal(4, s2.StepCount);
        Assert.Equal(12, s2.InitialClueCount);

        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3.Tier);
        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3Comp.Tier);
        Assert.Equal(5, s3.StepCount);
        Assert.Equal(15, s3.InitialClueCount);

        Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, s4.Tier);
        Assert.Equal(6, s4.StepCount);
        Assert.Equal(18, s4.InitialClueCount);

        // 2. 验证 EnsureSpecCompliance 自动对齐步骤数与含噪点线索数
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4106, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { t4ModA, t4ModB });
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("灭世双灾", engine.Agents, 4106);
        plan.EnsureSpecCompliance(s4, engine.Agents, 4106);
        Assert.Equal(6, plan.Steps.Count);
        Assert.Equal(18, plan.InitialClues.Count);
        Assert.True(plan.InitialClues.Count(c => c.IsNoise) >= 3);

        // 3. 验证灾爆前攻克了部分步骤但未完工 -> 灾爆时按比例物理削弱初始灾场（最高 35%）
        engine.InstallCrisisPlan(plan);
        plan.Steps[0].IsSolved = true;
        plan.Steps[0].ProgressPercent = 100;
        plan.Steps[1].IsSolved = true;
        plan.Steps[1].ProgressPercent = 100;
        plan.Steps[2].IsSolved = true;
        plan.Steps[2].ProgressPercent = 100;

        float expectedMit = plan.ComputePreIgniteMitigationRatio();
        Assert.True(expectedMit >= 0.15f && expectedMit <= 0.35f);

        while (engine.RemainingCountdownHours > 0f)
            engine.Step(1.0f, simHoursPerSec: 10f);

        Assert.True(plan.IsPartialMitigationApplied);
        Assert.True(plan.AppliedMitigationPercent >= 15f);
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

    [Fact]
    public void TriggerGate_MinRequestInterval_ThrottlesAutoPolling_WhileAllowingP0Immediate()
    {
        var gate = new TriggerGate(new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 5,
            MinIntervalBetweenRequestsSeconds = 5.0
        });

        Assert.True(gate.Enqueue(0, TriggerPriority.P1_KeyRole, "在线限速A", 10.0));
        Assert.True(gate.Enqueue(1, TriggerPriority.P1_KeyRole, "在线限速B", 10.0));

        var batch = new List<TriggerRequest>();
        // 第 1 次立即放行
        Assert.True(gate.TryDequeueBatch(10.0, batch));
        Assert.Equal(0, batch[0].NpcId);
        gate.NotifyRequestCompleted();

        // 2 秒后（< 5s 限速间隔）：自动轮询 P1 必须被限速拦截
        Assert.False(gate.TryDequeueBatch(12.0, batch));

        // 玩家手动点击 NPC #2（P0）：不受自动轮询限速阻塞，立即响应！
        Assert.True(gate.Enqueue(2, TriggerPriority.P0_PlayerSelected, "玩家点击聚焦", 12.5));
        Assert.True(gate.TryDequeueBatch(12.5, batch));
        Assert.Equal(2, batch[0].NpcId);
        gate.NotifyRequestCompleted();

        // 超过 5 秒间隔（12.5 + 5.1 = 17.6s）：自动轮询 P1 恢复放行
        Assert.True(gate.TryDequeueBatch(17.6, batch));
        Assert.Equal(1, batch[0].NpcId);
        gate.NotifyRequestCompleted();

        // 运行时动态改小间隔为 1.0s 立即生效
        gate.SetMinRequestInterval(1.0);
        Assert.True(gate.Enqueue(3, TriggerPriority.P2_EventCitizen, "动态调速", 18.0));
        Assert.False(gate.TryDequeueBatch(18.2, batch));
        Assert.True(gate.TryDequeueBatch(18.7, batch));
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
