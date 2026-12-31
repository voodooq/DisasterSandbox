using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 口粮饱和防扎堆与四大建筑职能物理分离专项回归测试：
/// - 东区超市 supermarket：仅生活用品/缺粮口粮补给（充足即停，不再把 5 天满粮者拽去门口拥堵分粮）；
/// - 医院/药房 hospital（兼容 pharmacy/drugstore 别名）：仅药品止血、疗伤回血与心理安抚，不发口粮；
/// - 图书馆/抗灾资料馆 library：查前代传世知识卷宗与已公开简报线索，不发口粮；
/// - 中央广场 center：多人公共集结降恐慌，不发粮不回血。
/// </summary>
public sealed class AbundantFoodAndBuildingRolesTests
{
    private const string LockedStaticPromptSha256 = "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    [Fact]
    public void OpeningSupplies_AreRealistic_AndHasAbundantFoodScalesWithCountdown()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 7101, maxKols: 4, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        foreach (var a in engine.Agents)
            Assert.InRange(a.SuppliesDays, 1.45f, 3.65f);

        // 默认 T-28.0h 场景：remainDays ≈ 1.17，阈值 = Max(2.5, 2.33) = 2.5
        var probe = engine.Agents[0];

        probe.SuppliesDays = 5.0f;
        Assert.True(engine.HasAbundantFood(probe));

        probe.SuppliesDays = 2.6f;
        Assert.True(engine.HasAbundantFood(probe));

