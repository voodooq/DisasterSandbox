using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;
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
    public void TenNpcsToSupermarket_DisperseOutsideBuilding_NoOverlap_AndRestockSucceeds()
    {
        var engine = CreateTestEngine(pop: 16, seed: 4202);
        var targets = new List<(float X, float Z)>(10);

        for (int i = 0; i < 10; i++)
        {
            var npc = engine.Agents[i];
            npc.CurrentAction = ActionType.HoardSupplies;
            npc.AiTargetIntent = "supermarket";
            npc.SuppliesDays = 1.0f;
            npc.LastSupermarketRestockSimHour = -99f;

            var (tx, tz) = engine.ComputeDispersedLandmarkPoint(
                npc.Id, engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, "supermarket");
            targets.Add((tx, tz));

            // 1) 每个人的终点必须在建筑碰撞体（含 1.8m 缓冲）外侧
            Assert.False(engine.Layout.IsInsideAnyBuilding(tx, tz, padding: 1.8f),
                $"NPC {npc.Id} 目标 ({tx:F1},{tz:F1}) 过于贴近或位于建筑内");

            // 将 NPC 放在各自的门前停靠点，验证能正常触发领粮不卡墙
            npc.X = tx;
            npc.Z = tz;
            npc.VelX = 0f;
            npc.VelZ = 0f;
            npc.VehicleId = null;
            npc.ShelteredInId = null;
        }

        // 2) 10 个终点两两互不重叠（最小间距 >= 1.2m）
        for (int i = 0; i < targets.Count; i++)
        {
            for (int j = i + 1; j < targets.Count; j++)
            {
                float dx = targets[i].X - targets[j].X;
                float dz = targets[i].Z - targets[j].Z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                Assert.True(d >= 1.2f, $"终点 {i} 与 {j} 距离过近：{d:F2}m");
            }
        }

        float stockBefore = engine.SupermarketStockDays;
        engine.Step(dtSec: 0.5f, simHoursPerSec: 0.05f);
        Assert.True(engine.SupermarketStockDays < stockBefore, "门前停靠环内的市民应成功触发超市领粮");
        for (int i = 0; i < 10; i++)
        {
            Assert.True(engine.Agents[i].SuppliesDays > 1.0f, $"NPC {i} 应成功领到超市口粮");
        }

        // 3) 站立完全叠在一起的两名 NPC 应被局部社交距离分离力柔和推开
        var s1 = engine.Agents[10];
        var s2 = engine.Agents[11];
        s1.X = targets[0].X; s1.Z = targets[0].Z; s1.VelX = 0f; s1.VelZ = 0f; s1.CurrentAction = ActionType.LiveNormally; s1.MovePlan = null;
        s2.X = targets[0].X; s2.Z = targets[0].Z; s2.VelX = 0f; s2.VelZ = 0f; s2.CurrentAction = ActionType.LiveNormally; s2.MovePlan = null;
        for (int step = 0; step < 30; step++)
            engine.Step(dtSec: 0.1f, simHoursPerSec: 0.01f);
        float sepDist = MathF.Sqrt((s1.X - s2.X) * (s1.X - s2.X) + (s1.Z - s2.Z) * (s1.Z - s2.Z));
        Assert.True(sepDist >= 0.4f, $"重叠市民应被局部排斥力推开，实际间距 {sepDist:F2}m");
    }

    [Fact]
    public void FaceToFaceClueExchange_DoesNotSpamSamePairWithinOneHour()
    {
        var engine = CreateTestEngine(pop: 8, seed: 4203);
        var plan = new CrisisSolutionPlan
        {
            Title = "测试危机",
            DisasterType = "测试灾害",
            Steps = new List<CrisisStep>
            {
                new() { StepIndex = 1, GoalTitle = "步骤一", SecretMethodSummary = "验证一" }
            }
        };
        engine.InstallCrisisPlan(plan);

        var a = engine.Agents[0];
        var b = engine.Agents[1];
        a.X = 10f; a.Z = 10f; a.VehicleId = null; a.ShelteredInId = null;
        b.X = 12f; b.Z = 10f; b.VehicleId = null; b.ShelteredInId = null;
        a.KnownClues.Clear();
        b.KnownClues.Clear();
        for (int c = 0; c < 8; c++)
        {
            a.KnownClues.Add($"线索A_{c}");
            b.KnownClues.Add($"线索B_{c}");
        }

        // 在同一个模拟小时内推进 6 轮面对面交换周期（每轮 >= 2.5s），不得无限 ping-pong 互刷记忆
        for (int k = 0; k < 20; k++)
            engine.Step(dtSec: 0.5f, simHoursPerSec: 0.01f);

        int shareMemCount = a.Memories.Count(m => m.Summary.Contains("分享了关键灾难线索", StringComparison.Ordinal));
        Assert.True(shareMemCount <= 1, $"同一对市民 1 模拟小时内不应重复互刷会面线索记忆，实际 {shareMemCount} 次");
    }

    [Fact]
    public void BuildingBounds_MatchRealGlbAndSwapOnRotation_AndNoMicroRestockLoop()
    {
        // 1. 过宽商业楼（variant=4 即 building-e）必须自动收尺且 90° 旋转时交换 HalfWidth / HalfDepth
        var (sc0, hw0, hd0) = CityLayout.ComputeRealBuildingBounds(BuildingKind.Commercial, 4, 11.2f, 0f, maxHalfExtent: 5.8f);
        var (sc90, hw90, hd90) = CityLayout.ComputeRealBuildingBounds(BuildingKind.Commercial, 4, 11.2f, MathF.PI * 0.5f, maxHalfExtent: 5.8f);
        Assert.Equal(sc0, sc90, precision: 3);
        Assert.True(hw0 >= 0.82f * sc0 && hd0 >= 0.50f * sc0, "碰撞箱必须完整包裹真实 GLB 外墙");
        Assert.True(hw0 <= 6.0f && hd0 <= 6.0f, "收尺后不得越界侵占人行道");
        Assert.Equal(hw0, hd90, precision: 3);
        Assert.Equal(hd0, hw90, precision: 3);

        // 2. 已有 5.45 天口粮的市民不得反复触发 0.05 天碎口粮微吸滞留超市门口
        var engine = CreateTestEngine(pop: 12, seed: 4204);
        var npc = engine.Agents[0];
        var (sx, sz) = engine.ComputeDispersedLandmarkPoint(npc.Id, engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, "supermarket");
        npc.X = sx; npc.Z = sz; npc.VehicleId = null; npc.ShelteredInId = null;
        npc.CurrentAction = ActionType.HoardSupplies;
        npc.AiTargetIntent = "supermarket";
        npc.SuppliesDays = 5.45f;
        npc.LastSupermarketRestockSimHour = -99f;
        float stockBefore = engine.SupermarketStockDays;
        engine.Step(dtSec: 0.5f, simHoursPerSec: 0.05f);
        Assert.Equal(stockBefore, engine.SupermarketStockDays);

        // 3. 10 名市民拥挤聚集于超市门前并推进 60 步（含视觉微踱步与 2.0m 社交排斥力），逻辑与视觉坐标均不得被挤压贴墙 < 1.5m
        for (int i = 0; i < 10; i++)
        {
            var a = engine.Agents[i];
            var (tx, tz) = engine.ComputeDispersedLandmarkPoint(a.Id, engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, "supermarket");
            a.X = tx; a.Z = tz; a.VehicleId = null; a.ShelteredInId = null;
            a.CurrentAction = ActionType.HoardSupplies;
            a.AiTargetIntent = "supermarket";
        }
        for (int step = 0; step < 60; step++)
            engine.Step(dtSec: 0.1f, simHoursPerSec: 0.02f);
        for (int i = 0; i < 10; i++)
        {
            var a = engine.Agents[i];
            Assert.False(engine.Layout.IsInsideAnyBuilding(a.X, a.Z, padding: 1.4f),
                $"NPC {i} 逻辑坐标被挤压贴墙: ({a.X:F2},{a.Z:F2})");
            Assert.False(engine.Layout.IsInsideAnyBuilding(a.X + a.VisualOffsetX, a.Z + a.VisualOffsetZ, padding: 1.4f),
                $"NPC {i} 视觉偏移贴墙: ({a.X + a.VisualOffsetX:F2},{a.Z + a.VisualOffsetZ:F2})");
        }
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_RemainsStrictlyUnchangedInP1()
    {
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal("FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699", sha);
    }
}
