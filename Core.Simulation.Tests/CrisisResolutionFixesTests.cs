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

        // 1. 严格步骤顺序锁：第 1 步未达 80% 前仅开放第 1 步，禁止跳步抢跑第 2/3 步
        var lockedEval = plan.GetEvaluableSteps();
        Assert.Contains(lockedEval, s => s.StepIndex == 1);
        Assert.DoesNotContain(lockedEval, s => s.StepIndex == 2);
        Assert.DoesNotContain(lockedEval, s => s.StepIndex == 3);

        // 第 1 步推进至 80% 后，解锁第 2 步协同推进（第 3 步仍需前序全破才开放）
        plan.Steps[0].ProgressPercent = 80;
        var evalSteps = plan.GetEvaluableSteps();
        Assert.Contains(evalSteps, s => s.StepIndex == 1);
        Assert.Contains(evalSteps, s => s.StepIndex == 2);
        Assert.DoesNotContain(evalSteps, s => s.StepIndex == 3);

        // 2. 退伍工兵（非写死的“电网工程师”）依据 0.3MHz 线索接力攻克第 2 步
        var actor = new NPCAgent { Id = engine.Agents[0].Id, Name = "朱思远", Occupation = "退伍工兵", EquippedTool = new CraftedTool { Name = "频谱干扰器", MobilityUtility = 0.7f } };
        var partner = new NPCAgent { Id = engine.Agents[1].Id, Name = "林梅", Occupation = "社区电工" };
        var verifier = new NPCAgent { Id = engine.Agents[2].Id, Name = "陈工", Occupation = "通信维修工" };
        engine.Agents[0].EquippedTool = actor.EquippedTool;
        engine.Agents[0].X = actor.X; engine.Agents[0].Z = actor.Z;
        actor.KnownClues.Add("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        actor.KnownClues.Add("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");

        // 公开前序线索满足 >40% 线索门槛
        plan.TryAddPublicClue("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        plan.TryAddPublicClue("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");
        plan.TryAddPublicClue("城郊废弃信号塔铁门焊死且留有高频灼蚀痕迹");

        var detEval = LLMScheduler.EvaluateCrisisAttemptDeterministically(
            evalSteps,
            actor,
            "依据0.3MHz载波频率特性组装电子干扰装置阻断纳米体增殖",
            hasPartner: true);

        Assert.Equal(2, detEval.MatchedStepIndex);
        Assert.True(detEval.Advanced);

        // 第 1 次接力：受单次物理上限（Ⅰ级 24%）封顶，不能 1~2 句话瞬秒 100%
        engine.ApplyCrisisAttemptEvaluation(actor, "组装0.3MHz电子干扰阻断装置", detEval);
        Assert.Equal(24, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);
        Assert.Equal(80, plan.Steps[0].ProgressPercent); // 未错误累加到第 1 步

        // 同伴站在 28m 内协同实操（禁隔空借用装备）-> 第 2 位同伴接力推至 48%
        partner.X = actor.X + 5f; partner.Z = actor.Z + 5f;
        verifier.X = actor.X + 8f; verifier.Z = actor.Z + 4f;
        verifier.EquippedTool = new CraftedTool { Name = "频谱校验仪", BlastShielding = 0.6f };
        engine.Agents[1].X = partner.X; engine.Agents[1].Z = partner.Z;
        engine.Agents[2].X = verifier.X; engine.Agents[2].Z = verifier.Z;
        engine.Agents[2].EquippedTool = verifier.EquippedTool;

        engine.ApplyCrisisAttemptEvaluation(
            partner,
            "联合测试0.3MHz电子干扰发射参数",
            new CrisisEvaluationResult(true, true, 100, "参数验证有效", null, MatchedStepIndex: 2));
        Assert.Equal(48, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);

        // 第 3 次、第 4 次、第 5 次跨人现场接力推满 100% 攻克第 2 步
        engine.ApplyCrisisAttemptEvaluation(
            verifier,
            "完成0.3MHz电子干扰发射实测",
            new CrisisEvaluationResult(true, true, 100, "实测有效", null, MatchedStepIndex: 2));
        Assert.Equal(72, plan.Steps[1].ProgressPercent);
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "复测调谐干扰功率",
            new CrisisEvaluationResult(true, true, 100, "功率达标", null, MatchedStepIndex: 2));
        Assert.Equal(96, plan.Steps[1].ProgressPercent);
        engine.ApplyCrisisAttemptEvaluation(
            verifier,
            "完成0.3MHz电子干扰阻断装置终验",
            new CrisisEvaluationResult(true, true, 100, "成功攻克干扰装置", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));

        Assert.True(plan.Steps[1].IsSolved);
        Assert.False(plan.Steps[0].IsSolved);
        Assert.Equal(1, plan.SolvedStepCount);
        // 第 3 步为汇总最终落地执行步骤，物理上需等第 1、2 步均查明后才开放，防止未定位源头就提前封堵
        Assert.DoesNotContain(plan.GetEvaluableSteps(), s => s.StepIndex == 3);

        // 5 轮跨人接力补齐第 1 步后，第 3 步立即开放
        NPCAgent[] relay = { actor, partner, verifier, actor, partner };
        for (int r = 0; r < relay.Length; r++)
        {
            engine.ApplyCrisisAttemptEvaluation(
                relay[r],
                $"协同勘查信号塔载波源头第{r + 1}次验证",
                new CrisisEvaluationResult(true, true, 100, "定位推进", r == relay.Length - 1 ? plan.Steps[0].UnlockClueOnComplete : null, MatchedStepIndex: 1));
        }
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
        // 满足顺序锁、线索发掘前置门槛与 28m 现场面对面协同
        plan.Steps[0].ProgressPercent = 100;
        plan.Steps[0].IsSolved = true;
        plan.TryAddPublicClue("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        plan.TryAddPublicClue("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");
        plan.TryAddPublicClue("城郊废弃信号塔铁门焊死且留有高频灼蚀痕迹");
        a1.X = 10f; a1.Z = 10f;
        a2.X = 14f; a2.Z = 10f;
        a3.X = 18f; a3.Z = 10f;

        // 1. 首次推进第 2 步（RequiresCollaboration=true & RequiresToolOrResearch=true，Ⅰ级单次封顶 24%）
        engine.ApplyCrisisAttemptEvaluation(a1, "拆解0.3MHz载波模块", new CrisisEvaluationResult(true, true, 100, "首轮推进", null, MatchedStepIndex: 2));
        Assert.Equal(24, plan.Steps[1].ProgressPercent);

        // 2. 同一人连续独自连刷同一步（即使不再有时间冷却）-> 必须被拦截（delta = 0），强制换另一位同伴协作接力！
        engine.ApplyCrisisAttemptEvaluation(a1, "我再自己验证一次载波模块", new CrisisEvaluationResult(true, true, 100, "自刷尝试", null, MatchedStepIndex: 2));
        Assert.Equal(24, plan.Steps[1].ProgressPercent);
        Assert.Contains("不可由同一人连续独自推进", plan.AttemptHistory[0].Feedback);

        // 3. 已取消步骤时间冷却：换同伴接力无等待，但全城/现场无实体装备时最高止步 60%！
        engine.ApplyCrisisAttemptEvaluation(a2, "立即接力协助测量载波频谱", new CrisisEvaluationResult(true, true, 100, "同伴接力", null, MatchedStepIndex: 2));
        Assert.Equal(48, plan.Steps[1].ProgressPercent);
        engine.ApplyCrisisAttemptEvaluation(a3, "继续理论测算但无实体装备", new CrisisEvaluationResult(true, true, 100, "理论测算", null, MatchedStepIndex: 2));
        Assert.Equal(60, plan.Steps[1].ProgressPercent);
        Assert.Contains("最高止步60%", plan.AttemptHistory[0].Feedback);

        // 4. 50% 以上若裁判评语含“缺乏/尚缺”核心条件 -> 严禁再靠半成品硬堆进度（delta = 0）！
        a2.EquippedTool = new CraftedTool { Name = "频谱屏蔽器", BlastShielding = 0.7f };
        a3.EquippedTool = new CraftedTool { Name = "校准仪", BlastShielding = 0.6f };
        engine.ApplyCrisisAttemptEvaluation(a2, "半成品排查", new CrisisEvaluationResult(true, false, 25, "方向正确，但缺乏全城同步阻断机制", null, MatchedStepIndex: 2));
        Assert.Equal(60, plan.Steps[1].ProgressPercent);
        Assert.Contains("50%以上须补齐所缺环节", plan.AttemptHistory[0].Feedback);

        // 5. 检验协作步骤单人封顶 75% 护栏：单人历史不足 2 人仍止步 75%
        plan.Steps[1].ProgressPercent = 60;
        plan.Steps[1].ContributorNpcIds.Clear();
        plan.Steps[1].ContributorNpcIds.Add(a1.Id);
        plan.Steps[1].LastContributorNpcId = -1;
        a1.EquippedTool = new CraftedTool { Name = "频谱探测仪", BlastShielding = 0.7f };

        engine.ApplyCrisisAttemptEvaluation(a1, "独自尝试组装完0.3MHz干扰器", new CrisisEvaluationResult(true, true, 100, "独自推进", null, MatchedStepIndex: 2));
        Assert.Equal(75, plan.Steps[1].ProgressPercent);
        Assert.False(plan.Steps[1].IsSolved);
        Assert.Contains("至少2位不同市民接力验证", plan.AttemptHistory[0].Feedback);

        // 6. 由第 2 位持工具同伴 a3 立即协同接力 -> 越过 75% 并在下一步收口攻克第 2 步！
        engine.ApplyCrisisAttemptEvaluation(a3, "协同接入电源完成0.3MHz干扰器实测", new CrisisEvaluationResult(true, true, 100, "协同推进", null, MatchedStepIndex: 2));
        Assert.Equal(99, plan.Steps[1].ProgressPercent);
        engine.ApplyCrisisAttemptEvaluation(a2, "协同收口定型0.3MHz干扰器", new CrisisEvaluationResult(true, true, 100, "协同攻克", plan.Steps[1].UnlockClueOnComplete, MatchedStepIndex: 2));
        Assert.True(plan.Steps[1].IsSolved);
        Assert.Equal(100, plan.Steps[1].ProgressPercent);

        // 7. 检验 EnsureSpecCompliance 补齐的线索绝不把 SecretMethodSummary 解决方案原文直接剧透出来
        var t2Spec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier2_RegionalCrisis);
        Assert.Equal(4, t2Spec.StepCount);
        Assert.Equal(22, t2Spec.SingleAttemptProgressCap);
        Assert.Equal(0f, t2Spec.StepCooldownHours, precision: 2);
        Assert.Equal(2.2f, t2Spec.FinalDeploymentHours, precision: 2);
        var freshPlan = BuildThreeStepNanoPlan();
        freshPlan.EnsureSpecCompliance(t2Spec, engine.Agents, 4109);
        foreach (var step in freshPlan.Steps)
        {
            Assert.DoesNotContain(freshPlan.InitialClues, c => c.ClueText.Contains(step.SecretMethodSummary, StringComparison.Ordinal));
        }

        // 8. 特殊能力者与团队协作分工校验（无时间冷却，仅拦不具备工具/专业或同人连刷）
        var divPlan = BuildThreeStepNanoPlan();
        foreach (var cl in divPlan.InitialClues)
            if (!cl.IsNoise) divPlan.TryAddPublicClue(cl.ClueText);
        divPlan.Steps[0].IsSolved = true;
        divPlan.Steps[0].ProgressPercent = 100;
        divPlan.Steps[1].ProgressPercent = 60;
        divPlan.Steps[1].LastProgressSimHour = 1.0f;
        divPlan.Steps[1].LastContributorNpcId = 99;

        var courier = new NPCAgent { Id = 10, Name = "程雅婷", Occupation = "外卖骑手" };
        var specialistWithTool = new NPCAgent
        {
            Id = 11, Name = "郑磊", Occupation = "急诊科医生",
            EquippedTool = new CraftedTool { Name = "生化采样监测仪", MedicalProtection = 0.8f }
        };

        // 即使刚过 0.1h（无时间冷却）：空手外卖骑手被挡（缺现场装备/专业），持工具专家立即放行推进！
        Assert.True(divPlan.ShouldSkipRedundantAttempt(courier, currentSimHour: 1.1f, cityToolCount: 0, qualifiedKolCount: 0, out string waitToolReason));
        Assert.Contains("工具", waitToolReason);
        Assert.False(divPlan.ShouldSkipRedundantAttempt(specialistWithTool, currentSimHour: 1.1f, cityToolCount: 1, qualifiedKolCount: 0, out _));

        // 9. 需 KOL 统一领导步骤（最终步/外交步）校验：无达标 KOL 或单打独斗散客严格止步 50%，正式 KOL 带队携现场装备协同攻克！
        var kolCfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4111, maxKols: 5);
        var kolEngine = new SimulationEngine(kolCfg, new IDisasterModule[] { new FireDisasterModule() });
        var kolPlan = BuildThreeStepNanoPlan();
        foreach (var cl in kolPlan.InitialClues)
            if (!cl.IsNoise) kolPlan.TryAddPublicClue(cl.ClueText);
        kolEngine.InstallCrisisPlan(kolPlan);
        kolPlan.Steps[0].IsSolved = true; kolPlan.Steps[0].ProgressPercent = 100;
        kolPlan.Steps[1].IsSolved = true; kolPlan.Steps[1].ProgressPercent = 100;

        var loneWolf = kolEngine.Agents[0];
        loneWolf.EquippedTool = new CraftedTool { Name = "干扰发射器", BlastShielding = 0.8f };
        var leader = kolEngine.Agents[1];
        leader.EquippedTool = new CraftedTool { Name = "总控增幅器", BlastShielding = 0.85f };
        var member = kolEngine.Agents[2];
        member.X = leader.X + 5f; member.Z = leader.Z + 5f;

        // 全城 0 达标 KOL 时，散客互推最终步最高止步 50%（0 等待，但缺乏 KOL 组织领导永远过不了 50%）
        kolEngine.ApplyCrisisAttemptEvaluation(loneWolf, "独自尝试全城同步广播", new CrisisEvaluationResult(true, true, 100, "初探", null, 3));
        Assert.Equal(24, kolPlan.Steps[2].ProgressPercent);
        kolEngine.ApplyCrisisAttemptEvaluation(member, "另一散客尝试同步广播", new CrisisEvaluationResult(true, true, 100, "散客续推", null, 3));
        Assert.Equal(48, kolPlan.Steps[2].ProgressPercent);
        kolEngine.ApplyCrisisAttemptEvaluation(loneWolf, "再探同步广播", new CrisisEvaluationResult(true, true, 100, "止步50", null, 3));
        Assert.Equal(50, kolPlan.Steps[2].ProgressPercent);
        Assert.Contains("正式KOL", kolPlan.AttemptHistory[0].Feedback);

        // 此时 ShouldSkipRedundantAttempt 拦截无达标 KOL 的继续碰壁（测非上一位提交者的其他散客）
        Assert.True(kolPlan.ShouldSkipRedundantAttempt(member, kolEngine.ElapsedSimHours, cityToolCount: 2, qualifiedKolCount: 0, out string kolWait, kolEngine.Agents));
        Assert.Contains("KOL", kolWait);

        // 一旦全城诞生达标 KOL（率领 >=2 名真实追随者）：单干散客仍被拒之门外，而达标 KOL 阵营接力协同攻克第 3 步！
        leader.IsKol = true;
        member.FollowingKolId = leader.Id;
        kolEngine.Agents[3].FollowingKolId = leader.Id;
        leader.FollowerCount = 2;
        Assert.True(kolPlan.ShouldSkipRedundantAttempt(loneWolf, kolEngine.ElapsedSimHours, cityToolCount: 2, qualifiedKolCount: 1, out _, kolEngine.Agents));
        Assert.False(kolPlan.ShouldSkipRedundantAttempt(leader, kolEngine.ElapsedSimHours, cityToolCount: 2, qualifiedKolCount: 1, out _, kolEngine.Agents));

        kolEngine.ApplyCrisisAttemptEvaluation(leader, "KOL 统一指挥全城阵营同步启动干扰覆盖", new CrisisEvaluationResult(true, true, 100, "领袖统筹推进", null, 3));
        Assert.Equal(74, kolPlan.Steps[2].ProgressPercent);
        kolEngine.ApplyCrisisAttemptEvaluation(member, "阵营成员协同部署中继节点", new CrisisEvaluationResult(true, true, 100, "协同部署", null, 3));
        Assert.Equal(98, kolPlan.Steps[2].ProgressPercent);
        kolEngine.ApplyCrisisAttemptEvaluation(leader, "全城阵营完成最终同步封控", new CrisisEvaluationResult(true, true, 100, "全面完成", null, 3));
        Assert.True(kolPlan.FinalDeploymentActive);
        Assert.Equal(SimulationEndState.Running, kolEngine.EndState);
        for (int t = 0; t < 80 && !kolEngine.IsCompleted; t++)
            kolEngine.Step(0.5f, simHoursPerSec: 0.4f);
        Assert.True(kolPlan.IsFullySolved);
        Assert.Equal(SimulationEndState.DisasterAvertedVictory, kolEngine.EndState);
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
        a1.EquippedTool = new CraftedTool { Name = "辅助干扰器", BlastShielding = 0.6f };
        a2.EquippedTool = new CraftedTool { Name = "便携电源", BlastShielding = 0.6f };
        a0.IsKol = true;
        a0.FollowerCount = 3;
        a1.FollowingKolId = a0.Id;
        a2.FollowingKolId = a0.Id;
        a0.X = 0f; a0.Z = 0f;
        a1.X = 4f; a1.Z = 0f;
        a2.X = 8f; a2.Z = 0f;
        plan.TryAddPublicClue("实验室监测显示噬硅纳米体依赖0.3MHz特定载波频率增殖");
        plan.TryAddPublicClue("民用电台在0.3MHz附近出现强烈啸叫，电子干扰或许能阻断信号");
        plan.TryAddPublicClue("城郊废弃信号塔铁门焊死且留有高频灼蚀痕迹");
        plan.TryAddPublicClue("东区配电站检测到0.3MHz高频谐振波");
        // 具备现场实体装备与达标 KOL 团队、跨人协作接力推进全部 3 步后，最终步触发真实物理部署倒计时！
        NPCAgent[] relayTeam = { a0, a1, a2, a0, a1 };
        for (int stepIdx = 1; stepIdx <= 3; stepIdx++)
        {
            for (int r = 0; r < relayTeam.Length; r++)
                engine.ApplyCrisisAttemptEvaluation(relayTeam[r], $"推进第{stepIdx}步-{r + 1}", new CrisisEvaluationResult(true, true, 100, $"推进{r + 1}", null, stepIdx));
        }

        Assert.True(plan.FinalDeploymentActive);
        Assert.Equal(SimulationEndState.Running, engine.EndState);
        // 推进模拟时钟完成最终物理部署倒计时（1.5h）后宣告灾前大捷！
        for (int tick = 0; tick < 60 && !engine.IsCompleted; tick++)
            engine.Step(0.5f, simHoursPerSec: 0.4f);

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
        Assert.Equal(0f, s1.StepCooldownHours, precision: 2);
        Assert.Equal(1.5f, s1.FinalDeploymentHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier2_RegionalCrisis, s2.Tier);
        Assert.Equal(4, s2.StepCount);
        Assert.Equal(12, s2.InitialClueCount);
        Assert.Equal(0f, s2.StepCooldownHours, precision: 2);
        Assert.Equal(2.2f, s2.FinalDeploymentHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3.Tier);
        Assert.Equal(CrisisComplexityTier.Tier3_CityExtinction, s3Comp.Tier);
        Assert.Equal(5, s3.StepCount);
        Assert.Equal(15, s3.InitialClueCount);
        Assert.Equal(0f, s3.StepCooldownHours, precision: 2);
        Assert.Equal(2.8f, s3.FinalDeploymentHours, precision: 2);

        Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, s4.Tier);
        Assert.Equal(6, s4.StepCount);
        Assert.Equal(18, s4.InitialClueCount);
        Assert.Equal(0f, s4.StepCooldownHours, precision: 2);
        Assert.Equal(3.5f, s4.FinalDeploymentHours, precision: 2);

        // 2. 验证 EnsureSpecCompliance 自动对齐 6 步与 18 条含噪点线索数
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4106, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { t4ModA, t4ModB });
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("灭世双灾", engine.Agents, 4106);
        plan.InitialClues.Add(new InitialCrisisClue("航天总师", "模拟编造的城内不存在职业线索", IsNoise: false));
        plan.EnsureSpecCompliance(s4, engine.Agents, 4106);
        Assert.Equal(6, plan.Steps.Count);
        Assert.Equal(18, plan.InitialClues.Count);
        Assert.True(plan.InitialClues.Count(c => c.IsNoise) >= 4);
        Assert.All(plan.InitialClues, cl =>
            Assert.Contains(engine.Agents, a => a.Occupation.Contains(cl.PreferredOccupationKeyword, StringComparison.Ordinal)));

        // 3. 验证灾爆前攻克了部分步骤（4/6 步）但未完工 -> 灾爆时按连续综合完成度削弱灾场（最高 55%，最低保留 0.45 原始强度）
        engine.InstallCrisisPlan(plan);
        for (int s = 0; s < 4; s++)
        {
            plan.Steps[s].IsSolved = true;
            plan.Steps[s].ProgressPercent = 100;
        }

        float expectedMit = plan.ComputePreIgniteMitigationRatio();
        Assert.True(expectedMit >= 0.30f && expectedMit <= 0.55f);

        while (engine.RemainingCountdownHours > 0f)
            engine.Step(1.0f, simHoursPerSec: 10f);

        Assert.True(plan.IsPartialMitigationApplied);
        Assert.True(plan.AppliedMitigationPercent >= 30f);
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

        // 4. 评审真正推进/攻克后的客观物理事实必须正常入池（按顺序锁先在已解锁的第 1 步推进）
        string cleanFact = "实测0.3MHz反向电子干扰波可使噬硅纳米体失活";
        Assert.True(CrisisSolutionPlan.IsCleanCrisisClue(cleanFact));
        engine.ApplyCrisisAttemptEvaluation(
            actor,
            "实地勘查信号塔排查0.3MHz载波源头",
            new CrisisEvaluationResult(true, true, 100, "突破成功", cleanFact, MatchedStepIndex: 1));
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

    [Fact]
    public void CrisisBottleneck_TriggersCitywideMeetingBriefing_StopsBlindRetry_AndUnlocksOnRealCollabWithTools()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4288, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var plan = new CrisisSolutionPlan
        {
            Title = "地壳撕裂阻断行动",
            DisasterType = "地壳撕裂巨震",
            DifficultySpec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier2_RegionalCrisis),
            Steps =
            {
                new CrisisStep
                {
                    StepIndex = 1,
                    GoalTitle = "电磁与物理阻尼联合稳固断层",
                    SecretMethodSummary = "专业人员造出电磁隔离仪与阻尼锚固件现场联合部署",
                    SuggestedProfessions = "工程师/电网调度员/汽修师傅",
                    RequiresCollaboration = true,
                    RequiresToolOrResearch = true,
                    ProgressPercent = 70
                },
                new CrisisStep
                {
                    StepIndex = 2,
                    GoalTitle = "全城KOL统领最终同步稳压封堵",
                    SecretMethodSummary = "全城统一协同完成最终断层阻断",
                    SuggestedProfessions = "社区领袖/电网调度员",
                    RequiresCollaboration = true,
                    RequiresDiplomacy = true,
                    ProgressPercent = 0
                }
            }
        };
        engine.InstallCrisisPlan(plan);

        // 先确保全城有 1 件普通工具（验证旧逻辑仅靠 cityToolCount==0 失效时，新会诊门禁依然能彻底拦住暴力碰壁！）
        var toolHolder = engine.Agents[0];
        toolHolder.EquippedTool = new CraftedTool { Name = "普通防尘口罩", MedicalProtection = 0.5f };

        var tester1 = engine.Agents[2];
        var tester2 = engine.Agents[3];
        var bystander = engine.Agents[4];
        bystander.AiDecisionCount = 1; // 模拟已觉醒市民

        // 1. 连续 2 次受挫 → 自动触发全城障碍会诊通报，全城同步知情卡点！
        var failEval = new CrisisEvaluationResult(false, false, 0, "已有70%进度，缺少重型阻尼锚固件与现场专业协同", null, MatchedStepIndex: 1);
        engine.ApplyCrisisAttemptEvaluation(tester1, "空口建议阻断断层", failEval);
        Assert.Equal(1, plan.Steps[0].ConsecutiveFailureCount);
        Assert.False(plan.Steps[0].BottleneckMeetingAnnounced);

        engine.ApplyCrisisAttemptEvaluation(tester2, "再次空口提议加固", failEval);
        Assert.Equal(2, plan.Steps[0].ConsecutiveFailureCount);
        Assert.True(plan.Steps[0].BottleneckMeetingAnnounced);
        Assert.Contains(engine.RecentWorldEvents, e => e.Text.Contains("全城会诊通报"));
        Assert.Contains(bystander.Memories, m => m.Summary.Contains("全城会诊通报"));

        // 2. 展板必须如实公开 sharedBottlenecks、stopBlindRetry=true 与 cityKeyAssets，驱动 AI 分析缺口而非暴力盲试
        var jsonOpts = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string boardJson = System.Text.Json.JsonSerializer.Serialize(
            plan.BuildNonSpoilerBoardForAi(engine.ElapsedSimHours, cityToolCount: 1, qualifiedKolCount: 0, allAgents: engine.Agents),
            jsonOpts);
        Assert.Contains("\"stopBlindRetry\":true", boardJson);
        Assert.Contains("sharedBottlenecks", boardJson);
        Assert.Contains("cityKeyAssets", boardJson);
        Assert.Contains("全城会诊共识", boardJson);

        // 3. 第 3 个单人市民（即便手上有旧工具但独自一人远在城郊、无现场同伴且全城无新装备）企图继续暴力试错 → 必须被严格拦截！
        var blindRetryNpc = engine.Agents.First(a => a.Id >= 5 && a.EquippedTool == null);
        blindRetryNpc.EquippedTool = toolHolder.EquippedTool;
        blindRetryNpc.X = -200f;
        blindRetryNpc.Z = 200f;
        bool skipped = plan.ShouldSkipRedundantAttempt(blindRetryNpc, engine.ElapsedSimHours, cityToolCount: 1, qualifiedKolCount: 0, out string skipReason, engine.Agents);
        Assert.True(skipped, "连续受挫触发全城会诊后，单人无新准备的暴力盲试必须被拦截");
        Assert.Contains("禁止盲目单试", skipReason);

        // 4. 当专业人员新造出对症实体装备，并与另一位专家/持线索同伴在 28m 内真实面对面汇合 → 立即解除锁定放行精准突破！
        var specialist = engine.Agents.First(a => CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation) && a.Id != toolHolder.Id);
        specialist.EquippedTool = new CraftedTool { Name = "重型阻尼锚固件", BlastShielding = 0.85f };
        specialist.X = toolHolder.X + 8f;
        specialist.Z = toolHolder.Z + 6f;

        bool skippedAfterCollab = plan.ShouldSkipRedundantAttempt(specialist, engine.ElapsedSimHours, cityToolCount: 2, qualifiedKolCount: 0, out _, engine.Agents);
        Assert.False(skippedAfterCollab, "造出新对症实体装备并在28m内真实面对面汇合同伴后，应立刻放行团队联合突破");
    }

    [Fact]
    public void CrisisPhysicalDifficulty_BlocksRemoteToolBorrowing_AndEnforcesTier3KolAndDualToolRequirements()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4295, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var plan = new CrisisSolutionPlan
        {
            Title = "T-9毒株源头封控",
            DisasterType = "高烈度复合毒雾",
            DifficultySpec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction),
            Steps =
            {
                new CrisisStep { StepIndex = 1, GoalTitle = "溯源", IsSolved = true, ProgressPercent = 100 },
                new CrisisStep { StepIndex = 2, GoalTitle = "制备阻断剂", RequiresCollaboration = true, RequiresToolOrResearch = true, ProgressPercent = 55 },
                new CrisisStep { StepIndex = 3, GoalTitle = "全城封控筑墙", RequiresCollaboration = true, RequiresDiplomacy = true, RequiresToolOrResearch = true, ProgressPercent = 50 }
            }
        };
        engine.InstallCrisisPlan(plan);

        // 1. 禁止隔空远程推进与借用装备：专家 A 手里有解毒阻断仪但在城南 (200, 200)，专家 B 在城北 (-150, -150) 独身空手提交 → 被 40%+ 现场协同硬门禁拦截，进度不涨！
        var holderFarAway = engine.Agents[0];
        holderFarAway.X = 200f; holderFarAway.Z = 200f;
        holderFarAway.EquippedTool = new CraftedTool { Name = "特种解毒阻断仪", MedicalProtection = 0.9f };

        var remoteActor = engine.Agents.First(a => a.Id != holderFarAway.Id && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));
        remoteActor.X = -150f; remoteActor.Z = -150f;
        remoteActor.EquippedTool = null;

        engine.ApplyCrisisAttemptEvaluation(remoteActor, "利用远处同伴的解毒阻断仪中和毒株", new CrisisEvaluationResult(true, true, 100, "方向正确", null, MatchedStepIndex: 2));
        Assert.Equal(55, plan.Steps[1].ProgressPercent);
        Assert.Contains("40%以上进入实地协同期", plan.AttemptHistory[0].Feedback);

        // 即使身边 28m 内有普通无装备同伴，仍因现场无实体装备而严格止步 60%（不可隔空借用城南工具）！
        var bareHelper = engine.Agents.First(a => a.Id != holderFarAway.Id && a.Id != remoteActor.Id);
        bareHelper.X = remoteActor.X + 5f; bareHelper.Z = remoteActor.Z + 5f;
        bareHelper.EquippedTool = null;
        bareHelper.KnownClues.Add("普通现场线索");
        engine.ApplyCrisisAttemptEvaluation(remoteActor, "与身旁无装备同伴远程借用城南阻断仪", new CrisisEvaluationResult(true, true, 100, "方向正确", null, MatchedStepIndex: 2));
        Assert.Equal(60, plan.Steps[1].ProgressPercent);
        Assert.Contains("不可隔空空喊借用工具", plan.AttemptHistory[0].Feedback);

        // 一旦 remoteActor 真开车/走到 holderFarAway 身边 10m 内面对面汇合 → 立即突破 60%（Ⅲ级单次 +20% → 75%/80%）！
        var peer2 = engine.Agents.First(a => a.Id != holderFarAway.Id && a.Id != remoteActor.Id && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));
        peer2.X = holderFarAway.X + 8f; peer2.Z = holderFarAway.Z + 6f;
        engine.ApplyCrisisAttemptEvaluation(peer2, "现场面对面协同操作解毒阻断仪", new CrisisEvaluationResult(true, true, 100, "现场操作有效", null, MatchedStepIndex: 2));
        Assert.True(plan.Steps[1].ProgressPercent > 60, "28m内面对面汇合持装备专家后应突破60%实操线");

        // 2. Ⅲ 级灭城危局最终第 3 步：须 KOL 率领 >= 4 名追随者且团队汇聚 >= 2 件实体装备！
        plan.Steps[1].IsSolved = true;
        plan.Steps[1].ProgressPercent = 100;

        var kol = engine.Agents[5];
        kol.IsKol = true;
        kol.FollowerCount = 2; // 仅 2 名追随者不足以统领 Ⅲ 级灭城封控（需 >= 4）
        kol.EquippedTool = new CraftedTool { Name = "冷库封控阀", BlastShielding = 0.8f };
        engine.ApplyCrisisAttemptEvaluation(kol, "率2人小队封控全城", new CrisisEvaluationResult(true, true, 100, "推进", null, MatchedStepIndex: 3));
        Assert.Equal(50, plan.Steps[2].ProgressPercent);
        Assert.Contains("至少4名追随者", plan.AttemptHistory[0].Feedback);

        // 追随者涨至 4 人，但团队仍只有 1 件工具 → 最高止步 60%！
        kol.FollowerCount = 4;
        var fol1 = engine.Agents[6]; fol1.FollowingKolId = kol.Id;
        engine.ApplyCrisisAttemptEvaluation(kol, "率4人阵营携单件装备封控", new CrisisEvaluationResult(true, true, 100, "推进", null, MatchedStepIndex: 3));
        Assert.Equal(60, plan.Steps[2].ProgressPercent);
        Assert.Contains("至少2件实体装备", plan.AttemptHistory[0].Feedback);

        // 阵营成员再造出第 2 件实体装备且现场协同 → 顺利越过 60%！
        fol1.EquippedTool = new CraftedTool { Name = "全城消毒喷淋网", MedicalProtection = 0.85f };
        fol1.X = kol.X + 6f; fol1.Z = kol.Z + 6f;
        engine.ApplyCrisisAttemptEvaluation(fol1, "双装备协同封控冷库与全城防线", new CrisisEvaluationResult(true, true, 100, "协同推进", null, MatchedStepIndex: 3));
        Assert.True(plan.Steps[2].ProgressPercent > 60);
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
