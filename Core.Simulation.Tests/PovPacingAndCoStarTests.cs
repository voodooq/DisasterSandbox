using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Narrative;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// POV 主角每 3~4 轮主线节拍（目标占总思考配额 22%~28%）、火种接棒调度切换、
/// 对手戏连携唤醒（一次性消耗 + 6 轮冷却防乒乓）及非 POV 模式零回归专项测试。
/// </summary>
public sealed class PovPacingAndCoStarTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void PovScheduler_120Rounds24Agents_Maintains20To30PercentShareAndAwakensAll()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 6101, maxKols: 4, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.ShrewdHoarder;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        int bearerId = engine.Torch.CurrentBearerNpcId;
        Assert.InRange(bearerId, 0, engine.Agents.Count - 1);

        var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        int first10BearerDispatches = 0;
        int totalBearerDispatches = 0;

        for (int round = 0; round < 120; round++)
        {
            // 模拟每轮全城存活市民都在候补池内等待公平评分（与真实调度同源）
            int bestNpcId = -1;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < engine.Agents.Count; i++)
            {
                var req = new TriggerRequest(i, TriggerPriority.P1_KeyRole, "模拟公平调度轮询", round);
                double score = scheduler.ComputeFairDispatchScore(engine, req);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestNpcId = i;
                }
            }

            Assert.InRange(bestNpcId, 0, engine.Agents.Count - 1);
            scheduler.RecordDispatchedNpc(bestNpcId);
            engine.Agents[bestNpcId].AiDecisionCount++;

            if (bestNpcId == bearerId)
            {
                totalBearerDispatches++;
                if (round < 10) first10BearerDispatches++;
            }
        }

        double share = totalBearerDispatches / 120.0;
        Assert.InRange(first10BearerDispatches, 2, 3);
        Assert.InRange(share, 0.20, 0.30);

        // 证明其余 23 位市民在 120 轮内全部正常觉醒，未被主角垄断
        int unawakened = engine.Agents.Count(a => a.AiDecisionCount == 0);
        Assert.Equal(0, unawakened);
    }

    [Fact]
    public void NonPovMode_FairDispatchScore_StaysUnchangedWithZeroBias()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6201, maxKols: 3, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.None;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        Assert.False(engine.Torch.IsActive);

        var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        // 人为设定所有市民均已觉醒 2 次，0 号角色多思考 4 次（共 6 次）
        for (int i = 0; i < engine.Agents.Count; i++)
            engine.Agents[i].AiDecisionCount = 2;
        engine.Agents[0].AiDecisionCount = 6;
        engine.Agents[1].AiDecisionCount = 2;

        // 非 POV 模式下即使 0 号偶发置标也不能享受免罚或比例基准
        double score0 = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(0, TriggerPriority.P1_KeyRole, "轮询", 1));
        double score1 = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(1, TriggerPriority.P1_KeyRole, "轮询", 1));
        // avg = (6 + 2*11)/12 = 2.333...; 0 号 deficit = -3.666... => -45 倍惩罚；1 号 deficit = +0.333... => +35 倍加分
        Assert.True(score0 < -100.0, $"非 POV 模式超额者应承受原 -45/次罚分，实际: {score0}");
        Assert.True(score1 > score0 + 150.0, $"非 POV 模式普通市民得分应远高于超额者: s1={score1}, s0={score0}");

        // 且 TryRegisterPovCoStar 在非 POV 模式必须拒绝触发
        Assert.False(scheduler.TryRegisterPovCoStar(engine, 1, "非POV不应触发"));
        Assert.False(scheduler.HasActivePovCoStarBonus(engine, 1));
    }

    [Fact]
    public void PovCoStarBonus_Grants35_ConsumesAfterOneDispatch_AndEnforcesSixRoundCooldown()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6301, maxKols: 3, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.PragmaticEngineer;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        int bearerId = engine.Torch.CurrentBearerNpcId;
        int partnerId = engine.Agents.First(a => a.Id != bearerId).Id;

        var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        // 全员均已觉醒 2 次，基线公平比较
        for (int i = 0; i < engine.Agents.Count; i++)
            engine.Agents[i].AiDecisionCount = 2;

        double baseScore = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(partnerId, TriggerPriority.P1_KeyRole, "基线", 1));
        Assert.True(scheduler.TryRegisterPovCoStar(engine, partnerId, "面对面换线索"));
        Assert.True(scheduler.HasActivePovCoStarBonus(engine, partnerId));

        double boostedScore = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(partnerId, TriggerPriority.P1_KeyRole, "对手戏", 1));
        Assert.Equal(baseScore + 35.0, boostedScore, precision: 3);

        // 冷却期（6 轮且 1.5 模拟小时内）重复触发必须被拒绝，防二人转死循环
        Assert.False(scheduler.TryRegisterPovCoStar(engine, partnerId, "重复互动尝试"));

        // 完成 1 次思考后立即消耗掉 +35 加成
        scheduler.RecordDispatchedNpc(partnerId);
        Assert.False(scheduler.HasActivePovCoStarBonus(engine, partnerId));

        // 推进不足 6 轮仍处于冷却中
        for (int i = 0; i < 4; i++)
            scheduler.RecordDispatchedNpc((partnerId + 1 + i) % engine.Agents.Count);
        Assert.False(scheduler.TryRegisterPovCoStar(engine, partnerId, "第5轮未出冷却"));

        // 再推进 1 轮（累计满 6 轮）后冷却解除，允许再次触发对手戏
        scheduler.RecordDispatchedNpc((partnerId + 5) % engine.Agents.Count);
        Assert.True(scheduler.TryRegisterPovCoStar(engine, partnerId, "满6轮可再触发"));
        Assert.True(scheduler.HasActivePovCoStarBonus(engine, partnerId));
    }

    [Fact]
    public void TorchRelay_SwitchesPovSchedulingBaselineAndRecent2ImmediatelyToSuccessor()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 6401, maxKols: 3, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.VeteranElder;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        int firstBearerId = engine.Torch.CurrentBearerNpcId;

        var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        // 模拟前任跑了若干轮，且即将接棒的新人先前也思考过 6 次（高历史计数）
        var successorCandidate = engine.Agents.First(a => a.Id != firstBearerId);
        successorCandidate.X = engine.Agents[firstBearerId].X + 4f;
        successorCandidate.Z = engine.Agents[firstBearerId].Z + 4f;
        for (int i = 0; i < engine.Agents.Count; i++)
            engine.Agents[i].AiDecisionCount = 2;
        successorCandidate.AiDecisionCount = 6;
        for (int r = 0; r < 12; r++)
            scheduler.RecordDispatchedNpc(r % 3 == 0 ? firstBearerId : (firstBearerId + 1 + (r % 5)) % engine.Agents.Count);

        // 触发前任阵亡并传火
        var firstBearer = engine.Agents[firstBearerId];
        firstBearer.Health = 0f;
        firstBearer.CauseOfDeath = DeathCause.Fire;
        Assert.True(engine.Torch.TryHandleAgentDeath(engine, firstBearer, out var relay));
        Assert.NotNull(relay);

        int newBearerId = engine.Torch.CurrentBearerNpcId;
        Assert.NotEqual(firstBearerId, newBearerId);

        // 即使新继承者接棒前有历史思考次数，接棒瞬间重置比例基准并获得开局穿插/免罚权
        double newBearerScore = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(newBearerId, TriggerPriority.P1_KeyRole, "接棒后调度", 20));
        Assert.True(newBearerScore > 100.0, $"新火种继承者接棒后应立即获得 POV 比例基准与穿插权，实际得分: {newBearerScore}");
    }

    [Fact]
    public void PovScheduler_195Rounds24Agents_Maintains22To28PercentShareAndSideCastAverageAbove5_5()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 6102, maxKols: 4, saboteurMode: SaboteurMode.Off);
        cfg.PovArchetype = ProtagonistArchetype.ShrewdHoarder;
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        Assert.Equal(195, engine.PreDisasterThoughtBudget);
        int bearerId = engine.Torch.CurrentBearerNpcId;

        var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        int totalBearerDispatches = 0;
        for (int round = 0; round < 195; round++)
        {
            int bestNpcId = -1;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < engine.Agents.Count; i++)
            {
                double score = scheduler.ComputeFairDispatchScore(engine, new TriggerRequest(i, TriggerPriority.P1_KeyRole, "模拟195轮平衡档", round));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestNpcId = i;
                }
            }
            scheduler.RecordDispatchedNpc(bestNpcId);
            engine.Agents[bestNpcId].AiDecisionCount++;
            if (bestNpcId == bearerId) totalBearerDispatches++;
        }

        double share = totalBearerDispatches / 195.0;
        Assert.InRange(share, 0.22, 0.28);
        Assert.Equal(0, engine.Agents.Count(a => a.AiDecisionCount == 0));

        double sideCastAvg = engine.Agents.Where(a => a.Id != bearerId).Average(a => a.AiDecisionCount);
        Assert.True(sideCastAvg >= 5.5, $"23 位配角平均思考次数应 >= 5.5，实际: {sideCastAvg:F2}");
    }

    [Fact]
    public void StaticPromptSha256_AndSummaryCsv41Columns_RemainLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
