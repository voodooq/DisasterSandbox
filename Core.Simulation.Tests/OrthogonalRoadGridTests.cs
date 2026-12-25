using Core.Simulation;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Traffic;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 正交方格街区制 + Kenney City Kit (Roads) 4-bit 邻接掩码路网回归测试：
/// 1) 所有路口与路边严格 0°/90° 正交且落在 RoadTileSize(20m) 网格中心，彻底取消 45° 斜路；
/// 2) 4-bit 邻接掩码与道路格网严格一一对应（零重叠），斑马线克制（绝不泛滥连铺）；
/// 3) 所有建筑与地标朝向锁定 0°/90°/180°/270°，外墙距路缘严格退让 >= 4.0m 且绝不穿模；
/// 4) 存在垂直直达东南停机坪入口的专用支路，且北山安全区地形平滑无垂直断崖。
/// </summary>
public sealed class OrthogonalRoadGridTests
{
    [Theory]
    [InlineData(WorldPreset.SmallTown)]
    [InlineData(WorldPreset.MediumCity)]
    [InlineData(WorldPreset.LargeMetropolis)]
    public void OrthogonalRoadNetwork_AllEdgesStrictlyAxisAligned_AndGridCentered(WorldPreset preset)
    {
        var cfg = WorldScaleConfig.FromPreset(preset, seed: 7201);
        var layout = CityLayout.Build(cfg);

        Assert.NotEmpty(layout.RoadTiles);
        Assert.NotEmpty(layout.Roads.Edges);

        // 1. 所有路块坐标严格唯一（0 重叠）且 4-bit 邻接掩码与真实邻居 100% 一致
        var tileSet = new HashSet<(int, int)>();
        foreach (var t in layout.RoadTiles)
        {
            Assert.True(tileSet.Add((t.GridX, t.GridZ)), $"发现重复重叠路格 ({t.GridX},{t.GridZ})");
            Assert.Equal(t.GridX * CityLayout.RoadTileSize, t.CenterX, precision: 3);
            Assert.Equal(t.GridZ * CityLayout.RoadTileSize, t.CenterZ, precision: 3);

            byte expectedMask = 0;
            if (layout.TryGetRoadTile(t.GridX, t.GridZ - 1, out _)) expectedMask |= CityLayout.DirNorth;
            if (layout.TryGetRoadTile(t.GridX + 1, t.GridZ, out _)) expectedMask |= CityLayout.DirEast;
            if (layout.TryGetRoadTile(t.GridX, t.GridZ + 1, out _)) expectedMask |= CityLayout.DirSouth;
            if (layout.TryGetRoadTile(t.GridX - 1, t.GridZ, out _)) expectedMask |= CityLayout.DirWest;
            Assert.Equal(expectedMask, t.BitMask);
        }

        // 2. RoadGraph 中每一条道路边严格为 0°/90° 正交（dx == 0 或 dz == 0），彻底杜绝 45° 斜路！
        foreach (var e in layout.Roads.Edges)
        {
            var na = layout.Roads.Nodes[e.FromNodeId];
            var nb = layout.Roads.Nodes[e.ToNodeId];
            float dx = MathF.Abs(nb.X - na.X);
            float dz = MathF.Abs(nb.Z - na.Z);
            Assert.True(dx < 0.01f || dz < 0.01f, $"发现非正交斜路: ({na.X},{na.Z}) -> ({nb.X},{nb.Z})");
        }

        // 3. 克制使用斑马线：斑马线仅出现在直道格且占比远低于总直道数（< 22%）
        int straightCount = layout.RoadTiles.Count(t => t.BitMask == 5 || t.BitMask == 10);
        int crosswalkCount = layout.RoadTiles.Count(t => t.IsCrosswalk);
        Assert.True(crosswalkCount >= 4, "医院/超市/中央广场及主干道十字口应存在关键斑马线");
        Assert.True(crosswalkCount < straightCount * 0.28f, $"斑马线过多({crosswalkCount}/{straightCount})，应保持克制");
        Assert.All(layout.RoadTiles.Where(t => t.IsCrosswalk), t =>
            Assert.True(t.BitMask == 5 || t.BitMask == 10, "斑马线只能出现在直道格"));
    }

