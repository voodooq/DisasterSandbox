using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Spatial;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// V2-A「背山面海立体微缩沙盘」空间几何、可通行边界与影棚参数回归测试：
/// 1) 中部核心路网严格保持 Y = 0 平坦；
/// 2) 南岸深水海湾严格位于全部道路与建筑外侧（杜绝车/人踩水），且深水格在 NavigationGrid 标为 Blocked；
/// 3) 东北高台岬角停机坪位于东北象限 (+X, -Z) 且高度 8m~12m，停机坪入口正交可达；
/// 4) 西北高地平滑抬升至 +18m~+38m；
/// 5) 全景阴影放宽至 580m、默认温暖日落桃金摄影棚色值与 StaticSingleStreamingSystemPrompt 字节级锁定。
/// </summary>
public sealed class DioramaLayoutV2Tests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Theory]
    [InlineData(WorldPreset.SmallTown)]
    [InlineData(WorldPreset.MediumCity)]
    [InlineData(WorldPreset.LargeMetropolis)]
    public void UrbanCoreRoads_StayFlatAtZero_AndNoRoadOrBuildingEntersDeepWater(WorldPreset preset)
    {
        var cfg = WorldScaleConfig.FromPreset(preset, seed: 8401);
        var layout = CityLayout.Build(cfg);
        var navGrid = new NavigationGrid(layout, cfg.NavigationResolution);

        // 1. 城区核心路格中心必须严格 Y = 0.0m，且全图零路格踩入东南深水海湾
        foreach (var t in layout.RoadTiles)
        {
            if (t.IsUrbanCore)
            {
                float y = layout.SampleDesignRoadBaseY(t.CenterX, t.CenterZ);
                Assert.Equal(0f, y, precision: 3);
            }

            Assert.False(layout.IsInDeepWater(t.CenterX, t.CenterZ),
                $"预设 {preset} 路格 ({t.GridX},{t.GridZ}) 落入深水海湾！");
            Assert.True(layout.SampleTerrainHeight(t.CenterX, t.CenterZ) >= -0.05f,
                $"预设 {preset} 路格 ({t.GridX},{t.GridZ}) 低于海平面！");
        }

        // 2. 全部建筑不得落入东南深水海湾
        foreach (var b in layout.Buildings)
        {
            Assert.False(layout.IsInDeepWater(b.CenterX, b.CenterZ),
                $"预设 {preset} 建筑 #{b.Id} 落入深水海湾！");
        }

        // 3. 东南最外角海域必为深水区且 NavigationGrid 严格标记为不可通行 (CostBlocked)
        float seaX = layout.HalfSize - 10f;
        float seaZ = layout.HalfSize - 10f;
        Assert.True(layout.IsInDeepWater(seaX, seaZ), $"预设 {preset} 东南角 ({seaX},{seaZ}) 应位于深水海湾");
        int seaCell = navGrid.ToCellIndex(seaX, seaZ);
        Assert.Equal(NavigationGrid.CostBlocked, navGrid.BaseCost[seaCell]);
    }

    [Fact]
    public void HelipadPlateau_IsNortheast_AndNorthWestHighlandElevatesProperly()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 8402, maxKols: 5);
        var layout = CityLayout.Build(cfg);

        // 1. 东北高台岬角停机坪位于 (+X, -Z) 象限，平台高 8m~12m，入口节点 Y = 0 且正交直连
        Assert.True(layout.HelipadPoint.X > 0f, "停机坪应位于东侧 (+X)");
        Assert.True(layout.HelipadPoint.Z < 0f, "停机坪应位于北侧 (-Z)");
        Assert.InRange(layout.HelipadBaseY, 8.0f, 12.0f);
        Assert.Equal(layout.HelipadBaseY, layout.SampleTerrainHeight(layout.HelipadPoint.X, layout.HelipadPoint.Z), precision: 2);

        var heliEntry = layout.Roads.Nodes.FirstOrDefault(n => n.Label == "停机坪入口");
        Assert.NotNull(heliEntry);
        Assert.Equal(0f, layout.SampleDesignRoadBaseY(heliEntry!.X, heliEntry.Z), precision: 3);
        Assert.Equal(layout.HelipadPoint.Z, heliEntry.Z, precision: 2);

        // 2. 西北高地抬升处于 +18m ~ +38m 区间，且北山营地坐标仍位于北山平台保持连通
        float nwY = layout.SampleTerrainHeight(-layout.HalfSize + 20f, -layout.HalfSize + 20f);
        Assert.InRange(nwY, 18.0f, 38.0f);
        Assert.NotEmpty(layout.SafeZoneCamps);
        Assert.All(layout.SafeZoneCamps, c =>
            Assert.Equal(layout.SafeCampPlateauY, layout.SampleDesignRoadBaseY(c.X, c.Z), precision: 2));
    }

    [Fact]
    public void StudioAtmosphereAndShadowBudget_MatchV2ASpec_AndStaticPromptUnchanged()
    {
        // 1. 阴影距离放宽至 580m，完整覆盖 322m 长焦全景下沙盘投向影棚底板的斜影
        Assert.Equal(580.0f, MiniatureBattlefieldConfig.ShadowMaxDistanceMeters, precision: 1);

        // 2. 默认日落桃金/沙褐摄影棚色值与暖琥珀斜阳（R > G > B）
        Assert.True(MiniatureBattlefieldConfig.DefaultStudioBg.R > MiniatureBattlefieldConfig.DefaultStudioBg.G);
        Assert.True(MiniatureBattlefieldConfig.DefaultStudioBg.G > MiniatureBattlefieldConfig.DefaultStudioBg.B);
        Assert.True(MiniatureBattlefieldConfig.DefaultStudioSunColor.R >= MiniatureBattlefieldConfig.DefaultStudioSunColor.G);
        Assert.Equal("日落桃金影棚", MiniatureBattlefieldConfig.GetPreset(BiomeThemeKind.Temperate).DisplayLabel);

        // 3. StaticSingleStreamingSystemPrompt 字节级零变动
        string actualSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
    }
}
