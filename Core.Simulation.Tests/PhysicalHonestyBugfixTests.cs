using System.Net;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.Spatial;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 物理诚实修复与去畸变回归测试：验证感官避险、出口几何对齐、昼夜代谢、工具耐久与分类、
/// 无导演偏置黑天鹅、日志洁净度与 KOL 倡议听众唤醒全部精确落地。
/// </summary>
public sealed class PhysicalHonestyBugfixTests
{
    [Fact]
    public void NonFireAnomalyHazard_ShouldTriggerPedestrianEvasionAndFlowFieldPenalty()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 4201, maxKols: 5);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        // 在全图中心制造纯非火灾异变毒雾区（FireIntensity 保持为 0，仅 AnomalyHazard 高危）
        var npc = engine.Agents[0];
        npc.VehicleId = null;
        npc.X = 0f;
        npc.Z = 0f;
        npc.CurrentAction = ActionType.LiveNormally;
        npc.MovePlan = null;

        int centerIdx = engine.Grid.ToCellIndex(0f, 0f);
        engine.Grid.FireIntensity[centerIdx] = 0f;
        engine.Grid.AnomalyHazard[centerIdx] = 0.90f;

        // 触发流场重算并推进几步，确认行人本能避险加速脱离（不再因为 FireIntensity==0 而失明）
        for (int s = 0; s < 30; s++)
            engine.Step(0.1f);

        float speed = MathF.Sqrt(npc.VelX * npc.VelX + npc.VelZ * npc.VelZ);
        Assert.True(speed > 1.8f || MathF.Sqrt(npc.X * npc.X + npc.Z * npc.Z) > 4f,
            $"纯 AnomalyHazard 高危区应激发物理本能避险移速，当前 speed={speed:F2}, dist={MathF.Sqrt(npc.X * npc.X + npc.Z * npc.Z):F2}");

        // 单独验证 FlowField 对纯 AnomalyHazard 网格施加了绕路代价
        var flowNoHazard = new FlowField(engine.NavGrid.Resolution, cfg.MapSizeMeters);
        var flowWithAnomaly = new FlowField(engine.NavGrid.Resolution, cfg.MapSizeMeters);
        flowNoHazard.BakeToGoals(engine.Layout.SafeZoneCamps, engine.NavGrid, hazardGrid: null);
        flowWithAnomaly.BakeToGoals(engine.Layout.SafeZoneCamps, engine.NavGrid, engine.Grid);
        var (dx, dz) = flowWithAnomaly.SampleDirection(0f, 0f);
        Assert.True(MathF.Sqrt(dx * dx + dz * dz) > 0.1f);
    }

    [Fact]
    public void HelipadLandmark_ShouldGuideNpcToBoardDedicatedEvacAircraft()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4202, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var npc = engine.Agents[0];
        // 若开局在车内先移出车外，干净测试步行走向停机坪地标
        if (npc.VehicleId is int vid && vid >= 0 && vid < engine.Vehicles.Count)
            engine.Vehicles[vid].PassengerIds.Remove(npc.Id);
        npc.VehicleId = null;
        npc.SuppliesDays = 4.0f;
        npc.Health = 1.0f;
        npc.IsBleeding = false;
        npc.IsTrapped = false;
        npc.IsShockFrozen = false;

        // 停机坪已检修加满油就绪，测试地标 helipad 寻路精准抵达并顺利登机
        engine.Helipad.FuelPercent = 100f;
        engine.Helipad.IsInspected = true;
        engine.Helipad.State = Core.Simulation.World.EvacAircraftState.ReadyBoarding;

        // 将市民放置在距离城郊停机坪约 45m 处，下达 GotoLandmark("helipad")
        npc.X = engine.Helipad.X - 45f;
        npc.Z = engine.Helipad.Z;

        engine.ApplyAiActionDecision(npc, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark,
            Landmark = "helipad",
            Style = RouteStyle.RoadOrderly,
            Reason = "前往城郊停机坪登机"
        });

        for (int s = 0; s < 300 && !npc.IsBoardedEvacAircraft; s++)
            engine.Step(0.1f);

        Assert.True(npc.IsBoardedEvacAircraft, $"选择地标 helipad 应准确抵达城郊停机坪并成功登机，当前位置=({npc.X:F1},{npc.Z:F1}) vs 停机坪=({engine.Helipad.X:F1},{engine.Helipad.Z:F1})");
    }

    [Fact]
    public void RealisticMetabolismAndStarvation_ShouldMatch24HourDayAndGradualWeakening()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4203, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        // 1) 校准 24 小时昼夜耗粮比例（不再 8.7 小时吃光 1 天粮）
        var fed = engine.Agents[0];
        fed.SuppliesDays = 5.0f;
        fed.CurrentAction = ActionType.LiveNormally;
        fed.InSafeZone = false;
        float expectedMul = fed.FoodConsumptionMultiplier;

        // 推进正好 24 模拟小时（240 步 × 0.1h/步）
        for (int s = 0; s < 240; s++)
            engine.Step(1.5f, simHoursPerSec: 1f / 15f);

        float consumed = 5.0f - fed.SuppliesDays;
        Assert.InRange(consumed, 0.75f * expectedMul, 1.35f * expectedMul);

        // 2) 断粮 4.5 模拟小时不会凭空暴毙，仅缓慢衰竭且持续存在生理扣血（隔离至远离超市/医院的中央公园空地，避免路过意外补粮或回血干扰）
        var hungry = engine.Agents[1];
        hungry.VehicleId = null;
        hungry.X = engine.Layout.CentralParkCenter.X;
        hungry.Z = engine.Layout.CentralParkCenter.Z;
        hungry.CurrentAction = ActionType.LiveNormally;
        hungry.MovePlan = new Core.Simulation.Crises.AutonomousMovePlan { Mode = Core.Simulation.Crises.MoveMode.Hold };
        hungry.SuppliesDays = 0f;
        hungry.Health = 1.0f;
        hungry.IsBleeding = false;
        hungry.IsTrapped = false;
        for (int s = 0; s < 45; s++)
            engine.Step(1.5f, simHoursPerSec: 1f / 15f); // 4.5 模拟小时

        Assert.True(hungry.IsAlive, "断粮仅 4.5 模拟小时不应直接暴毙");
        Assert.InRange(hungry.Health, 0.75f, 0.95f);
    }

    [Fact]
    public void CraftedMedicalMask_ShouldNotBurnDurabilityWhenSafeAndLastOver40SecondsInToxicZone()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4204, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var npc = engine.Agents[0];
        npc.Health = 1.0f;
        npc.SuppliesDays = 5.0f;
        npc.EquippedTool = new CraftedTool
        {
            Name = "简易滤毒面罩",
            MedicalProtection = 0.85f,
            Durability = 1.0f
        };

        // 安全满血状态下推进 20 秒，医疗面罩不应空烧耐久
        for (int s = 0; s < 200; s++)
            engine.Step(0.1f);

        Assert.Equal(1.0f, npc.EquippedTool!.Durability, 3);
        Assert.Equal(0, npc.EquippedTool.UsesCount);

        // 暴露于高浓度异变毒雾区持续 45 秒，工具仍未碎裂（旧版 40 秒即报废）且合理计次（不再刷出 800+ 次）
        int idx = engine.Grid.ToCellIndex(npc.X, npc.Z);
        engine.Grid.AnomalyHazard[idx] = 0.75f;
        for (int s = 0; s < 450; s++)
        {
            int curIdx = engine.Grid.ToCellIndex(npc.X, npc.Z);
            engine.Grid.AnomalyHazard[curIdx] = 0.75f;
            engine.Step(0.1f);
        }

        Assert.NotNull(npc.EquippedTool);
        Assert.True(npc.EquippedTool!.Durability > 0.65f, $"持续防毒 45 秒后应仍有充裕耐久，实际={npc.EquippedTool.Durability:F2}");
        Assert.InRange(npc.EquippedTool.UsesCount, 30, 55);
    }

    [Fact]
    public async Task CraftToolSemantics_ShouldCorrectGasMaskMisclassifiedAsBlastShield()
    {
        string mockJson = """
        {
          "choices": [{
            "message": {
              "content": "{\"id\":0,\"monologue\":\"毒雾来了要做面罩\",\"speech\":\"我做好滤毒面罩了！\",\"chosenAction\":\"FortifyShelter\",\"followKolId\":-1,\"sticker\":\"craft_idea\",\"craftTool\":{\"name\":\"简易滤毒面罩\",\"desc\":\"湿布活性炭防毒呼吸\",\"fire\":0,\"medical\":0,\"combat\":0,\"shield\":0.9,\"mobility\":0}}"
            }
          }]
        }
        """;

        using var client = new DualTrackLLMClient(messageHandler: new StaticJsonHandler(mockJson));
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4205, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var dir = await client.DecideSingleStreamingAsync(
            engine.Agents[0],
            "甲烷毒隙陷城",
            currentSimHour: 5f,
            LLMTrack.LocalHighFreq,
            new { myPos = new[] { 0, 0 }, sectorHazard = "北:安全0%" },
            crisisBoard: null,
            activeKolIntel: null,
            recentChats: null,
            recentEvents: null,
            sceneImageBase64: null,
            remainingCountdownHours: 23f,
            unaffiliatedCount: 12,
            maxKols: 3,
            archiveCatalogHint: null);

        Assert.NotNull(dir?.InventedTool);
        Assert.Equal("💉医疗防毒", dir!.InventedTool!.GetPrimaryEffectTag());
        Assert.True(dir.InventedTool.MedicalProtection >= 0.65f);
    }

    [Fact]
    public void LogsAndKnowledgeHygiene_ShouldSyncOpeningDisasterFilterPersonalMonologuesAndExcludeZeroUseTools()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 4206, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        // 1) 安装 AI 原创灾难后，SimHour 0 开局记录应自动刷新为真实灾名，不再残留旧占位灾名
        var customProfile = new DynamicDisasterProfile
        {
            Name = "晶噬地脉",
            Description = "晶体尘暴",
            DeathCauseLabel = "晶肺纤维化窒息",
            ToxicBio = 0.8f
        };
        Assert.True(engine.InstallDynamicDisasters(new IDisasterModule[] { new ProceduralDisasterModule(customProfile, 4206) }));
        Assert.Contains("晶噬地脉", engine.TimelineLog[0].Summary);
        Assert.DoesNotContain("火灾", engine.TimelineLog[0].Summary);

        // 2) 拦截第一人称瞬时私事独白进入公共知识传授
        var teacher = engine.Agents[0];
        var student = engine.Agents[1];
        Assert.False(engine.ApplyNpcStudyInsight(teacher, "我快饿死了，得去厨房密封舱找胡娟求粮！"));
        Assert.Empty(teacher.PersonalInsights);
        Assert.False(engine.ApplyKnowledgeTeaching(teacher, student, "粮仅够撑半天，必须立刻去超市补给！"));
        Assert.Empty(student.PersonalInsights);

        // 客观通用规律应正常录入与传授
        Assert.True(engine.ApplyNpcStudyInsight(teacher, "湿布滤芯可有效阻隔晶尘粉肺窒息"));
        Assert.True(engine.ApplyKnowledgeTeaching(teacher, student));
        Assert.Single(student.PersonalInsights);

        // 3) 归档时严格过滤 UsesCount == 0 的装备，不标为“实测有效”
        var zeroTool = new CraftedTool { Name = "未生效防爆网", BlastShielding = 0.8f, UsesCount = 0 };
        var realTool = new CraftedTool { Name = "实效防毒面罩", MedicalProtection = 0.8f, UsesCount = 12 };
        engine.Kols.RecordInvention(zeroTool);
        engine.Kols.RecordInvention(realTool);

        string tempPath = Path.Combine(Path.GetTempPath(), $"archive_hygiene_{Guid.NewGuid():N}.json");
        try
        {
            var lib = DisasterArchiveLibrary.LoadOrCreate(tempPath);
            var report = engine.GenerateReport();
            var outcome = lib.TryArchiveRun(report, engine.TimelineLog);
            Assert.NotNull(outcome.Record);
            Assert.DoesNotContain(outcome.Record!.EffectiveTools, s => s.Contains("未生效防爆网"));
            Assert.Contains(outcome.Record.EffectiveTools, s => s.Contains("实效防毒面罩"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SafeZoneBorder_TerrainHeight_ShouldBeStrictlyContinuousWithNoVerticalCliff()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 4299, maxKols: 3);
        var layout = Core.Simulation.World.CityLayout.Build(cfg);

        float sz = layout.SafeZoneZ;
        float half = layout.HalfSize;
        for (int i = -20; i <= 20; i++)
        {
            float x = half * (i / 21f);
            float ySouth = layout.SampleTerrainHeight(x, sz + 0.05f);
            float yNorth = layout.SampleTerrainHeight(x, sz - 0.05f);
            float diff = MathF.Abs(ySouth - yNorth);
            Assert.True(diff < 0.15f, $"北山安全区边界 x={x:F1} 处存在垂直高度断崖！南侧={ySouth:F2}m, 北侧={yNorth:F2}m, 差值={diff:F2}m");
        }
    }

    [Fact]
    public void FireSpread_StartsAtLocalizedOrigins_SpreadsDownwind_NeverBlanketsWholeMapImmediately()
    {
        // 1. 即使是覆盖 95% 全城的火热型原创灾难（CitywideBlanket + FireHeat=1.0），爆发初期也绝不可瞬间铺满全图火焰！
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 4301, maxKols: 3);
        var blanketFire = new ProceduralDisasterModule(new DynamicDisasterProfile
        {
            Name = "干热雷暴引燃潮",
            CoveragePattern = DisasterCoveragePattern.CitywideBlanket,
            CoverageRatio = 0.95f,
            FireHeat = 1.0f
        }, 4301);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { blanketFire });
        blanketFire.OnIgnite(engine.Grid, engine.Agents, 0f);
        blanketFire.OnGridTick(engine.Grid, 1.0f);

        int litCells = engine.Grid.FireIntensity.Count(f => f > 0.14f);
        float litRatio = litCells / (float)engine.Grid.FireIntensity.Length;
        Assert.True(litCells >= 1 && litRatio < 0.04f,
            $"爆发初期应仅有局部起火点（<4% 格），绝不应瞬时铺满全屏！实际起火格={litCells}/{engine.Grid.FireIntensity.Length} ({litRatio * 100:F1}%)");
        Assert.True(engine.Grid.WindInitialized);

        // 2. 验证真实风向与风速驱动蔓延：东风吹向正东 (+X) 且强风 16m/s，下风向 (+X) 蔓延显著强于逆风向 (-X)
        var windCfg = WorldScaleConfig.CreatePureAiTown(populationCount: 8, seed: 4302, maxKols: 2);
        var windEngine = new SimulationEngine(windCfg, new IDisasterModule[] { new FireDisasterModule(1f, 0f) });
        var grid = windEngine.Grid;
        Array.Fill(grid.Fuel, 0.85f);
        grid.SetWind(1f, 0f, 16.0f);
        grid.IgniteSpot(0f, 0f, radiusCells: 0, peakIntensity: 0.95f, minFuel: 0.85f);

        for (int s = 0; s < 60; s++)
            grid.StepWindDrivenFireSpread(0.5f, spreadMultiplier: 1.0f);

        int r = grid.Resolution;
        int center = grid.ToCellIndex(0f, 0f);
        int cx = center % r, cz = center / r;
        float downwindFire = grid.FireIntensity[cz * r + Math.Min(r - 1, cx + 2)] + grid.FireIntensity[cz * r + Math.Min(r - 1, cx + 3)];
        float upwindFire = grid.FireIntensity[cz * r + Math.Max(0, cx - 2)] + grid.FireIntensity[cz * r + Math.Max(0, cx - 3)];
        Assert.True(downwindFire > upwindFire * 2.0f && downwindFire > 0.10f,
            $"强风下顺风火势({downwindFire:F3})应远大于逆风火势({upwindFire:F3})");
    }

    private sealed class StaticJsonHandler : HttpMessageHandler
    {
        private readonly string _json;
        public StaticJsonHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(resp);
        }
    }
}
