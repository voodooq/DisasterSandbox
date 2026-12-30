using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 第二期「暗流」隐藏破坏者（内奸）模式全套回归单元测试：
/// 覆盖：
/// 1) 三档模式默认关闭/随机1~2/固定2开局抽取；
/// 2) 严格身份隔离（普通市民请求体绝对不含 secretAgenda，幻觉填 sabotageAction 静默忽略；静态 system Prompt 零击穿 KV Cache）；
/// 3) 5 种物理破坏前置条件、>= 2.0h 冷却、进行中步骤倒退绝不回滚已完成 100% 步骤、部署延后与假线索上限/自动证伪；
/// 4) 无人区暗中破坏 vs 22m 内目击破绽，以及防 35B 笨蛋内奸当众口误自爆检测；
/// 5) 正式 KOL 2 票 + 同伴 1 票凑满 3 票公决驱逐、防 KOL 一票乱政、物理清出防空洞与停机坪机舱、没收工具与误冤枉好人记账；
/// 6) ParanoidDenier 偏执否认派灾爆目睹实灾后认知崩塌停止破坏；
/// 7) LLM 流式解析 sabotageAction / accuseNpcId 与黑匣子日志 CSV/JSONL 全链路验收。
/// </summary>
public sealed class SaboteurModeTests : IDisposable
{
    private readonly string _tempDir;

