using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Spatial;
using Core.Simulation.Traffic;
using Core.Simulation.UtilityAI;
using Xunit;

namespace Core.Simulation.Tests;

public class CoreSimulationTests
{
    [Fact]
    public void BprSpeed_DropsSharplyAboveCapacity()
    {
        var edge = new RoadEdge { BaseCapacity = 20f, FreeSpeedMps = 16f, Integrity = 1f, Blockage = 0f };
        edge.CurrentLoad = 10f;
        float freeLike = edge.ComputeActualSpeedMps();

        edge.CurrentLoad = 40f; // 200% 负荷
        float jammed = edge.ComputeActualSpeedMps();

        Assert.True(freeLike > 14f);
        Assert.True(jammed < freeLike * 0.45f);
    }

    [Fact]
    public void BeliefPropagator_RespectsSkepticismAndDebunking()
    {
        var skeptic = new NPCAgent
        {
            Id = 1,
            DisasterConfidence = 0.2f,
            Traits = new AgentTraits { AuthorityTrust = 0.8f, Skepticism = 0.9f }
        };
        var trusting = new NPCAgent
        {
            Id = 2,
            DisasterConfidence = 0.2f,
            Traits = new AgentTraits { AuthorityTrust = 0.8f, Skepticism = 0.1f }
        };

        BeliefPropagator.ApplyMessage(skeptic, InfoSourceType.OfficialBroadcast, 0.9f, 1f);
        BeliefPropagator.ApplyMessage(trusting, InfoSourceType.OfficialBroadcast, 0.9f, 1f);

        Assert.True(trusting.DisasterConfidence > skeptic.DisasterConfidence);

        float beforeDebunk = trusting.DisasterConfidence;
        BeliefPropagator.ApplyMessage(trusting, InfoSourceType.OfficialBroadcast, 0.1f, 2f);
        Assert.True(trusting.DisasterConfidence < beforeDebunk);
    }

    [Fact]
    public void SpatialHashGrid_FindsOnlyWithinRadius()
    {
        var grid = new SpatialHashGrid(25f);
        var a = new NPCAgent { Id = 0, X = 0, Z = 0 };
        var near = new NPCAgent { Id = 1, X = 10, Z = 5 };
        var far = new NPCAgent { Id = 2, X = 80, Z = 80 };
        grid.Rebuild(new[] { a, near, far });

        var results = new List<NPCAgent>();
        grid.QueryRadius(a, 20f, results);

        Assert.Single(results);
        Assert.Equal(1, results[0].Id);
    }

