using System.Net;
using System.Net.Http;
using System.Text;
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
/// 城郊固定停机坪 + 8 座应急直升机（每局 1 架次）全套物理与跨代留痕联动测试：
/// 1) 彻底移除四边自动脱离：贴近北/南/东/西边界不再免费脱离城市；
/// 2) 增量加油检修 + 8 座稀缺上限 + 平坦地形无穿模；
/// 3) 防前期 1 人误起飞（CountdownHours > 4h 未满员停留 ReadyBoarding）；
/// 4) 满员 8/8 或临爆 <= 4h 启动 1.2h 引擎预热倒计时 -> 正式起飞脱离且停机坪永久清空；
/// 5) 极端打击毁机迫降：舱内乘客承受真实伤害并强制下机，不变成无敌掩体；
/// 6) 乘机脱离与跨代留痕（entrusted_note）完整打通：受托乘客起飞后手记 Integrity=1.0 完整入馆。
/// </summary>
public sealed class EvacuationHelipadTests
{
    [Fact]
    public void MapBorders_NoLongerAutoEscape_AndHelipadTerrainIsFlatAndBuildingFree()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 6101, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        float half = cfg.MapSizeMeters * 0.5f;

        // 1. 验证四边边界即使携足粮且处于 Evacuate，也不再免费自动脱离城市
        (float X, float Z, string Landmark)[] borderSamples =
        {
            (0f, -half * 0.94f, "north_camp"),
            (0f,  half * 0.94f, "south_gate"),
            ( half * 0.94f, engine.Layout.UrbanCenterZ, "east_suburb"),
            (-half * 0.94f, engine.Layout.UrbanCenterZ, "west_suburb")
        };

