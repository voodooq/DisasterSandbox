using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class EndgameAndDiplomacyTests
{
    [Fact]
    public void Disasters_RandomizeOriginAcrossSeeds_AndStayDeterministicForSameSeed()
    {
        // 不同种子下，火灾引爆后的风向与燃烧格分布应明显不同，证明不再是固定脚本套路
        var eA1 = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 1001), new FireDisasterModule());
        var eA2 = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 1001), new FireDisasterModule());
        var eB = new SimulationEngine(WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 8899), new FireDisasterModule());

        // 快速推进跨越倒计时引爆点
        for (int i = 0; i < 40; i++)
        {
            eA1.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
            eA2.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
            eB.Step(dtSec: 1.0f, simHoursPerSec: 0.7f);
        }

        // 同种子火势网格完全逐格一致（确定性可复现）
        for (int c = 0; c < eA1.Grid.FireIntensity.Length; c++)
            Assert.Equal(eA1.Grid.FireIntensity[c], eA2.Grid.FireIntensity[c], precision: 4);

        // 不同种子火势起爆与蔓延格分布显著不同（告别固定路线）
        int fireDiffCells = 0;
        for (int c = 0; c < eA1.Grid.FireIntensity.Length; c++)
            if (MathF.Abs(eA1.Grid.FireIntensity[c] - eB.Grid.FireIntensity[c]) > 0.15f)
                fireDiffCells++;

        Assert.True(fireDiffCells > 0, "不同种子下的灾难起爆火场分布应体现随机差异");
    }

    [Fact]
    public void KolSystem_AudienceFitDifferentiatesByTraitsAndRole()
    {
        var doctor = new NPCAgent
        {
            Role = AgentRole.Doctor,
            DisasterConfidence = 0.85f,
            Traits = new AgentTraits { Altruism = 0.85f, RiskAversion = 0.80f, AuthorityTrust = 0.75f, Skepticism = 0.15f }
        };
        var skeptic = new NPCAgent
        {
            Role = AgentRole.Civilian,
            DisasterConfidence = 0.15f,
            Traits = new AgentTraits { Skepticism = 0.90f, AuthorityTrust = 0.15f, Conformity = 0.25f, Altruism = 0.40f }
        };
        var looterType = new NPCAgent
        {
            Role = AgentRole.Civilian,
            DisasterConfidence = 0.70f,
            SuppliesDays = 1.0f,
            Panic = 0.75f,
            Traits = new AgentTraits { Altruism = 0.12f, RiskAversion = 0.20f, Skepticism = 0.50f }
        };

        // 医生适合秩序撤离派，对末日掠夺派与辟谣派完全免疫
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.OrderlyEvacuation) > 0.5f);
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.AnarchistLooter) < 0f);
        Assert.True(KolSystem.EvaluateAudienceFit(doctor, KolIdeology.Denialist) < 0f);

        // 极端怀疑论者适合否认辟谣派，抗拒秩序撤离派
        Assert.True(KolSystem.EvaluateAudienceFit(skeptic, KolIdeology.Denialist) > 0.5f);
        Assert.True(KolSystem.EvaluateAudienceFit(skeptic, KolIdeology.OrderlyEvacuation) < 0f);

        // 极度利己缺粮者容易被末日掠夺派拉拢
        Assert.True(KolSystem.EvaluateAudienceFit(looterType, KolIdeology.AnarchistLooter) > 0.5f);
    }

    [Fact]
    public void KolSystem_OverRecruitingDepletesSuppliesAndCausesDefectionOrStarvation()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 3030);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var kol = engine.Agents[0];
        kol.FactionSupplies = 0.2f; // 势力公粮已近乎见底

        // 安排 25 名依附该 KOL 的缺粮追随者观察断粮叛逃，另安排 5 名无补给断粮市民持续锁定不囤粮以验证最终饿死结算
        for (int i = 10; i < 40; i++)
        {
            var f = engine.Agents[i];
            f.IsKol = false;
            f.FollowingKolId = i < 35 ? kol.Id : null;
            f.Allegiance = i < 35 ? 0.20f : 0f;
            f.SuppliesDays = i < 35 ? 0.05f : 0f;
            f.Health = i < 35 ? 0.70f : 0.45f;
            f.CurrentAction = ActionType.LiveNormally;
            f.ActionLockTimer = 999f;
        }

        // 按校准后的真实昼夜生理断粮速率推进 40 模拟小时（160 步 × 0.25h），观察断粮叛逃与最终饿死
        for (int s = 0; s < 160; s++)
        {
            for (int i = 35; i < 40; i++)
            {
                engine.Agents[i].SuppliesDays = 0f;
                engine.Agents[i].CurrentAction = ActionType.LiveNormally;
            }
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.25f);
        }

        int starvedDeaths = engine.Agents.Count(a => !a.IsAlive && a.CauseOfDeath == DeathCause.Starvation);

        Assert.True(engine.Kols.TotalStarvationDefections > 0,
            $"势力断粮应引发追随者叛逃，实际叛逃数: {engine.Kols.TotalStarvationDefections}");
        Assert.True(starvedDeaths > 0,
            $"彻底断粮且无补给的市民应出现饿死记录，实际饿死数: {starvedDeaths}");
    }

    [Fact]
    public void KolSystem_FormsAlliancesAndExecutesSabotages()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 确保存在多个不同阵营 KOL（秩序撤离 + 囤货固守可结盟，否认/掠夺互相陷害）
        engine.AppointPlayerKol(5, KolIdeology.AnarchistLooter, "抢光物资才能活！");
        engine.AppointPlayerKol(8, KolIdeology.FortifyAndHoard, "囤够干粮死守社区！");

        // 推进足够多轮外交周期（每 13s 一次，推进 260s = 20 轮外交博弈）
        for (int s = 0; s < 260; s++)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.04f);

        Assert.True(engine.Kols.TotalAlliancesFormed > 0,
            $"相容派系 KOL 应至少缔结 1 次同盟，实际: {engine.Kols.TotalAlliancesFormed}");
        Assert.True(engine.Kols.TotalSabotagesExecuted > 0,
            $"对立阵营 KOL 应至少发动 1 次互相陷害，实际: {engine.Kols.TotalSabotagesExecuted}");
    }

    [Fact]
    public void Endgame_AllDeadTriggersDisasterVictoryImmediately()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 5150);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 模拟极端灭绝场景：所有市民生命值归零（倒计时远未结束）
        foreach (var a in engine.Agents)
        {
            a.Health = 0f;
            a.CurrentAction = ActionType.Dead;
            a.CauseOfDeath = DeathCause.AlienStrike;
        }

        engine.Step(dtSec: 0.5f);

        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.DisasterVictory, engine.EndState);
        Assert.Equal(0, engine.AliveCount);

        var report = engine.GenerateReport();
        Assert.Equal(SimulationEndState.DisasterVictory, report.EndState);
        Assert.Equal(0, report.Survivors);
        Assert.Empty(report.SurvivorProfiles);
        Assert.NotEmpty(report.FinalCasualties);
        Assert.Contains("灾难一方获胜", report.FormatConsoleSummary());
    }

    [Fact]
    public void Endgame_TimeUpWithAliveAgentsTriggersSurvivorsVictoryAndListsSurvivors()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 6060);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 给一批位于北山安全区的市民充足口粮，确保时间走完时存在明确幸存者
        for (int i = 0; i < 15; i++)
        {
            var s = engine.Agents[i];
            s.X = 0f;
            s.Z = engine.Layout.SafeZoneZ - 12f;
            s.SuppliesDays = 25f;
            s.Health = 1.0f;
        }

        int guard = 0;
        while (!engine.IsCompleted && guard++ < 500)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.4f);

        Assert.True(engine.IsCompleted);
        Assert.Equal(SimulationEndState.SurvivorsVictory, engine.EndState);
        Assert.True(engine.AliveCount > 0);

        var report = engine.GenerateReport();
        Assert.Equal(SimulationEndState.SurvivorsVictory, report.EndState);
        Assert.Equal(engine.AliveCount, report.Survivors);
        Assert.Equal(report.Survivors, report.SurvivorProfiles.Count);
        Assert.NotEmpty(report.TopFactions);
        Assert.Contains("人类文明幸存", report.FormatConsoleSummary());
    }

    [Fact]
    public void NpcIdentity_GeneratesUniqueChineseNamesAndRichOccupations()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 4821);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var uniqueNames = new HashSet<string>();
        var uniqueOccupations = new HashSet<string>();
        foreach (var a in engine.Agents)
        {
            Assert.False(string.IsNullOrWhiteSpace(a.Name));
            Assert.DoesNotContain("NPC-", a.Name);
            Assert.False(string.IsNullOrWhiteSpace(a.Occupation));
            uniqueNames.Add(a.Name);
            uniqueOccupations.Add(a.Occupation);
        }

        // 1,000 人全部拥有唯一中文姓名且涵盖至少 20 种真实社会职业
        Assert.Equal(engine.Agents.Count, uniqueNames.Count);
        Assert.True(uniqueOccupations.Count >= 20, $"应涵盖至少 20 种细分职业，实际 {uniqueOccupations.Count}");
    }

    [Fact]
    public void Vehicle_ConsumesFuelAndForcesPassengersToWalkWhenEmpty()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4242);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var v = engine.Vehicles[0];
        v.IsAbandoned = false;
        v.IsDestroyed = false;
        v.Fuel = 0.6f; // 极少余油，几秒内必然耗尽
        var p = engine.Agents.First(a => a.CanDriveVehicle);
        p.VehicleId = v.Id;
        v.PassengerIds.Add(p.Id);

        for (int i = 0; i < 16; i++)
        {
            engine.Step(dtSec: 0.5f);
            if (v.OutOfFuel) break;
        }

        Assert.True(v.OutOfFuel, "载具行驶耗尽汽油后应标记 OutOfFuel");
        Assert.True(v.IsAbandoned, "没油抛锚后载具应停止行动");
        Assert.Equal(0f, v.Fuel, precision: 3);
        Assert.Null(p.VehicleId);
        Assert.Empty(v.PassengerIds);
    }

    [Fact]
    public void Vehicles_KeepMovingDuringPeacefulPrecursor_AndChangeLaneAroundAbandonedCar()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 4244, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 1. 没人驾驶的车辆绝不自己跑、也不烧油抛锚
        for (int i = 0; i < 60; i++)
            engine.Step(dtSec: 0.5f, simHoursPerSec: 0.01f);

        Assert.Equal(0, engine.Vehicles.Count(v => v.IsAbandoned));
        Assert.All(engine.Vehicles, v => Assert.Equal(0f, v.CurrentSpeedMps));

        // 2. 构造双车道前车抛锚 + 后车由成年人驾驶场景，验证有人驾驶后车自动变道超车绕行不被堵死
        int twoLaneEdge = Enumerable.Range(0, engine.Roads.Edges.Count)
            .First(e => engine.Roads.Edges[e].Lanes >= 2 && engine.Roads.Edges[e].LengthMeters >= 40f);
        var blocker = engine.Vehicles[0];
        var follower = engine.Vehicles[1];
        for (int i = 2; i < engine.Vehicles.Count; i++)
            if (engine.Vehicles[i].CurrentEdgeId == twoLaneEdge)
                engine.Vehicles[i].CurrentEdgeId = (twoLaneEdge + 1) % engine.Roads.Edges.Count;

        blocker.CurrentEdgeId = twoLaneEdge;
        blocker.LaneSlot = 0;
        blocker.EdgeProgress = 0.65f;
        blocker.IsAbandoned = true;
        blocker.CurrentSpeedMps = 0f;

        var driver = engine.Agents.First(a => a.CanDriveVehicle);
        follower.CurrentEdgeId = twoLaneEdge;
        follower.LaneSlot = 0;
        follower.EdgeProgress = 0.48f;
        follower.IsAbandoned = false;
        follower.Fuel = follower.MaxFuel;
        follower.PassengerIds.Clear();
        follower.TryBoardPassenger(driver.Id);
        driver.VehicleId = follower.Id;
        driver.CurrentAction = ActionType.LiveNormally;

        engine.Step(dtSec: 0.25f, simHoursPerSec: 0.01f);
        Assert.Equal(1, follower.LaneSlot);
        Assert.True(follower.CurrentSpeedMps > 2.0f, "有人驾驶的后车应自动切换至空车道绕开抛锚车辆");
    }

    [Fact]
    public void Vehicle_RamsAndKnocksBackZombiesAtHighSpeed()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4343);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        var v = engine.Vehicles[0];
        var driver = engine.Agents.First(a => a.CanDriveVehicle && a.Id != 10);
        v.IsAbandoned = false;
        v.IsDestroyed = false;
        v.Fuel = v.MaxFuel;
        v.EdgeProgress = 0.25f;
        v.TurnBlend = 1f;
        v.PassengerIds.Clear();
        v.TryBoardPassenger(driver.Id);
        driver.VehicleId = v.Id;
        driver.CurrentAction = ActionType.LiveNormally;
        // 清理同路段前方近距离车辆，避免测试受特定随机种子偶发贴脸堵车干扰
        for (int i = 1; i < engine.Vehicles.Count; i++)
        {
            if (engine.Vehicles[i].CurrentEdgeId == v.CurrentEdgeId && engine.Vehicles[i].EdgeProgress > v.EdgeProgress)
                engine.Vehicles[i].EdgeProgress = 0.05f;
        }
        var (vx, vz, hx, hz) = engine.Roads.SampleVehiclePose(v.CurrentEdgeId, v.EdgeProgress, v.LaneSlot);
        v.X = vx; v.Z = vz; v.HeadingX = hx; v.HeadingZ = hz;

        // 将一名僵尸放到行驶车辆正前方 1.8m 处
        var z = engine.Agents[10];
        z.IsZombie = true;
        z.X = v.X + v.HeadingX * 1.8f;
        z.Z = v.Z + v.HeadingZ * 1.8f;

        for (int i = 0; i < 4; i++)
            engine.Step(dtSec: 0.25f);

        Assert.True(v.ZombiesRammed >= 1, $"高速车辆应撞开前方拦路僵尸，实际撞击数: {v.ZombiesRammed}");
    }

    [Fact]
    public void Pedestrian_LeavesRoadToFleeImmediateDanger()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 4444);
        var engine = new SimulationEngine(cfg, new ZombieDisasterModule());

        // 隔离随机路过车辆（避免路过车辆在 StepVehicles 阶段直接把测试僵尸撞飞碾死或把测试行人顺路载走）
        foreach (var v in engine.Vehicles)
        {
            v.PassengerIds.Clear();
            v.IsAbandoned = true;
        }

        var npc = engine.Agents[12];
        npc.VehicleId = null;
        npc.InSafeZone = false;
        npc.CurrentAction = ActionType.LiveNormally;
        int origEdge = npc.WalkEdgeId;

        // 在行人身旁 4.5m 处放一只近身僵尸，验证行人立刻脱离原道路灵活逃跑
        var z = engine.Agents[20];
        z.VehicleId = null;
        z.IsZombie = true;
        z.X = npc.X + 4.5f;
        z.Z = npc.Z;

        engine.Step(dtSec: 0.25f);

        Assert.True(origEdge >= 0);
        Assert.Equal(-1, npc.WalkEdgeId);
    }

    [Fact]
    public void KolSystem_RespectsConfiguredMaxKolsLimit()
    {
        // 默认上限为 5，自定义上限为 3 时严格不超限
        var defaultCfg = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 5001);
        Assert.Equal(5, defaultCfg.MaxKols);

        var cfg3 = WorldScaleConfig.FromPreset(WorldPreset.MediumCity, seed: 5001, maxKols: 3);
        var engine = new SimulationEngine(cfg3, new FireDisasterModule());
        for (int i = 0; i < 120; i++)
            engine.Step(dtSec: 1.0f);

        int aliveKols = engine.Agents.Count(a => a.IsAlive && a.IsKol);
        Assert.InRange(aliveKols, 1, 3);
    }

    [Fact]
    public void CraftedTool_ExtinguishesFireAndRefuelsStrandedVehicle()
    {
        var cfg = WorldScaleConfig.FromPreset(WorldPreset.SmallTown, seed: 5002);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var npc = engine.Agents[5];
        npc.VehicleId = null;
        int cell = engine.Grid.ToCellIndex(npc.X, npc.Z);
        engine.Grid.FireIntensity[cell] = 0.70f;

        // 安排一辆没油抛锚车停在 NPC 旁边（并将其他车设为满员避免测试期间 NPC 顺手搭走别的车）
        for (int i = 1; i < engine.Vehicles.Count; i++) engine.Vehicles[i].IsAbandoned = true;
        var v = engine.Vehicles[0];
        v.X = npc.X + 2f;
        v.Z = npc.Z + 2f;
        v.Fuel = 0f;
        v.OutOfFuel = true;
        v.IsAbandoned = true;
        v.IsDestroyed = false;

        // AI 自由发明任意名称的工具（含灭火与现场补油物理效应）
        var customTool = new CraftedTool
        {
            Name = "自制苏打灭火兼抽油泵",
            Description = "利用高压容器与耐油软管改装的多用途应急装置",
            CreatorName = npc.Name,
            CreatorOccupation = npc.Occupation,
            FireSuppression = 0.90f,
            MobilityUtility = 0.85f
        };
        Assert.True(engine.EquipAndBroadcastTool(npc, customTool));

        engine.Step(dtSec: 1.0f);

        Assert.True(engine.Grid.FireIntensity[cell] < 0.70f, "自制灭火工具应显著压低脚下火势");
        Assert.False(v.OutOfFuel, "自制补油工具应成功给附近抛锚车辆现场加油重启");
        Assert.False(v.IsAbandoned);
        Assert.True(v.Fuel > 10f);
        Assert.True(engine.Kols.TotalToolsCrafted >= 1);
    }

    [Fact]
    public void DualTrackLLMClient_ParsesOpenDoctrineCraftToolAndDiplomacyJson()
    {
        const string fakeResp = """
        {
          "choices": [{
            "message": {
              "content": "{\"decisions\":[{\"id\":0,\"speech\":\"大家跟我造防爆盾！\",\"monologue\":\"必须靠技术自救\",\"broadcastConfidence\":0.9,\"evacuateBias\":0.2,\"fortifyBias\":0.5,\"doctrineName\":\"铁壁工程自救社\",\"manifesto\":\"以工代赈，筑墙抗灾！\",\"craftTool\":{\"name\":\"铆接钢板防爆盾\",\"desc\":\"废钢板配水管握把\",\"fire\":0.2,\"medical\":0.1,\"combat\":0.4,\"shield\":0.95,\"mobility\":0.0},\"diplomacy\":{\"action\":\"ally\",\"targetId\":10,\"reason\":\"互补物资\"}}]}"
            }
          }]
        }
        """;

        var parsed = new Dictionary<int, LLMDirective>();
        Core.LLMBridge.DualTrackLLMClient.ParseCompletionJson(fakeResp, 5.0f, parsed);

        Assert.True(parsed.TryGetValue(0, out var dir));
        Assert.Equal("铁壁工程自救社", dir!.ProposedDoctrineName);
        Assert.Equal("以工代赈，筑墙抗灾！", dir.ProposedManifesto);
        Assert.NotNull(dir.InventedTool);
        Assert.Equal("铆接钢板防爆盾", dir.InventedTool!.Name);
        Assert.True(dir.InventedTool.BlastShielding > 0.75f);
        Assert.NotNull(dir.DiplomacyOrder);
        Assert.Equal("ally", dir.DiplomacyOrder!.Value.Action);
        Assert.Equal(10, dir.DiplomacyOrder.Value.TargetKolId);
    }

    [Fact]
    public async Task DualTrackLLMClient_SendsMultimodalVisionAndFallsBackToTextWhenUnsupported()
    {
        int calls = 0;
        bool sawImageUrl = false;
        bool secondCallWasTextOnly = false;

        var handler = new VisionFallbackMockHandler(async req =>
        {
            calls++;
            string body = await req.Content!.ReadAsStringAsync();
            if (calls == 1)
            {
                sawImageUrl = body.Contains("\"image_url\"") && body.Contains("data:image/jpeg;base64,ZmFrZV9qcGc=");
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
            }

            secondCallWasTextOnly = !body.Contains("\"image_url\"");
            const string okJson = """
            {"choices":[{"message":{"content":"{\"decisions\":[{\"id\":3,\"replyToId\":0,\"sticker\":\"fire_panic\",\"visualNote\":\"看到路口冒黑烟\",\"speech\":\"@陈志强 前面着火堵死啦！\",\"monologue\":\"必须绕路\",\"broadcastConfidence\":0.9}]}"}}]}
            """;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(okJson, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using var client = new Core.LLMBridge.DualTrackLLMClient(
            local: new Core.LLMBridge.LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "qwen4-35b", Timeout = TimeSpan.FromSeconds(5) },
            messageHandler: handler);

        var npc = new NPCAgent { Id = 3, Name = "林浩然", Occupation = "外卖骑手" };
        var res = await client.DecideBatchAsync(
            new[] { npc }, "城市特大火灾", 4.0f,
            Core.LLMBridge.LLMTrack.LocalHighFreq,
            sceneImageBase64: "ZmFrZV9qcGc=");

        Assert.Equal(2, calls);
        Assert.True(sawImageUrl, "首次请求应携带标准 OpenAI 多模态 image_url");
        Assert.True(secondCallWasTextOnly, "400 不支持图片时应自动无感降级为纯文本重试");
        Assert.True(res.TryGetValue(3, out var dir));
        Assert.Equal(0, dir!.ReplyToNpcId);
        Assert.Equal("fire_panic", dir.StickerId);
        Assert.Equal("看到路口冒黑烟", dir.VisualObservation);
    }

    [Fact]
    public void PureAiMode_DisablesFormulaActionsAndAutoKols_OnlyObeysAiDirectDecisions()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 50, seed: 7001, maxKols: 5);
        Assert.True(cfg.PureAiMode);
        Assert.Equal(50, cfg.PopulationCount);

        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        Assert.Equal(0, engine.Agents.Count(a => a.IsKol));

        // 即使提高灾难确信度并推进 30 秒，纯 AI 模式下绝不触发 Utility 公式偷偷改动作，也不由系统强刷 KOL
        engine.Agents[0].DisasterConfidence = 0.95f;
        engine.Agents[1].DisasterConfidence = 0.95f;
        for (int i = 0; i < 30; i++)
            engine.Step(dtSec: 1.0f);

        Assert.Equal(0, engine.Agents.Count(a => a.IsKol));
        Assert.Equal(ActionType.LiveNormally, engine.Agents[0].CurrentAction);
        Assert.Equal(ActionType.LiveNormally, engine.Agents[1].CurrentAction);

        // 只有由 AI 亲自拍板后才改变动作、自主崛起 KOL 与自主站队
        engine.ApplyAiActionDecision(engine.Agents[0], ActionType.FortifyShelter, "stay");
        Assert.Equal(ActionType.FortifyShelter, engine.Agents[0].CurrentAction);
        Assert.Equal(1, engine.Agents[0].AiDecisionCount);

        Assert.True(engine.Kols.TryPromoteByAiWill(engine.Agents[0], "星火自救公社", "人人出力共渡难关！", null, engine.Agents, engine.ElapsedSimHours, engine.Grid));
        Assert.True(engine.Agents[0].IsKol);
        Assert.Equal("星火自救公社", KolSystem.GetKolDoctrineTitle(engine.Agents[0]));

        Assert.True(engine.Kols.ApplyAiFollowChoice(engine.Agents[1], engine.Agents[0].Id, engine.Agents, engine.ElapsedSimHours));
        Assert.Equal(engine.Agents[0].Id, engine.Agents[1].FollowingKolId);
    }

    [Fact]
    public void PureAiMode_ParsesPersonaChosenActionBecomeKolAndFollowChoice()
    {
        const string json = """
        {
          "choices": [{
            "message": {
              "content": "{\"decisions\":[{\"id\":7,\"persona\":\"果断执拗的急诊大夫，宁可冒险也要救下路边伤员\",\"chosenAction\":\"HelpOthers\",\"targetIntent\":\"hospital\",\"becomeKol\":true,\"followKolId\":-2,\"doctrineName\":\"医院红十字防线\",\"manifesto\":\"伤员都来医院集合！\",\"speech\":\"所有人跟我回医院抢救物资！\",\"monologue\":\"不能丢下病房里的急救药\",\"sticker\":\"medic_heart\"}]}"
            }
          }]
        }
        """;

        var map = new Dictionary<int, LLMDirective>();
        Core.LLMBridge.DualTrackLLMClient.ParseCompletionJson(json, 3.0f, map);

        Assert.True(map.TryGetValue(7, out var dir));
        Assert.Contains("急诊大夫", dir!.ProposedPersona);
        Assert.Equal(ActionType.HelpOthers, dir.ChosenAction);
        Assert.Equal("hospital", dir.TargetIntent);
        Assert.True(dir.WantBecomeKol);
        Assert.Null(dir.WantFollowKolId); // -2 表示维持现状不改变
        Assert.Equal("医院红十字防线", dir.ProposedDoctrineName);
    }

    private sealed class VisionFallbackMockHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> _fn;
        public VisionFallbackMockHandler(Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) => _fn(request);
    }
}
