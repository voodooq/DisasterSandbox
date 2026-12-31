using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 方案 B 四大新增剧情建筑专项回归测试：
/// - 社区药店 pharmacy：有限药品库存、不发口粮、清零触发 pharmacy_depleted；
/// - 变电预警塔 power_station：破坏跳闸断电（内奸冷却与目击约束）、影响部署速率、市民到场抢修复电（防永久死锁）；
/// - 五金工坊 workshop：有限备件池、造物 1.18x 强化与满耐久、耗尽停加；
/// - 海岸观潮雷达哨 radar_station：可达陆地校验（不落水不撞楼）、T-12h 前兆锁定触发 radar_omen_locked、假线索证伪；
/// - StaticSingleStreamingSystemPrompt SHA-256 与 runs_summary.csv 严格 41 列硬锁。
/// </summary>
public sealed class StoryBuildingsTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void Pharmacy_HasFiniteStock_NeverGivesFood_AndEmitsDepletedEvent()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 8101, maxKols: 4, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var events = new List<StoryBuildingEvent>();
        engine.OnStoryBuildingEvent += events.Add;

        // 隔离无关市民
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            engine.Agents[i].X = -160f;
            engine.Agents[i].Z = -160f;
            engine.Agents[i].VehicleId = null;
            engine.Agents[i].ShelteredInId = null;
            engine.Agents[i].CurrentAction = ActionType.LiveNormally;
        }

        int initStock = engine.StoryBuildings.PharmacyInitialStock;
        Assert.InRange(initStock, 8, 22);

        // 逐个派遣不同伤员领空药店库存，验证止血/回血/降恐慌且口粮零增加
        for (int r = 0; r < initStock; r++)
        {
            var taker = engine.Agents[r];
            taker.X = engine.Layout.PharmacyPoint.X;
            taker.Z = engine.Layout.PharmacyPoint.Z + 6f;
            taker.Health = 0.50f;
            taker.Panic = 0.70f;
            taker.IsBleeding = true;
            taker.SuppliesDays = 1.5f;
            engine.Step(1.5f, simHoursPerSec: 1.0f);
            Assert.False(taker.IsBleeding);
            Assert.True(taker.SuppliesDays <= 1.5f, "社区药店绝不能发放口粮");
            // 领完后撤离药店以免后续轮次抢扣库存
            taker.X = -160f;
            taker.Z = -160f;
        }

        Assert.Equal(0, engine.StoryBuildings.PharmacyStock);
        Assert.True(engine.StoryBuildings.PharmacyDepleted);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.PharmacyDepleted);
    }

    [Fact]
    public void PowerStation_SabotageRequiresProximityAndCooldown_SlowsDeployment_AndCanBeRepaired()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 8201, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var events = new List<StoryBuildingEvent>();
        engine.OnStoryBuildingEvent += events.Add;

        var sab = engine.Agents[0];
        sab.HiddenMotive = SaboteurMotive.DoomsdayAcceleration;
        sab.X = 0f; sab.Z = 0f; // 远离变电塔应被拒

        Assert.False(engine.StoryBuildings.TrySabotagePowerStation(sab, engine.Layout, engine.Agents, engine.ElapsedSimHours, e => events.Add(e), out string reasonFar));
        Assert.Equal("too_far", reasonFar);

        // 移到 10m 内 + 放置一名目击者
        sab.X = engine.Layout.PowerStationPoint.X + 4f;
        sab.Z = engine.Layout.PowerStationPoint.Z + 4f;
        var witness = engine.Agents[1];
        witness.X = sab.X + 3f;
        witness.Z = sab.Z;
        witness.Traits = new AgentTraits { Skepticism = 0.80f };

        Assert.True(engine.StoryBuildings.TrySabotagePowerStation(sab, engine.Layout, engine.Agents, engine.ElapsedSimHours, e => events.Add(e), out _));
        Assert.False(engine.StoryBuildings.PowerOnline);
        Assert.Equal(0.45f, engine.StoryBuildings.DeploymentPowerMultiplier, precision: 2);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.PowerOutage);
        Assert.Contains(witness.Memories, m => m.Summary.Contains("变电塔"));

        // 工程师到场抢修复电（防永久死锁）
        var eng = engine.Agents[2];
        eng.Role = AgentRole.Engineer;
        eng.X = engine.Layout.PowerStationPoint.X + 4f;
        eng.Z = engine.Layout.PowerStationPoint.Z + 4f;
        eng.VehicleId = null;
        eng.ShelteredInId = null;
        for (int i = 0; i < 12; i++)
            engine.Step(1.0f);

        Assert.True(engine.StoryBuildings.PowerOnline);
        Assert.Equal(100f, engine.StoryBuildings.PowerIntegrity, precision: 1);
        Assert.Equal(1.0f, engine.StoryBuildings.DeploymentPowerMultiplier, precision: 2);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.PowerRestored);
    }

    [Fact]
    public void Workshop_BoostsCraftedTool_ConsumesFiniteParts_AndStopsWhenEmpty()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 8301, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var events = new List<StoryBuildingEvent>();
        engine.OnStoryBuildingEvent += events.Add;

        int initParts = engine.StoryBuildings.WorkshopParts;
        Assert.InRange(initParts, 6, 18);

        var smith = engine.Agents[0];
        smith.X = engine.Layout.WorkshopPoint.X;
        smith.Z = engine.Layout.WorkshopPoint.Z + 6f;

        var tool1 = new CraftedTool { Name = "脉冲驱离器", FireSuppression = 0.50f, Durability = 0.60f };
        Assert.True(engine.EquipAndBroadcastTool(smith, tool1));
        Assert.Equal(initParts - 1, engine.StoryBuildings.WorkshopParts);
        Assert.NotNull(smith.EquippedTool);
        Assert.Equal(0.59f, smith.EquippedTool!.FireSuppression, precision: 2);
        Assert.Equal(1.0f, smith.EquippedTool!.Durability, precision: 2);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.WorkshopCrafted);

        // 耗尽其余备件后应触发 workshop_depleted 且不再强化
        for (int i = 1; i < initParts; i++)
            Assert.True(engine.EquipAndBroadcastTool(smith, new CraftedTool { Name = $"备件工具{i}", FireSuppression = 0.50f }));

        Assert.Equal(0, engine.StoryBuildings.WorkshopParts);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.WorkshopDepleted);

        var unboosted = new CraftedTool { Name = "无加成工具", FireSuppression = 0.50f, Durability = 0.60f };
        engine.EquipAndBroadcastTool(smith, unboosted);
        Assert.Equal(0.50f, smith.EquippedTool!.FireSuppression, precision: 2);
    }

    [Fact]
    public void RadarStation_IsReachableOnLand_LocksT12Omen_AndDebunksPoisonedClue()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 8401, maxKols: 4, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        var rx = engine.Layout.RadarStationPoint.X;
        var rz = engine.Layout.RadarStationPoint.Z;

        // 严禁落水、严禁压楼、解析别名一致
        Assert.False(engine.Layout.IsInDeepWater(rx, rz));
        Assert.False(engine.Layout.IsInsideAnyBuilding(rx, rz, padding: 1.0f));
        Assert.True(engine.Layout.TryResolveLandmarkPoint("radar", out float ax, out float az));
        Assert.Equal(rx, ax);
        Assert.Equal(rz, az);

        var events = new List<StoryBuildingEvent>();
        engine.OnStoryBuildingEvent += events.Add;

        var plan = CrisisSolutionPlan.CreateRandomizedFallback("城市特大火灾", engine.Agents, 8401);
        Assert.True(plan.TryAddPoisonedPublicClue("假信号：东南海面一切平静不用疏散", authorNpcId: 3, simHour: 1.0f));
        engine.InstallCrisisPlan(plan);

        // 将观察员置于雷达哨旁并推进使进入 T-12h 或直接核查假线索证伪
        var scout = engine.Agents[0];
        scout.X = rx + 4f;
        scout.Z = rz + 4f;
        scout.VehicleId = null;
        scout.ShelteredInId = null;

        // 直接调用 StoryBuildings.Step 模拟 T-11.5h 到场核查（验证断电保护、前兆锁定与假线索证伪）
        engine.StoryBuildings.Step(
            engine.Layout, engine.Agents, engine.Vehicles, engine.CrisisPlan,
            remainingCountdownHours: 11.5f, elapsedSimHours: 2.0f, dtSec: 0.2f,
            hasActiveOmen: true, omenSummary: "外围海湾异常浮刺", omenFocusX: 120f, omenFocusZ: 120f,
            emit: events.Add);

        Assert.True(engine.StoryBuildings.RadarOmenLocked);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.RadarOmenLocked);
        Assert.Contains(events, e => e.Kind == StoryBuildingEventKind.RadarClueDebunked);
        Assert.Contains(engine.CrisisPlan!.DiscoveredClues, c => c.StartsWith("[已证伪]", StringComparison.Ordinal));
    }

    [Fact]
    public void StaticPromptSha256_AndSummaryCsv41Columns_RemainStrictlyLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
