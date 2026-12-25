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

        // 2. 退伍工兵（非写死的“电网工程师”）依据 0.3MHz 线索接力攻克第 2 步（单次受物理上限 35% 封顶 + 2.2h 硬核验冷却 + 实体工具与跨人协作门槛！）
        var actor = new NPCAgent { Id = engine.Agents[0].Id, Name = "朱思远", Occupation = "退伍工兵", EquippedTool = new CraftedTool { Name = "频谱干扰器", MobilityUtility = 0.7f } };
        var partner = new NPCAgent { Id = engine.Agents[1].Id, Name = "林梅", Occupation = "社区电工" };
        var verifier = new NPCAgent { Id = engine.Agents[2].Id, Name = "陈工", Occupation = "通信维修工" };
        engine.Agents[0].EquippedTool = actor.EquippedTool;
        actor.KnownClues.Add("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        actor.KnownClues.Add("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");

        var detEval = LLMScheduler.EvaluateCrisisAttemptDeterministically(
            evalSteps,
            actor,
            "依据0.3MHz载波频率特性组装电子干扰装置阻断纳米体增殖",
            hasPartner: true);

        Assert.Equal(2, detEval.MatchedStepIndex);
        Assert.True(detEval.Advanced);

        // 第 1 次接力：受单次物理上限（Ⅰ级 35%）封顶，不能 1 句话瞬秒 100%
        engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz电子干扰阻断装置", detEval);
        Assert.Equal(35, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);
        Assert.Equal(0, plan.Steps[0].ProgressPercent); // 未错误累加到第 1 步

        // 推进 2.5h 物理验证落地 -> 第 2 位同伴接力推至 70%
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(
            partner,
            "联合测试0.3MHz电子干扰发射参数",
            new CrisisEvaluationResult(true, true, 100, "参数验证有效", null, MatchedStepIndex: 2));
        Assert.Equal(70, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);

        // 再推进 2.5h -> 第 3 位同伴收口推至 100% 攻克第 2 步
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(
            verifier,
            "完成0.3MHz电子干扰阻断装置终验",
            new CrisisEvaluationResult(true, true, 100, "成功攻克干扰装置", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));

        Assert.True(plan.Steps[1].IsSolved);
        Assert.False(plan.Steps[0].IsSolved);
        Assert.Equal(1, plan.SolvedStepCount);
        // 第 3 步为汇总最终落地执行步骤，物理上需等第 1、2 步均查明后才开放，防止未定位源头就提前封堵
        Assert.DoesNotContain(plan.GetEvaluableSteps(), s => s.StepIndex == 3);

        // 3 轮跨人接力（含 >=2.2h 硬核验间隔）补齐第 1 步后，第 3 步立即开放
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "勘查城郊废弃信号塔灼蚀铁门定位载波发射器",
            new CrisisEvaluationResult(true, true, 100, "初步定位信号源", null, MatchedStepIndex: 1));
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(
            partner,
            "复测信号塔地下机房载波强度",
            new CrisisEvaluationResult(true, true, 100, "复测确认异常源", null, MatchedStepIndex: 1));
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(
            verifier,
            "核实城郊废弃信号塔地下机房载波坐标",
            new CrisisEvaluationResult(true, true, 100, "已精准定位信号源", plan.Steps[0].UnlockClueOnComplete, MatchedStepIndex: 1));
        Assert.Contains(plan.GetEvaluableSteps(), s => s.StepIndex == 3);
    }

    [Fact]
    public void CrisisAntiSpeedrun_EnforcesSamePersonBlock_Cooldown_CollaborationCap_AndNoSpoilerClues()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 4109, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var plan = BuildThreeStepNanoPlan();
        engine.InstallCrisisPlan(plan);

        var a1 = engine.Agents[0];
        var a2 = engine.Agents[1];
        var a3 = engine.Agents[2];

        // 1. 首次推进第 2 步（RequiresCollaboration=true & RequiresToolOrResearch=true，Ⅰ级单次封顶 35%）
        engine.ApplyCrisisAttemptEvaluation(a1, "拆解0.3MHz载波模块", new CrisisEvaluationResult(true, true, 100, "首轮推进", null, MatchedStepIndex: 2));
        Assert.Equal(35, plan.Steps[1].ProgressPercent);

        // 2. 同一人短时间（<3.5h）连续自刷同一步 -> 必须被拦截（delta = 0）且反馈说明原因
        engine.ApplyCrisisAttemptEvaluation(a1, "我再自己验证一次载波模块", new CrisisEvaluationResult(true, true, 100, "自刷尝试", null, MatchedStepIndex: 2));
        Assert.Equal(35, plan.Steps[1].ProgressPercent);
        Assert.Contains("同一人短时间内不可连续刷满进度", plan.AttemptHistory[0].Feedback);

        // 3. 另一人于 < 2.2h 硬核验冷却期内提交 -> 严格 delta = 0（彻底杜绝 7 人 0.8h 内每人+8% 蚂蚁搬家！）
        engine.Step(1.0f, simHoursPerSec: 0.4f);
        engine.ApplyCrisisAttemptEvaluation(a2, "趁热协助测量载波频谱", new CrisisEvaluationResult(true, true, 100, "冷却期协助", null, MatchedStepIndex: 2));
        Assert.Equal(35, plan.Steps[1].ProgressPercent);
        Assert.Contains("现场核验尚在进行", plan.AttemptHistory[0].Feedback);

        // 4. 跨越 2.5h 后全城仍无实体工具 -> 第 2 步(RequiresToolOrResearch)理论推演最高止步 60%！
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(a2, "口头提出干扰方案但未造实体装置", new CrisisEvaluationResult(true, true, 100, "方向可行", null, MatchedStepIndex: 2));
        Assert.Equal(60, plan.Steps[1].ProgressPercent);
        Assert.Contains("最高止步60%", plan.AttemptHistory[0].Feedback);

        // 5. 50% 以上若裁判评语含“缺乏/尚缺”核心条件 -> 严禁再靠半成品硬堆进度（delta = 0）！
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        a2.EquippedTool = new CraftedTool { Name = "频谱屏蔽器", BlastShielding = 0.7f };
        engine.ApplyCrisisAttemptEvaluation(a3, "半成品排查", new CrisisEvaluationResult(true, false, 25, "方向正确，但缺乏全城同步阻断机制", null, MatchedStepIndex: 2));
        Assert.Equal(60, plan.Steps[1].ProgressPercent);
        Assert.Contains("50%以上须补齐所缺环节", plan.AttemptHistory[0].Feedback);

        // 6. 检验协作步骤单人封顶 75% 护栏：把第 2 步重置为仅由 a1 推进至 60% 且已有实体工具并跨越 4.0h 后，a1 独自再推仍只能停在 75%
        plan.Steps[1].ProgressPercent = 60;
        plan.Steps[1].ContributorNpcIds.Clear();
        plan.Steps[1].ContributorNpcIds.Add(a1.Id);
        plan.Steps[1].LastContributorNpcId = a1.Id;
        plan.Steps[1].LastProgressSimHour = engine.ElapsedSimHours - 4.0f;

        engine.ApplyCrisisAttemptEvaluation(a1, "独自尝试组装完0.3MHz干扰器", new CrisisEvaluationResult(true, true, 100, "独自推进", null, MatchedStepIndex: 2));
        Assert.Equal(75, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);
        Assert.Contains("至少2位同伴协作接力验证", plan.AttemptHistory[0].Feedback);

        // 7. 推进 2.5h 后由第 2 位同伴 a3 协同收口 -> 顺利越过 75% 攻克第 2 步！
        engine.Step(1.0f, simHoursPerSec: 2.5f);
        engine.ApplyCrisisAttemptEvaluation(a3, "协同接入电源完成0.3MHz干扰器实测", new CrisisEvaluationResult(true, true, 100, "协同攻克", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));
        Assert.True(plan.Steps[1].IsSolved);
        Assert.Equal(100, plan.Steps[1].ProgressPercent);

        // 8. 检验 EnsureSpecCompliance 补齐的线索绝不把 SecretMethodSummary 解决方案原文直接剧透出来
        var t2Spec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier2_RegionalCrisis);
        Assert.Equal(32, t2Spec.SingleAttemptProgressCap);
        var freshPlan = BuildThreeStepNanoPlan();
        freshPlan.EnsureSpecCompliance(t2Spec, engine.Agents, 4109);
        foreach (var step in freshPlan.Steps)
        {
            Assert.DoesNotContain(freshPlan.InitialClues, c => c.ClueText.Contains(step.SecretMethodSummary, StringComparison.Ordinal));
        }

        // 9. 社会分工防碰壁校验：当剩余可评估步处于冷却或卡 60% 等实体工具时，空手非专业市民被拦截避免刷屏碰壁，专业持工具人员放行
        var divPlan = BuildThreeStepNanoPlan();
        divPlan.Steps[0].IsSolved = true;
        divPlan.Steps[0].ProgressPercent = 100;
        divPlan.Steps[1].ProgressPercent = 60;
        divPlan.Steps[1].LastProgressSimHour = 1.0f;

        var courier = new NPCAgent { Id = 10, Name = "程雅婷", Occupation = "外卖骑手" };
        var specialistWithTool = new NPCAgent
        {
            Id = 11, Name = "郑磊", Occupation = "急诊科医生",
            EquippedTool = new CraftedTool { Name = "生化采样监测仪", MedicalProtection = 0.8f }
        };

        // 冷却期内（simHour = 2.0h < 1.0 + 2.2h）：所有人均应等待冷却不重复提交
        Assert.True(divPlan.ShouldSkipRedundantAttempt(courier, currentSimHour: 2.0f, cityToolCount: 0, qualifiedKolCount: 0, out string coolReason));
        Assert.Contains("冷却", coolReason);
        Assert.True(divPlan.ShouldSkipRedundantAttempt(specialistWithTool, currentSimHour: 2.0f, cityToolCount: 1, qualifiedKolCount: 0, out _));

        // 冷却结束后（simHour = 5.0h）但全城 0 工具：空手外卖骑手被挡（等待专业道具），持工具专家放行推进！
        Assert.True(divPlan.ShouldSkipRedundantAttempt(courier, currentSimHour: 5.0f, cityToolCount: 0, qualifiedKolCount: 0, out string waitToolReason));
        Assert.Contains("工具", waitToolReason);
        Assert.False(divPlan.ShouldSkipRedundantAttempt(specialistWithTool, currentSimHour: 5.0f, cityToolCount: 1, qualifiedKolCount: 0, out _));

        // 10. 需 KOL 统一领导步骤（最终步/外交步）校验：无达标 KOL 或单打独斗散客严格止步 50%，正式 KOL(>=2追随者)带队方可突破！
        var kolCfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4111, maxKols: 5);
        var kolEngine = new SimulationEngine(kolCfg, new IDisasterModule[] { new FireDisasterModule() });
        var kolPlan = BuildThreeStepNanoPlan();
        kolEngine.InstallCrisisPlan(kolPlan);
        kolPlan.Steps[0].IsSolved = true; kolPlan.Steps[0].ProgressPercent = 100;
        kolPlan.Steps[1].IsSolved = true; kolPlan.Steps[1].ProgressPercent = 100;

        var loneWolf = kolEngine.Agents[0];
        loneWolf.EquippedTool = new CraftedTool { Name = "干扰发射器", BlastShielding = 0.8f };
        var leader = kolEngine.Agents[1];
        var member = kolEngine.Agents[2];

        // 全城 0 达标 KOL 时，单干散客推最终步最高止步 50%（先推到 35%，再过冷却推被卡在 50%）
        kolEngine.ApplyCrisisAttemptEvaluation(loneWolf, "独自尝试全城同步广播", new CrisisEvaluationResult(true, true, 100, "初探", null, 3));
        Assert.Equal(35, kolPlan.Steps[2].ProgressPercent);
        kolEngine.Step(1.0f, simHoursPerSec: 2.5f);
        kolEngine.ApplyCrisisAttemptEvaluation(member, "另一散客尝试同步广播", new CrisisEvaluationResult(true, true, 100, "散客续推", null, 3));
        Assert.Equal(50, kolPlan.Steps[2].ProgressPercent);
        Assert.Contains("正式KOL", kolPlan.AttemptHistory[0].Feedback);

        // 此时 ShouldSkipRedundantAttempt 拦截无达标 KOL 的继续碰壁
        kolEngine.Step(1.0f, simHoursPerSec: 2.5f);
        Assert.True(kolPlan.ShouldSkipRedundantAttempt(loneWolf, kolEngine.ElapsedSimHours, cityToolCount: 1, qualifiedKolCount: 0, out string kolWait, kolEngine.Agents));
        Assert.Contains("KOL", kolWait);

        // 一旦全城诞生达标 KOL（率领 >=2 名真实追随者）：单干散客仍被拒之门外，而达标 KOL 本人及其阵营成员可顺利突破 50% 推进至启动部署！
        leader.IsKol = true;
        member.FollowingKolId = leader.Id;
        kolEngine.Agents[3].FollowingKolId = leader.Id;
        leader.FollowerCount = 2;
        Assert.True(kolPlan.ShouldSkipRedundantAttempt(loneWolf, kolEngine.ElapsedSimHours, cityToolCount: 1, qualifiedKolCount: 1, out _, kolEngine.Agents));
        Assert.False(kolPlan.ShouldSkipRedundantAttempt(leader, kolEngine.ElapsedSimHours, cityToolCount: 1, qualifiedKolCount: 1, out _, kolEngine.Agents));

        kolEngine.ApplyCrisisAttemptEvaluation(leader, "KOL 统一指挥全城阵营同步启动干扰覆盖", new CrisisEvaluationResult(true, true, 100, "领袖统筹大步推进", null, 3));
        Assert.Equal(85, kolPlan.Steps[2].ProgressPercent);
        kolEngine.Step(1.0f, simHoursPerSec: 2.5f);
        kolEngine.ApplyCrisisAttemptEvaluation(member, "阵营成员协同完成最终同步启动", new CrisisEvaluationResult(true, true, 100, "协同启动部署", null, 3));
        Assert.True(kolPlan.FinalDeploymentActive);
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

        var a0 = engine.Agents[0];
        var a1 = engine.Agents[1];
        var a2 = engine.Agents[2];
        a0.EquippedTool = new CraftedTool { Name = "应急干扰装置", BlastShielding = 0.7f };
        a0.IsKol = true;
        a0.FollowerCount = 3;
        a1.FollowingKolId = a0.Id;
        a2.FollowingKolId = a0.Id;
        // 每步经 3 轮跨人接力验证（含 >=2.2h 硬核验间隔 + 实体工具与达标 KOL 团队统领）攻克
        for (int stepIdx = 1; stepIdx <= 3; stepIdx++)
        {
            engine.ApplyCrisisAttemptEvaluation(a0, $"推进第{stepIdx}步-1", new CrisisEvaluationResult(true, true, 100, "推进1", null, stepIdx));
            engine.Step(1.0f, simHoursPerSec: 2.5f);
            engine.ApplyCrisisAttemptEvaluation(a1, $"推进第{stepIdx}步-2", new CrisisEvaluationResult(true, true, 100, "推进2", null, stepIdx));
            engine.Step(1.0f, simHoursPerSec: 2.5f);
            engine.ApplyCrisisAttemptEvaluation(a2, $"收口第{stepIdx}步-3", new CrisisEvaluationResult(true, true, 100, "攻克", null, stepIdx));
            if (stepIdx < 3) engine.Step(1.0f, simHoursPerSec: 2.5f);
        }
        Assert.True(plan.FinalDeploymentActive);
        Assert.Equal(SimulationEndState.Running, engine.EndState);

        // 推进模拟时间完成物理部署倒计时 -> 触发灾前化解大捷
        for (int i = 0; i < 60 && !engine.IsCompleted; i++)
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
        Assert.Equal(1.2f, s1.StepCooldownHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier2_RegionalCrisis, s2.Tier);
        Assert.Equal(3, s2.StepCount);
        Assert.Equal(10, s2.InitialClueCount);
        Assert.Equal(1.3f, s2.StepCooldownHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3.Tier);
        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3Comp.Tier);
        Assert.Equal(3, s3.StepCount);
        Assert.Equal(12, s3.InitialClueCount);
        Assert.Equal(1.4f, s3.StepCooldownHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, s4.Tier);
        Assert.Equal(3, s4.StepCount);
        Assert.Equal(14, s4.InitialClueCount);
        Assert.Equal(1.5f, s4.StepCooldownHours, precision: 2);

        // 2. 验证 EnsureSpecCompliance 自动对齐 3 步与含噪点线索数
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4106, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { t4ModA, t4ModB });
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("灭世双灾", engine.Agents, 4106);
        plan.InitialClues.Add(new InitialCrisisClue("航天总师", "模拟编造的城内不存在职业线索", IsNoise: false));
        plan.EnsureSpecCompliance(s4, engine.Agents, 4106);
        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal(14, plan.InitialClues.Count);
        Assert.True(plan.InitialClues.Count(c => c.IsNoise) >= 3);
        Assert.All(plan.InitialClues, cl =>
            Assert.Contains(engine.Agents, a => a.Occupation.Contains(cl.PreferredOccupationKeyword, StringComparison.Ordinal)));

        // 3. 验证灾爆前攻克了部分步骤（2/3 步）但未完工 -> 灾爆时按比例物理削弱初始灾场（最高 35%）
        engine.InstallCrisisPlan(plan);
        plan.Steps[0].IsSolved = true;
        plan.Steps[0].ProgressPercent = 100;
        plan.Steps[1].IsSolved = true;
        plan.Steps[1].ProgressPercent = 100;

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

    [Fact]
    public void PersonalInsights_DeduplicatesNearDuplicates_EvictsOldestFifo_AndPreventsMemeFossilization()
    {
        // 1. 实机同义复读句去重校验（防止同模因近义改写占死 2/2 槽位）
        const string oldSporeA = "地下菌网孢子经金属导体自由电子链传导，断电隔离可阻断寄生扩散路径";
        const string oldSporeB = "金属自由电子链可定向传导孢子扩散路径，断电隔离与切断金属通路能有效阻断寄";
        const string newMagnet = "超磁风暴期间避开高层钢筋与变电所，优先进入地下加固掩体防感应电弧";
        const string newLava   = "熔岩裂隙沿低洼排水道蔓延，需立即撤往北山高地或备足口粮争夺停机坪";

        Assert.True(NPCAgent.AreInsightsTooSimilar(oldSporeA, oldSporeB));
        Assert.False(NPCAgent.AreInsightsTooSimilar(oldSporeA, newMagnet));
        Assert.False(NPCAgent.AreInsightsTooSimilar(
            "高温火海需用湿毛巾捂口鼻低姿沿无烟街区撤离",
            "高温火海应立即协作加固地下掩体并储备饮水口粮"));

        var veteran = new NPCAgent { Id = 1, Name = "姜明轩", Occupation = "交警队长" };
        Assert.True(veteran.PushPersonalInsight(oldSporeA));
        Assert.False(veteran.PushPersonalInsight(oldSporeB)); // 高度相似句被拦截，不占第 2 槽！
        Assert.Single(veteran.PersonalInsights);

        // 2. 新语义心得写入第 2 槽，再写入第 3 条语义不同的新心得时按 FIFO 淘汰最旧一条（oldSporeA 被自然淘汰）
        Assert.True(veteran.PushPersonalInsight(newMagnet));
        Assert.Equal(2, veteran.PersonalInsights.Count);
        Assert.True(veteran.PushPersonalInsight(newLava));
        Assert.Equal(2, veteran.PersonalInsights.Count);
        Assert.Equal(newLava, veteran.PersonalInsights[0]);
        Assert.Equal(newMagnet, veteran.PersonalInsights[1]);

        // 3. 街头自动面授节制：不强行顶掉已满槽学员的心得，且同一老模因街头自动扩散上限为 6 次防全城复读刷屏
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4199, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var teacher = engine.Agents[0];
        teacher.PushPersonalInsight(oldSporeA);

        // 满槽学员不受街头擦肩自动面授强行覆盖，但老师 AI 主动点名（viaFaceToFace: false）允许新陈代谢
        var fullStudent = engine.Agents[1];
        fullStudent.PushPersonalInsight(newMagnet);
        fullStudent.PushPersonalInsight(newLava);
        Assert.False(engine.ApplyKnowledgeTeaching(teacher, fullStudent, customInsight: null, viaFaceToFace: true));
        Assert.Equal(newLava, fullStudent.PersonalInsights[0]);

        // 连续 8 名空槽新人通过街头面授学同一句老心得：最多扩散 6 次后自动停止病毒式复读
        int spreadCount = 0;
        for (int i = 2; i < 10; i++)
        {
            if (engine.ApplyKnowledgeTeaching(teacher, engine.Agents[i], customInsight: null, viaFaceToFace: true))
                spreadCount++;
        }
        Assert.Equal(6, spreadCount);

        // 老兵跨代回归：先通过真实终局归档生成 VeteranSurvivorRecord，验证仅带入 1 条核心前世心得（空出第 2 槽迎接本轮新灾难）
        string tmpLineage = Path.Combine(Path.GetTempPath(), $"lineage_insight_{Guid.NewGuid():N}.json");
        try
        {
            var store = Core.Simulation.Analytics.SurvivorLineageStore.LoadOrCreate(tmpLineage);
            fullStudent.PushPersonalInsight(newLava);
            fullStudent.PushPersonalInsight(newMagnet);
            // 仅保留 fullStudent 存活并记入本轮老兵库，再开下一世验证只带入 1 条心得
            for (int i = 0; i < engine.Agents.Count; i++)
                if (i != fullStudent.Id) engine.Agents[i].Health = 0f;
            store.RecordCompletedRun(engine, engine.GenerateReport());
            Assert.Equal(1, store.ActiveVeteranCount);

            var nextEngine = new SimulationEngine(cfg, store, new FireDisasterModule());
            Assert.Single(nextEngine.Agents[0].PersonalInsights);
            Assert.Equal(newLava, nextEngine.Agents[0].PersonalInsights[0]);
        }
        finally
        {
            if (File.Exists(tmpLineage)) File.Delete(tmpLineage);
        }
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