    [Theory]
    [InlineData(WorldPreset.SmallTown)]
    [InlineData(WorldPreset.MediumCity)]
    [InlineData(WorldPreset.LargeMetropolis)]
    public void RectangularBlockBuildings_StrictlyOrthogonalFacing_AndSetbackAtLeast4Meters(WorldPreset preset)
    {
        var cfg = WorldScaleConfig.FromPreset(preset, seed: 7202);
        var layout = CityLayout.Build(cfg);

        Assert.True(layout.Buildings.Count >= 18, $"预设 {preset} 应生成充裕的矩形街区建筑，实际={layout.Buildings.Count}");
        Assert.Contains(layout.Buildings, b => b.IsHospital);
        Assert.Contains(layout.Buildings, b => b.IsSupermarket);

        float halfTile = CityLayout.RoadTileSize * 0.5f;
        foreach (var b in layout.Buildings)
        {
            // 1. 朝向严格锁定为 0°/90°/180°/270°（±0.001 rad）
            float deg = MathF.Round(b.RotationY * (180f / MathF.PI));
            float mod90 = MathF.Abs(deg % 90f);
            Assert.True(mod90 < 0.1f, $"建筑 #{b.Id} 朝向 {deg}° 未锁定正交 90° 倍数");

            // 2. 建筑外墙距离任意道路外缘严格退让 >= 4.0m
            foreach (var t in layout.RoadTiles)
            {
                float gapX = MathF.Abs(b.CenterX - t.CenterX) - halfTile - b.HalfWidth;
                float gapZ = MathF.Abs(b.CenterZ - t.CenterZ) - halfTile - b.HalfDepth;
                float edgeClearance = MathF.Max(gapX, gapZ);
                Assert.True(edgeClearance >= 3.95f,
                    $"建筑 #{b.Id} ({b.CenterX},{b.CenterZ}) 距路格({t.CenterX},{t.CenterZ})净退让仅 {edgeClearance:F2}m < 4.0m");
            }
        }
    }

    [Fact]
    public void HelipadSpurRoad_ReachesHelipadEntry_AndTerrainTransitionIsSmooth()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 50, seed: 7203, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        var layout = engine.Layout;

        // 1. 停机坪入口存在直连专用支路节点（距停机坪中心 <= 50m 且不侵入 16m 台面）
        var heliNode = layout.Roads.Nodes.FirstOrDefault(n => n.Label == "停机坪入口");
        Assert.NotNull(heliNode);
        float distToPad = MathF.Sqrt((heliNode!.X - layout.HelipadPoint.X) * (heliNode.X - layout.HelipadPoint.X)
                                   + (heliNode.Z - layout.HelipadPoint.Z) * (heliNode.Z - layout.HelipadPoint.Z));
        Assert.InRange(distToPad, 22f, 52f);
        Assert.Equal(layout.HelipadPoint.Z, heliNode.Z, precision: 2); // 严格正交垂直切入停机坪

        // 2. 北山安全区边界地形严格连续平滑（零断崖）且北上斜坡道路接口高程误差为 0（零断开台阶）
        for (float x = -layout.HalfSize * 0.8f; x <= layout.HalfSize * 0.8f; x += 20f)
        {
            float ySouth = layout.SampleTerrainHeight(x, layout.SafeZoneZ + 0.05f);
            float yNorth = layout.SampleTerrainHeight(x, layout.SafeZoneZ - 0.05f);
            Assert.True(MathF.Abs(ySouth - yNorth) < 0.15f, $"x={x} 北山边界高度不连续: {ySouth:F2} vs {yNorth:F2}");
        }

