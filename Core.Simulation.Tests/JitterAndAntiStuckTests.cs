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
}
