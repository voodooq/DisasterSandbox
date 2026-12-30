using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// P1 NPC 动态增强与防卡死自愈专项单元测试：
/// 1. 步行三级看门狗（6s L1 切向直步 / 12s L2 强推离建筑+±45°绕障 / 22s L3 认知重决策）与 L3 零扣时不消耗配额；
/// 2. 抵达目标加分封顶 +45 且同人 1 模拟小时限享 1 次，绝不绕过超额衰减与 Top 3 公平上限；
/// 3. B 层表演层严格「视觉与逻辑分离」：微踱步 <= 4.0m 与聚谈圈朝向绝不修改 NPCAgent 逻辑坐标 (X, Z) 或逻辑朝向；
/// 4. StaticSingleStreamingSystemPrompt 字节级 SHA-256 严格零变动。
/// </summary>
public sealed class NpcLivelinessTests
{
    private static SimulationEngine CreateTestEngine(int pop = 24, int seed = 2026)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.UseThoughtQuotaClock = true;
        return engine;
    }

    [Fact]
    public void WalkingWatchdog_TriggersL1L2L3_AndL3RecoveryConsumesZeroQuotaAndCountdown()
    {
        var engine = CreateTestEngine();
        var npc = engine.Agents[0];
        var rng = new Random(7);
        npc.X = 0f;
        npc.Z = 0f;
        npc.VehicleId = null;
        npc.ShelteredInId = null;
        npc.WalkEdgeId = 5;

        bool sawL1 = false;
        bool sawL2 = false;
        // 连续 23 秒原地无进展朝远处目标前进
        for (int s = 0; s < 23; s++)
        {
            var (forceDirect, sx, sz, forcePush) = engine.Liveliness.UpdateWalkingProgress(
                npc, hasActiveGoal: true, "pt:hospital", "中心医院",
                targetX: 120f, targetZ: 120f, arriveRadius: 12f,
                dtSec: 1.0f, elapsedSimHours: engine.ElapsedSimHours, rng);

            if (s == 5)
            {
                Assert.True(forceDirect);
                Assert.Equal(-1, npc.WalkEdgeId);
                sawL1 = true;
            }
            if (s == 11)
            {
                Assert.True(forcePush);
                Assert.True(MathF.Abs(sx) > 0.01f || MathF.Abs(sz) > 0.01f);
                sawL2 = true;
            }
        }

        Assert.True(sawL1);
        Assert.True(sawL2);
        Assert.True(npc.PendingStuckRecoveryThink);
        Assert.Contains(npc.Memories, m => m.Summary.Contains("[路线受阻]", StringComparison.Ordinal));
        Assert.Equal(1, engine.Liveliness.StuckTier1Count);
        Assert.Equal(1, engine.Liveliness.StuckTier2Count);
        Assert.Equal(1, engine.Liveliness.StuckTier3Count);

        // 验证 L3 脱困重决策在 LLMScheduler 完成后严格 0 扣时（不消耗 PreDisasterThoughtsCompleted 与 RemainingCountdownHours）
        using var scheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 20,
            MinIntervalBetweenRequestsSeconds = 0.0
        })
        {
            Mode = LLMRunMode.DemoMock,
            UseStreamingSingleMode = true
        };
        scheduler.ResetForNewSimulation(engine);
        float cdBefore = engine.RemainingCountdownHours;
        int budgetUsedBefore = engine.PreDisasterThoughtsCompleted;

        // Enqueue L3 脱困请求并驱动 DemoMock 回收
        Assert.True(scheduler.Gate.Enqueue(npc.Id, TriggerPriority.P1_KeyRole, "[L3脱困] 前往医院受阻", nowSec: 1.0, bypassCooldown: true));
        // 直接调用 Tick 启动与完成
        for (int i = 0; i < 6; i++)
        {
            scheduler.Tick(engine, "测试火灾", 0.1f);
            Thread.Sleep(45);
        }

        Assert.Equal(budgetUsedBefore, engine.PreDisasterThoughtsCompleted);
        Assert.Equal(cdBefore, engine.RemainingCountdownHours);
    }

    [Fact]
    public void ArrivalBonus_CappedAt45_OncePerSimHour_AndPreservesTop3FairnessLimit()
    {
        var engine = CreateTestEngine(pop: 24, seed: 3030);
        using var scheduler = new LLMScheduler();
        scheduler.ResetForNewSimulation(engine);

        // 全员均完成 3 次思考，消除 0 思考保底干扰
        foreach (var a in engine.Agents)
        {
            a.AiDecisionCount = 3;
            a.IdleWaitSeconds = 0f;
            a.LastArrivalBonusSimHour = -99f;
        }

        var arrived = engine.Agents[0];
        var normal = engine.Agents[1];
        arrived.JustArrivedTarget = true;

        var reqArr = new TriggerRequest(arrived.Id, TriggerPriority.P2_EventCitizen, "[抵达] 已到达医院", 1.0);
        var reqNorm = new TriggerRequest(normal.Id, TriggerPriority.P2_EventCitizen, "公平轮询", 1.0);

        double diffFirst = scheduler.ComputeFairDispatchScore(engine, reqArr) - scheduler.ComputeFairDispatchScore(engine, reqNorm);
        Assert.Equal(45.0, diffFirst, precision: 2);

        // 1 模拟小时内再次标记抵达：不得再次白嫖 +45 加分
        arrived.LastArrivalBonusSimHour = engine.ElapsedSimHours;
        double diffCooldown = scheduler.ComputeFairDispatchScore(engine, reqArr) - scheduler.ComputeFairDispatchScore(engine, reqNorm);
        Assert.Equal(0.0, diffCooldown, precision: 2);

        // 验证超额衰减不被抵达加分绕过：若某人已比均值多思考 4 次，即便抵达也不压过正常市民
        arrived.LastArrivalBonusSimHour = -99f;
        arrived.AiDecisionCount = 7; // 超出均值 ~4 次 -> -180 衰减远超 +45
        double diffOver = scheduler.ComputeFairDispatchScore(engine, reqArr) - scheduler.ComputeFairDispatchScore(engine, reqNorm);
        Assert.True(diffOver < -50.0, $"超额者即使抵达也不应绕过衰减，实际分差={diffOver:F1}");

        // 验证空闲等待加权：IdleWaitSeconds * 1.8 生效且封顶 36.0
        normal.IdleWaitSeconds = 10f;
        var reqIdle = new TriggerRequest(normal.Id, TriggerPriority.P2_EventCitizen, "公平轮询", 1.0);
        var reqActive = new TriggerRequest(engine.Agents[2].Id, TriggerPriority.P2_EventCitizen, "公平轮询", 1.0);
        Assert.Equal(18.0, scheduler.ComputeFairDispatchScore(engine, reqIdle) - scheduler.ComputeFairDispatchScore(engine, reqActive), precision: 2);

        normal.IdleWaitSeconds = 100f;
        Assert.Equal(36.0, scheduler.ComputeFairDispatchScore(engine, reqIdle) - scheduler.ComputeFairDispatchScore(engine, reqActive), precision: 2);

        // 120 轮调度模拟（持续给前 3 名塞抵达事件）：Top 3 占比仍不得超过 45%
        foreach (var a in engine.Agents)
        {
            a.AiDecisionCount = 0;
            a.IdleWaitSeconds = 0f;
            a.LastArrivalBonusSimHour = -99f;
        }
        var dispatchCounts = new int[engine.Agents.Count];
        var buf = new List<TriggerRequest>(4);
        double clock = 0.0;
        var simScheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 100,
            MinIntervalBetweenRequestsSeconds = 0.0,
            CooldownP1Seconds = 0.0,
            CooldownP2Seconds = 0.0
        });
        simScheduler.ResetForNewSimulation(engine);

        for (int round = 0; round < 120; round++)
        {
            clock += 2.0;
            for (int i = 0; i < engine.Agents.Count; i++)
            {
                bool spamArrival = i < 3;
                if (spamArrival)
                {
                    engine.Agents[i].JustArrivedTarget = true;
                    simScheduler.Gate.Enqueue(i, TriggerPriority.P2_EventCitizen, "[抵达] 模拟高频抵达", clock, bypassCooldown: true);
                }
                else
                {
                    simScheduler.Gate.Enqueue(i, TriggerPriority.P2_EventCitizen, "轮询", clock, bypassCooldown: true);
                }
            }

            Assert.True(simScheduler.Gate.TryDequeueBatch(clock, buf, r => simScheduler.ComputeFairDispatchScore(engine, r)));
            int picked = buf[0].NpcId;
            dispatchCounts[picked]++;
            engine.Agents[picked].AiDecisionCount++;
            engine.Agents[picked].LastArrivalBonusSimHour = engine.ElapsedSimHours;
            engine.Agents[picked].JustArrivedTarget = false;
            simScheduler.Gate.NotifyRequestCompleted();
        }

        int top3Sum = dispatchCounts.OrderByDescending(c => c).Take(3).Sum();
        double top3Ratio = top3Sum / 120.0;
        Assert.True(top3Ratio <= 0.45, $"Top 3 占比应 <= 45%，实际 {top3Ratio * 100:F1}%");
    }

    [Fact]
    public void IdlePerformance_SeparatesVisualFromLogic_Respects4mCap_AndToggleOffClearsOffsets()
    {
        var engine = CreateTestEngine(pop: 24, seed: 4040);
        var a = engine.Agents[0];
        var b = engine.Agents[1];
        a.X = 10f; a.Z = 10f; a.HeadingX = 0f; a.HeadingZ = 1f; a.VelX = 0f; a.VelZ = 0f; a.VehicleId = null; a.ShelteredInId = null; a.CurrentAction = ActionType.LiveNormally;
        b.X = 14f; b.Z = 10f; b.HeadingX = 0f; b.HeadingZ = 1f; b.VelX = 0f; b.VelZ = 0f; b.VehicleId = null; b.ShelteredInId = null; b.CurrentAction = ActionType.LiveNormally;

        var rng = new Random(99);
        for (int i = 0; i < 60; i++)
        {
            engine.Liveliness.UpdateIdlePerformance(
                engine.Agents, engine.Layout, enabled: true, engine.RemainingCountdownHours, engine.Helipad, dtSec: 0.25f, rng);

            // 逻辑坐标与逻辑朝向 100% 物理纯净，绝不被微踱步或聚谈圈篡改！
            Assert.Equal(10f, a.X);
            Assert.Equal(10f, a.Z);
            Assert.Equal(0f, a.HeadingX);
            Assert.Equal(1f, a.HeadingZ);
            Assert.Equal(14f, b.X);
            Assert.Equal(10f, b.Z);

            float offLenA = MathF.Sqrt(a.VisualOffsetX * a.VisualOffsetX + a.VisualOffsetZ * a.VisualOffsetZ);
            float offLenB = MathF.Sqrt(b.VisualOffsetX * b.VisualOffsetX + b.VisualOffsetZ * b.VisualOffsetZ);
            Assert.True(offLenA <= NpcLivelinessTracker.MaxVisualAnchorRadiusMeters + 0.001f);
            Assert.True(offLenB <= NpcLivelinessTracker.MaxVisualAnchorRadiusMeters + 0.001f);
        }

        // 近距离两位驻足同伴应触发聚谈圈姿态与视觉朝向彼此
        Assert.Equal(NpcVisualPose.Chatting, a.VisualPose);
        Assert.True(a.HasVisualHeadingOverride);
        Assert.True(a.VisualHeadingX > 0.7f);

        // 一键关闭开关：立刻清零视觉偏移与姿态覆写
        engine.Liveliness.UpdateIdlePerformance(
            engine.Agents, engine.Layout, enabled: false, engine.RemainingCountdownHours, engine.Helipad, dtSec: 0.1f, rng);
        Assert.Equal(0f, a.VisualOffsetX);
        Assert.Equal(0f, a.VisualOffsetZ);
        Assert.False(a.HasVisualHeadingOverride);
        Assert.Equal(NpcVisualPose.Normal, a.VisualPose);
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_RemainsStrictlyUnchangedInP1()
    {
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal("FD59E1AB42E1A8D0BBF7DD30E17988FD941FE74AE1417EE2A4E3FC33BE92761D", sha);
    }
}