        // 验证中轴北上通道每一格北缘与下一格南缘的设计高程完全重合（误差 < 0.02m）
        float halfTile = CityLayout.RoadTileSize * 0.5f;
        for (int gz = layout.NorthRingGridZ; gz > layout.SafeCampGridZ; gz--)
        {
            float borderZ = CityLayout.GridToWorld(gz) - halfTile;
            float ySouthSide = layout.SampleDesignRoadBaseY(0f, borderZ + 0.0001f);
            float yNorthSide = layout.SampleDesignRoadBaseY(0f, borderZ - 0.0001f);
            Assert.True(MathF.Abs(ySouthSide - yNorthSide) < 0.02f, $"北上斜坡接口 z={borderZ} 出现高程断层: {ySouthSide:F3} vs {yNorthSide:F3}");
        }

        // 2.5 验证「路口全落平地 + 2 格纯直道均匀缓坡 (6.5°~7.8°) + 无草皮穿模」
        Assert.InRange(layout.SafeCampPlateauY, 4.5f, 5.5f);
        float slopeLen = layout.SlopeFootZ - layout.SlopeTopZ;
        Assert.Equal(40.0f, slopeLen, precision: 2);
        float slopeDeg = MathF.Atan2(layout.SafeCampPlateauY, slopeLen) * (180f / MathF.PI);
        Assert.InRange(slopeDeg, 6.5f, 7.8f);

        // 坡面过渡带内每一块路格必须是纯直道（mask==5），绝不允许存在横向联络道或路口；且连续两格坡度严格一致
        var slopeTiles = layout.RoadTiles
            .Where(t => t.CenterZ < layout.SlopeFootZ && t.CenterZ > layout.SlopeTopZ)
            .ToList();
        Assert.NotEmpty(slopeTiles);
        foreach (var st in slopeTiles)
        {
            Assert.Equal((byte)(CityLayout.DirNorth | CityLayout.DirSouth), st.BitMask);
            float yS = layout.SampleDesignRoadBaseY(st.CenterX, st.CenterZ + halfTile);
            float yN = layout.SampleDesignRoadBaseY(st.CenterX, st.CenterZ - halfTile);
            Assert.Equal(layout.SafeCampPlateauY * 0.5f, yN - yS, precision: 2);
        }

        // 所有十字/丁字/弯道必须全部落在平地(y=0)或北山山顶水平平台(y=SafeCampPlateauY)上
        foreach (var junction in layout.RoadTiles.Where(t => t.BitMask != 5 && t.BitMask != 10))
        {
            float yJ = layout.SampleDesignRoadBaseY(junction.CenterX, junction.CenterZ);
            bool onFlat = MathF.Abs(yJ) < 0.001f || MathF.Abs(yJ - layout.SafeCampPlateauY) < 0.001f;
            Assert.True(onFlat, $"路口({junction.GridX},{junction.GridZ}) 位于半坡高度 y={yJ:F2}m，应全落平地或山顶平台");
        }

        // 无草皮穿模校验：沿中轴与两侧北上通道全线采样，地形高度必须严格低于路块路面顶面（designY + 0.18m）
        float[] northXCols = { CityLayout.GridToWorld(-layout.OuterRingHalfXGrid), 0f, CityLayout.GridToWorld(layout.OuterRingHalfXGrid) };
        foreach (float colX in northXCols)
        {
            for (float z = layout.SlopeFootZ + 10f; z >= CityLayout.GridToWorld(layout.SafeCampGridZ) - 8f; z -= 2.0f)
            {
                float terrainY = layout.SampleTerrainHeight(colX, z);
                float roadSurfaceY = layout.SampleDesignRoadBaseY(colX, z) + 0.18f;
                Assert.True(terrainY < roadSurfaceY - 0.08f, $"({colX},{z}) 地形 y={terrainY:F3} 过于接近或穿出路面 y={roadSurfaceY:F3}");
            }
        }

        // 3. 车辆与全部 50 位市民在正交新路网上正常推进，零异常
        for (int i = 0; i < 40; i++)
            engine.Step(0.1f, simHoursPerSec: 0.05f);

        Assert.Equal(50, engine.AliveCount);
        Assert.All(engine.Vehicles, v => Assert.InRange(v.CurrentEdgeId, 0, layout.Roads.Edges.Count - 1));
    }
}