        for (int i = 0; i < borderSamples.Length; i++)
        {
            var a = engine.Agents[i];
            a.VehicleId = null;
            a.SuppliesDays = 4.0f;
            a.X = borderSamples[i].X;
            a.Z = borderSamples[i].Z;
            a.CurrentAction = ActionType.Evacuate;
            a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = borderSamples[i].Landmark };
        }

        for (int s = 0; s < 10; s++)
            engine.Step(0.2f, simHoursPerSec: 0.05f);

        for (int i = 0; i < borderSamples.Length; i++)
            Assert.False(engine.Agents[i].HasEscapedRegion, $"四边边界({borderSamples[i].Landmark})已取消免费自动脱离，必须乘机脱离");

        // 2. 验证停机坪地形绝对平坦且无建筑穿模
        float padY = engine.Helipad.BaseY;
        Assert.Equal(padY, engine.Layout.SampleTerrainHeight(engine.Helipad.X + 12f, engine.Helipad.Z), precision: 2);
        Assert.Equal(padY, engine.Layout.SampleTerrainHeight(engine.Helipad.X, engine.Helipad.Z - 12f), precision: 2);
        Assert.False(engine.Layout.IsInsideAnyBuilding(engine.Helipad.X, engine.Helipad.Z, padding: 12f));
    }

    [Fact]
    public void Helipad_IncrementalRefuel_PreventsEarlySoloLaunch_AndLaunchesOnFull8Seats()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 14, seed: 6102, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        Assert.Equal(EvacAircraftState.StandbyRefueling, engine.Helipad.State);
        Assert.Equal(35f, engine.Helipad.FuelPercent);
        Assert.False(engine.Helipad.IsInspected);

        // 安排 2 名带机动工具的 NPC 前往停机坪协作增量加油并检修（35% + 35% + 35% = 100% 且检修完成）
        for (int i = 0; i < 2; i++)
        {
            var tech = engine.Agents[i];
            tech.VehicleId = null;
            tech.X = engine.Helipad.X + i * 3f;
            tech.Z = engine.Helipad.Z;
            tech.EquippedTool = new CraftedTool { Name = "应急燃油泵", MobilityUtility = 0.8f, Durability = 1.0f };
            engine.ApplyAiActionDecision(tech, ActionType.Evacuate, "helipad", new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark, Landmark = "helipad", Style = RouteStyle.ShortcutOffroad
            });
        }

        // 第 1 步两人协作把油从 35% 补满到 100% 且完成检修；油满检毕后第 2 步两人都完成登机
        engine.Step(0.5f, simHoursPerSec: 0.1f);
        Assert.Equal(100f, engine.Helipad.FuelPercent);
        Assert.True(engine.Helipad.IsInspected);
        Assert.Equal(EvacAircraftState.ReadyBoarding, engine.Helipad.State);
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.Equal(2, engine.Helipad.BoardedNpcIds.Count);
        Assert.True(engine.Agents[0].IsBoardedEvacAircraft);

        // 防前期 1~2 人误起飞：此时 CountdownHours 远大于 4h 且未满 8 人，推进多步仍停留在 ReadyBoarding，绝不提前偷跑！
        Assert.True(engine.RemainingCountdownHours > 10f);
        for (int s = 0; s < 12; s++)
            engine.Step(0.5f, simHoursPerSec: 0.2f);
        Assert.Equal(EvacAircraftState.ReadyBoarding, engine.Helipad.State);
        Assert.False(engine.Agents[0].HasEscapedRegion);

        // 再派 7 名市民赶往停机坪（总计 9 人，核载上限 8 人 -> 第 9 人必须被满员挡在舱外！）
        for (int i = 2; i < 9; i++)
        {
            var pax = engine.Agents[i];
            pax.VehicleId = null;
            pax.X = engine.Helipad.X + (i - 5) * 2f;
            pax.Z = engine.Helipad.Z + 3f;
            engine.ApplyAiActionDecision(pax, ActionType.Evacuate, "helipad", new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark, Landmark = "helipad", Style = RouteStyle.ShortcutOffroad
            });
        }

        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.Equal(8, engine.Helipad.BoardedNpcIds.Count);
        Assert.Equal(EvacAircraftState.WarmingUp, engine.Helipad.State); // 满员 8/8 立即启动 1.2h 引擎预热倒计时！
        Assert.False(engine.Agents[8].IsBoardedEvacAircraft); // 第 9 人未能登机

        // 推进模拟时间完成 1.2h 引擎预热 -> 直升机起飞脱离城市，停机坪永久清空！
        for (int s = 0; s < 30 && engine.Helipad.State != EvacAircraftState.Departed; s++)
            engine.Step(0.5f, simHoursPerSec: 0.25f);

        Assert.Equal(EvacAircraftState.Departed, engine.Helipad.State);
        Assert.Equal(8, engine.Helipad.DepartedNpcIds.Count);
        Assert.Equal(8, engine.EscapedRegionCount);
        Assert.Empty(engine.Helipad.BoardedNpcIds);
        for (int i = 0; i < 8; i++)
        {
            Assert.True(engine.Agents[i].HasEscapedRegion);
            Assert.False(engine.Agents[i].IsBoardedEvacAircraft);
        }
        // 停机坪已清空，第 9 人无法再登机脱离
        Assert.False(engine.Agents[8].HasEscapedRegion);
    }

    [Fact]
    public void Helipad_LaunchesInUrgentWindow_AndTransfersEntrustedRelicToArchiveIntact()
    {
        string tmpRelic = Path.Combine(Path.GetTempPath(), $"heli_relic_{Guid.NewGuid():N}.json");
        try
        {
            var bank = CivilizationRelicBank.LoadOrCreate(tmpRelic);
            var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 8, seed: 6103, maxKols: 2);
            var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() }) { RelicBank = bank };

            // 先准备满油且检修就绪，仅 1 名乘客登机
            engine.Helipad.FuelPercent = 100f;
            engine.Helipad.IsInspected = true;
            engine.Helipad.State = EvacAircraftState.ReadyBoarding;

            var passenger = engine.Agents[0];
            passenger.VehicleId = null;
            passenger.X = engine.Helipad.X;
            passenger.Z = engine.Helipad.Z;
            engine.ApplyAiActionDecision(passenger, ActionType.Evacuate, "helipad", new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark, Landmark = "helipad"
            });
            engine.Step(0.2f, simHoursPerSec: 0.05f);
            Assert.True(passenger.IsBoardedEvacAircraft);

            // 留城者在停机坪旁（10m 内）将遗言手记托付给即将乘机起飞的乘客
            var stayer = engine.Agents[1];
            stayer.VehicleId = null;
            stayer.X = engine.Helipad.X + 8f;
            stayer.Z = engine.Helipad.Z;
            Assert.True(engine.ApplyNpcLegacyAction(stayer, new LegacyActionOrder(
                RelicCarrierType.EntrustedNote,
                "请把这份灾难观测手记带出城市交给后人！",
                passenger.Id)));

            // 推进至临爆窗口（CountdownHours <= 4.0h），即使只有 1 人也启动预热并成功起飞脱离！
            while (engine.RemainingCountdownHours > 3.5f)
                engine.Step(1.0f, simHoursPerSec: 4.0f);

            for (int s = 0; s < 30 && engine.Helipad.State != EvacAircraftState.Departed; s++)
                engine.Step(0.5f, simHoursPerSec: 0.25f);

            Assert.Equal(EvacAircraftState.Departed, engine.Helipad.State);
            Assert.True(passenger.HasEscapedRegion);

            // 终局结算：受托乘客乘机脱离后，手记以 Integrity = 1.0 且 IsCatalogedInArchive = true 完整入馆！
            stayer.Health = 0f; // 留城作者后来阵亡，但托付手记已随乘客飞离
            var summary = bank.SettleCompletedRun(1, "特大火灾", engine.Agents, engine.CurrentRunCreatedRelics, seed: 6103);
            Assert.Single(summary.SettledRelics);
            Assert.Equal(1.0f, summary.SettledRelics[0].Integrity);
            Assert.True(summary.SettledRelics[0].IsCatalogedInArchive);
            Assert.Equal(1, bank.CatalogedCount);
        }
        finally
        {
            if (File.Exists(tmpRelic)) File.Delete(tmpRelic);
        }
    }

    [Fact]
    public void Helipad_ExtremeHazardDestroysAircraft_InjuresAndEjectsPassengers()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 8, seed: 6104, maxKols: 2);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        // 在油满检毕前，即使市民冲到停机坪也不能先坐进去，必须先完成检修和加油！
        var earlyPax = engine.Agents[0];
        earlyPax.VehicleId = null;
        earlyPax.Health = 1.0f;
        earlyPax.X = engine.Helipad.X;
        earlyPax.Z = engine.Helipad.Z;
        engine.ApplyAiActionDecision(earlyPax, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "helipad"
        });
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.False(earlyPax.IsBoardedEvacAircraft, "未完成检修和加满油 100% 之前严禁登机");

        // 油满检毕后顺利登机
        engine.Helipad.FuelPercent = 100f;
        engine.Helipad.IsInspected = true;
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(earlyPax.IsBoardedEvacAircraft);

        // 在停机坪网格施加极端高危烈焰/冲击场，持续损耗机身直至报废
        int padCell = engine.Grid.ToCellIndex(engine.Helipad.X, engine.Helipad.Z);
        for (int s = 0; s < 60 && engine.Helipad.State != EvacAircraftState.Destroyed; s++)
        {
            engine.Grid.FireIntensity[padCell] = 1.0f;
            engine.Grid.AnomalyHazard[padCell] = 1.0f;
            engine.Step(0.5f, simHoursPerSec: 0.02f);
        }

        Assert.Equal(EvacAircraftState.Destroyed, engine.Helipad.State);
        Assert.False(earlyPax.IsBoardedEvacAircraft); // 强制下机，绝不变无敌掩体
        Assert.False(earlyPax.HasEscapedRegion);
        Assert.True(earlyPax.Health < 0.90f, $"毁机迫降应造成真实物理伤害，当前血量={earlyPax.Health:F2}");
        Assert.Empty(engine.Helipad.BoardedNpcIds);
    }

    [Fact]
    public async Task Helipad_Final5HourWindow_RequiresRepairBeforeBoarding_AndBlocksKolsAndKeySolvers()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 6105, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });
        engine.InstallCrisisPlan(CrisisSolutionPlan.CreateRandomizedFallback("测试天灾", engine.Agents, 6105));

        // 1. 倒计时 > 5.0h 时，最后 5 小时窗口尚未开放
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(engine.RemainingCountdownHours > EvacuationHelipad.BoardingWindowCountdownHours);
        Assert.False(engine.Helipad.FinalWindowAnnounced);

        // 2. 推进至倒计时 <= 5.0h 且危机仍未化解：开启最后 5.0h 自发抢修抢座窗口
        while (engine.RemainingCountdownHours > 4.6f)
            engine.Step(1.0f, simHoursPerSec: 4.0f);
        Assert.True(engine.Helipad.FinalWindowAnnounced);

        // 3. 构造 3 类禁登机核心人物 + 1 位普通市民
        var kol = engine.Agents[0];
        kol.IsKol = true;

        var contributor = engine.Agents[1];
        contributor.CrisisContributionsCount = 1;

        var keySpecialist = engine.Agents.First(a => a.Id > 1 && CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));
        keySpecialist.KnownClues.Clear();
        keySpecialist.KnownClues.Add("线索1");
        keySpecialist.KnownClues.Add("线索2");
        keySpecialist.KnownClues.Add("线索3");

        var ordinary = engine.Agents.First(a => a.Id > 1 && a.Id != keySpecialist.Id && !CrisisSolutionPlan.IsSpecialistOccupation(a.Occupation));

        // 校验资格判定与 AI Prompt 注入内容
        Assert.True(EvacuationHelipad.IsRestrictedFromBoarding(kol, crisisStillActive: true, out _));
        Assert.True(EvacuationHelipad.IsRestrictedFromBoarding(contributor, crisisStillActive: true, out _));
        Assert.True(EvacuationHelipad.IsRestrictedFromBoarding(keySpecialist, crisisStillActive: true, out _));
        Assert.False(EvacuationHelipad.IsRestrictedFromBoarding(ordinary, crisisStillActive: true, out _));

        var mockHandler = new HelipadBriefCaptureHandler();
        var client = new DualTrackLLMClient(
            new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock-local", Timeout = TimeSpan.FromSeconds(5) },
            new LLMTrackEndpoint(),
            mockHandler);

        // 普通市民收到“最后5小时·停机坪抢修与抢座”及“必须先赶去检修并加满油100%才能登机”提示
        var ordBrief = new { evacHub = engine.Helipad.BuildBriefForAi(engine.RemainingCountdownHours, ordinary, crisisStillActive: true) };
        await client.DecideSingleStreamingAsync(
            ordinary, "测试天灾", engine.ElapsedSimHours, LLMTrack.LocalHighFreq,
            ordBrief, null, null, null, null, null, engine.RemainingCountdownHours, 24, 3, null);
        Assert.Contains("必须先赶去检修并加满油100%才能登机", mockHandler.LastRequestBody);
        Assert.DoesNotContain("voteHeliSeatNpcId", mockHandler.LastRequestBody);

        // KOL 收到“核心职责：禁止前往停机坪坐直升机”提示
        var kolBrief = new { evacHub = engine.Helipad.BuildBriefForAi(engine.RemainingCountdownHours, kol, crisisStillActive: true) };
        await client.DecideSingleStreamingAsync(
            kol, "测试天灾", engine.ElapsedSimHours, LLMTrack.LocalHighFreq,
            kolBrief, null, null, null, null, null, engine.RemainingCountdownHours, 24, 3, null);
        Assert.Contains("禁止前往停机坪坐直升机", mockHandler.LastRequestBody);

        // 4. 物理强校验：直升机未检修/未满油时，即使普通市民站在停机坪也不允许直接登机
        ordinary.VehicleId = null;
        ordinary.SuppliesDays = 0.1f; // 口粮不足以单人加满油
        ordinary.X = engine.Helipad.X;
        ordinary.Z = engine.Helipad.Z;
        engine.ApplyAiActionDecision(ordinary, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "helipad"
        });
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.False(engine.Helipad.IsFuelAndCheckReady);
        Assert.False(ordinary.IsBoardedEvacAircraft, "未检修且未满油 100% 时绝不允许提前坐上直升机");

        // 5. 由多位普通市民合力把油加满至 100% 并完成自检后：
        //    KOL / 已解题功臣 / 持多条线索的关键专家即便亲赴停机坪也严禁登机，只有普通市民顺利登机！
        var helpers = engine.Agents
            .Where(a => a.Id != kol.Id && a.Id != contributor.Id && a.Id != keySpecialist.Id && a.Id != ordinary.Id && !EvacuationHelipad.CanInspectAircraft(a))
            .Take(4)
            .ToList();
        Assert.Equal(4, helpers.Count);
        foreach (var h in helpers)
        {
            h.EquippedTool = null;
            h.VehicleId = null;
            h.SuppliesDays = 2.5f;
            h.X = engine.Helipad.X + 2f;
            h.Z = engine.Helipad.Z;
            engine.ApplyAiActionDecision(h, ActionType.Evacuate, "helipad", new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark, Landmark = "helipad"
            });
        }
        foreach (var blocked in new[] { kol, contributor, keySpecialist })
        {
            blocked.VehicleId = null;
            blocked.X = engine.Helipad.X - 2f;
            blocked.Z = engine.Helipad.Z;
            engine.ApplyAiActionDecision(blocked, ActionType.Evacuate, "helipad", new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark, Landmark = "helipad"
            });
        }

        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.Equal(100f, engine.Helipad.FuelPercent);
        Assert.True(engine.Helipad.IsInspected);
        Assert.True(ordinary.IsBoardedEvacAircraft);
        Assert.False(kol.IsBoardedEvacAircraft, "KOL 严禁乘坐直升机");
        Assert.False(contributor.IsBoardedEvacAircraft, "已推进危机破解的关键功臣严禁乘坐直升机");
        Assert.False(keySpecialist.IsBoardedEvacAircraft, "掌握多条线索的专业解题关键人物严禁乘坐直升机");
    }

    private sealed class HelipadBriefCaptureHandler : HttpMessageHandler
    {
        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);

            const string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\\\"monologue\\\":\\\"先去停机坪帮忙检修加油再抢座\\\",\\\"speech\\\":\\\"大家快去修直升机加油！\\\",\\\"chosenAction\\\":\\\"Evacuate\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"car_go\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"goto_landmark\\\",\\\"landmark\\\":\\\"helipad\\\",\\\"style\\\":\\\"shortcut_offroad\\\",\\\"reason\\\":\\\"抢修加油抢座\\\"}}\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
