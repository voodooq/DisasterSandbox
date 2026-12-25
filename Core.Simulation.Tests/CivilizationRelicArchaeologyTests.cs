using System.Net;
using System.Net.Http;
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
/// 第二步「取消上帝自动归档 → 绝境 NPC 自主物理留痕与跨世代考古」全套单元测试：
/// 1) 4 类载体前置条件与真实机会成本校验（暂停移动逃生 + 消耗体力与口粮）；
/// 2) 不同灾场维度（EMP 毁电台但不毁密封盒、塌陷毁密封盒）的物理抗毁差异；
/// 3) 确定性残缺熵增（完整 / 半残 / 彻底不可读）与跨世代自然风化衰减；
/// 4) 受托人逃生完整传世入馆 vs 受托人半路遇难降级掉落；
/// 5) 下一世实地发掘注入个人记忆且严格隔离本局 CrisisClues + 全灭无载体真实文明断代（切断上帝战报通道）；
/// 6) StaticSingleStreamingSystemPrompt 保持字节级静态不变，条件化提示仅走 user.activeHints。
/// </summary>
public sealed class CivilizationRelicArchaeologyTests
{
    [Fact]
    public void LegacyCarriers_EnforcePreconditions_AndImposeRealOpportunityCost()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 6, seed: 5101, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        var npc = engine.Agents[0];
        npc.VehicleId = null;
        npc.X = 120f;
        npc.Z = 120f; // 远离北山高地与资料馆
        npc.InSafeZone = false;
        npc.ShelteredInId = null;
        npc.CurrentAction = ActionType.LiveNormally;
        npc.Health = 0.85f;
        npc.SuppliesDays = 2.0f;

        // 把其他 NPC 移到 100m 之外，确认无人可托付
        for (int i = 1; i < engine.Agents.Count; i++)
        {
            engine.Agents[i].X = -150f;
            engine.Agents[i].Z = -150f;
        }

        // 未身处掩体、无 15m 同伴时：掩体密封盒与托付手记必须被拒绝
        Assert.False(engine.ApplyNpcLegacyAction(npc, new LegacyActionOrder(RelicCarrierType.ShelterCapsule, "我们在城南防空洞坚持到了最后")));
        Assert.False(engine.ApplyNpcLegacyAction(npc, new LegacyActionOrder(RelicCarrierType.EntrustedNote, "请把我们的名字带出这座城")));
        Assert.False(npc.HasCreatedRelicThisRun);

        // 原址刻字零门槛，应成功并施加真实机会成本（暂停移动 + 消耗体力与口粮）
        float hpBefore = npc.Health;
        float foodBefore = npc.SuppliesDays;
        Assert.True(engine.ApplyNpcLegacyAction(npc, new LegacyActionOrder(RelicCarrierType.SiteInscription, "2026年冬，这里住过50个普通人，林工造了第一副面罩")));
        Assert.True(npc.HasCreatedRelicThisRun);
        Assert.True(npc.LegacyActionLockTimer >= 2.9f);
        Assert.True(npc.Health < hpBefore);
        Assert.True(npc.SuppliesDays < foodBefore);

