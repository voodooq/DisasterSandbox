using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 全城 NPC 与车辆防抖动/防哆嗦/防卡死回归测试：
/// 覆盖姿态 Schmitt Trigger 迟滞防闪跳、建筑墙体碰撞不卡穿模与车辆变道冷却稳态运行。
/// </summary>
public sealed class JitterAndAntiStuckTests
{
    [Fact]
    public void NpcLivelinessTracker_PoseHysteresis_PreventsRescueFlicker()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7101, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var tracker = new NpcLivelinessTracker();
        var npc = engine.Agents.First(a => !a.IsKol && a.Role == AgentRole.Civilian);
        npc.CurrentAction = ActionType.HelpOthers;
        var rng = new Random(7101);

        // 先处于静止作业状态
        npc.VelX = 0.05f;
        npc.VelZ = 0f;
        tracker.UpdateIdlePerformance(new[] { npc }, engine.Layout, true, 25f, engine.Helipad, 0.1f, rng);
        Assert.Equal(NpcVisualPose.Working, npc.VisualPose);
        Assert.Equal(NpcTaskKind.Rescue, npc.ActiveTaskKind);

        // 模拟速度在旧阈值 0.25 附近（0.20 ↔ 0.42）高频震荡 30 帧：不得闪跳回 Normal 或丢失 Rescue！
        for (int f = 0; f < 30; f++)
        {
            npc.VelX = (f % 2 == 0) ? 0.20f : 0.42f;
            tracker.UpdateIdlePerformance(new[] { npc }, engine.Layout, true, 25f, engine.Helipad, 0.05f, rng);
            Assert.Equal(NpcVisualPose.Working, npc.VisualPose);
            Assert.Equal(NpcTaskKind.Rescue, npc.ActiveTaskKind);
        }

