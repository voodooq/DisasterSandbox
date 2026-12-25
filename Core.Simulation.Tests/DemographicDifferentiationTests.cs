using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class DemographicDifferentiationTests
{
    private sealed class CapturePromptStreamHandler : HttpMessageHandler
    {
        public string LastUserText { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                string body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var outer = JsonDocument.Parse(body);
                LastUserText = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
            }

            string reply = "{\"id\":0,\"monologue\":\"我年纪大了跑不快，得早点找车或求同行帮一把\",\"speech\":\"我腿脚慢，谁有车顺路带我一段！\",\"chosenAction\":\"Evacuate\",\"followKolId\":-1,\"sticker\":\"car_go\",\"movePlan\":{\"mode\":\"goto_landmark\",\"landmark\":\"north_camp\",\"style\":\"road_orderly\",\"reason\":\"早撤避险\"}}";
            string sse = "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = reply } } }
            }) + "\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void PopulationDemographics_HaveBalancedGenderAgeGroupsAndSensibleOccupations()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 120, seed: 950, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        int males = engine.Agents.Count(a => a.Gender == NpcGender.Male);
        int females = engine.Agents.Count(a => a.Gender == NpcGender.Female);
        Assert.True(males >= 35 && females >= 35, $"性别分布应均衡，实际男={males}, 女={females}");

        int youth = engine.Agents.Count(a => a.AgeGroup == AgeGroup.Youth);
        int young = engine.Agents.Count(a => a.AgeGroup == AgeGroup.YoungAdult);
        int mid = engine.Agents.Count(a => a.AgeGroup == AgeGroup.MiddleAged);
        int senior = engine.Agents.Count(a => a.AgeGroup == AgeGroup.Senior);
        Assert.True(youth > 0 && young > 0 && mid > 0 && senior > 0,
            $"四代年龄段均应出现：少={youth}, 青={young}, 中={mid}, 老={senior}");

        // 所有 4 种体型均应出现
        foreach (BodyBuild b in Enum.GetValues<BodyBuild>())
            Assert.Contains(engine.Agents, a => a.Build == b);

        // 少年不应匹配高龄或成人专业职业；长者女性不应叫“退休大爷”
        foreach (var a in engine.Agents)
        {
            Assert.InRange(a.Age, 12, 76);
            if (a.AgeGroup == AgeGroup.Youth)
            {
                Assert.Equal(AgentRole.Civilian, a.Role);
                Assert.DoesNotContain("退休", a.Occupation);
                Assert.DoesNotContain("外科主任", a.Occupation);
            }
            if (a.Gender == NpcGender.Female)
                Assert.DoesNotContain("大爷", a.Occupation);
            if (a.Gender == NpcGender.Male)
                Assert.DoesNotContain("阿姨", a.Occupation);
        }
    }

    [Fact]
    public void AppearanceGenes_DifferentiateHeightAndWidthByAgeGenderAndBuild()
    {
        var rng = new Random(951);
        var youthSlim = new NPCAgent { Id = 1, Role = AgentRole.Civilian, Gender = NpcGender.Female, Age = 14, Build = BodyBuild.Slim };
        var adultMaleAthletic = new NPCAgent { Id = 2, Role = AgentRole.Civilian, Gender = NpcGender.Male, Age = 27, Build = BodyBuild.Athletic };
        var adultMaleStocky = new NPCAgent { Id = 3, Role = AgentRole.Civilian, Gender = NpcGender.Male, Age = 42, Build = BodyBuild.Stocky };
        var seniorFemale = new NPCAgent { Id = 4, Role = AgentRole.Civilian, Gender = NpcGender.Female, Age = 68, Build = BodyBuild.Slim };

        var gYouth = AppearanceGene.Generate(rng, youthSlim);
        var gAthletic = AppearanceGene.Generate(rng, adultMaleAthletic);
        var gStocky = AppearanceGene.Generate(rng, adultMaleStocky);
        var gSenior = AppearanceGene.Generate(rng, seniorFemale);

        Assert.Equal(BodySilhouette.Youth, gYouth.Silhouette);
        Assert.Equal(BodySilhouette.AdultMale, gAthletic.Silhouette);
        Assert.Equal(BodySilhouette.Elder, gSenior.Silhouette);

        Assert.True(gYouth.HeightScale < gAthletic.HeightScale - 0.15f,
            $"少年身高({gYouth.HeightScale:F2})应明显矮于健壮青年男性({gAthletic.HeightScale:F2})");
        Assert.True(gSenior.HeightScale < gAthletic.HeightScale - 0.08f,
            $"长者女性身高({gSenior.HeightScale:F2})应低于健壮青年男性({gAthletic.HeightScale:F2})");
        Assert.True(gStocky.WidthScale > gYouth.WidthScale + 0.20f,
            $"敦实体型宽度({gStocky.WidthScale:F2})应明显大于纤瘦少年({gYouth.WidthScale:F2})");
        Assert.True(gAthletic.WidthScale > gSenior.WidthScale + 0.15f);
    }

    [Fact]
    public void CognitiveDifferentiation_YouthReactsFasterToSocialChat_SeniorMoreSkepticalAndCalmer()
    {
        var sameTraits = new AgentTraits
        {
            RiskAversion = 0.5f,
            Conformity = 0.6f,
            Altruism = 0.5f,
            AuthorityTrust = 0.6f,
            Skepticism = 0.35f,
            Resilience = 0.5f
        };

        var youth = new NPCAgent { Id = 1, Age = 15, Gender = NpcGender.Female, Traits = sameTraits, DisasterConfidence = 0.10f, Panic = 0.10f };
        var senior = new NPCAgent { Id = 2, Age = 67, Gender = NpcGender.Male, Traits = sameTraits, DisasterConfidence = 0.10f, Panic = 0.10f };

        BeliefPropagator.ApplyMessage(youth, InfoSourceType.SocialChat, 0.90f, simHour: 1f, relationTrust: 0.55f);
        BeliefPropagator.ApplyMessage(senior, InfoSourceType.SocialChat, 0.90f, simHour: 1f, relationTrust: 0.55f);

        Assert.True(youth.DisasterConfidence > senior.DisasterConfidence + 0.05f,
            $"少年社交采信({youth.DisasterConfidence:F3})应高于长者({senior.DisasterConfidence:F3})");

        // 官方广播场景：同底值下长者对官方广播采信更高
        var youth2 = new NPCAgent { Id = 3, Age = 15, Traits = sameTraits, DisasterConfidence = 0.10f };
        var senior2 = new NPCAgent { Id = 4, Age = 67, Traits = sameTraits, DisasterConfidence = 0.10f };
        BeliefPropagator.ApplyMessage(youth2, InfoSourceType.OfficialBroadcast, 0.90f, simHour: 1f);
        BeliefPropagator.ApplyMessage(senior2, InfoSourceType.OfficialBroadcast, 0.90f, simHour: 1f);
        Assert.True(senior2.DisasterConfidence > youth2.DisasterConfidence + 0.04f);

        // 群体恐慌传染：同高恐慌邻居下少年更易受群体恐慌影响，长者相对沉稳
        var panickingNeighbors = new List<NPCAgent> { new() { Panic = 0.95f }, new() { Panic = 0.90f } };
        youth.DisasterConfidence = 0.60f;
        senior.DisasterConfidence = 0.60f;
        BeliefPropagator.UpdatePanic(youth, panickingNeighbors, remainingHours: 2f, dtSec: 4f);
        BeliefPropagator.UpdatePanic(senior, panickingNeighbors, remainingHours: 2f, dtSec: 4f);
        Assert.True(youth.Panic > senior.Panic + 0.05f,
            $"少年恐慌上升({youth.Panic:F3})应高于阅历沉稳的长者({senior.Panic:F3})");
    }

    [Fact]
    public void PhysicalResistanceAndMetabolism_DifferentiateAthleticYoungAdultVsSlimSenior()
    {
        var athleticMale = new NPCAgent { Id = 1, Gender = NpcGender.Male, Age = 26, Build = BodyBuild.Athletic, Health = 1.0f };
        var slimSeniorFemale = new NPCAgent { Id = 2, Gender = NpcGender.Female, Age = 70, Build = BodyBuild.Slim, Health = 1.0f };

        Assert.True(athleticMale.MoveSpeedMultiplier > slimSeniorFemale.MoveSpeedMultiplier + 0.25f);
        Assert.True(athleticMale.PhysicalResistance > slimSeniorFemale.PhysicalResistance + 0.45f);
        Assert.True(athleticMale.PhysicalStrength > slimSeniorFemale.PhysicalStrength + 0.50f);
        Assert.True(slimSeniorFemale.InfectionSusceptibility > athleticMale.InfectionSusceptibility + 0.50f);

        // 真实代谢权衡：健壮青年耗粮偏高，纤瘦长者女性基础口粮消耗更省
        Assert.True(athleticMale.FoodConsumptionMultiplier > slimSeniorFemale.FoodConsumptionMultiplier + 0.25f);

        // 承受同等 0.30 原始灾害伤害，健壮青壮年掉血明显更少
        float dmgYoung = athleticMale.ScaleIncomingDamage(0.30f);
        float dmgSenior = slimSeniorFemale.ScaleIncomingDamage(0.30f);
        Assert.True(dmgYoung < 0.26f && dmgSenior > 0.40f,
            $"抗伤折算应明显分化：青壮={dmgYoung:F3}, 长者={dmgSenior:F3}");
    }

    [Fact]
    public void VeteranLineage_PreservesGenderAgeAndBuildAcrossGenerations()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"lineage_demo_{Guid.NewGuid():N}.json");
        try
        {
            var store = SurvivorLineageStore.LoadOrCreate(tempPath);
            var cfg1 = WorldScaleConfig.CreatePureAiTown(populationCount: 18, seed: 952, maxKols: 5);
            var eng1 = new SimulationEngine(cfg1, store, new FireDisasterModule());

            var sampleSurvivor = eng1.Agents[0];
            var expectedGender = sampleSurvivor.Gender;
            int expectedAge = sampleSurvivor.Age;
            var expectedBuild = sampleSurvivor.Build;
            string expectedName = sampleSurvivor.Name;

            var report = eng1.GenerateReport();
            // 终局报告应包含年龄段存活率对比
            Assert.True(report.TraitGroupSurvival.ContainsKey("少年群体(12-17岁)"));
            Assert.True(report.TraitGroupSurvival.ContainsKey("长者群体(55岁及以上)"));
            Assert.Contains(report.SurvivorProfiles, p => p.Name == expectedName && p.Age == expectedAge && p.Gender == expectedGender);

            store.RecordCompletedRun(eng1, report);

            // 从磁盘重新加载验证 JSON 持久化不丢性别/年龄/体型
            var reloaded = SurvivorLineageStore.LoadOrCreate(tempPath);
            var cfg2 = WorldScaleConfig.CreatePureAiTown(populationCount: 18, seed: 953, maxKols: 5);
            var eng2 = new SimulationEngine(cfg2, reloaded, new FireDisasterModule());

            var reborn = eng2.Agents.FirstOrDefault(a => a.Name == expectedName);
            Assert.NotNull(reborn);
            Assert.Equal(expectedGender, reborn!.Gender);
            Assert.Equal(expectedAge, reborn.Age);
            Assert.Equal(expectedBuild, reborn.Build);
            Assert.Equal(1, reborn.SurvivedGenerations);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task StreamingPrompt_InjectsCompactBodyProfileIntoMePayload()
    {
        var handler = new CapturePromptStreamHandler();
        using var client = new DualTrackLLMClient(messageHandler: handler);

        var elder = new NPCAgent
        {
            Id = 0,
            Name = "张桂英",
            Occupation = "退休阿姨",
            Gender = NpcGender.Female,
            Age = 68,
            Build = BodyBuild.Slim,
            Health = 0.92f,
            SuppliesDays = 2.4f
        };

        var dir = await client.DecideSingleStreamingAsync(
            elder,
            "城市特大火灾",
            currentSimHour: 2.0f,
            LLMTrack.LocalHighFreq,
            spatialContext: new { myPos = new[] { 10, 20 }, myZone = "城区" },
            crisisBoard: null,
            activeKolIntel: null,
            recentChats: null,
            recentEvents: null,
            sceneImageBase64: null,
            remainingCountdownHours: 14f,
            unaffiliatedCount: 40,
            maxKols: 5,
            archiveCatalogHint: null);

        Assert.NotNull(dir);
        Assert.Contains("\"body\":", handler.LastUserText);
        Assert.Contains("女·68岁(长者)·纤瘦", handler.LastUserText);
        Assert.Contains("体弱抗性低", handler.LastUserText);
    }
}
