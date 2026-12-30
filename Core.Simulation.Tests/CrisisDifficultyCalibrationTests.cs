using System.Text;
using System.Text.Json;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 物理诚实难度校准专项回归测试：
/// 1) Ⅰ~Ⅳ 级 3/4/5/6 步分级与 1.5/2.2/2.8/3.5h 最终部署倒计时；
/// 2) 严格步骤顺序锁：第 N 步未达 80%/完成前严禁跳步推进第 N+1 步；
/// 3) C# 引擎硬核验堵死裁判放水：40%+ 现场 28m 协同/装备校验 + 缺项/未现场协同评语压低增量(<=5%)且禁止收口至 100%；
/// 4) 线索发掘前置门槛：全城公开有效线索不足时，当前步最多止步 40%；
/// 5) 最终步方案定稿后强制触发 startedDeployment=true 并经过真实物理部署耗时才能解除危机。
/// </summary>
public sealed class CrisisDifficultyCalibrationTests
{
    private static SimulationEngine CreateTown(int seed = 5501, int pop = 24)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5);
        return new SimulationEngine(cfg, new FireDisasterModule(), new PlagueDisasterModule());
    }

    [Fact]
    public void TierSpecs_ScaleSteps3To6_AndDeploymentHours1_5To3_5()
    {
        var t1 = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier1_LocalAnomaly);
        var t2 = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier2_RegionalCrisis);
        var t3 = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction);
        var t4 = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier4_Apocalypse);

        Assert.Equal(3, t1.StepCount);
        Assert.Equal(4, t2.StepCount);
        Assert.Equal(5, t3.StepCount);
        Assert.Equal(6, t4.StepCount);

        Assert.Equal(1.5f, t1.FinalDeploymentHours, precision: 2);
        Assert.Equal(2.2f, t2.FinalDeploymentHours, precision: 2);
        Assert.Equal(2.8f, t3.FinalDeploymentHours, precision: 2);
        Assert.Equal(3.5f, t4.FinalDeploymentHours, precision: 2);

        // 验证 EnsureSpecCompliance 自动生成对应 6 步与 18 条线索
        var engine = CreateTown(seed: 5502);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("灭世双灾", engine.Agents, 5502);
        plan.EnsureSpecCompliance(t4, engine.Agents, 5502);
        Assert.Equal(6, plan.Steps.Count);
        Assert.Equal(18, plan.InitialClues.Count);
    }

    [Fact]
    public void StrictOrderLock_BlocksSkippingToStep2BeforeStep1Reaches80Percent()
    {
        var engine = CreateTown(seed: 5503);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("黑菌尸潮", engine.Agents, 5503);
        plan.EnsureSpecCompliance(CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction), engine.Agents, 5503);
        engine.InstallCrisisPlan(plan);

        // 第 1 步仅 38%（复现本地局实测场景）：GetEvaluableSteps 不得包含第 2 步，且强行提交步 2 必须被拦截！
        plan.Steps[0].ProgressPercent = 38;
        Assert.Single(plan.GetEvaluableSteps());
        Assert.Equal(1, plan.GetEvaluableSteps()[0].StepIndex);

        var actor = engine.Agents[0];
        actor.EquippedTool = new CraftedTool { Name = "检测装备", BlastShielding = 0.7f };
        bool advanced = engine.ApplyCrisisAttemptEvaluation(
            actor,
            "直接抢跑步2切断电力链封控",
            new CrisisEvaluationResult(true, false, 20, "联合落地封控", null, MatchedStepIndex: 2));

        Assert.False(advanced);
        Assert.Equal(0, plan.Steps[1].ProgressPercent);
        Assert.Contains("严格步骤顺序锁", plan.AttemptHistory[0].Feedback);

        // 第 1 步推进到 80% 后，立刻解锁第 2 步！
        plan.Steps[0].ProgressPercent = 80;
        var unlocked = plan.GetEvaluableSteps();
        Assert.Contains(unlocked, s => s.StepIndex == 1);
        Assert.Contains(unlocked, s => s.StepIndex == 2);
        Assert.DoesNotContain(unlocked, s => s.StepIndex == 3);
    }

    [Fact]
    public void EngineHardGuards_ClampLeakyJudgeFeedback_AndBlock40PercentWithoutOnsiteOrClues()
    {
        var engine = CreateTown(seed: 5504);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("黑菌尸潮", engine.Agents, 5504);
        plan.EnsureSpecCompliance(CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction), engine.Agents, 5504);
        engine.InstallCrisisPlan(plan);

        // 1) 裁判放水拦截（<50% 写“相距77m未现场协同”或“抑菌剂配制未涉及”但给了 +18/+20）→ 强制压低至 <= 5%！
        var a0 = engine.Agents[0];
        var a1 = engine.Agents[1];
        a0.X = 0f; a0.Z = 0f; a0.EquippedTool = null;
        a1.X = 120f; a1.Z = 120f; a1.EquippedTool = null;

        plan.Steps[0].ProgressPercent = 20;
        engine.ApplyCrisisAttemptEvaluation(
            a0,
            "远程比对时间线锁定源头方向",
            new CrisisEvaluationResult(true, false, 18, "时间线比对锁定源头方向，但电网调度员相距77m未现场协同", null, MatchedStepIndex: 1));
        Assert.InRange(plan.Steps[0].ProgressPercent, 20, 25);

        // 2) 裁判在 80% 临门收口写“但缺爆破封管与居民疏散维度”却给 +20 判完成 → 严禁收口至 100%！
        for (int i = 0; i < 5; i++)
        {
            engine.Agents[i].X = 10f; engine.Agents[i].Z = 10f;
            engine.Agents[i].EquippedTool = new CraftedTool { Name = $"工具{i}", BlastShielding = 0.7f };
            plan.Steps[0].ContributorNpcIds.Add(engine.Agents[i].Id);
        }
        foreach (var cl in plan.InitialClues)
            if (!cl.IsNoise) plan.TryAddPublicClue(cl.ClueText);

        plan.Steps[0].ProgressPercent = 80;
        plan.Steps[0].LastContributorNpcId = engine.Agents[0].Id;
        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[1],
            "联合封堵主管道",
            new CrisisEvaluationResult(true, true, 20, "有装备协同+封堵方案落地，但缺爆破封管与居民疏散维度", null, MatchedStepIndex: 1));

        Assert.False(plan.Steps[0].IsSolved);
        Assert.True(plan.Steps[0].ProgressPercent < 100, $"缺核心维度评语绝不可收口至100%，实际={plan.Steps[0].ProgressPercent}");

        // 3) 线索发掘前置门槛：清空公共线索后，哪怕现场有装备有同伴，步 1 超过 40% 必须被拦截在 40%！
        plan.DiscoveredClues.Clear();
        plan.Steps[0].ProgressPercent = 30;
        plan.Steps[0].LastContributorNpcId = -1;
        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[2],
            "直接推进排查源头超过40%",
            new CrisisEvaluationResult(true, false, 20, "排查方向准确", null, MatchedStepIndex: 1));
        Assert.Equal(40, plan.Steps[0].ProgressPercent);
        Assert.Contains("公开至少", plan.AttemptHistory[0].Feedback);

        // 4) 现场 28m 实体协同硬校验：公开线索充足后，若独自一人在偏僻处且无装备，严禁突破 40%！
        foreach (var cl in plan.InitialClues)
            if (!cl.IsNoise) plan.TryAddPublicClue(cl.ClueText);
        var loner = engine.Agents[10];
        loner.X = -260f; loner.Z = -260f;
        loner.EquippedTool = null;
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            if (i == loner.Id) continue;
            if (MathF.Abs(engine.Agents[i].X - loner.X) < 40f && MathF.Abs(engine.Agents[i].Z - loner.Z) < 40f)
            {
                engine.Agents[i].X = 100f;
                engine.Agents[i].Z = 100f;
            }
        }
        plan.Steps[0].ProgressPercent = 35;
        plan.Steps[0].LastContributorNpcId = -1;
        engine.ApplyCrisisAttemptEvaluation(
            loner,
            "单人远程推进管网排查",
            new CrisisEvaluationResult(true, false, 20, "方向准确", null, MatchedStepIndex: 1));
        Assert.Equal(40, plan.Steps[0].ProgressPercent);
        Assert.Contains("40%以上进入实地协同期", plan.AttemptHistory[0].Feedback);
    }

    [Fact]
    public void FinalStep_TriggersStartedDeploymentTrue_AndRequiresRealDeploymentTimeToWin()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ds_deploy_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var engine = CreateTown(seed: 5505);
            var logger = new RunTelemetryLogger(tempDir, "test-model", "Local", runIdOverride: "deploy_01");
            engine.TelemetryLogger = logger;

            var plan = CrisisSolutionPlan.CreateRandomizedFallback("黑菌尸潮", engine.Agents, 5505);
            var tier3 = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction);
            plan.EnsureSpecCompliance(tier3, engine.Agents, 5505);
            engine.InstallCrisisPlan(plan);
            logger.BeginRun(engine, "test-model", "Local", "黑菌尸潮");

            foreach (var cl in plan.InitialClues)
                if (!cl.IsNoise) plan.TryAddPublicClue(cl.ClueText);

            // 前 4 步已全部攻克，准备攻克第 5 步（最终全城执行步）
            for (int i = 0; i < plan.Steps.Count - 1; i++)
            {
                plan.Steps[i].ProgressPercent = 100;
                plan.Steps[i].IsSolved = true;
            }

            var kol = engine.Agents[0];
            kol.IsKol = true;
            kol.FollowerCount = 5;
            kol.X = 0f; kol.Z = 0f;
            kol.EquippedTool = new CraftedTool { Name = "全城阻断主阀", BlastShielding = 0.8f };
            for (int i = 1; i <= 5; i++)
            {
                engine.Agents[i].FollowingKolId = kol.Id;
                engine.Agents[i].X = i * 3f;
                engine.Agents[i].Z = 0f;
                engine.Agents[i].EquippedTool = new CraftedTool { Name = $"协同装备{i}", BlastShielding = 0.7f };
            }

            var finalStep = plan.GetFinalExecutionStep()!;
            finalStep.ProgressPercent = 90;
            for (int i = 0; i < 4; i++) finalStep.ContributorNpcIds.Add(engine.Agents[i].Id);
            finalStep.LastContributorNpcId = engine.Agents[3].Id;

            // 第 5 人定稿最终步 → 必须启动 FinalDeploymentActive 且日志 startedDeployment == true，绝不 0 秒直接判胜！
            bool triggered = engine.ApplyCrisisAttemptEvaluation(
                engine.Agents[4],
                "KOL率全城团队同步部署管网阻断与抑菌封控",
                new CrisisEvaluationResult(true, true, 20, "全城同步封控方案已定稿", null, MatchedStepIndex: finalStep.StepIndex));

            Assert.True(triggered);
            Assert.True(plan.FinalDeploymentActive);
            Assert.Equal(2.8f, plan.FinalDeploymentRequiredHours, precision: 2);
            Assert.False(finalStep.IsSolved);
            Assert.Equal(SimulationEndState.Running, engine.EndState);

            // 验证 JSONL 黑匣子中 crisis_eval 真实记录了 startedDeployment = true 且 completed = false
            string[] lines = File.ReadAllLines(logger.JsonlPath, Encoding.UTF8);
            var evalLine = lines.Last(l => l.Contains("\"event\":\"crisis_eval\"", StringComparison.Ordinal));
            using (var doc = JsonDocument.Parse(evalLine))
            {
                Assert.True(doc.RootElement.GetProperty("startedDeployment").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("completed").GetBoolean());
            }

            // 推进模拟时间走完物理部署倒计时 → 正式宣告灾前大捷！
            for (int t = 0; t < 120 && !engine.IsCompleted; t++)
                engine.Step(0.5f, simHoursPerSec: 0.4f);

            Assert.True(plan.IsFullySolved);
            Assert.Equal(SimulationEndState.DisasterAvertedVictory, engine.EndState);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