        // 验证锁定期内物理步进确实暂停移动（真实机会成本）
        float x0 = npc.X, z0 = npc.Z;
        engine.ApplyAiActionDecision(npc, ActionType.Evacuate, "north_camp", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "north_camp", Style = RouteStyle.ShortcutOffroad
        });
        engine.Step(0.5f);
        Assert.Equal(x0, npc.X, precision: 2);
        Assert.Equal(z0, npc.Z, precision: 2);
    }

    [Fact]
    public void PhysicalResistance_EmpDestroysRadioNotCapsule_CollapseDestroysCapsule()
    {
        // 场景 A：极端 EMP / 雷暴灾场（PeakEmp = 1.0, PeakKinetic = 0）
        var empExposure = new HazardExposureProfile();
        empExposure.RecordSample(heat: 0.1f, toxicity: 0.0f, emp: 1.0f, kinetic: 0.0f);

        float capsuleInEmp = CivilizationRelicBank.ComputePostDisasterIntegrity(RelicCarrierType.ShelterCapsule, empExposure);
        float radioInEmp = CivilizationRelicBank.ComputePostDisasterIntegrity(RelicCarrierType.RadioBeacon, empExposure);
        Assert.True(capsuleInEmp >= 0.90f, $"掩体密封盒应高抗 EMP，实际={capsuleInEmp:F2}");
        Assert.True(radioInEmp < 0.20f, $"无线电信标应被强 EMP 彻底烧毁，实际={radioInEmp:F2}");

        // 场景 B：高强度地裂/塌陷灾场（PeakKinetic = 1.0）
        var collapseExposure = new HazardExposureProfile();
        collapseExposure.RecordSample(heat: 0.1f, toxicity: 0.0f, emp: 0.0f, kinetic: 1.0f);

        float capsuleInCollapse = CivilizationRelicBank.ComputePostDisasterIntegrity(RelicCarrierType.ShelterCapsule, collapseExposure);
        Assert.True(capsuleInCollapse < 0.20f, $"高强度塌陷应直接掩埋摧毁掩体密封盒，实际={capsuleInCollapse:F2}");
    }

    [Fact]
    public void DeterministicEntropy_IntactPartialDestroyed_AndCrossGenWeathering()
    {
        const string raw = "2026年冬，噬硅纳米灰暴靠0.3MHz载波增殖，普通布罩挡不住，别信东北传言，林伟明留。";
        var heatExp = new HazardExposureProfile();
        heatExp.RecordSample(heat: 0.9f, toxicity: 0.1f, emp: 0f, kinetic: 0f);

        // 1. 完整可读（>= 0.80）
        var (intactMsg, intactNote) = CivilizationRelicBank.RenderDegradedMessage(raw, RelicCarrierType.ShelterCapsule, 0.92f, heatExp, deterministicSeed: 777);
        Assert.Equal(raw, intactMsg);
        Assert.Equal(string.Empty, intactNote);

        // 2. 半残缺（0.20 <= Integrity < 0.80）：确定性可复现，且带火热痕迹标记
        var (part1, note1) = CivilizationRelicBank.RenderDegradedMessage(raw, RelicCarrierType.SiteInscription, 0.45f, heatExp, deterministicSeed: 777);
        var (part2, _) = CivilizationRelicBank.RenderDegradedMessage(raw, RelicCarrierType.SiteInscription, 0.45f, heatExp, deterministicSeed: 777);
        Assert.Equal(part1, part2);
        Assert.Contains("[焦黑无法辨认]", part1);
        Assert.NotEqual(raw, part1);
        Assert.Equal(string.Empty, note1);

        // 3. 彻底不可读（< 0.20）：清空文本，仅留残骸描述
        var (deadMsg, deadNote) = CivilizationRelicBank.RenderDegradedMessage(raw, RelicCarrierType.ShelterCapsule, 0.10f, heatExp, deterministicSeed: 777);
        Assert.Equal(string.Empty, deadMsg);
        Assert.False(string.IsNullOrWhiteSpace(deadNote));

        // 4. 跨世代风化：密封盒衰减最慢，原址刻字衰减最快
        string tmp = Path.Combine(Path.GetTempPath(), $"relic_weather_{Guid.NewGuid():N}.json");
        try
        {
            var bank = CivilizationRelicBank.LoadOrCreate(tmp);
            var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 4, seed: 5102, maxKols: 2);
            var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
            foreach (var a in engine.Agents) a.Health = 0f; // 无人带出，均留在废墟

            var rCap = new CivilizationRelic { Id = "R1_1", CarrierType = RelicCarrierType.ShelterCapsule, AuthorName = "甲", AuthorRole = "工程师", RawMessage = raw };
            var rSite = new CivilizationRelic { Id = "R1_2", CarrierType = RelicCarrierType.SiteInscription, AuthorName = "乙", AuthorRole = "市民", RawMessage = raw };
            bank.SettleCompletedRun(1, "测试灾变", engine.Agents, new[] { rCap, rSite }, seed: 100);

            float capGen1 = bank.GetAllRelicsSnapshot().First(x => x.Id == "R1_1").Integrity;
            float siteGen1 = bank.GetAllRelicsSnapshot().First(x => x.Id == "R1_2").Integrity;

            // 推进下一代结算触发跨代风化
            bank.SettleCompletedRun(2, "测试灾变2", engine.Agents, Array.Empty<CivilizationRelic>(), seed: 101);
            float capGen2 = bank.GetAllRelicsSnapshot().First(x => x.Id == "R1_1").Integrity;
            float siteGen2 = bank.GetAllRelicsSnapshot().First(x => x.Id == "R1_2").Integrity;

            Assert.True(capGen1 - capGen2 < siteGen1 - siteGen2, "掩体密封盒风化速度应显著慢于原址刻字");
            Assert.Equal(1, bank.GetAllRelicsSnapshot().First(x => x.Id == "R1_1").AgeGenerations);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void EntrustedNote_TrusteeEscapesCatalogedIntact_VsTrusteeDiesDropsAndDegrades()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"relic_entrust_{Guid.NewGuid():N}.json");
        try
        {
            var bank = CivilizationRelicBank.LoadOrCreate(tmp);
            var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 4, seed: 5103, maxKols: 2);
            var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() }) { RelicBank = bank };

            var author = engine.Agents[0];
            var trusteeA = engine.Agents[1];
            var trusteeB = engine.Agents[2];
            author.VehicleId = null; trusteeA.VehicleId = null; trusteeB.VehicleId = null;

            // 1. 受托人 A 逃离灾区 -> Integrity = 1.0 且直接 IsCatalogedInArchive = true
            author.X = 10f; author.Z = 10f;
            trusteeA.X = 14f; trusteeA.Z = 10f;
            Assert.True(engine.ApplyNpcLegacyAction(author, new LegacyActionOrder(RelicCarrierType.EntrustedNote, "请告诉后人北山通道可走", trusteeA.Id)));
            author.Health = 0f;
            trusteeA.HasEscapedRegion = true;

            // 2. 受托人 B 半路遇难并身处大火区 -> 降级掉落并严重损毁，不得入库
            var author2 = engine.Agents[3];
            author2.VehicleId = null;
            author2.X = 40f; author2.Z = 40f;
            trusteeB.X = 45f; trusteeB.Z = 40f;
            Assert.True(engine.ApplyNpcLegacyAction(author2, new LegacyActionOrder(RelicCarrierType.EntrustedNote, "地下管网有毒雾切勿进入", trusteeB.Id)));
            author2.Health = 0f;
            trusteeB.Health = 0f;
            engine.CurrentRunCreatedRelics[1].Exposure.RecordSample(heat: 1.0f, toxicity: 0.6f, emp: 0f, kinetic: 0.5f);

            var summary = bank.SettleCompletedRun(1, "特大火灾", engine.Agents, engine.CurrentRunCreatedRelics, seed: 5103);
            var relA = summary.SettledRelics[0];
            var relB = summary.SettledRelics[1];

            Assert.Equal(1.0f, relA.Integrity);
            Assert.True(relA.IsCatalogedInArchive);
            Assert.True(relB.EntrustedCarrierDropped);
            Assert.False(relB.IsCatalogedInArchive);
            Assert.True(relB.Integrity < 0.20f);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void NextGenDiscovery_InjectsMemoryOnly_IsolatesCrisisClues_AndTotalExtinctionCausesGap()
    {
        string tmpRelic = Path.Combine(Path.GetTempPath(), $"relic_gap_{Guid.NewGuid():N}.json");
        string tmpArch = Path.Combine(Path.GetTempPath(), $"arch_god_{Guid.NewGuid():N}.json");
        try
        {
            var relicBank = CivilizationRelicBank.LoadOrCreate(tmpRelic);
            var godArchive = DisasterArchiveLibrary.LoadOrCreate(tmpArch);

            // 1. 第 1 世全员覆灭且无人留痕 -> 哪怕上帝战报库(ArchiveLibrary)记录了历史，世界内资料馆仍为空（真实文明断代！）
            var cfg1 = WorldScaleConfig.CreatePureAiTown(populationCount: 4, seed: 5104, maxKols: 2);
            var eng1 = new SimulationEngine(cfg1, new IDisasterModule[] { new FireDisasterModule() })
            {
                ArchiveLibrary = godArchive,
                RelicBank = relicBank
            };
            foreach (var a in eng1.Agents) a.Health = 0f;
            var gapSummary = relicBank.SettleCompletedRun(1, "灭世黑潮", eng1.Agents, eng1.CurrentRunCreatedRelics, seed: 5104);
            godArchive.TryArchiveRun(eng1.GenerateReport(), eng1.TimelineLog);

            Assert.True(gapSummary.IsCivilizationGap);
            Assert.True(godArchive.Count > 0); // 上帝战报已存档（仅玩家可见）
            Assert.Equal(0, relicBank.CatalogedCount); // 世界内资料馆彻底断代为空！

            // 2. 在第 1 世留下 1 件未入库但完整度 0.90 的掩体密封盒，验证第 2 世实地考古发掘：
            var relicSeed = new CivilizationRelic
            {
                Id = "R1_9",
                CarrierType = RelicCarrierType.ShelterCapsule,
                AuthorName = "老工程师",
                AuthorRole = "结构工程师",
                X = 25f,
                Z = 25f,
                RawMessage = "前世警示：地下蓄水池旁可挡酸雨，我们尽力了"
            };
            relicBank.SettleCompletedRun(1, "酸雨黑潮", eng1.Agents, new[] { relicSeed }, seed: 5104);

            var cfg2 = WorldScaleConfig.CreatePureAiTown(populationCount: 4, seed: 5105, maxKols: 2);
            var eng2 = new SimulationEngine(cfg2, new IDisasterModule[] { new FireDisasterModule() })
            {
                ArchiveLibrary = godArchive,
                RelicBank = relicBank
            };
            eng2.LoadWorldRelicsFromBank();
            eng2.InstallCrisisPlan(CrisisSolutionPlan.CreateRandomizedFallback("城市特大火灾", eng2.Agents, 5105));

            // 此时即便上帝战报库有记录，NPC 进资料馆也读不到任何上帝战报
            var explorer = eng2.Agents[0];
            explorer.VehicleId = null;
            Assert.False(eng2.TryStudyAtArchiveLibrary(explorer, bypassDistanceCheck: true));

            // 走到废墟遗物坐标 (25, 25) 触发实地考古发掘
            int cluesBefore = explorer.KnownClues.Count;
            int publicCluesBefore = eng2.CrisisPlan!.DiscoveredClues.Count;
            explorer.X = 26f;
            explorer.Z = 26f;
            for (int i = 0; i < 4; i++) eng2.Step(0.5f);

            Assert.Contains("R1_9", explorer.DiscoveredRelicIds);
            Assert.Contains(explorer.Memories, m => m.Summary.Contains("考古发掘") && m.Summary.Contains("酸雨"));
            // 严格隔离：绝不污染本局灾前危机线索池！
            Assert.Equal(cluesBefore, explorer.KnownClues.Count);
            Assert.Equal(publicCluesBefore, eng2.CrisisPlan.DiscoveredClues.Count);
            Assert.DoesNotContain(eng2.CrisisPlan.DiscoveredClues, c => c.Contains("酸雨"));

            // 将发掘到的遗物亲手带到城市资料馆归档入库后，资料馆才正式拥有该条传世记录
            explorer.X = eng2.Layout.LibraryPoint.X;
            explorer.Z = eng2.Layout.LibraryPoint.Z;
            for (int i = 0; i < 4; i++) eng2.Step(0.5f);

            Assert.Equal(1, relicBank.CatalogedCount);
            Assert.True(eng2.TryStudyAtArchiveLibrary(explorer, bypassDistanceCheck: true));
        }
        finally
        {
            if (File.Exists(tmpRelic)) File.Delete(tmpRelic);
            if (File.Exists(tmpArch)) File.Delete(tmpArch);
        }
    }

    [Fact]
    public async Task StaticSystemPrompt_RemainsByteIdentical_AndLegacyHintOnlyInjectedInPostIgniteDespair()
    {
        var handler = new InspectMessagesHandler();
        var client = new DualTrackLLMClient(
            new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock-35b", Timeout = TimeSpan.FromSeconds(5) },
            new LLMTrackEndpoint(),
            handler);

        var healthyNpc = new NPCAgent { Id = 0, Name = "健康市民", Occupation = "教师", Health = 1.0f, SuppliesDays = 4.0f };
        var dyingNpc = new NPCAgent { Id = 1, Name = "垂死工兵", Occupation = "退伍工兵", Health = 0.25f, SuppliesDays = 0.3f, IsKol = true };

        await client.DecideSingleStreamingAsync(
            healthyNpc, "特大火灾", 2f, LLMTrack.LocalHighFreq, new { myZone = "城区" },
            crisisBoard: null, activeKolIntel: null, recentChats: null, recentEvents: null,
            sceneImageBase64: null, remainingCountdownHours: 12f, unaffiliatedCount: 10, maxKols: 5,
            archiveCatalogHint: null, legacyActionHint: null);
        string sys1 = handler.LastSystemContent;
        string usr1 = handler.LastUserContent;

        await client.DecideSingleStreamingAsync(
            dyingNpc, "特大火灾", 36f, LLMTrack.LocalHighFreq, new { myZone = "城区" },
            crisisBoard: null, activeKolIntel: null, recentChats: null, recentEvents: null,
            sceneImageBase64: null, remainingCountdownHours: -8f, unaffiliatedCount: 2, maxKols: 5,
            archiveCatalogHint: null, legacyActionHint: " 绝境可选legacyAction(非必选):可用[site_inscription(原址刻字,停3s,易损)]。");
        string sys2 = handler.LastSystemContent;
        string usr2 = handler.LastUserContent;

        // 字节级 100% 静态固定（守护 KV Prefix Cache）
        Assert.Equal(DualTrackLLMClient.StaticSingleStreamingSystemPrompt, sys1);
        Assert.Equal(sys1, sys2);

        // 条件提示仅出现在灾后绝境的 user.activeHints 中
        Assert.DoesNotContain("绝境可选legacyAction", usr1);
        Assert.Contains("绝境可选legacyAction", usr2);
    }

    private sealed class InspectMessagesHandler : HttpMessageHandler
    {
        public string LastSystemContent { get; private set; } = string.Empty;
        public string LastUserContent { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var msgs = doc.RootElement.GetProperty("messages");
            LastSystemContent = msgs[0].GetProperty("content").GetString() ?? string.Empty;
            LastUserContent = msgs[1].GetProperty("content").GetString() ?? string.Empty;

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":1,\\\"monologue\\\":\\\"刻下警告留给后来人\\\",\\\"speech\\\":\\\"把真相刻在墙上！\\\",\\\"chosenAction\\\":\\\"HelpOthers\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"craft_idea\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"hold\\\",\\\"style\\\":\\\"road_orderly\\\",\\\"reason\\\":\\\"刻录遗言\\\"},\\\"legacyAction\\\":{\\\"carrierType\\\":\\\"site_inscription\\\",\\\"message\\\":\\\"城北毒雾不可硬闯\\\"}}\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