        // 持续高速度 >= 0.85 m/s 且跨过 0.65s 保持窗后应正常切回行走 Normal
        npc.VelX = 1.2f;
        for (int f = 0; f < 16; f++)
            tracker.UpdateIdlePerformance(new[] { npc }, engine.Layout, true, 25f, engine.Helipad, 0.05f, rng);
        Assert.Equal(NpcVisualPose.Normal, npc.VisualPose);
    }

    [Fact]
    public void SimulationEngine_TownAndVehicles_StayStableWithoutNanOrBuildingTrap()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 7202, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 人为制造一名贴近城市中心建筑墙根且试图援救同伴的市民，验证持续推进不会穿墙卡死或产生 NaN
        var bldg = engine.Layout.Buildings[0];
        var tester = engine.Agents[0];
        tester.CurrentAction = ActionType.HelpOthers;
        tester.X = bldg.CenterX;
        tester.Z = bldg.CenterZ + bldg.HalfDepth + 1.0f;
        tester.VelX = 0f;
        tester.VelZ = -2.0f; // 刻意指向墙体内部

        for (int step = 0; step < 300; step++)
        {
            engine.Step(0.1f);
        }

        for (int i = 0; i < engine.Agents.Count; i++)
        {
            var a = engine.Agents[i];
            Assert.False(float.IsNaN(a.X) || float.IsNaN(a.Z) || float.IsNaN(a.VelX) || float.IsNaN(a.VelZ));
            if (a.IsAlive && a.VehicleId == null && !a.ShelteredInId.HasValue && !a.IsBoardedEvacAircraft && !a.HasEscapedRegion)
                Assert.False(engine.Layout.IsInsideAnyBuilding(a.X, a.Z, padding: 0.4f), $"NPC {a.Name} 卡入建筑内部");
        }

        for (int i = 0; i < engine.Vehicles.Count; i++)
        {
            var v = engine.Vehicles[i];
            Assert.False(float.IsNaN(v.X) || float.IsNaN(v.Z) || float.IsNaN(v.CurrentSpeedMps));
            Assert.True(v.CurrentSpeedMps >= 0f);
            Assert.True(v.LaneChangeCooldownSec >= 0f);
        }
    }

    [Fact]
    public void FortifyShelter_WithExplicitMovePlan_UnlocksMovementInsteadOfFreezingNpc()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9101, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents.First(a => !a.IsKol && a.VehicleId == null);

        // 先切到 FortifyShelter，再赋予明确赴五金工坊的 MovePlan
        npc.CurrentAction = ActionType.FortifyShelter;
        npc.MovePlan = new Core.Simulation.Crises.AutonomousMovePlan
        {
            Mode = Core.Simulation.Crises.MoveMode.GotoLandmark,
            Landmark = "workshop"
        };

        Assert.True(engine.TryResolveAgentDesiredDestination(npc, out _, out _, out _, out string label, out _));
        Assert.Contains("工坊", label);

        // ApplyAiActionDecision 同步收到 FortifyShelter + 明确 MovePlan 时应自动转为可移动状态
        engine.ApplyAiActionDecision(npc, ActionType.FortifyShelter, "workshop", npc.MovePlan);
        Assert.NotEqual(ActionType.FortifyShelter, npc.CurrentAction);

        float startX = npc.X, startZ = npc.Z;
        for (int i = 0; i < 40; i++)
            engine.Step(0.1f);
        float moved = MathF.Sqrt((npc.X - startX) * (npc.X - startX) + (npc.Z - startZ) * (npc.Z - startZ));
        Assert.True(moved > 1.5f, $"带有明确工坊目标的市民不应被 FortifyShelter 锁死在原地，实际位移={moved:F2}m");
    }

    [Fact]
    public void AllEightLandmarks_AndStaleHoldClearance_MoveWithoutStuck()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 9201, maxKols: 4, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        string[] allTargets = { "library", "center", "hospital", "pharmacy", "workshop", "power_station", "radar_station", "helipad", "north_camp" };

        for (int i = 0; i < allTargets.Length; i++)
        {
            string lm = allTargets[i];
            var npc = engine.Agents[i];
            npc.VehicleId = null;
            npc.ShelteredInId = null;
            npc.IsTrapped = false;
            npc.IsShockFrozen = false;
            // 先故意放入旧 Hold 残留，模拟上一轮驻守后 AI 只传新 targetIntent 未传 movePlan 的场景
            npc.MovePlan = new Core.Simulation.Crises.AutonomousMovePlan { Mode = Core.Simulation.Crises.MoveMode.Hold };
            npc.CurrentAction = ActionType.FortifyShelter;

            engine.ApplyAiActionDecision(npc, ActionType.LiveNormally, lm, movePlan: null);
            Assert.Null(npc.MovePlan);
            Assert.True(
                engine.TryResolveAgentDesiredDestination(npc, out _, out _, out _, out string label, out _),
                $"地标意图 '{lm}' 必须能成功解析目标，不得被旧 Hold 覆盖或丢失");
            Assert.False(string.IsNullOrWhiteSpace(label));

            // 确保位于远处时能实际迈步前进不卡死
            float sx = npc.X, sz = npc.Z;
            for (int step = 0; step < 30; step++)
                engine.Step(0.1f);
            float distMoved = MathF.Sqrt((npc.X - sx) * (npc.X - sx) + (npc.Z - sz) * (npc.Z - sz));
            Assert.True(distMoved > 0.5f, $"地标意图 '{lm}' ({label}) 市民 3s 内应实际移动不卡死，实际位移={distMoved:F2}m");
        }
    }

    [Fact]
    public void GoalDirectedNpc_ReversesWrongWayEdge_AndReachesDirectlyWithoutBacktracking()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9301, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents.First(a => !a.IsKol && a.VehicleId == null);
        // 清空车辆以纯粹验证步行最短路与绕楼不抽搐
        engine.Vehicles.Clear();
        npc.VehicleId = null;
        npc.ShelteredInId = null;
        npc.IsTrapped = false;
        npc.IsShockFrozen = false;

        var ws = engine.Layout.WorkshopPoint;
        var (tx, tz) = engine.ComputeDispersedLandmarkPoint(npc.Id, ws.X, ws.Z, "workshop");

        // 找到一条距离五金工坊 45~95m 且当前方向明确“背离”目标的有向边
        int wrongEdgeId = -1;
        for (int i = 0; i < engine.Roads.Edges.Count; i++)
        {
            var e = engine.Roads.Edges[i];
            if (e.IsOffRoadOnly || e.LengthMeters < 20f) continue;
            var na = engine.Roads.Nodes[e.FromNodeId];
            var nb = engine.Roads.Nodes[e.ToNodeId];
            float mx = (na.X + nb.X) * 0.5f;
            float mz = (na.Z + nb.Z) * 0.5f;
            float dFrom = MathF.Sqrt((na.X - tx) * (na.X - tx) + (na.Z - tz) * (na.Z - tz));
            float dTo = MathF.Sqrt((nb.X - tx) * (nb.X - tx) + (nb.Z - tz) * (nb.Z - tz));
            float dMid = MathF.Sqrt((mx - tx) * (mx - tx) + (mz - tz) * (mz - tz));
            if (dMid >= 42f && dMid <= 95f && dTo > dFrom + 12f)
            {
                wrongEdgeId = i;
                break;
            }
        }
        Assert.True(wrongEdgeId >= 0, "测试应能在城内找到背离五金工坊的街道边");

        var (sx, sz, _, _) = engine.Roads.SampleSidewalkPose(wrongEdgeId, 0.55f, 0f);
        npc.X = sx;
        npc.Z = sz;
        npc.WalkEdgeId = wrongEdgeId;
        npc.WalkProgress = 0.55f;

        engine.ApplyAiActionDecision(npc, ActionType.LiveNormally, "workshop", new Core.Simulation.Crises.AutonomousMovePlan
        {
            Mode = Core.Simulation.Crises.MoveMode.GotoLandmark,
            Landmark = "workshop"
        });

        // 1. 拿到目标当帧应立刻掉头切换至反向最短路边，不再背着目标走完整条街
        Assert.NotEqual(wrongEdgeId, npc.WalkEdgeId);

        // 2. 连续模拟直到抵达：全程记录距目标最近距离与最大回弹，严禁来回兜圈大幅折返
        float startDist = MathF.Sqrt((npc.X - tx) * (npc.X - tx) + (npc.Z - tz) * (npc.Z - tz));
        float minDist = startDist;
        float maxBacktrack = 0f;
        for (int step = 0; step < 1200; step++)
        {
            engine.Step(0.1f);
            float d = MathF.Sqrt((npc.X - tx) * (npc.X - tx) + (npc.Z - tz) * (npc.Z - tz));
            if (d < minDist) minDist = d;
            float back = d - minDist;
            if (back > maxBacktrack) maxBacktrack = back;
            if (d <= 6.0f) break;
        }

        Assert.True(minDist <= 6.0f, $"有明确目标赴五金工坊应在合理时间内径直抵达，实际最近距离={minDist:F2}m");
        Assert.True(maxBacktrack <= 20.0f, $"有明确目标不应来回折返绕大圈，实际最大回弹={maxBacktrack:F2}m");
    }

    [Fact]
    public void GoalDirectedNpc_Within36mUnobstructed_WalksDirectlyToGoal()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9302, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents[0];
        npc.VehicleId = null;
        npc.ShelteredInId = null;
        npc.IsTrapped = false;
        npc.IsShockFrozen = false;

        // 选在资料馆南侧开阔公园平地（Z=56，避开资料馆 Z∈[33.5, 46.5] 墙体及 1.6m 缓冲）
        var center = engine.Layout.CentralParkCenter;
        npc.X = center.X - 20f;
        npc.Z = center.Z + 16f;
        npc.WalkEdgeId = -1;
        float goalX = center.X;
        float goalZ = center.Z + 16f;
        (npc.X, npc.Z) = engine.Layout.PushOutOfBuildings(npc.X, npc.Z, radius: 2.0f);
        (goalX, goalZ) = engine.Layout.PushOutOfBuildings(goalX, goalZ, radius: 2.0f);

        engine.ApplyAiActionDecision(npc, ActionType.LiveNormally, "", new Core.Simulation.Crises.AutonomousMovePlan
        {
            Mode = Core.Simulation.Crises.MoveMode.GotoPoint,
            TargetX = goalX,
            TargetZ = goalZ
        });

        float prevDist = MathF.Sqrt((npc.X - goalX) * (npc.X - goalX) + (npc.Z - goalZ) * (npc.Z - goalZ));
        for (int i = 0; i < 200; i++)
        {
            engine.Step(0.1f);
            float d = MathF.Sqrt((npc.X - goalX) * (npc.X - goalX) + (npc.Z - goalZ) * (npc.Z - goalZ));
            if (d <= 4.2f)
            {
                prevDist = d;
                break;
            }
            prevDist = d;
        }
        Assert.True(prevDist <= 4.2f, $"无遮挡近距明确目标应径直抵达（GotoPoint 停靠半径 4.0m），最终剩余距离={prevDist:F2}m");
    }

    [Fact]
    public void IdleNpc_WithoutGoal_StillCruisesNormally()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9303, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents.First(a => !a.IsKol && a.VehicleId == null);
        npc.CurrentAction = ActionType.LiveNormally;
        npc.AiTargetIntent = string.Empty;
        npc.MovePlan = null;

        Assert.False(engine.TryResolveAgentDesiredDestination(npc, out _, out _, out _, out _, out _));
        float sx = npc.X, sz = npc.Z;
        for (int i = 0; i < 80; i++)
            engine.Step(0.1f);
        float moved = MathF.Sqrt((npc.X - sx) * (npc.X - sx) + (npc.Z - sz) * (npc.Z - sz));
        Assert.True(moved > 3.0f, $"无明确目标市民应保持正常漫步巡游演出，实际位移={moved:F2}m");
    }

    [Fact]
    public void DisembarkedNpc_DoesNotReboardSameCarOrSameGoal_WalksDirectlyInsteadOfLooping()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9401, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var npc = engine.Agents.First(a => a.CanDriveVehicle && !a.IsKol && a.VehicleId == null);
        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0 && v.Fuel > 20f);

        // 模拟截图现场：目标距当前弯道 73m，刚从蓝车下车准备步行走完最后 73m
        var exitGoalX = npc.X + 73f;
        var exitGoalZ = npc.Z;
        npc.X = Math.Clamp(npc.X, -80f, 80f);
        npc.Z = Math.Clamp(npc.Z, -80f, 80f);
        exitGoalX = npc.X + 73f;
        exitGoalZ = npc.Z;
        car.X = npc.X + 2f;
        car.Z = npc.Z + 1f;

        engine.ApplyAiActionDecision(npc, ActionType.Evacuate, "", new Core.Simulation.Crises.AutonomousMovePlan
        {
            Mode = Core.Simulation.Crises.MoveMode.GotoPoint,
            TargetX = exitGoalX,
            TargetZ = exitGoalZ
        });
        npc.LastVehicleDisembarkSimHour = engine.ElapsedSimHours;
        npc.LastDisembarkVehicleId = car.Id;
        npc.HasLastDisembarkGoal = true;
        npc.LastDisembarkGoalX = exitGoalX;
        npc.LastDisembarkGoalZ = exitGoalZ;

        float startDist = MathF.Sqrt((npc.X - exitGoalX) * (npc.X - exitGoalX) + (npc.Z - exitGoalZ) * (npc.Z - exitGoalZ));
        // 连续推进 15s（超过旧 0.12h = 1.8s~3.8s 下车冷却），严禁再次钻回身旁同一辆车打转
        for (int i = 0; i < 150; i++)
        {
            engine.Step(0.1f);
            Assert.True(npc.VehicleId == null, $"下车步行前往同一目标时（第 {i * 0.1f:F1}s）严禁重新钻回车辆打转！");
        }

        float endDist = MathF.Sqrt((npc.X - exitGoalX) * (npc.X - exitGoalX) + (npc.Z - exitGoalZ) * (npc.Z - exitGoalZ));
        Assert.True(endDist < startDist - 10f, $"下车后应持续步行直抵目标，起点距离={startDist:F1}m，15s 后剩余={endDist:F1}m");
    }

    [Fact]
    public void VehicleNodeLoop_EnforcesMaxEntries_AndCleansOnDisembarkDeathEscapeAndReset()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9501, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0 && v.Fuel > 20f);
        var adult = engine.Agents.First(a => a.CanDriveVehicle && a.VehicleId == null);

        var recordMethod = typeof(SimulationEngine).GetMethod(
            "RecordAndCheckVehicleNodeLoop",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(recordMethod);

        // 1. 单车连续写入 20 个不同节点，硬上限裁剪必须 <= 16 条，防止 72h 内存增长
        for (int n = 0; n < 20; n++)
        {
            bool tripped = (bool)recordMethod!.Invoke(engine, new object[] { car.Id, n })!;
            Assert.False(tripped);
        }
        Assert.InRange(engine.GetVehicleNodeLoopEntryCount(car.Id), 1, 16);

        // 2. 乘客死亡导致空车后，推进 1 帧必须清理残留条目
        Assert.True(car.TryBoardPassenger(adult.Id));
        adult.VehicleId = car.Id;
        adult.Health = 0f;
        adult.CurrentAction = ActionType.Dead;
        engine.Step(0.1f);
        Assert.Equal(0, engine.GetVehicleNodeLoopEntryCount(car.Id));

        // 3. 乘客登机撤离（HasEscapedRegion / IsBoardedEvacAircraft）后必须无残留条目
        var adult2 = engine.Agents.First(a => a.Id != adult.Id && a.CanDriveVehicle && a.VehicleId == null);
        Assert.True(car.TryBoardPassenger(adult2.Id));
        adult2.VehicleId = car.Id;
        recordMethod!.Invoke(engine, new object[] { car.Id, 101 });
        Assert.Equal(1, engine.GetVehicleNodeLoopEntryCount(car.Id));
        adult2.IsBoardedEvacAircraft = true;
        engine.Step(0.1f);
        Assert.Equal(0, engine.GetVehicleNodeLoopEntryCount(car.Id));

        // 4. 新局/显式重置清理
        recordMethod!.Invoke(engine, new object[] { car.Id, 202 });
        Assert.True(engine.TotalVehicleNodeLoopKeys > 0);
        engine.ResetVehicleNodeLoopHistory();
        Assert.Equal(0, engine.TotalVehicleNodeLoopKeys);
    }

    [Fact]
    public void VehicleNodeLoop_ReboardAfterTripLoop_DoesNotImmediatelyRetrigger()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 9502, maxKols: 2, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0 && v.Fuel > 20f);
        var driver = engine.Agents.First(a => a.CanDriveVehicle && !a.IsKol && a.VehicleId == null);

        var recordMethod = typeof(SimulationEngine).GetMethod(
            "RecordAndCheckVehicleNodeLoop",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(recordMethod);

        // 同一节点 24s 内前 2 次不触发，第 3 次触发环路熔断并立即清零字典条目
        Assert.False((bool)recordMethod!.Invoke(engine, new object[] { car.Id, 7 })!);
        Assert.False((bool)recordMethod!.Invoke(engine, new object[] { car.Id, 7 })!);
        Assert.True((bool)recordMethod!.Invoke(engine, new object[] { car.Id, 7 })!);
        Assert.Equal(0, engine.GetVehicleNodeLoopEntryCount(car.Id));

        // 模拟重新上车（再写入 1 次同节点）不会因残留旧时间戳立刻二次误触发熔断
        driver.LastVehicleDisembarkSimHour = -99f;
        driver.HasLastDisembarkGoal = false;
        driver.LastDisembarkVehicleId = -1;
        Assert.False((bool)recordMethod!.Invoke(engine, new object[] { car.Id, 7 })!);
        Assert.Equal(1, engine.GetVehicleNodeLoopEntryCount(car.Id));
    }
}
