using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class DynamicRandomDisasterTests
{
    private sealed class MockOriginalDisasterHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string replyContent = Calls == 1
                ? "{\"disasters\":[{\"name\":\"深空硅基微尘风暴\",\"desc\":\"高导电硅尘游走瘫痪车辆并引发肺部灼伤\",\"deathCause\":\"硅基微尘窒息\",\"precursor\":\"大气检测仪出现异常硅酸盐悬浮峰值\",\"pattern\":\"moving_eye\",\"coverage\":0.62,\"fire\":0.15,\"toxic\":0.88,\"kinetic\":0.45,\"thermal\":0.25,\"emp\":0.80,\"spoil\":0.40,\"mutate\":0.20,\"rgb\":[0.72,0.52,0.96],\"vfx\":\"lightning\"},{\"name\":\"极地液氨寒流\",\"desc\":\"贴地低温毒雾由北向南倒灌导致快速失温\",\"deathCause\":\"液氨寒流冻毙\",\"precursor\":\"北山测站录得零下四十度突降\",\"pattern\":\"sweeping\",\"coverage\":0.70,\"fire\":0.0,\"toxic\":0.75,\"kinetic\":0.15,\"thermal\":0.92,\"emp\":0.30,\"spoil\":0.50,\"mutate\":0.0,\"rgb\":[0.58,0.90,1.0],\"vfx\":\"plume\"}]}"
                : "{\"title\":\"硅尘电离层共振源头\",\"secretRootCause\":\"高压变电站与气象塔异常共振吸引尘云\",\"steps\":[{\"stepIndex\":1,\"goalTitle\":\"检测尘埃成分\",\"secretMethod\":\"医生与工程师化验样本\",\"suggestedJobs\":\"医生/工程师\",\"venue\":\"hospital\",\"needCollab\":true,\"needTool\":false,\"needDiplomacy\":false,\"unlockClue\":\"样本对高频逆波敏感\"},{\"stepIndex\":2,\"goalTitle\":\"搭建消尘发射塔\",\"secretMethod\":\"工程师制作逆相干扰器\",\"suggestedJobs\":\"工程师\",\"venue\":\"library\",\"needCollab\":false,\"needTool\":true,\"needDiplomacy\":false,\"unlockClue\":\"需要全城同意断电重启\"},{\"stepIndex\":3,\"goalTitle\":\"全城联合驱散\",\"secretMethod\":\"协调全城统一启动驱散\",\"suggestedJobs\":\"社区领袖\",\"venue\":\"center\",\"needCollab\":true,\"needTool\":false,\"needDiplomacy\":true,\"unlockClue\":\"风暴消散\"}],\"initialClues\":[{\"jobKeyword\":\"医\",\"clue\":\"急诊科收到吸入金属光泽粉尘患者\"}]}";

            string resp = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = replyContent } } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void ProceduralDisasterModule_AllSevenCoveragePatterns_ExecuteCleanlyAndWriteHazardField()
    {
        foreach (DisasterCoveragePattern pattern in Enum.GetValues<DisasterCoveragePattern>())
        {
            var profile = new DynamicDisasterProfile
            {
                Name = $"测试灾变_{pattern}",
                Description = "测试全空间覆盖形态物理模拟",
                DeathCauseLabel = $"{pattern}致死",
                CoveragePattern = pattern,
                CoverageRatio = 0.68f,
                FireHeat = 0.20f,
                ToxicBio = 0.78f,
                KineticShock = 0.65f,
                ThermalExtreme = 0.70f,
                EmpDisrupt = 0.60f,
                SupplySpoilage = 0.50f,
                ColorR = 0.55f,
                ColorG = 0.85f,
                ColorB = 0.98f,
                StrikeVfxStyle = pattern == DisasterCoveragePattern.ScatteredStrikes ? "meteor" : "shock"
            };

            var mod = new ProceduralDisasterModule(profile, seed: 100 + (int)pattern);
            var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 200 + (int)pattern, maxKols: 3);
            var engine = new SimulationEngine(cfg, mod);

            // 直接推进跨过倒计时并进入灾后运行数秒，确保每种覆盖形态都稳定点火并填充 AnomalyHazard
            for (int step = 0; step < 30; step++)
                engine.Step(0.5f, simHoursPerSec: 2.5f);

            Assert.True(mod.IsActive);
            Assert.Contains(engine.Grid.AnomalyHazard, h => h > 0.15f);
            Assert.NotEmpty(mod.CoverageSummary);
        }
    }

    [Fact]
    public void RandomDisasterFactory_ProducesDiverseDisastersCoveragePatternsAndCompounds()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var patterns = new HashSet<DisasterCoveragePattern>();
        int compoundCount = 0;

        for (int seed = 1000; seed < 1040; seed++)
        {
            var set = RandomDisasterFactory.CreateRandomDisasterSet(seed, includeClassicDisasters: true, compoundProbability: 0.35f);
            Assert.InRange(set.Length, 1, 2);
            if (set.Length == 2) compoundCount++;

            foreach (var d in set)
            {
                names.Add(d.Name);
                if (d is ProceduralDisasterModule pm)
                    patterns.Add(pm.Profile.CoveragePattern);
            }
        }

        // 40 局应产生远超 5 种的多样灾难名、多种覆盖形态以及合理的复合局比例
        Assert.True(names.Count >= 10, $"预期至少 10 种不同灾难，实际仅 {names.Count} 种");
        Assert.True(patterns.Count >= 5, $"预期至少 5 种覆盖形态，实际仅 {patterns.Count} 种");
        Assert.True(compoundCount >= 5, $"预期存在多局双灾难复合，实际 {compoundCount} 局");
    }

    [Fact]
    public void ProceduralDisasterModule_RecordsPreciseCustomDeathCause_AndSupportsToolProtection()
    {
        var profile = new DynamicDisasterProfile
        {
            Name = "极寒白化暴风雪",
            Description = "全城零下六十度暴风雪",
            DeathCauseLabel = "极寒暴风雪冻毙",
            CoveragePattern = DisasterCoveragePattern.CitywideBlanket,
            CoverageRatio = 1.0f,
            ThermalExtreme = 0.98f,
            ToxicBio = 0.80f,
            SupplySpoilage = 0.60f,
            ColorR = 0.62f,
            ColorG = 0.88f,
            ColorB = 1.0f
        };

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 444, maxKols: 3);
        var engine = new SimulationEngine(cfg, new ProceduralDisasterModule(profile, 444));

        // 0 号赤手空拳且低血，1 号有高防毒+防爆隔热装备且固守掩体
        engine.Agents[0].Health = 0.12f;
        engine.Agents[0].CurrentAction = ActionType.LiveNormally;
        engine.Agents[1].Health = 1.0f;
        engine.Agents[1].CurrentAction = ActionType.FortifyShelter;
        engine.Agents[1].EquippedTool = new CraftedTool
        {
            Name = "电热防寒防毒服",
            MedicalProtection = 0.90f,
            BlastShielding = 0.85f
        };

        // 先推进 28 步越过 28h 倒计时引爆暴风雪，再持续暴露在灾后暴风雪中 25 秒验证精准冻毙与防寒服护体效果
        for (int s = 0; s < 28; s++)
            engine.Step(0.5f, simHoursPerSec: 2.05f);
        engine.Agents[0].Health = 0.25f;
        engine.Agents[0].VehicleId = null;
        for (int s = 0; s < 50; s++)
            engine.Step(0.5f, simHoursPerSec: 0.1f);

        Assert.False(engine.Agents[0].IsAlive);
        Assert.Equal(DeathCause.DynamicAnomaly, engine.Agents[0].CauseOfDeath);
        Assert.Equal("极寒暴风雪冻毙", engine.Agents[0].CustomDeathCauseLabel);
        Assert.True(engine.Agents[1].Health > 0.35f);

        var report = engine.GenerateReport();
        Assert.True(report.DynamicDeathsByLabel.TryGetValue("极寒暴风雪冻毙", out int count) && count >= 1);
        Assert.Contains(engine.RecentWorldEvents, e => e.Kind == WorldFeedKind.Death && e.Text.Contains("极寒暴风雪冻毙"));
    }

    [Fact]
    public async Task LLMScheduler_GeneratesOriginalCompoundDisastersFromLlm_AndHotInstallsIntoEngine()
    {
        var handler = new MockOriginalDisasterHandler();
        using var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock-35b", Timeout = TimeSpan.FromSeconds(5) },
            messageHandler: handler);

        using var scheduler = new LLMScheduler(client)
        {
            Mode = LLMRunMode.LocalOllama,
            AutoGenerateDynamicDisaster = true,
            AutoGenerateCrisisPlan = true
        };

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 555, maxKols: 4);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        scheduler.ResetForNewSimulation(engine);

        string installedTitle = string.Empty;
        scheduler.OnDynamicDisasterInstalled += (title, _) => installedTitle = title;

        // 驱动调度器等待异步原创灾难与危机方案落盘
        for (int i = 0; i < 40; i++)
        {
            scheduler.Tick(engine, engine.GetDisasterSummary(), 0.05f);
            if (!string.IsNullOrEmpty(installedTitle) && engine.CrisisPlan != null) break;
            await Task.Delay(25);
        }

        Assert.Contains("深空硅基微尘风暴", installedTitle);
        Assert.Contains("极地液氨寒流", installedTitle);
        Assert.Equal(2, engine.Disasters.Count);
        Assert.NotNull(engine.CrisisPlan);
        Assert.Equal("硅尘电离层共振源头", engine.CrisisPlan!.Title);
    }

    [Fact]
    public void ParseDynamicDisastersJson_ClampsOutOfRangeValuesAndNormalizesRgb255()
    {
        string raw = "{\"name\":\"超维重力潮汐\",\"desc\":\"高空抛物并压塌路网\",\"deathCause\":\"重力潮汐压碎\",\"pattern\":\"safe_ambush\",\"coverage\":180,\"fire\":0,\"toxic\":0,\"kinetic\":0,\"thermal\":0,\"rgb\":[255,128,64],\"vfx\":\"unknown\"}";
        var list = DualTrackLLMClient.ParseDynamicDisastersJson(raw);

        Assert.NotNull(list);
        Assert.Single(list!);
        var p = list[0];
        Assert.Equal(DisasterCoveragePattern.SafeZoneAmbush, p.CoveragePattern);
        Assert.Equal(1.0f, p.CoverageRatio, precision: 2); // 180% -> 自动归一化并钳位至 1.0
        Assert.True(p.ToxicBio >= 0.35f);                  // 全 0 权重自动注入保底致伤通道
        Assert.InRange(p.ColorR, 0.99f, 1.0f);             // 255 -> 1.0
        Assert.InRange(p.ColorG, 0.48f, 0.52f);            // 128 -> 0.50
        Assert.True(p.GeneratedByLlm);
    }
}