    [Fact]
    public void DeterministicSeed_ProducesIdenticalSurvivalReport()
    {
        var cfg1 = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 2026);
        var cfg2 = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 2026);

        var e1 = new SimulationEngine(cfg1, new FireDisasterModule());
        var e2 = new SimulationEngine(cfg2, new FireDisasterModule());

        for (int i = 0; i < 60; i++)
        {
            e1.Step(0.5f);
            e2.Step(0.5f);
        }

        var r1 = e1.GenerateReport();
        var r2 = e2.GenerateReport();

        Assert.Equal(r1.Survivors, r2.Survivors);
        Assert.Equal(r1.AbandonedVehicles, r2.AbandonedVehicles);
    }

    [Theory]
    [InlineData(WorldPreset.SmallTown)]
    [InlineData(WorldPreset.MediumCity)]
    [InlineData(WorldPreset.LargeMetropolis)]
    public void CityLayout_BuildingsNeverOverlapRoadways(WorldPreset preset)
    {
        var cfg = WorldScaleConfig.FromPreset(preset, seed: 4821);
        var layout = Core.Simulation.World.CityLayout.Build(cfg);

        Assert.NotEmpty(layout.Buildings);
        Assert.NotEmpty(layout.Roads.Edges);

        foreach (var b in layout.Buildings)
        {
            foreach (var e in layout.Roads.Edges)
            {
                if (e.FromNodeId > e.ToNodeId) continue;
                var na = layout.Roads.Nodes[e.FromNodeId];
                var nb = layout.Roads.Nodes[e.ToNodeId];
                float d2 = Core.Simulation.World.CityLayout.PointToSegmentDistSq(b.CenterX, b.CenterZ, na.X, na.Z, nb.X, nb.Z);
                float minClearance = e.RoadWidthMeters * 0.5f + MathF.Min(b.HalfWidth, b.HalfDepth) * 0.7f;
                Assert.True(d2 >= minClearance * minClearance, $"Building #{b.Id} ({b.Kind}) encroached on road edge #{e.Id}");
            }
        }
    }

    [Fact]
    public void SimulationEngine_WalkingAgentsStayOutsideBuildings()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        for (int i = 0; i < 120; i++)
            engine.Step(dtSec: 0.5f);

        int clipped = 0;
        foreach (var npc in engine.Agents)
        {
            if (!npc.IsAlive || npc.VehicleId != null) continue;
            if (engine.Layout.IsInsideAnyBuilding(npc.X, npc.Z, padding: -0.25f))
                clipped++;
        }

        Assert.Equal(0, clipped);
    }

    [Fact]
    public void RoadGraph_BidirectionalVehiclesKeepRightLaneSeparated()
    {
        var graph = new RoadGraph();
        int a = graph.AddNode("A", 0f, 0f);
        int b = graph.AddNode("B", 0f, -100f);
        graph.AddBidirectionalRoad(a, b, RoadType.Arterial);

        var (x1, z1, _, _) = graph.SampleVehiclePose(edgeId: 0, progress: 0.5f, laneSlot: 0);
        var (x2, z2, _, _) = graph.SampleVehiclePose(edgeId: 1, progress: 0.5f, laneSlot: 0);

        // 向北行驶靠右 (+X)，向南行驶靠右 (-X)，二者横向距离至少 4m，绝不重叠对撞
        Assert.True(x1 > 1.5f);
        Assert.True(x2 < -1.5f);
        Assert.True(MathF.Abs(x1 - x2) >= 4.0f);
        Assert.Equal(z1, z2, precision: 2);
    }

    [Fact]
    public void WorldScaleConfig_LargeMetropolisHas30HourCountdown()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.LargeMetropolis, seed: 1);
        Assert.Equal(30f, cfg.CountdownHours);
        Assert.Equal(1440f, cfg.MapSizeMeters);
    }

    [Fact]
    public void SimulationEngine_VehiclesStayStrictlyOnRoadway()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        for (int i = 0; i < 160; i++)
            engine.Step(dtSec: 0.25f);

        foreach (var v in engine.Vehicles)
        {
            Assert.InRange(v.CurrentEdgeId, 0, engine.Roads.Edges.Count - 1);
            // 无论直线或转弯过渡期，每辆车都必须紧贴道路网络（绝不跑进草地或建筑物）
            Assert.True(engine.Layout.IsNearAnyRoad(v.X, v.Z, extraPadding: 2.5f),
                $"Vehicle #{v.Id} drifted off roadway at ({v.X:F1}, {v.Z:F1})");
        }
    }

    [Fact]
    public void SimulationEngine_PedestriansDoNotJitterFlipHeading()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 预热 40 步进入常规沿街行走
        for (int i = 0; i < 40; i++) engine.Step(dtSec: 0.05f);

        int severeFlips = 0;
        var prevHx = new float[engine.Agents.Count];
        var prevHz = new float[engine.Agents.Count];
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            prevHx[i] = engine.Agents[i].HeadingX;
            prevHz[i] = engine.Agents[i].HeadingZ;
        }

        for (int step = 0; step < 30; step++)
        {
            engine.Step(dtSec: 0.05f);
            for (int i = 0; i < engine.Agents.Count; i++)
            {
                var a = engine.Agents[i];
                if (!a.IsAlive || a.VehicleId != null) continue;
                float dot = prevHx[i] * a.HeadingX + prevHz[i] * a.HeadingZ;
                if (dot < -0.5f) severeFlips++;
                prevHx[i] = a.HeadingX;
                prevHz[i] = a.HeadingZ;
            }
        }

        // 30 帧 × 1,000 人 = 30,000 人次中，单帧剧烈反折(>120°)必须严格为 0
        Assert.Equal(0, severeFlips);
    }
}
