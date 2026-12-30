using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 全灾种统一登场与满破拦截演出管线单元测试：
/// 覆盖 7 大演出家族自动路由（含无限原创灾）、OnsetStrike/MitigatedRepel 状态流转、
/// 3.5s 撞击帧前暂缓瞬杀致死、Ⅳ 级双兽 18-22s 错峰二连演出、S 级运镜拉距标尺、
/// disaster_onset 埋点与 41 列 CSV 及静态 Prompt SHA-256 锁定。
/// </summary>
public sealed class DisasterOnsetTests
{
    private const string ExpectedStaticPromptSha256 =
        "FD59E1AB42E1A8D0BBF7DD30E17988FD941FE74AE1417EE2A4E3FC33BE92761D";

    [Fact]
    public void Router_ClassifiesAllSevenFamiliesIncludingProceduralDisasters()
    {
        Assert.Equal(DisasterOnsetFamily.TsunamiFlood,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "超级海啸巨浪倒灌", KineticShock = 0.9f }, 1) }));
        Assert.Equal(DisasterOnsetFamily.BlizzardFreeze,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "极寒白化暴风雪", ThermalExtreme = 0.95f, FireHeat = 0f }, 2) }));
        Assert.Equal(DisasterOnsetFamily.QuakeRift,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "7.8级强烈地震", KineticShock = 0.96f }, 3) }));
        Assert.Equal(DisasterOnsetFamily.MeteorVolcanoBomb,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new WarBombingModule() }));
        Assert.Equal(DisasterOnsetFamily.StormEmpAlien,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new AlienInvasionModule() }));
        Assert.Equal(DisasterOnsetFamily.PlagueToxicSpore,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new PlagueDisasterModule() }));
        Assert.Equal(DisasterOnsetFamily.KaijuInvasion,
            DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { new KaijuInvasionModule(42) }));

        // 未知命名无限原创灾：按 7 维物理伤害峰值归类
        var origCold = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "霜域穹顶", ThermalExtreme = 0.85f, FireHeat = 0.1f }, 9);
        Assert.Equal(DisasterOnsetFamily.BlizzardFreeze, DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { origCold }));
        var origEmp = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "紫曜脉冲潮", EmpDisrupt = 0.92f, FireHeat = 0.2f }, 10);
        Assert.Equal(DisasterOnsetFamily.StormEmpAlien, DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { origEmp }));
        var origBio = new ProceduralDisasterModule(new DynamicDisasterProfile { Name = "荧光菌潮", BioMutation = 0.88f }, 11);
        Assert.Equal(DisasterOnsetFamily.PlagueToxicSpore, DisasterOnsetRouter.ClassifyFamily(new IDisasterModule[] { origBio }));
    }

    [Fact]
    public void OnsetDirector_HoldsLethalDamageUntilImpactFrame_AndSupportsMitigatedRepel()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, 333);
        var engine = new SimulationEngine(cfg, new WarBombingModule());
        // 先一步将灾前倒计时推进归零进入 T=0 正式爆发
        engine.Step(dtSec: 0.1f, simHoursPerSec: 300f);

        // 推进 1 步触发正式爆发 -> 进入 OnsetStrike (~5.5s)，撞击帧前暂缓致死
        engine.Step(dtSec: 0.1f, simHoursPerSec: 0f);
        Assert.Equal(DisasterOnsetCinematicState.OnsetStrike, engine.OnsetDirector.State);
        Assert.True(engine.OnsetDirector.ShouldHoldLethalDamage);

        // 模拟视野外瞬间致命伤害在撞击帧前被保底保护
        for (int i = 0; i < 4; i++)
        {
            engine.Agents[i].Health = 0.01f;
            engine.Step(dtSec: 0.2f, simHoursPerSec: 0f);
        }
        Assert.True(engine.OnsetDirector.ElapsedSec < DisasterOnsetRouter.DefaultImpactTimeSec);

        // 推进跨过 3.5s 撞击帧 -> ImpactTriggered = true 并生成最近目击者待唤醒事件
        for (int step = 0; step < 20; step++)
            engine.Step(dtSec: 0.2f, simHoursPerSec: 0f);

        Assert.True(engine.OnsetDirector.ImpactTriggered);
        Assert.False(engine.OnsetDirector.ShouldHoldLethalDamage);
        Assert.NotEmpty(engine.PendingOnsetImpactWitnesses);

        // 单独验证 MitigatedRepel 4.0s 拦截逆转状态流转
        var dir = new DisasterOnsetDirector();
        var repPlan = dir.BeginMitigatedRepel(engine.Disasters, engine.Layout);
        Assert.Equal(DisasterOnsetCinematicState.MitigatedRepel, repPlan.State);
        Assert.Equal(4.0f, repPlan.DurationSec);
        Assert.True(repPlan.IsMitigated);
        for (int i = 0; i < 20; i++) dir.Tick(0.22f);
        Assert.Equal(DisasterOnsetCinematicState.None, dir.State);
    }

    [Fact]
    public void DualKaiju_StaggersSecondSpawnBy18To22Seconds()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, 444);
        var km = new KaijuInvasionModule(444, dualMode: true, KaijuArchetypeId.BreathTitan, KaijuArchetypeId.SkySovereign);
        var engine = new SimulationEngine(cfg, km);
        engine.Step(dtSec: 0.1f, simHoursPerSec: 300f);

        engine.Step(dtSec: 0.1f, simHoursPerSec: 0f);
        Assert.False(km.Kaijus[0].IsAwaitingStaggeredOnset, "第 1 只巨兽应于 T=0 立即登场");
        Assert.True(km.Kaijus[1].IsAwaitingStaggeredOnset, "第 2 只巨兽应等待 18-22s 错峰二连演出");
        Assert.True(engine.OnsetDirector.HasPendingSecondKaiju);
        Assert.InRange(engine.OnsetDirector.SecondKaijuCountdownSec, 18f, 22f);

        // 推进 23s（确保第 1 次 5.5s 演出结束且 20s 错峰倒计时归零）
        for (int i = 0; i < 120; i++)
            engine.Step(dtSec: 0.2f, simHoursPerSec: 0f);

        Assert.False(km.Kaijus[1].IsAwaitingStaggeredOnset, "错峰窗口结束后应释放第 2 只巨兽");
        Assert.True(engine.OnsetDirector.SecondKaijuTriggered);
    }

    [Fact]
    public void AutoDirector_LocksOnsetCinematicWithinKaijuRange()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, 555);
        var km = new KaijuInvasionModule(555, dualMode: false, KaijuArchetypeId.SkySovereign);
        var engine = new SimulationEngine(cfg, km);
        var plan = DisasterOnsetRouter.BuildPlan(DisasterOnsetCinematicState.OnsetStrike, engine.Disasters, engine.Layout, km.Kaijus[0]);

        var director = new AutoDirector();
        Assert.True(director.TriggerOnsetCinematicShot(plan));
        Assert.Equal(DirectorShotKind.OnsetCinematic, director.CurrentShot!.Kind);
        Assert.InRange(director.CurrentShot.ZoomDistanceMeters, 165f, 190f);
    }

    [Fact]
    public void TelemetryLogger_WritesDisasterOnsetEvent_WithoutChanging41Columns()
    {
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);
        string tempDir = Path.Combine(Path.GetTempPath(), $"onset_log_{Guid.NewGuid():N}");
        try
        {
            var logger = new RunTelemetryLogger(tempDir, "test-model", "Mock");
            var engine = new SimulationEngine(WorldScaleConfig.CreatePureAiTown(24, 666), new FireDisasterModule());
            logger.BeginRun(engine, "test-model", "Mock", "城市特大火灾");
            engine.AdvancePreDisasterThoughtClock();
            logger.LogDisasterOnset(28f, 0f, "OnsetStrike", "MeteorVolcanoBomb", "天火坠落", 0f, 0f, isMitigated: false);
            logger.FinalizeRun(engine, manualAbort: true, "城市特大火灾");

            string jsonl = File.ReadAllText(Directory.GetFiles(tempDir, "run_*.jsonl").Single());
            Assert.Contains("\"event\":\"disaster_onset\"", jsonl);
            Assert.Equal(41, File.ReadLines(Path.Combine(tempDir, RunTelemetryLogger.SummaryCsvFileName)).First().Split(',').Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void StaticSystemPrompt_Sha256RemainsStrictlyLocked()
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Equal(ExpectedStaticPromptSha256, Convert.ToHexString(SHA256.HashData(utf8)));
    }
}
