using System.Text;
using System.Text.Json;
using Core.Simulation;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 灾难烈度预设（DisasterIntensityPreset）专项单元测试：
/// 1) 4 种烈度预设连续抽样严格满足对应 CrisisComplexityTier 范围；
/// 2) 高危末日（Ⅲ~Ⅳ 级）与灭世深渊（固定 Ⅳ 级）同时稳定产出「超级单灾」与「双灾复合」（保留主题纯净度）；
/// 3) AI 动态原创偏低覆幅蓝图经物理地板校准器后自然抬升至目标档位；
/// 4) 经典单灾在高危/灭世预设下获得真实物理增强并落入目标档位；
/// 5) RunTelemetryLogger 的 run_start 事件准确写入 intensityPreset 字段。
/// </summary>
public sealed class DisasterIntensityPresetTests
{
    [Fact]
    public void HighRiskApocalypse_StrictlyTier3Or4_WithBothSuperSingleAndCompound()
    {
        int singleCount = 0;
        int compoundCount = 0;
        int tier3Count = 0;
        int tier4Count = 0;

        for (int s = 1000; s < 1060; s++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(s, DisasterIntensityPreset.HighRiskApocalypse);
            var spec = CrisisComplexityCalculator.Evaluate(mods);

            Assert.True(
                spec.Tier is CrisisComplexityTier.Tier3_CityExtinction or CrisisComplexityTier.Tier4_Apocalypse,
                $"种子 {s} 在 HighRiskApocalypse 下错误落入 {spec.Tier}");

            if (mods.Length == 1) singleCount++;
            else compoundCount++;

            if (spec.Tier == CrisisComplexityTier.Tier3_CityExtinction) tier3Count++;
            else tier4Count++;
        }

        // 严格验证既有超级单灾也有双灾复合（约 50/50 分布），绝非全是双灾拼盘
        Assert.True(singleCount >= 18, $"超级单灾占比过低：{singleCount}/60");
        Assert.True(compoundCount >= 18, $"双灾复合占比过低：{compoundCount}/60");
        Assert.True(tier3Count >= 10, $"Ⅲ级样本过少：{tier3Count}/60");
        Assert.True(tier4Count >= 10, $"Ⅳ级样本过少：{tier4Count}/60");
    }

    [Fact]
    public void AbyssTier4_StrictlyTier4_WithBothSuperSingleAndCompound()
    {
        int singleCount = 0;
        int compoundCount = 0;

        for (int s = 2000; s < 2050; s++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(s, DisasterIntensityPreset.AbyssTier4);
            var spec = CrisisComplexityCalculator.Evaluate(mods);

            Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, spec.Tier);
            if (mods.Length == 1) singleCount++;
            else compoundCount++;
        }

        Assert.True(singleCount >= 15, $"灭世深渊下超级单灾过少：{singleCount}/50");
        Assert.True(compoundCount >= 15, $"灭世深渊下双灾复合过少：{compoundCount}/50");
    }

    [Fact]
    public void StandardEvolution_StrictlyTier2To4_NeverTier1()
    {
        for (int s = 3000; s < 3060; s++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(s, DisasterIntensityPreset.StandardEvolution);
            var spec = CrisisComplexityCalculator.Evaluate(mods);

            Assert.NotEqual(CrisisComplexityTier.Tier1_LocalAnomaly, spec.Tier);
            Assert.True(spec.Tier >= CrisisComplexityTier.Tier2_RegionalCrisis);
        }
    }

    [Fact]
    public void FullRandom_CoversFullSpectrumIncludingTier1AndTier4()
    {
        var seenTiers = new HashSet<CrisisComplexityTier>();
        for (int s = 4000; s < 4120; s++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(s, DisasterIntensityPreset.FullRandom);
            var spec = CrisisComplexityCalculator.Evaluate(mods);
            seenTiers.Add(spec.Tier);
        }

        Assert.Contains(CrisisComplexityTier.Tier1_LocalAnomaly, seenTiers);
        Assert.Contains(CrisisComplexityTier.Tier2_RegionalCrisis, seenTiers);
        Assert.Contains(CrisisComplexityTier.Tier3_CityExtinction, seenTiers);
        Assert.Contains(CrisisComplexityTier.Tier4_Apocalypse, seenTiers);
    }

    [Fact]
    public void CalibrateProfilesAndClassicModules_RaiseWeakInputsToTargetFloor()
    {
        // 模拟 AI 导演在灭世深渊下偶尔生成了一个覆幅仅 0.42 的温和单灾 → 物理校准器必须将其抬升为灭世级超级单灾（Ⅳ级）
        var weakProfile = new DynamicDisasterProfile
        {
            Name = "极寒白化风暴",
            CoveragePattern = DisasterCoveragePattern.LocalizedCluster,
            CoverageRatio = 0.42f,
            ThermalExtreme = 0.70f,
            EmpDisrupt = 0.20f
        };
        var calibrated = RandomDisasterFactory.CalibrateProfilesForPreset(
            new[] { weakProfile }, DisasterIntensityPreset.AbyssTier4, seed: 5001, treatAsCompoundOverride: false);
        Assert.Single(calibrated);
        Assert.True(calibrated[0].CoverageRatio >= 0.87f);
        var evalMod = new IDisasterModule[] { new ProceduralDisasterModule(calibrated[0], 5001) };
        Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, CrisisComplexityCalculator.Evaluate(evalMod).Tier);

        // 经典单灾在 AbyssTier4 下经物理强化亦诚实落入 Ⅳ 级
        IDisasterModule[] classicFire = { new FireDisasterModule() };
        RandomDisasterFactory.ApplyIntensityPresetToModules(classicFire, DisasterIntensityPreset.AbyssTier4, seed: 5002);
        Assert.Equal(CrisisComplexityTier.Tier4_Apocalypse, CrisisComplexityCalculator.Evaluate(classicFire).Tier);
    }

    [Fact]
    public void RunTelemetryLogger_RunStart_RecordsIntensityPreset()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ds_intensity_log_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = WorldScaleConfig.CreatePureAiTown(24, seed: 6001, maxKols: 5, intensityPreset: DisasterIntensityPreset.AbyssTier4);
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(6001, cfg.IntensityPreset);
            var engine = new SimulationEngine(cfg, mods);
            var logger = new RunTelemetryLogger(tempDir, "test-model", "Local", runIdOverride: "preset_log_01");
            engine.TelemetryLogger = logger;

            logger.BeginRun(engine, "test-model", "Local", engine.GetDisasterSummary());

            string firstLine = File.ReadAllLines(logger.JsonlPath, Encoding.UTF8)[0];
            using var doc = JsonDocument.Parse(firstLine);
            Assert.Equal("run_start", doc.RootElement.GetProperty("event").GetString());
            Assert.Equal("AbyssTier4", doc.RootElement.GetProperty("intensityPreset").GetString());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
