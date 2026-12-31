using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Analytics;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 全谱系怪兽入侵专项单元测试：
/// 覆盖 5 大原型独立技能、东南海湾登岸、停机坪制空封锁、防空洞破土破坏、
/// HazardIntensityScale 连续减灾、提前撤离、动画模糊映射、roster 配置、
/// AutoDirector 165m-190m 镜头标尺、JSONL 埋点与 41 列 CSV 零改动及静态 Prompt 哈希锁。
/// </summary>
public sealed class KaijuInvasionTests
{
    private const string ExpectedStaticPromptSha256 =
        "FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699";

    private static SimulationEngine CreateEngineWithKaiju(int seed, bool dualMode = false, KaijuArchetypeId? forced = null)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, seed);
        var km = new KaijuInvasionModule(seed, dualMode: dualMode, forcedArchetype: forced);
        return new SimulationEngine(cfg, km);
    }

    [Fact]
    public void BreathTitan_SpawnsInSoutheastBay_ChargesAndIgnitesFire()
    {
        var engine = CreateEngineWithKaiju(101, forced: KaijuArchetypeId.BreathTitan);
        var km = engine.ActiveKaijuModule!;
        var rng = new Random(101);

        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var titan = km.Kaijus[0];

        Assert.True(titan.X > 0f && titan.Z > 0f, "核能巨蜥应自东南海湾出发");
        Assert.True(titan.IsInWater, "初始位置应处于东南深水区");
        Assert.Equal(50f, titan.Spec.TargetHeightMeters);

        // 推入陆地并清零冷却触发蓄力吐息
        titan.X = 20f;
        titan.Z = 20f;
        titan.IsInWater = false;
        titan.AbilityCooldownSec = 0f;
        km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.1f, simHour: 28.1f, rng);
        Assert.Equal(KaijuBehaviorState.Charging, titan.State);

        // 推进足够时长完成 1.0h 蓄力释放核能吐息并点燃沿线火场
        for (int i = 0; i < 180 && titan.State == KaijuBehaviorState.Charging; i++)
            km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.1f, simHour: 28.2f + i * 0.01f, rng);

        Assert.True(titan.BreathBeamActive, "蓄力满 1.0h 后应释放直线高热核能吐息");
        bool anyFire = false;
        for (int i = 0; i < engine.Grid.FireIntensity.Length; i++)
            if (engine.Grid.FireIntensity[i] > 0.3f) { anyFire = true; break; }
        Assert.True(anyFire, "核能吐息应真实点燃城市火场网格");
    }

    [Fact]
    public void ApexBrawler_LeapsOrThrowsBoulder_WithoutCrash()
    {
        var engine = CreateEngineWithKaiju(202, forced: KaijuArchetypeId.ApexBrawler);
        var km = engine.ActiveKaijuModule!;
        var rng = new Random(202);

        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var ape = km.Kaijus[0];
        Assert.True(ape.X < 0f && ape.Z < 0f, "泰坦巨猿应自西北岩山跃下");
        Assert.Equal(42f, ape.Spec.TargetHeightMeters);

        ape.AbilityCooldownSec = 0f;
        km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.1f, simHour: 28.1f, rng);

        bool triggeredLeapOrThrow = ape.IsLeaping
            || km.PendingEvents.Any(e => e.Kind == KaijuEventKind.Ability && e.Detail.Contains("巨石"))
            || engine.Grid.PendingVfxEvents.Any(v => v.Type == DisasterVfxType.MeteorImpact);
        Assert.True(triggeredLeapOrThrow, "泰坦巨猿技能冷却归零后应执行跨街跳跃或抛掷巨石");
    }

    [Fact]
    public void SkySovereign_BlockadesHelipadAirspace()
    {
        var engine = CreateEngineWithKaiju(303, forced: KaijuArchetypeId.SkySovereign);
        var km = engine.ActiveKaijuModule!;
        var rng = new Random(303);

        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var dragon = km.Kaijus[0];
        dragon.X = engine.Helipad.X + 10f;
        dragon.Z = engine.Helipad.Z - 8f;

        km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.2f, simHour: 28.1f, rng);

        Assert.True(dragon.IsBlockingHelipad);
        Assert.True(engine.IsHelipadAirspaceBlockaded(), "灾厄翼皇盘旋停机坪上空时应触发制空封锁");
        Assert.Equal(62f, dragon.Spec.WingspanMeters);
    }

    [Fact]
    public void SubterraneanWorm_BurrowsAndDamagesShelterIntegrity()
    {
        var engine = CreateEngineWithKaiju(404, forced: KaijuArchetypeId.SubterraneanWorm);
        var km = engine.ActiveKaijuModule!;
        var rng = new Random(404);

        var shelter = new BuiltShelter
        {
            Id = 0,
            Name = "北郊装甲掩体",
            X = 12f,
            Z = 18f,
            Capacity = 10,
            Integrity = 1.0f,
            Kind = ShelterKind.Bunker
        };
        engine.BuiltShelters.Add(shelter);
        km.BindWorldContext(engine.Layout, engine.Helipad, engine.BuiltShelters);

        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var worm = km.Kaijus[0];
        Assert.Equal(KaijuBehaviorState.Burrowing, worm.State);

        worm.X = shelter.X + 3f;
        worm.Z = shelter.Z + 3f;
        worm.TargetX = shelter.X;
        worm.TargetZ = shelter.Z;
        km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.1f, simHour: 28.2f, rng);

        Assert.Equal(KaijuBehaviorState.Surfacing, worm.State);
        Assert.True(shelter.Integrity < 0.8f, "地脉钻地兽破土应真实重创防空洞耐久度");
    }

    [Fact]
    public void BroodMatriarch_EmitsToxinsAndSpawnsCappedMinions()
    {
        var engine = CreateEngineWithKaiju(505, forced: KaijuArchetypeId.BroodMatriarch);
        var km = engine.ActiveKaijuModule!;
        var rng = new Random(505);

        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var brood = km.Kaijus[0];

        km.OnGridTick(engine.Grid, dtSec: 1.0f);
        int cell = engine.Grid.ToCellIndex(brood.X, brood.Z);
        Assert.True(engine.Grid.PathogenDensity[cell] > 0.05f, "母巢兽本体应持续扩散局部毒雾");

        // 连续触发 5 次孵化，总数严格封顶 <= MaxActiveMinions (10) 且高度 2.5m
        for (int i = 0; i < 5; i++)
        {
            brood.AbilityCooldownSec = 0f;
            km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 0.1f, simHour: 28.2f + i, rng);
        }

        Assert.InRange(km.Minions.Count, 1, KaijuInvasionModule.MaxActiveMinions);
        Assert.All(km.Minions, m => Assert.Equal(2.5f, m.ScaleHeightMeters));
    }

    [Fact]
    public void DualMode_AndMitigationScale_AndRetreatWorkProperly()
    {
        var engine = CreateEngineWithKaiju(606, dualMode: true);
        var km = engine.ActiveKaijuModule!;
        Assert.Equal(2, km.Kaijus.Count);
        Assert.NotEqual(km.Kaijus[0].ArchetypeId, km.Kaijus[1].ArchetypeId);

        km.HazardIntensityScale = 0.45f;
        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);

        // 在低 HazardIntensityScale 下技能冷却消耗速率应被等比放缓至 0.45x
        float initCd = km.Kaijus[0].AbilityCooldownSec;
        km.OnEntityTick(engine.Grid, engine.Agents, engine.Vehicles, dtSec: 1.0f, simHour: 28.1f, new Random(606));
        float cdDrop = initCd - km.Kaijus[0].AbilityCooldownSec;
        Assert.InRange(cdDrop, 0.40f, 0.50f);

        // 单行紧凑 AI 威胁感知不含任何系统提示污染
        string? brief = km.BuildCompactThreatBriefForAi(engine.Agents[0]);
        Assert.False(string.IsNullOrWhiteSpace(brief));
        Assert.DoesNotContain("\n", brief);

        // 满破提前撤离
        km.TriggerRetreat();
        Assert.All(km.Kaijus, k => Assert.True(k.IsRetreating));
        Assert.Empty(km.Minions);
        Assert.Contains(km.PendingEvents, e => e.Kind == KaijuEventKind.Retreat);
    }

    [Fact]
    public void AnimationMatcher_FuzzyMapsQuaterniusClipNames()
    {
        string[] clips = { "RESET", "Dragon_Flying", "Stand_Idle", "Giant_Bite", "Die_Fall" };
        Assert.Equal("Stand_Idle", KaijuAnimationMatcher.MatchClipName(clips, KaijuAnimSlot.Idle));
        Assert.Equal("Dragon_Flying", KaijuAnimationMatcher.MatchClipName(clips, KaijuAnimSlot.Move));
        Assert.Equal("Giant_Bite", KaijuAnimationMatcher.MatchClipName(clips, KaijuAnimSlot.Attack));
        Assert.Equal("Die_Fall", KaijuAnimationMatcher.MatchClipName(clips, KaijuAnimSlot.Death));
        Assert.Null(KaijuAnimationMatcher.MatchClipName(Array.Empty<string>(), KaijuAnimSlot.Idle));
    }

    [Fact]
    public void KaijuRosterJson_CoversAllFiveArchetypes()
    {
        string rosterPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Engine.Presentation", "Assets", "Models", "Kaiju", "kaiju_roster.json"));
        Assert.True(File.Exists(rosterPath), $"未找到 kaiju_roster.json: {rosterPath}");

        string json = File.ReadAllText(rosterPath);
        var cfg = JsonSerializer.Deserialize<KaijuRosterConfig>(json);
        Assert.NotNull(cfg);
        Assert.Equal(5, cfg!.Roster.Count);

        var expectedModels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BreathTitan"] = "Big/Dino.gltf",
            ["ApexBrawler"] = "Big/Yeti.gltf",
            ["SkySovereign"] = "Flying/Dragon_Evolved.gltf",
            ["SubterraneanWorm"] = "Flying/Squidle.gltf",
            ["BroodMatriarch"] = "Flying/Armabee_Evolved.gltf"
        };

        foreach (var (arch, model) in expectedModels)
        {
            var entry = cfg.Roster.FirstOrDefault(r => string.Equals(r.Archetype, arch, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(entry);
            Assert.Equal(model, entry!.ModelFile);
        }

        var brood = cfg.Roster.First(r => string.Equals(r.Archetype, "BroodMatriarch", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Flying/Armabee.gltf", brood.MinionModelFile);
    }

    [Fact]
    public void ModelPathResolver_PrioritizesBigAndFlyingOverBlob()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kaiju_paths_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "Big"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Flying"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Blob"));

            string bigYeti = Path.Combine(tempDir, "Big", "Yeti.gltf");
            string blobYeti = Path.Combine(tempDir, "Blob", "Yeti.gltf");
            string flyingDragon = Path.Combine(tempDir, "Flying", "Dragon_Evolved.gltf");
            File.WriteAllText(bigYeti, "{}");
            File.WriteAllText(blobYeti, "{}");
            File.WriteAllText(flyingDragon, "{}");

            // 同名 Yeti 同时存在于 Big/ 与 Blob/ 时，只传文件名必须严格优先选中 Big/Yeti.gltf
            Assert.Equal(bigYeti, KaijuModelPathResolver.ResolveFirstExistingFile(tempDir, "Yeti.gltf"));
            Assert.Equal(bigYeti, KaijuModelPathResolver.ResolveFirstExistingFile(tempDir, "Yeti.glb"));
            Assert.Equal(flyingDragon, KaijuModelPathResolver.ResolveFirstExistingFile(tempDir, "Dragon_Evolved.gltf"));

            // 显式指定子目录与反斜杠路径归一化
            Assert.Equal(blobYeti, KaijuModelPathResolver.ResolveFirstExistingFile(tempDir, @"Blob\Yeti.gltf"));

            // 拒绝目录穿越段
            Assert.Equal("Big/Dino.gltf", KaijuModelPathResolver.NormalizeRelativePath(@"..\..\Big\Dino.gltf"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AutoDirector_Uses165To190MeterFramingForKaijuEvents()
    {
        var director = new AutoDirector();
        var evt = new BroadcastEvent(
            BroadcastEventTier.S_Cataclysm,
            98,
            "kaiju_spawn",
            "深海核能巨蜥破水登岸",
            -1,
            120f,
            110f,
            ForceCameraCut: true,
            0f);

        bool cut = director.TriggerPriorityEventShot(evt);
        Assert.True(cut);
        Assert.NotNull(director.CurrentShot);
        Assert.Equal(DirectorShotKind.KaijuFocus, director.CurrentShot!.Kind);
        Assert.InRange(director.CurrentShot.ZoomDistanceMeters, 165f, 190f);
        Assert.InRange(MiniatureBattlefieldConfig.KaijuZoomMinMeters, 165f, 190f);
        Assert.InRange(MiniatureBattlefieldConfig.KaijuZoomMaxMeters, 165f, 190f);
    }

    [Fact]
    public void TelemetryLogger_LogsKaijuMilestones_AndPreserves41ColumnCsv()
    {
        Assert.Equal(41, RunTelemetryLogger.SummaryCsvHeaders.Length);

        string tempDir = Path.Combine(Path.GetTempPath(), $"kaiju_telemetry_{Guid.NewGuid():N}");
        try
        {
            var logger = new RunTelemetryLogger(tempDir, "test-model", "Mock");
            var engine = CreateEngineWithKaiju(707, forced: KaijuArchetypeId.BreathTitan);
            logger.BeginRun(engine, "test-model", "Mock", "怪兽入侵·深海核能巨蜥");
            engine.AdvancePreDisasterThoughtClock();
            logger.LogKaijuSpawn(0.2f, 27.8f, 0, "深海核能巨蜥", 180f, 180f, 50f);
            logger.LogKaijuAbility(0.5f, 27.5f, 0, "深海核能巨蜥", "释放直线核能吐息", 60f, 40f);
            logger.LogKaijuRetreat(1.0f, 27.0f, 0, "深海核能巨蜥", "满破撤退");
            logger.FinalizeRun(engine, manualAbort: true, "怪兽入侵·深海核能巨蜥");

            string[] jsonlFiles = Directory.GetFiles(tempDir, "run_*.jsonl");
            Assert.Single(jsonlFiles);
            string jsonl = File.ReadAllText(jsonlFiles[0]);
            Assert.Contains("\"event\":\"kaiju_spawn\"", jsonl);
            Assert.Contains("\"event\":\"kaiju_ability\"", jsonl);
            Assert.Contains("\"event\":\"kaiju_retreat\"", jsonl);

            string csvPath = Path.Combine(tempDir, RunTelemetryLogger.SummaryCsvFileName);
            Assert.True(File.Exists(csvPath));
            string firstLine = File.ReadLines(csvPath).First();
            Assert.Equal(41, firstLine.Split(',').Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CrisisFallback_BuildsDedicatedSixStepKaijuPlan_NeverFireGasTemplate()
    {
        var engine = CreateEngineWithKaiju(808, forced: KaijuArchetypeId.BreathTitan);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback("怪兽入侵·深海核能巨蜥", engine.Agents, 808);
        var spec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier3_CityExtinction);
        plan.EnsureSpecCompliance(spec, engine.Agents, 808);

        Assert.Equal(6, plan.Steps.Count);
        string combined = string.Join(" | ", plan.Steps.Select(s => $"{s.GoalTitle}:{s.SecretMethodSummary}"));
        Assert.Contains("声呐", combined);
        Assert.Contains("弱点", combined);
        Assert.Contains("疏散", combined);
        Assert.Contains("次声波", combined);
        Assert.Contains("前沿", combined);
        Assert.Contains("全功率", combined);
        Assert.DoesNotContain("燃气", combined);
        Assert.DoesNotContain("阻燃", combined);
        Assert.DoesNotContain("防火隔离", combined);
    }

    [Fact]
    public void PrecursorShadow_ActivatesAtTMinus12Hours_WithoutHarmingAgentsOrRoads()
    {
        var engine = CreateEngineWithKaiju(909, forced: KaijuArchetypeId.BreathTitan);
        var km = engine.ActiveKaijuModule!;
        int aliveBefore = engine.AliveCount;
        float minIntegrityBefore = engine.Roads.Edges.Min(e => e.Integrity);

        km.OnPrecursorTick(engine.Grid, engine.Agents, remainingHours: 14.0f, simHour: 14.0f);
        Assert.False(km.HasVisiblePrecursorShadows, "T-14h 不应提前显现外围阴影前兆");

        km.OnPrecursorTick(engine.Grid, engine.Agents, remainingHours: 11.5f, simHour: 16.5f);
        Assert.True(km.HasVisiblePrecursorShadows, "T-12h 内应开启阴影前兆游弋");
        Assert.True(km.Kaijus[0].IsPrecursorShadow);
        Assert.Contains("海湾巨影", km.Kaijus[0].ActiveWarningText);
        Assert.Equal(aliveBefore, engine.AliveCount);
        Assert.Equal(minIntegrityBefore, engine.Roads.Edges.Min(e => e.Integrity));
    }

    [Fact]
    public void Tier4Reinforcement_SpawnsComplementaryPartnerOnlyBelow50Percent()
    {
        var engLow = CreateEngineWithKaiju(1010, dualMode: false);
        var kmLow = engLow.ActiveKaijuModule!;
        Assert.Single(kmLow.Kaijus);
        bool spawnedLow = kmLow.TrySpawnComplementaryReinforcement(preDisasterProgress01: 0.25f, engLow.Layout.HalfSize, simHour: 28f);
        Assert.True(spawnedLow);
        Assert.Equal(2, kmLow.Kaijus.Count);
        Assert.NotEqual(kmLow.Kaijus[0].ArchetypeId, kmLow.Kaijus[1].ArchetypeId);

        var engHigh = CreateEngineWithKaiju(1011, dualMode: false);
        var kmHigh = engHigh.ActiveKaijuModule!;
        bool spawnedHigh = kmHigh.TrySpawnComplementaryReinforcement(preDisasterProgress01: 0.65f, engHigh.Layout.HalfSize, simHour: 28f);
        Assert.False(spawnedHigh);
        Assert.Single(kmHigh.Kaijus);

        // 显式互补海空夹击（巨蜥+翼皇）
        var duo = new KaijuInvasionModule(1012, dualMode: true, KaijuArchetypeId.BreathTitan, KaijuArchetypeId.SkySovereign);
        Assert.Equal(2, duo.Kaijus.Count);
        Assert.Equal(KaijuArchetypeId.BreathTitan, duo.Kaijus[0].ArchetypeId);
        Assert.Equal(KaijuArchetypeId.SkySovereign, duo.Kaijus[1].ArchetypeId);
    }

    [Fact]
    public void RandomDisasterFactory_AssignsAbout35PercentWeightToKaiju()
    {
        int kaijuHits = 0;
        const int total = 400;
        for (int s = 1; s <= total; s++)
        {
            var mods = RandomDisasterFactory.CreateRandomDisasterSet(s * 17, DisasterIntensityPreset.HighRiskApocalypse, includeClassicDisasters: true);
            if (mods.Any(m => m is KaijuInvasionModule))
                kaijuHits++;
        }
        double ratio = kaijuHits / (double)total;
        Assert.InRange(ratio, 0.25, 0.45);
    }

    [Fact]
    public void LivePkEngine_MapsHighTierClashToJammerAndPheromoneInKaijuRun()
    {
        var engine = CreateEngineWithKaiju(1212, forced: KaijuArchetypeId.BreathTitan);
        var km = engine.ActiveKaijuModule!;
        km.OnIgnite(engine.Grid, engine.Agents, simHour: 28f);
        var titan = km.Kaijus[0];
        titan.State = KaijuBehaviorState.Charging;
        titan.ChargeProgress = 0.65f;
        titan.AbilityCooldownSec = 9.0f;

        var pk = new LivePkEngine { EnableL1EnvironmentalEvents = true };
        // 1) 红方高额发起生物信息素狂化 12s 对冲
        var redRes = pk.SubmitGift(engine, "v_red", "红方观众", LiveSide.Red, LiveGiftTier.High);
        Assert.True(redRes.Accepted);
        Assert.Equal("kaiju_pheromone_frenzy_lock", redRes.Code);

        // 2) 蓝方中额即时发射高频干扰弹拦截 -> 打断蓄力并压制移速
        var blueInt = pk.SubmitGift(engine, "v_blue", "蓝方观众", LiveSide.Blue, LiveGiftTier.Medium);
        Assert.True(blueInt.Accepted);
        Assert.Equal("intercept_kaiju_jammer", blueInt.Code);
        Assert.Equal(0f, titan.ChargeProgress);
        Assert.True(titan.SuppressRemainingSec > 10f);
        Assert.True(engine.AliveCount > 0, "严守零秒杀护栏");

        // 3) 再次触发红方狂化（先推进足够 CD），无人拦截到期结算清零冷却
        var pk2 = new LivePkEngine { EnableL1EnvironmentalEvents = true };
        var redRes2 = pk2.SubmitGift(engine, "v_red2", "红方二号", LiveSide.Red, LiveGiftTier.High);
        Assert.True(redRes2.Accepted);
        var settled = pk2.Tick(engine, 13.0f);
        Assert.Contains(settled, e => e.Code == "kaiju_frenzy_hit");
        Assert.Equal(0f, titan.AbilityCooldownSec);
    }

    [Fact]
    public void DisasterCategoryPreset_StrictlyIsolatesNaturalKaijuOtherAndMixed()
    {
        Assert.Equal(DisasterCategoryPreset.Natural, RandomDisasterFactory.ParseCategoryFromEnv("natural"));
        Assert.Equal(DisasterCategoryPreset.Natural, RandomDisasterFactory.ParseCategoryFromEnv("自然灾害"));
        Assert.Equal(DisasterCategoryPreset.Kaiju, RandomDisasterFactory.ParseCategoryFromEnv("kaiju"));
        Assert.Equal(DisasterCategoryPreset.Kaiju, RandomDisasterFactory.ParseCategoryFromEnv("怪兽灾害"));
        Assert.Equal(DisasterCategoryPreset.Other, RandomDisasterFactory.ParseCategoryFromEnv("other"));
        Assert.Equal(DisasterCategoryPreset.Other, RandomDisasterFactory.ParseCategoryFromEnv("其他灾害"));
        Assert.Equal(DisasterCategoryPreset.Mixed, RandomDisasterFactory.ParseCategoryFromEnv("mixed"));
        Assert.Equal(DisasterCategoryPreset.Mixed, RandomDisasterFactory.ParseCategoryFromEnv(""));

        for (int s = 1; s <= 100; s++)
        {
            var nat = RandomDisasterFactory.CreateRandomDisasterSetByCategory(s * 13, DisasterIntensityPreset.HighRiskApocalypse, DisasterCategoryPreset.Natural);
            Assert.NotEmpty(nat);
            Assert.DoesNotContain(nat, m => m is KaijuInvasionModule or ZombieDisasterModule or AlienInvasionModule or WarBombingModule or PlagueDisasterModule);
            foreach (var m in nat)
                if (m is ProceduralDisasterModule pm)
                    Assert.True(RandomDisasterFactory.IsPrototypeInCategory(pm.Profile.Name, DisasterCategoryPreset.Natural), $"自然灾害池误混入: {pm.Profile.Name}");

            var kaiju = RandomDisasterFactory.CreateRandomDisasterSetByCategory(s * 13, DisasterIntensityPreset.HighRiskApocalypse, DisasterCategoryPreset.Kaiju);
            Assert.Single(kaiju);
            Assert.IsType<KaijuInvasionModule>(kaiju[0]);

            var other = RandomDisasterFactory.CreateRandomDisasterSetByCategory(s * 13, DisasterIntensityPreset.HighRiskApocalypse, DisasterCategoryPreset.Other);
            Assert.NotEmpty(other);
            Assert.DoesNotContain(other, m => m is KaijuInvasionModule or FireDisasterModule);
            foreach (var m in other)
                if (m is ProceduralDisasterModule pm)
                    Assert.True(RandomDisasterFactory.IsPrototypeInCategory(pm.Profile.Name, DisasterCategoryPreset.Other), $"其他灾害池误混入: {pm.Profile.Name}");
        }

        int mixedKaiju = 0;
        int mixedNonKaiju = 0;
        for (int s = 1; s <= 100; s++)
        {
            var mix = RandomDisasterFactory.CreateRandomDisasterSetByCategory(s * 19, DisasterIntensityPreset.HighRiskApocalypse, DisasterCategoryPreset.Mixed);
            if (mix.Any(m => m is KaijuInvasionModule)) mixedKaiju++;
            else mixedNonKaiju++;
        }
        Assert.True(mixedKaiju > 0 && mixedNonKaiju > 0, "混合随机池应同时包含怪兽与非怪兽灾害");
    }

    [Fact]
    public void IntensityAndSpecificDisasterTypeKeys_ResolveAccurately()
    {
        Assert.Equal(DisasterIntensityPreset.HighRiskApocalypse, RandomDisasterFactory.ParseIntensityFromEnv("high"));
        Assert.Equal(DisasterIntensityPreset.AbyssTier4, RandomDisasterFactory.ParseIntensityFromEnv("abyss"));
        Assert.Equal(DisasterIntensityPreset.StandardEvolution, RandomDisasterFactory.ParseIntensityFromEnv("standard"));
        Assert.Equal(DisasterIntensityPreset.FullRandom, RandomDisasterFactory.ParseIntensityFromEnv("full"));

        Assert.True(RandomDisasterFactory.TryCreateBySpecificTypeKey("kaiju_duo", 77, DisasterIntensityPreset.AbyssTier4, out var duo));
        Assert.Single(duo);
        Assert.Equal(2, ((KaijuInvasionModule)duo[0]).Kaijus.Count);

        Assert.True(RandomDisasterFactory.TryCreateBySpecificTypeKey("kaiju_titan", 78, DisasterIntensityPreset.HighRiskApocalypse, out var titan));
        Assert.Equal(KaijuArchetypeId.BreathTitan, ((KaijuInvasionModule)titan[0]).Kaijus[0].ArchetypeId);

        Assert.True(RandomDisasterFactory.TryCreateBySpecificTypeKey("tsunami", 79, DisasterIntensityPreset.HighRiskApocalypse, out var ts));
        Assert.Contains("海啸", ts[0].Name);

        Assert.True(RandomDisasterFactory.TryCreateBySpecificTypeKey("nuke", 80, DisasterIntensityPreset.AbyssTier4, out var nuke));
        Assert.Contains("核弹", nuke[0].Name);

        Assert.True(RandomDisasterFactory.TryCreateBySpecificTypeKey("blizzard", 81, DisasterIntensityPreset.StandardEvolution, out var snow));
        Assert.Contains("暴风雪", snow[0].Name);

        Assert.False(RandomDisasterFactory.TryCreateBySpecificTypeKey("", 82, DisasterIntensityPreset.HighRiskApocalypse, out _));
    }

    [Fact]
    public void IsPlausibleCrisisAttempt_AcceptsKaijuContainmentActions()
    {
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("布设声呐阵列定位巨兽地脉"));
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("研制次声波驱离发射器"));
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("在海岸前沿完成供能并网"));
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("协同防线疏散外围民众"));
        // 兜底放行：不含旧灾种关键词但字数 >= 6 且非纯求生空话，绝不误吞
        Assert.True(CrisisSolutionPlan.IsPlausibleCrisisAttempt("调校南门接收端测量震颤波形"));
        Assert.False(CrisisSolutionPlan.IsPlausibleCrisisAttempt("去超市囤粮抢食物"));
    }

    [Fact]
    public void QualityCrisisRelay_ScalesTo25And30Percent_WhileEmptyShoutStaysZero()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(24, 1515);
        var km = new KaijuInvasionModule(1515, dualMode: false, KaijuArchetypeId.BreathTitan);
        var engine = new SimulationEngine(cfg, km);
        var plan = CrisisSolutionPlan.CreateRandomizedFallback(km.Name, engine.Agents, 1515);
        engine.InstallCrisisPlan(plan);
        // 准备足够的公开线索避免触发前置线索门槛拦截
        for (int i = 0; i < 6; i++)
            plan.TryAddPublicClue($"怪兽异常声呐实测样本#{i + 1}");

        var specialist = engine.Agents.First(a => CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));
        var partner = engine.Agents.First(a => a.Id != specialist.Id);
        partner.X = specialist.X + 4f;
        partner.Z = specialist.Z + 4f;

        // 1) 空喊口号（delta=0, Advanced=false）仍为 0
        var emptyEval = new CrisisEvaluationResult(false, false, 0, "空喊口号没有具体方案", null, 1);
        engine.ApplyCrisisAttemptEvaluation(specialist, "加油大家快想办法", emptyEval);
        Assert.Equal(0, plan.Steps[0].ProgressPercent);

        // 2) 关键专业 + 28m 同伴现场协同（无实体工具）-> 高质量推进提升至 25%
        var goodEval = new CrisisEvaluationResult(true, false, 18, "现场定位参数已初步核实", null, 1);
        engine.ApplyCrisisAttemptEvaluation(specialist, "协同南门测量低频声呐震波", goodEval);
        Assert.Equal(25, plan.Steps[0].ProgressPercent);

        // 3) 换人接力 + 关键专业 + 28m 同伴 + 实体装备 -> 最高提质至 30%
        var specialist2 = engine.Agents.FirstOrDefault(a => a.Id != specialist.Id && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation)) ?? partner;
        specialist2.X = partner.X + 3f;
        specialist2.Z = partner.Z + 3f;
        specialist2.EquippedTool = new Core.Simulation.Agents.CraftedTool
        {
            Name = "便携声呐仪",
            Description = "现场测震",
            Durability = 1.0f,
            MedicalProtection = 0.5f
        };
        engine.ApplyCrisisAttemptEvaluation(specialist2, "启用便携声呐仪复测共振频段", goodEval);
        int expectedAfter = 25 + (CrisisSolutionPlan.IsSpecialistOccupation(specialist2.Occupation) ? 30 : 25);
        Assert.Equal(expectedAfter, plan.Steps[0].ProgressPercent);
    }

    [Fact]
    public void LayeredCrisisActionHint_ExpandsDynamicallyAtEscalationTriggers()
    {
        var engine = CreateEngineWithKaiju(1616, forced: KaijuArchetypeId.BreathTitan);
        var highAltruist = new Core.Simulation.Agents.NPCAgent { Id = 100, Name = "高利他", Occupation = "外卖骑手", Traits = new Core.Simulation.Agents.AgentTraits { Altruism = 0.72f } };
        var swingMid = new Core.Simulation.Agents.NPCAgent { Id = 101, Name = "中间派", Occupation = "外卖骑手", Traits = new Core.Simulation.Agents.AgentTraits { Altruism = 0.48f } };
        var kolFollower = new Core.Simulation.Agents.NPCAgent { Id = 102, Name = "队员", Occupation = "外卖骑手", Traits = new Core.Simulation.Agents.AgentTraits { Altruism = 0.30f }, FollowingKolId = 1 };
        var selfishLoner = new Core.Simulation.Agents.NPCAgent { Id = 103, Name = "独行侠", Occupation = "外卖骑手", Traits = new Core.Simulation.Agents.AgentTraits { Altruism = 0.22f } };

        // 开局 T=25h、无 KOL、0 步完成：仅高利他/专业/持>=2线索者收到提示
        Assert.True(DualTrackLLMClient.ShouldReceiveCrisisActionHint(highAltruist, false, 25f, false, 0));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(swingMid, false, 25f, false, 0));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(kolFollower, false, 25f, false, 0));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(selfishLoner, false, 25f, false, 0));

        // 触发条件 1：T <= 14h 外围前兆 -> 中等利他中间派转化，低利他独行侠仍保持自由
        Assert.True(DualTrackLLMClient.ShouldReceiveCrisisActionHint(swingMid, false, 13.5f, false, 0));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(selfishLoner, false, 13.5f, false, 0));

        // 触发条件 2：全城出现正式 KOL -> KOL 追随者与中间派转化，独行侠仍不催促
        Assert.True(DualTrackLLMClient.ShouldReceiveCrisisActionHint(kolFollower, false, 25f, true, 0));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(selfishLoner, false, 25f, true, 0));

        // 触发条件 3：已攻克 >= 2 步
        Assert.True(DualTrackLLMClient.ShouldReceiveCrisisActionHint(swingMid, false, 25f, false, 2));
        Assert.False(DualTrackLLMClient.ShouldReceiveCrisisActionHint(selfishLoner, false, 25f, false, 2));
    }

    [Fact]
    public void TelemetryLogger_TracksNonEmptyCrisisActionsAndSkipReasons()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"crisis_diag_{Guid.NewGuid():N}");
        try
        {
            var logger = new RunTelemetryLogger(tempDir, "test-model", "Mock");
            var engine = CreateEngineWithKaiju(1717, forced: KaijuArchetypeId.BreathTitan);
            logger.BeginRun(engine, "test-model", "Mock", "怪兽入侵·深海核能巨蜥");
            engine.AdvancePreDisasterThoughtClock();
            logger.LogLlmDone(0.2f, 27.8f, new LlmCallTelemetry(0, "测试员", 0.5, 1.0, 1.5, false, false, true, false, HasCrisisAction: true, CrisisSkipReason: "pre_eval_suppressed"), 0.2f, 0.01f);
            logger.LogLlmDone(0.4f, 27.6f, new LlmCallTelemetry(1, "专家", 0.5, 1.0, 1.5, false, false, true, false, HasCrisisAction: true, CrisisSkipReason: null), 0.2f, 0.02f);
            logger.FinalizeRun(engine, manualAbort: true, "怪兽入侵·深海核能巨蜥");

            string jsonl = File.ReadAllText(Directory.GetFiles(tempDir, "run_*.jsonl").Single());
            Assert.Contains("\"hasCrisisAction\":true", jsonl);
            Assert.Contains("\"crisisSkipReason\":\"pre_eval_suppressed\"", jsonl);
            Assert.Contains("\"nonEmptyCrisisActionCount\":2", jsonl);
            Assert.Contains("\"pre_eval_suppressed\":1", jsonl);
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
        string actualHash = Convert.ToHexString(SHA256.HashData(utf8));
        Assert.Equal(ExpectedStaticPromptSha256, actualHash);
    }
}