        probe.SuppliesDays = 1.2f;
        Assert.False(engine.HasAbundantFood(probe));
    }

    [Fact]
    public void AbundantFoodNpc_DoesNotRestockOrNavigateToSupermarket_WhileHungryNpcCan()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7201, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var full = engine.Agents[0];
        full.SuppliesDays = 5.0f;
        full.X = engine.Layout.SupermarketPoint.X;
        full.Z = engine.Layout.SupermarketPoint.Z + 8f;
        full.CurrentAction = ActionType.HoardSupplies;
        full.AiTargetIntent = "supermarket";
        full.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "supermarket" };
        full.VehicleId = null;
        full.ShelteredInId = null;

        // 满粮者导航目标应释放，不再强拽去超市
        Assert.False(engine.TryResolveAgentDesiredDestination(full, out _, out _, out _, out _, out _));

        // 隔离其他市民以免干扰超市库存计数
        for (int i = 1; i < engine.Agents.Count; i++)
        {
            engine.Agents[i].X = engine.Layout.HospitalPoint.X - 60f;
            engine.Agents[i].Z = engine.Layout.HospitalPoint.Z - 60f;
            engine.Agents[i].CurrentAction = ActionType.LiveNormally;
        }

        float stockBefore = engine.SupermarketStockDays;
        engine.Step(0.1f);
        Assert.Equal(stockBefore, engine.SupermarketStockDays, precision: 3);
        Assert.True(full.SuppliesDays <= 5.0f);

        // 对比缺粮者：应能正常前往超市并成功领粮
        var hungry = engine.Agents[1];
        hungry.SuppliesDays = 1.0f;
        hungry.X = engine.Layout.SupermarketPoint.X;
        hungry.Z = engine.Layout.SupermarketPoint.Z + 8f;
        hungry.CurrentAction = ActionType.HoardSupplies;
        hungry.AiTargetIntent = "supermarket";
        hungry.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "supermarket" };
        hungry.VehicleId = null;
        hungry.ShelteredInId = null;
        hungry.LastSupermarketRestockSimHour = -99f;

        Assert.True(engine.TryResolveAgentDesiredDestination(hungry, out _, out _, out _, out string lbl, out _));
        Assert.Contains("超市", lbl);

        engine.Step(0.1f);
        Assert.True(engine.SupermarketStockDays < stockBefore, "缺粮市民抵达超市后应正常扣库存领粮");
        Assert.True(hungry.SuppliesDays > 1.0f);
        Assert.True(hungry.SuppliesDays <= SimulationEngine.AbundantFoodDaysThreshold + 0.35f);
    }

    [Fact]
    public void BuildingRoles_ArePhysicallySeparated_HospitalHeals_LibraryBriefs_PharmacyAliasResolves()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(12, seed: 7301, maxKols: 3, saboteurMode: SaboteurMode.Off);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 1) pharmacy / drugstore 别名解析到独立社区药店坐标（已与西区医院物理分离！）
        Assert.True(engine.Layout.TryResolveLandmarkPoint("pharmacy", out float px, out float pz));
        Assert.Equal(engine.Layout.PharmacyPoint.X, px);
        Assert.Equal(engine.Layout.PharmacyPoint.Z, pz);
        Assert.NotEqual(engine.Layout.HospitalPoint.Z, pz);
        Assert.True(engine.Layout.TryResolveLandmarkPoint("drugstore", out float dx, out float dz));
        Assert.Equal(engine.Layout.PharmacyPoint.X, dx);
        Assert.Equal(engine.Layout.PharmacyPoint.Z, dz);

        // 先隔离全员
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            engine.Agents[i].X = -150f;
            engine.Agents[i].Z = -150f;
            engine.Agents[i].VehicleId = null;
            engine.Agents[i].ShelteredInId = null;
            engine.Agents[i].CurrentAction = ActionType.LiveNormally;
        }

        // 2) 医院/药房：伤员在 22m 内止血、回血、降恐慌，且绝不发口粮
        var patient = engine.Agents[0];
        patient.X = engine.Layout.HospitalPoint.X;
        patient.Z = engine.Layout.HospitalPoint.Z + 8f;
        patient.Health = 0.50f;
        patient.Panic = 0.70f;
        patient.IsBleeding = true;
        patient.SuppliesDays = 1.0f;

        engine.Step(1.0f);
        Assert.False(patient.IsBleeding);
        Assert.True(patient.Health > 0.50f, "医院/药房内应止血并疗伤回血");
        Assert.True(patient.Panic < 0.70f, "医院/药房内应安抚恐慌情绪");
        Assert.True(patient.SuppliesDays <= 1.0f, "医院/药房不应发口粮");

        // 3) 图书馆/抗灾资料馆：灾前查阅已公开简报线索，且不发口粮
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("城市特大火灾", engine.Agents, 7301);
        plan.DiscoveredClues.Add("地下管网声呐出现异常高频谐振");
        engine.InstallCrisisPlan(plan);

        var reader = engine.Agents[1];
        reader.X = engine.Layout.LibraryPoint.X;
        reader.Z = engine.Layout.LibraryPoint.Z + 8f;
        reader.KnownClues.Clear();
        reader.SuppliesDays = 1.0f;

        engine.Step(0.2f);
        Assert.Contains("地下管网声呐出现异常高频谐振", reader.KnownClues);
        Assert.True(reader.SuppliesDays <= 1.0f, "图书馆不应发口粮");

        // 4) 中央广场：多人集结降恐慌，不发粮也不回血
        var sqA = engine.Agents[2];
        var sqB = engine.Agents[3];
        sqA.X = engine.Layout.CenterSquarePoint.X;
        sqA.Z = engine.Layout.CenterSquarePoint.Z;
        sqB.X = engine.Layout.CenterSquarePoint.X + 4f;
        sqB.Z = engine.Layout.CenterSquarePoint.Z;
        sqA.Health = 0.60f;
        sqA.Panic = 0.75f;
        sqA.SuppliesDays = 1.0f;

        engine.Step(1.0f);
        Assert.True(sqA.Panic < 0.75f, "中央广场多人集结应安抚降低恐慌");
        Assert.True(sqA.Health <= 0.60f, "中央广场不应疗伤回血");
        Assert.True(sqA.SuppliesDays <= 1.0f, "中央广场不应发口粮");
    }

    [Fact]
    public void StaticPromptSha256_AndSummaryCsv41Columns_StayLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, actualSha);
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
    }
}
