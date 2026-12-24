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

public sealed class ArchiveLibraryTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);

            string resp = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = "{\"decisions\":[{\"id\":0,\"chosenAction\":\"HoardSupplies\",\"targetIntent\":\"library\",\"followKolId\":-1,\"speech\":\"我去资料馆查历史案例！\",\"monologue\":\"先看前人怎么活下来的\"}]}"
                        }
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        }
    }

    private static SurvivalReport MakeReport(string disaster, int seed, int survivors, int total = 50)
    {
        var tool = new CraftedTool
        {
            Name = "铁架路障拒马",
            CombatPower = 0.8f,
            BlastShielding = 0.6f,
            CreatorName = "钟建国",
            CreatorOccupation = "结构工程师",
            UsesCount = 5
        };

        return new SurvivalReport
        {
            Seed = seed,
            EndState = survivors > 0 ? SimulationEndState.SurvivorsVictory : SimulationEndState.DisasterVictory,
            DisasterSummary = disaster,
            ElapsedSimHours = 40f,
            TotalPopulation = total,
            Survivors = survivors,
            SafeZoneSurvivors = survivors / 2,
            DeathsByCause = new Dictionary<DeathCause, int> { [DeathCause.ZombieBite] = total - survivors },
            TraitGroupSurvival = new Dictionary<string, (int, int)>
            {
                ["单打独斗(独立求生者)"] = (survivors / 3, total / 2),
                ["派系抱团(KOL与追随者)"] = (survivors - survivors / 3, total / 2)
            },
            NotableInventions = new List<CraftedTool> { tool }
        };
    }

    [Fact]
    public void DisasterArchiveLibrary_KeepsTop3HighSurvivalCases_AndPersistsToJson()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"disaster_archive_test_{Guid.NewGuid():N}.json");
        try
        {
            var lib = DisasterArchiveLibrary.LoadOrCreate(tempPath);
            var steps = new List<ArchiveTimelineStep>
            {
                new() { SimHour = 1f, RemainingCountdownHours = 27f, Category = "KOL崛起", Summary = "邹超创立战地互助团" },
                new() { SimHour = 5f, RemainingCountdownHours = 23f, Category = "工具发明", Summary = "钟建国造出【铁架路障拒马】" },
                new() { SimHour = 22f, RemainingCountdownHours = 6f, Category = "总撤离", Summary = "KOL下令全阵营提前北撤" }
            };

            // 连续归档 4 局同类灾难（存活率 32% / 56% / 78% / 20%），最终只保留 Top 3 (78%, 56%, 32%)
            Assert.True(lib.TryArchiveRun(MakeReport("僵尸潮爆发", 1001, 16), steps).Archived); // 32%
            Assert.True(lib.TryArchiveRun(MakeReport("僵尸潮爆发", 1002, 28), steps).Archived); // 56%
            Assert.True(lib.TryArchiveRun(MakeReport("僵尸潮爆发", 1003, 39), steps).Archived); // 78%
            Assert.False(lib.TryArchiveRun(MakeReport("僵尸潮爆发", 1004, 10), steps).Archived); // 20% 低于现有 Top 3

            // 再来一局 86% 新纪录，应挤掉 32% 旧卷
            var topRes = lib.TryArchiveRun(MakeReport("僵尸潮爆发", 1005, 43), steps);
            Assert.True(topRes.Archived);
            Assert.Equal(3, lib.Count);

            // 从磁盘重载验证持久化完好且降序排列
            var reloaded = DisasterArchiveLibrary.LoadOrCreate(tempPath);
            var all = reloaded.GetAllCasesSnapshot();
            Assert.Equal(3, all.Count);
            Assert.Equal(86.0f, all[0].SurvivalRatePercent, precision: 1);
            Assert.Equal(78.0f, all[1].SurvivalRatePercent, precision: 1);
            Assert.Equal(56.0f, all[2].SurvivalRatePercent, precision: 1);
            Assert.Equal(3, all[0].TimelineSteps.Count);

            // 验证目录提示与借阅研读笔记
            string? catalogHint = reloaded.GetCatalogHintForDisaster("僵尸潮爆发");
            Assert.NotNull(catalogHint);
            Assert.Contains("86%", catalogHint);
            Assert.True(reloaded.TryBorrowStudyBrief("僵尸潮爆发", out string title, out string brief));
            Assert.Contains("86%", title);
            Assert.Contains("铁架路障拒马", brief);
            Assert.Contains("流程:", brief);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SimulationEngine_NpcReachingArchiveLibrary_StudiesCaseAndRecordsTimeline()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 505, maxKols: 5);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        var lib = new DisasterArchiveLibrary();
        lib.TryArchiveRun(
            MakeReport("僵尸潮爆发", 7777, 40),
            new[] { new ArchiveTimelineStep { SimHour = 3f, RemainingCountdownHours = 25f, Category = "总撤离", Summary = "提前造路障并组队北撤" } });
        engine.ArchiveLibrary = lib;

        var scholar = engine.Agents[0];
        scholar.VehicleId = null;
        scholar.AiTargetIntent = "library";
        scholar.X = engine.Layout.LibraryPoint.X + 8f;
        scholar.Z = engine.Layout.LibraryPoint.Z + 6f;

        engine.Step(0.1f);

        Assert.True(scholar.HasStudiedArchive);
        Assert.True(scholar.ArchiveStudyPendingAiDigest);
        Assert.True(engine.ArchiveStudiesThisRun >= 1);
        Assert.Contains("80%", scholar.StudiedArchiveBrief);
        Assert.Contains(engine.TimelineLog, s => s.Category == "资料馆学习");
    }

    [Fact]
    public async Task DualTrackLLMClient_InjectsArchiveCatalogAndStudiedCaseOnlyForScholars()
    {
        var handler = new CaptureHandler();
        using var client = new DualTrackLLMClient(messageHandler: handler);

        var scholar = new NPCAgent
        {
            Id = 0,
            Name = "林哲",
            Occupation = "大学教授",
            HasStudiedArchive = true,
            StudiedArchiveTitle = "僵尸潮·80%高存活典范",
            StudiedArchiveBrief = "提前造近战工具并抱团北撤，避开断粮"
        };
        var novice = new NPCAgent
        {
            Id = 1,
            Name = "王强",
            Occupation = "外卖骑手",
            HasStudiedArchive = false
        };

        await client.DecideBatchAsync(
            new[] { scholar, novice },
            "僵尸潮爆发",
            currentSimHour: 4f,
            LLMTrack.LocalHighFreq,
            archiveCatalogHint: "城中抗灾资料馆存有1卷历代记录(存活80%)");

        using var outer = JsonDocument.Parse(handler.LastBody);
        string userPrompt = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
        Assert.Contains("archiveCatalog", userPrompt);
        Assert.Contains("提前造近战工具并抱团北撤", userPrompt);

        using var userDoc = JsonDocument.Parse(userPrompt);
        var npcs = userDoc.RootElement.GetProperty("npcs");
        Assert.True(npcs[0].TryGetProperty("studiedCase", out _));
        Assert.False(npcs[1].TryGetProperty("studiedCase", out _)); // 未入馆者省略字段零 Token 浪费
    }

    [Fact]
    public void SurvivorLineageStore_CarriesOverSurvivorsWithMemory_FillsNewcomers_AndRanksBestMethods()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"lineage_test_{Guid.NewGuid():N}.json");
        try
        {
            var store = SurvivorLineageStore.LoadOrCreate(tempPath);

            // 第 1 轮：24 名初代新人，模拟 8 人存活（含 1 位 KOL 与带工具者），16 人遇难
            var cfg1 = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 601, maxKols: 5);
            var eng1 = new SimulationEngine(cfg1, store, new ZombieDisasterModule());
            Assert.Equal(1, eng1.GenerationNumber);
            Assert.Equal(0, eng1.StartingVeteranCount);
            Assert.Equal(24, eng1.StartingNewcomerCount);

            eng1.Agents[0].PersonaBio = "冷静果断的组织者";
            eng1.Agents[0].EquippedTool = new CraftedTool { Name = "钢筋长矛", CombatPower = 0.85f };
            eng1.Agents[0].InSafeZone = true;
            eng1.Agents[1].HasStudiedArchive = true;
            for (int i = 8; i < eng1.Agents.Count; i++)
            {
                eng1.Agents[i].Health = 0f;
                eng1.Agents[i].CurrentAction = ActionType.Dead;
                eng1.Agents[i].CauseOfDeath = DeathCause.ZombieBite;
            }

            var rep1 = eng1.GenerateReport();
            var m1 = store.RecordCompletedRun(eng1, rep1);
            Assert.Equal(1, m1.GenerationNumber);
            Assert.Equal(8, m1.Survivors);
            Assert.Equal(8, store.ActiveVeteranCount);

            // 从磁盘重载并开启第 2 轮：应自动复生 8 名带前世记忆老兵 + 补充 16 名不重名新人 = 24 人
            var reloaded = SurvivorLineageStore.LoadOrCreate(tempPath);
            var cfg2 = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 602, maxKols: 5);
            var eng2 = new SimulationEngine(cfg2, reloaded, new FireDisasterModule());

            Assert.Equal(2, eng2.GenerationNumber);
            Assert.Equal(8, eng2.StartingVeteranCount);
            Assert.Equal(16, eng2.StartingNewcomerCount);
            Assert.Equal(24, eng2.Agents.Count);

            var vet0 = eng2.Agents.First(a => a.Name == eng1.Agents[0].Name);
            Assert.Equal(1, vet0.SurvivedGenerations);
            Assert.Equal("冷静果断的组织者", vet0.PersonaBio);
            Assert.NotEmpty(vet0.VeteranLessons);
            Assert.Contains("钢筋长矛", vet0.VeteranBestToolHint);
            Assert.Equal(24, eng2.Agents.Select(a => a.Name).Distinct().Count()); // 老兵与新人绝不重名

            // 第 2 轮假设 18/24 存活 (75%)，验证跨轮次趋势分析能定位第 2 轮为峰值并给出策略排行
            for (int i = 18; i < eng2.Agents.Count; i++)
            {
                eng2.Agents[i].Health = 0f;
                eng2.Agents[i].CurrentAction = ActionType.Dead;
                eng2.Agents[i].CauseOfDeath = DeathCause.Fire;
            }
            reloaded.RecordCompletedRun(eng2, eng2.GenerateReport());

            var analysis = reloaded.BuildCrossGenerationAnalysis();
            Assert.Equal(2, analysis.CompletedRounds);
            Assert.NotNull(analysis.BestRun);
            Assert.Equal(2, analysis.BestRun!.GenerationNumber);
            Assert.Equal(75.0f, analysis.BestRun.SurvivalRatePercent, precision: 1);
            Assert.NotEmpty(analysis.StrategyRankings);
            Assert.Contains("第 2 轮", analysis.ConclusionSummary);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task DualTrackLLMClient_InjectsVeteranPastLessonsOnlyForVeterans()
    {
        var handler = new CaptureHandler();
        using var client = new DualTrackLLMClient(messageHandler: handler);

        var vet = new NPCAgent
        {
            Id = 0,
            Name = "韩舒雅",
            Occupation = "健身教练",
            SurvivedGenerations = 2,
            VeteranBestToolHint = "铁架路障拒马(武装防卫)"
        };
        vet.VeteranLessons.Add("[第2轮·僵尸潮幸存] 抱团提前北撤活下来");

        var rookie = new NPCAgent
        {
            Id = 1,
            Name = "李明",
            Occupation = "大学生",
            SurvivedGenerations = 0
        };

        await client.DecideBatchAsync(new[] { vet, rookie }, "城市特大火灾", currentSimHour: 1f, LLMTrack.LocalHighFreq);

        using var outer = JsonDocument.Parse(handler.LastBody);
        string userPrompt = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
        using var userDoc = JsonDocument.Parse(userPrompt);
        var npcs = userDoc.RootElement.GetProperty("npcs");

        Assert.True(npcs[0].TryGetProperty("gen", out _));
        Assert.True(npcs[0].TryGetProperty("pastLessons", out _));
        Assert.False(npcs[1].TryGetProperty("gen", out _));
        Assert.False(npcs[1].TryGetProperty("pastLessons", out _));
    }

    [Fact]
    public void SimulationEngine_DetectsNpcDeathsWithCause_AndLootConflicts_IntoWorldFeed()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 808, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 1. 触发 NPC #0 断粮饿死，验证零遗漏自动播报精确死因
        var victimStarve = engine.Agents[0];
        victimStarve.SuppliesDays = 0f;
        victimStarve.Health = 0.001f;

        // 2. 安排掠夺者 #1 近距离遭遇带粮的 #2，触发抢粮争斗事件
        var looter = engine.Agents[1];
        var target = engine.Agents[2];
        looter.VehicleId = null;
        target.VehicleId = null;
        looter.CurrentAction = ActionType.LootSupplies;
        target.CurrentAction = ActionType.FortifyShelter; // 受害者原地固守，避免提前走离 12m 交互半径
        target.SuppliesDays = 3.0f;

        // 推进 5 秒：每步让目标保持在掠夺者 4m 范围内，确保 4.5s 冲突周期精准触发
        for (int s = 0; s < 10; s++)
        {
            target.X = looter.X + 3f;
            target.Z = looter.Z + 2f;
            engine.Step(0.5f);
        }

        Assert.Contains(engine.RecentWorldEvents, e => e.Kind == WorldFeedKind.Death && e.Text.Contains("断粮饿死"));
        Assert.Contains(engine.RecentWorldEvents, e => e.Kind == WorldFeedKind.Conflict && e.Text.Contains("抢粮"));
        Assert.True(engine.PendingUiFeedEvents.Count >= 2);
    }

    [Fact]
    public async Task DualTrackLLMClient_InjectsRecentEventsForOtherNpcs()
    {
        var handler = new CaptureHandler();
        using var client = new DualTrackLLMClient(messageHandler: handler);

        var npc = new NPCAgent { Id = 0, Name = "陈明", Occupation = "急诊科医生" };
        var events = new[]
        {
            "☠️ 遇难：疾控研究员戴建国 在城区因【战争轰炸/流弹】身亡！",
            "⚔️ 抢粮冲突：超市老板马金宝 暴力抢走 大学生李明 0.6天口粮！"
        };

        await client.DecideBatchAsync(
            new[] { npc },
            "战争与城区轰炸",
            currentSimHour: 12f,
            LLMTrack.LocalHighFreq,
            recentEvents: events);

        using var outer = JsonDocument.Parse(handler.LastBody);
        string userPrompt = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
        Assert.Contains("recentEvents", userPrompt);
        Assert.Contains("战争轰炸/流弹", userPrompt);
        Assert.Contains("抢粮冲突", userPrompt);
    }
}