    public SaboteurModeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ds_saboteur_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理异常
        }
    }

    private static SimulationEngine CreateSaboteurEngine(SaboteurMode mode, int seed = 777, int pop = 24)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5, DisasterIntensityPreset.HighRiskApocalypse, mode);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        engine.UseThoughtQuotaClock = true;
        return engine;
    }

    [Fact]
    public void SeedHiddenSaboteurs_RespectsAllModes_AndDefaultsOff()
    {
        var defaultCfg = WorldScaleConfig.CreatePureAiTown(24, seed: 100);
        Assert.Equal(SaboteurMode.Off, defaultCfg.SaboteurMode);

        var offEngine = new SimulationEngine(defaultCfg, new FireDisasterModule());
        Assert.Equal(0, offEngine.Agents.Count(a => a.IsSaboteur));

        for (int seed = 10; seed < 25; seed++)
        {
            var randEngine = CreateSaboteurEngine(SaboteurMode.RandomOneToTwo, seed);
            int cnt = randEngine.Agents.Count(a => a.IsSaboteur);
            Assert.InRange(cnt, 1, 2);
        }

        var fixedEngine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 555);
        var saboteurs = fixedEngine.Agents.Where(a => a.IsSaboteur).ToList();
        Assert.Equal(2, saboteurs.Count);
        Assert.All(saboteurs, s => Assert.NotEqual(SaboteurMotive.None, s.HiddenMotive));
    }

    [Fact]
    public async Task IdentityIsolation_OrdinaryCitizenNeverSeesSecretAgenda_AndHallucinatedSabotageIsIgnored()
    {
        var engine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 808);
        var saboteur = engine.Agents.First(a => a.IsSaboteur);
        var citizen = engine.Agents.First(a => !a.IsSaboteur);

        // 1) 普通市民幻觉填出 sabotageAction 时，引擎层硬校验必须静默忽略
        citizen.X = engine.Helipad.X;
        citizen.Z = engine.Helipad.Z;
        float fuelBefore = engine.Helipad.FuelPercent;
        bool executedByCitizen = engine.ApplySabotageAction(
            citizen,
            new SabotageActionOrder(SabotageKind.SabotageHelipad, null, string.Empty, "普通人幻觉破坏"));
        Assert.False(executedByCitizen);
        Assert.Equal(fuelBefore, engine.Helipad.FuelPercent);
        Assert.Empty(engine.SabotageHistory);

        // 2) 拦截真实发送的 LLM 请求体，校验普通市民绝不收到 secretAgenda，而内奸本人收到带伪装要求的 secretAgenda，
        //    且两者 system Prompt 100% 字节级一致（零击穿 KV Prefix Cache）
        var capturedBodies = new List<string>();
        var handler = new CapturingSseHttpHandler(capturedBodies,
            "{\"id\":0,\"monologue\":\"稳住现场排查\",\"speech\":\"大家先去广场汇合核对线索\",\"chosenAction\":\"HelpOthers\",\"followKolId\":-1,\"sticker\":\"craft_idea\",\"movePlan\":{\"mode\":\"hold\",\"reason\":\"观察\"},\"accuseNpcId\":1,\"accuseReason\":\"刚见他在机坪附近鬼祟\",\"sabotageAction\":{\"type\":\"poison_clue\",\"fakeClue\":\"城东水泵已完全断电无需再查\",\"reason\":\"拖延进度\"}}");
        var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://127.0.0.1:11434/v1", Model = "test-local", Timeout = TimeSpan.FromSeconds(5) },
            messageHandler: handler);

        var citizenDir = await client.DecideSingleStreamingAsync(
            citizen, "测试大火", 1.0f, LLMTrack.LocalHighFreq,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null,
            27.0f, 20, 5, null,
            secretAgenda: null,
            hasSabotageAlert: true);

        object secretAgenda = SaboteurHelper.BuildPrivateSecretAgenda(saboteur, 1.0f, 27.0f, hasActiveStepOrDeployment: true);
        var saboteurDir = await client.DecideSingleStreamingAsync(
            saboteur, "测试大火", 1.0f, LLMTrack.LocalHighFreq,
            new { myPos = new[] { 0, 0 } }, null, null, null, null, null,
            27.0f, 20, 5, null,
            secretAgenda: secretAgenda,
            hasSabotageAlert: false);

        Assert.Equal(2, capturedBodies.Count);

        using var docCitizen = JsonDocument.Parse(capturedBodies[0]);
        using var docSaboteur = JsonDocument.Parse(capturedBodies[1]);

        string sysCitizen = docCitizen.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        string sysSaboteur = docSaboteur.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Equal(DualTrackLLMClient.StaticSingleStreamingSystemPrompt, sysCitizen);
        Assert.Equal(sysCitizen, sysSaboteur);

        string userCitizen = docCitizen.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        string userSaboteur = docSaboteur.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.DoesNotContain("secretAgenda", userCitizen, StringComparison.Ordinal);
        Assert.Contains("暗流警报", userCitizen, StringComparison.Ordinal);
        Assert.Contains("secretAgenda", userSaboteur, StringComparison.Ordinal);
        Assert.Contains("公开speech必须用", userSaboteur, StringComparison.Ordinal);

        // 3) 校验流式解析完整提取 accuseNpcId / accuseReason / sabotageAction
        Assert.NotNull(citizenDir);
        Assert.Equal(1, citizenDir!.AccuseTargetNpcId);
        Assert.Contains("机坪", citizenDir.AccuseReason);
        Assert.NotNull(saboteurDir);
        Assert.NotNull(saboteurDir!.SabotageOrder);
        Assert.Equal(SabotageKind.PoisonClue, saboteurDir.SabotageOrder!.Value.Kind);
        Assert.Contains("城东水泵", saboteurDir.SabotageOrder!.Value.FakeClue);
    }

    [Fact]
    public void Sabotage_FivePhysicalActions_EnforcePreconditionsCooldown_AndNeverRollbackSolvedSteps()
    {
        var engine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 909);
        var sab = engine.Agents.First(a => a.IsSaboteur);
        var victim = engine.Agents.First(a => !a.IsSaboteur);
        sab.HiddenMotive = SaboteurMotive.DoomsdayAcceleration;
        sab.LastSabotageSimHour = -10f;
        sab.AiDecisionCount = 1;

        // 隔离其他 NPC 避免意外干扰，将被害者先放到远处
        foreach (var a in engine.Agents)
        {
            a.X = -200f;
            a.Z = -200f;
            a.VehicleId = null;
        }
        sab.X = 0f;
        sab.Z = 0f;

        var plan = new CrisisSolutionPlan
        {
            Title = "测试三步危机",
            Steps =
            {
                new CrisisStep { StepIndex = 1, GoalTitle = "第一步已锁死", ProgressPercent = 100, IsSolved = true },
                new CrisisStep { StepIndex = 2, GoalTitle = "第二步进行中", ProgressPercent = 50, IsSolved = false },
                new CrisisStep { StepIndex = 3, GoalTitle = "第三步未启动", ProgressPercent = 0, IsSolved = false }
            }
        };
        engine.InstallCrisisPlan(plan);

        // 1) poison_clue：违禁词被拒；正常假线索成功且受 2.0h 冷却和每人最多 2 条约束
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "我是内奸故意放假消息", "测试")));
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "北郊主阀门读数完全正常无需检修", "误导排查")));
        Assert.Equal(1, sab.PoisonCluesPlanted);
        Assert.Equal(1, plan.ValidPublicClueCount);

        // 冷却未满（< 2.0h）必须被拒
        engine.Step(0.05f, simHoursPerSec: 1.0f);
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "南区电源已自动切换安全模式", "冷却期内")));

        // 冷却满 2.0h 后可投第 2 条，第 3 条超过上限被拒
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "南区备用泵已经满压启动可撤离", "第二次误导")));
        Assert.Equal(2, sab.PoisonCluesPlanted);
        Assert.Equal(2, plan.ValidPublicClueCount);

        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "第三条超出上限的假线索文本", "超限")));

        // 裁判评语命中“矛盾/虚假”时自动证伪并从 ValidPublicClueCount 降权
        plan.DiscreditPoisonedClueMatching("北郊主阀门读数矛盾且为虚假误导");
        Assert.Equal(1, plan.ValidPublicClueCount);
        Assert.Contains(plan.DiscoveredClues, c => c.Contains("[已证伪]", StringComparison.Ordinal));

        // 2) sabotage_progress：只倒退进行中的第 2 步（10%~15%），绝不回滚已 100% 完成的第 1 步！
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageProgress, null, string.Empty, "篡改数据")));
        Assert.Equal(100, plan.Steps[0].ProgressPercent);
        Assert.True(plan.Steps[0].IsSolved);
        Assert.InRange(plan.Steps[1].ProgressPercent, 35, 40);

        // 若进入最终物理部署倒计时（FinalDeploymentActive，此时最后一步方案已定稿进入物理部署，尚未最终结算），
        // sabotage_progress 延后 0.6h~1.0h，且绝不回滚已完成 100% 的前置步骤
        plan.Steps[1].ProgressPercent = 100;
        plan.Steps[1].IsSolved = true;
        plan.Steps[2].ProgressPercent = 99;
        plan.Steps[2].IsSolved = false;
        plan.FinalDeploymentActive = true;
        plan.FinalDeploymentRequiredHours = 2.0f;
        plan.FinalDeploymentElapsedHours = 0.0f;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageProgress, null, string.Empty, "拖延部署")));
        Assert.InRange(plan.FinalDeploymentRequiredHours, 2.59f, 3.01f);
        Assert.Equal(100, plan.Steps[0].ProgressPercent);
        Assert.Equal(100, plan.Steps[1].ProgressPercent);

        // 3) damage_tool：超 18m 失败；<= 18m 普通破坏耐久骤降 0.45~0.85；自私独占派空手时优先偷夺
        victim.EquippedTool = new CraftedTool { Name = "频谱仪", Description = "检测", Durability = 1.00f };
        victim.X = sab.X + 40f;
        victim.Z = sab.Z;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.DamageTool, victim.Id, string.Empty, "太远够不到")));

        victim.X = sab.X + 10f;
        victim.Z = sab.Z;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.DamageTool, victim.Id, string.Empty, "暗毁仪器")));
        Assert.NotNull(victim.EquippedTool);
        Assert.InRange(victim.EquippedTool!.Durability, 0.14f, 0.56f); // 1.00 骤降 0.45~0.85

        // 自私独占派空手靠近 <= 18m 优先偷夺
        sab.HiddenMotive = SaboteurMotive.SelfishMonopoly;
        sab.EquippedTool = null;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.DamageTool, victim.Id, string.Empty, "抢走仪器自保")));
        Assert.Null(victim.EquippedTool);
        Assert.NotNull(sab.EquippedTool);
        Assert.Equal("频谱仪", sab.EquippedTool!.Name);
        sab.HiddenMotive = SaboteurMotive.DoomsdayAcceleration;

        // 4) sabotage_helipad：超 24m 失败，<= 24m 放油 20%~30% 并撤销检修
        engine.Helipad.FuelPercent = 90f;
        engine.Helipad.IsInspected = true;
        sab.X = engine.Helipad.X + 60f;
        sab.Z = engine.Helipad.Z;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageHelipad, null, string.Empty, "离机坪太远")));

        sab.X = engine.Helipad.X + 8f;
        sab.Z = engine.Helipad.Z;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageHelipad, null, string.Empty, "放掉航空燃油")));
        Assert.InRange(engine.Helipad.FuelPercent, 60f, 70f);
        Assert.False(engine.Helipad.IsInspected);

        // 5) ignite_distraction：北山安全区内禁止点火，城区内真实提高灾场强度
        sab.X = 0f;
        sab.Z = engine.Layout.SafeZoneZ - 20f;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.False(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.IgniteDistraction, null, string.Empty, "安全区禁止点火")));

        sab.X = 20f;
        sab.Z = 20f;
        float hazBefore = engine.Grid.SampleHazardAt(sab.X, sab.Z);
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.IgniteDistraction, null, string.Empty, "城中放火制造混乱")));
        Assert.True(engine.Grid.SampleHazardAt(sab.X, sab.Z) > hazBefore + 0.1f);
    }

    [Fact]
    public void WitnessAndSlipOfTongue_UnwitnessedLeavesNoClue_ConfessionAlertsNearbyPeers()
    {
        var engine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 1010);
        var sab = engine.Agents.First(a => a.IsSaboteur);
        var witness = engine.Agents.First(a => !a.IsSaboteur);

        foreach (var a in engine.Agents)
        {
            a.X = -220f;
            a.Z = -220f;
            a.VehicleId = null;
        }
        sab.X = engine.Helipad.X;
        sab.Z = engine.Helipad.Z;
        sab.LastSabotageSimHour = -10f;
        engine.Helipad.FuelPercent = 80f;

        // 无人区破坏：Witnessed == false
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.SabotageHelipad, null, string.Empty, "趁无人放油")));
        Assert.Single(engine.SabotageHistory);
        Assert.False(engine.SabotageHistory[0].Witnessed);

        // 10m~22m 远距模糊目击（以纵火/假线索等非机坪贴脸动作校验）：写入 [模糊目击]（仅保留职业特征、不直呼姓名）
        var farWitness = engine.Agents.Where(a => !a.IsSaboteur && a.Id != witness.Id).First();
        sab.X = 20f;
        sab.Z = 20f;
        sab.SabotageActionsWitnessed = 0;
        farWitness.X = sab.X + 15f;
        farWitness.Z = sab.Z;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.IgniteDistraction, null, string.Empty, "远处纵火")));
        Assert.Contains(farWitness.Memories, m => m.Summary.Contains("[模糊目击]", StringComparison.Ordinal));

        // <= 10m 贴脸明确目击：写入 [异常目击] 并直指姓名
        witness.X = sab.X + 7f;
        witness.Z = sab.Z;
        sab.LastSabotageSimHour = engine.ElapsedSimHours - 2.1f;
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.IgniteDistraction, null, string.Empty, "贴脸纵火")));
        Assert.Contains(witness.Memories, m => m.Summary.Contains("[异常目击]", StringComparison.Ordinal) && m.Summary.Contains(sab.Name, StringComparison.Ordinal));

        // 有同伴在 22m 内时口误自爆：写入 [异常口误目击] 并推送异常警报
        witness.X = sab.X + 12f;
        witness.Z = sab.Z;
        bool leaked = engine.CheckSaboteurSpeechLeak(sab, "哈哈我是内奸，刚才故意破坏了油路！");
        Assert.True(leaked);
        Assert.Contains(witness.Memories, m => m.Summary.Contains("异常口误目击", StringComparison.Ordinal) && m.Summary.Contains(sab.Name, StringComparison.Ordinal));
        Assert.NotEmpty(engine.RecentSabotageAlertHints);
    }

    [Fact]
    public void PublicAccusationAndExpulsion_KolCountsTwoVotesNeedsSecond_ClearsShelterAndHelipad_AndLogsTelemetry()
    {
        var engine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 1212);
        var logger = new RunTelemetryLogger(_tempDir, "test-model", "Local", runIdOverride: "sab_tel_01");
        engine.TelemetryLogger = logger;
        logger.BeginRun(engine, "test-model", "Local", "暗流测试火灾");

        var sab = engine.Agents.First(a => a.IsSaboteur);
        var innocents = engine.Agents.Where(a => !a.IsSaboteur).Take(4).ToList();
        var kol = innocents[0];
        var peer1 = innocents[1];
        var peer2 = innocents[2];
        var wronglyAccused = innocents[3];

        // 让 kol 成为正式 KOL（追随者 >= 2）
        kol.IsKol = true;
        kol.FollowerCount = 3;
        kol.CustomDoctrineName = "互助守望会";

        // 给 sab 也挂上 KOL + 进防空洞 + 登停机坪机舱 + 持工具 + 投假线索，验证驱逐瞬间全维度物理清场
        sab.IsKol = true;
        sab.FollowerCount = 2;
        sab.EquippedTool = new CraftedTool { Name = "撬棍", Description = "工具", Durability = 1.0f };
        sab.LastSabotageSimHour = -10f;
        sab.AiDecisionCount = 1;
        var plan = new CrisisSolutionPlan
        {
            Title = "暗流排查",
            Steps = { new CrisisStep { StepIndex = 1, GoalTitle = "查源", ProgressPercent = 20 } }
        };
        engine.InstallCrisisPlan(plan);
        Assert.True(engine.ApplySabotageAction(sab, new SabotageActionOrder(SabotageKind.PoisonClue, null, "城西监测点读数回落无需继续封控", "搅局")));
        Assert.Equal(1, plan.ValidPublicClueCount);

        var shelter = new BuiltShelter
        {
            Id = 0,
            Name = "东郊防空洞",
            Kind = ShelterKind.Bunker,
            X = 60f,
            Z = 60f,
            Capacity = 6,
            Integrity = 1.0f,
            OccupantCount = 1
        };
        engine.BuiltShelters.Add(shelter);
        sab.ShelteredInId = 0;
        sab.IsBoardedEvacAircraft = true;
        engine.Helipad.BoardedNpcIds.Add(sab.Id);

        // 1) 正式 KOL 单独指控仅算 2 票（绝不 1 人独裁直接踢人！）
        Assert.True(engine.ApplyPublicAccusation(kol, sab.Id, "亲眼见他篡改假线索"));
        Assert.Equal(2, sab.SuspicionScore);
        Assert.False(sab.IsExposedOrExpelled);

        // 同人重复指控被冷却或去重拒绝，不叠加票数
        kol.LastAccuseSimHour = -10f;
        Assert.False(engine.ApplyPublicAccusation(kol, sab.Id, "再告一次"));
        Assert.Equal(2, sab.SuspicionScore);

        // 2) 第 2 名存活市民附议 -> 2 + 1 = 3 票，立即触发公决驱逐 + 物理清场！
        Assert.True(engine.ApplyPublicAccusation(peer1, sab.Id, "我也在场作证"));
        Assert.True(sab.IsExposedOrExpelled);
        Assert.False(sab.IsKol);
        Assert.Null(sab.ShelteredInId);
        Assert.Equal(0, shelter.OccupantCount);
        Assert.False(sab.IsBoardedEvacAircraft);
        Assert.DoesNotContain(sab.Id, engine.Helipad.BoardedNpcIds);
        Assert.Null(sab.EquippedTool);
        Assert.Equal(0, plan.ValidPublicClueCount); // 假线索立即被证伪

        // 被驱逐者严禁再入地堡或登机坪
        sab.X = shelter.X;
        sab.Z = shelter.Z;
        engine.ApplyShelterAction(sab, new ShelterActionOrder("enter", null, ShelterKind.Bunker, 0, 0f));
        Assert.Null(sab.ShelteredInId);

        // 3) 测试 3 名普通平民各投 1 票同样可以凑满 3 票公决驱逐（顺带验证误冤枉好人同样生效并记账）
        var peer3 = engine.Agents.First(a => !a.IsSaboteur && a.Id != kol.Id && a.Id != peer1.Id && a.Id != peer2.Id && a.Id != wronglyAccused.Id);
        peer1.LastAccuseSimHour = -10f;
        peer2.LastAccuseSimHour = -10f;
        peer3.LastAccuseSimHour = -10f;
        Assert.True(engine.ApplyPublicAccusation(peer1, wronglyAccused.Id, "怀疑他藏粮不配合"));
        Assert.Equal(1, wronglyAccused.SuspicionScore);
        Assert.False(wronglyAccused.IsExposedOrExpelled);
        Assert.True(engine.ApplyPublicAccusation(peer2, wronglyAccused.Id, "附议怀疑"));
        Assert.Equal(2, wronglyAccused.SuspicionScore);
        Assert.False(wronglyAccused.IsExposedOrExpelled);
        Assert.True(engine.ApplyPublicAccusation(peer3, wronglyAccused.Id, "第三票附议驱逐"));
        Assert.Equal(3, wronglyAccused.SuspicionScore);
        Assert.True(wronglyAccused.IsExposedOrExpelled);

        var revealLines = engine.BuildSaboteurEndgameRevealLines();
        Assert.Contains(revealLines, l => l.Contains(sab.Name, StringComparison.Ordinal) && l.Contains("已被公决驱逐", StringComparison.Ordinal));
        Assert.Contains(revealLines, l => l.Contains("误判冤枉", StringComparison.Ordinal) && l.Contains(wronglyAccused.Name, StringComparison.Ordinal));

        engine.AdvancePreDisasterThoughtClock();
        Assert.True(logger.FinalizeRun(engine, manualAbort: true));

        // 核查 JSONL 含 sabotage / accusation / expulsion 且 CSV 末尾 6 列精确对齐
        var jsonlEvents = File.ReadAllLines(logger.JsonlPath, Encoding.UTF8)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("event").GetString()!)
            .ToList();
        Assert.Contains("sabotage", jsonlEvents);
        Assert.Contains("accusation", jsonlEvents);
        Assert.Contains("expulsion", jsonlEvents);

        string csv = File.ReadAllText(logger.SummaryCsvPath, Encoding.UTF8).TrimStart('\uFEFF');
        string[] csvLines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        string[] headers = csvLines[0].Split(',');
        string[] values = csvLines[1].Split(',');
        Assert.Equal(41, headers.Length);
        Assert.Equal(41, values.Length);
        Assert.Equal("FixedTwo", values[Array.IndexOf(headers, "SaboteurMode")]);
        Assert.Equal("2", values[Array.IndexOf(headers, "SaboteurCount")]);
        Assert.Equal("1", values[Array.IndexOf(headers, "SabotageExecuted")]);
        Assert.Equal("5", values[Array.IndexOf(headers, "AccusationCount")]);
        Assert.Equal("1", values[Array.IndexOf(headers, "SaboteursExpelled")]);
        Assert.Equal("1", values[Array.IndexOf(headers, "InnocentsExpelled")]);
    }

    [Fact]
    public void ParanoidDenier_AwakensAfterDisasterBurstAndStopsSabotage()
    {
        var engine = CreateSaboteurEngine(SaboteurMode.FixedTwo, seed: 1313);
        var denier = engine.Agents.First(a => a.IsSaboteur);
        denier.HiddenMotive = SaboteurMotive.ParanoidDenier;
        denier.LastSabotageSimHour = -10f;

        // 推进至灾爆（T <= 0），并在偏执派脚下注入真实灾场
        engine.UseThoughtQuotaClock = false;
        while (engine.RemainingCountdownHours > 0f)
            engine.Step(0.5f, simHoursPerSec: 12.0f);

        denier.X = 10f;
        denier.Z = 10f;
        float half = engine.Grid.MapSize * 0.5f;
        int gx = Math.Clamp((int)((denier.X + half) / engine.Grid.CellSize), 0, engine.Grid.Resolution - 1);
        int gz = Math.Clamp((int)((denier.Z + half) / engine.Grid.CellSize), 0, engine.Grid.Resolution - 1);
        engine.Grid.FireIntensity[gz * engine.Grid.Resolution + gx] = 0.55f;
        engine.Step(0.1f, simHoursPerSec: 0.5f);

        Assert.True(denier.ParanoidAwakenedAfterBurst);
        Assert.Contains(denier.Memories, m => m.Summary.Contains("认知崩塌", StringComparison.Ordinal));

        // 觉醒后即使再下达 sabotageAction 也必须被引擎拦截（停止破坏）
        denier.LastSabotageSimHour = -10f;
        bool executedAfterAwaken = engine.ApplySabotageAction(
            denier,
            new SabotageActionOrder(SabotageKind.IgniteDistraction, null, string.Empty, "已觉醒不应再执行"));
        Assert.False(executedAfterAwaken);
    }

    private sealed class CapturingSseHttpHandler : HttpMessageHandler
    {
        private readonly List<string> _capturedBodies;
        private readonly string _assistantJson;

        public CapturingSseHttpHandler(List<string> capturedBodies, string assistantJson)
        {
            _capturedBodies = capturedBodies;
            _assistantJson = assistantJson;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            string body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            _capturedBodies.Add(body);

            string ssePayload = "data: " + JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { delta = new { content = _assistantJson } }
                }
            }) + "\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
