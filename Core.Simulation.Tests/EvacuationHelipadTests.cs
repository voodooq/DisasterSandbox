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

        engine.Step(0.5f, simHoursPerSec: 0.1f);
        Assert.Equal(100f, engine.Helipad.FuelPercent);
        Assert.True(engine.Helipad.IsInspected);
        Assert.Equal(EvacAircraftState.ReadyBoarding, engine.Helipad.State);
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

        var pax = engine.Agents[0];
        pax.VehicleId = null;
        pax.Health = 1.0f;
        pax.X = engine.Helipad.X;
        pax.Z = engine.Helipad.Z;
        engine.ApplyAiActionDecision(pax, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "helipad"
        });
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(pax.IsBoardedEvacAircraft);

        // 在停机坪网格施加极端高危烈焰/冲击场，持续损耗机身直至报废
        int padCell = engine.Grid.ToCellIndex(engine.Helipad.X, engine.Helipad.Z);
        for (int s = 0; s < 60 && engine.Helipad.State != EvacAircraftState.Destroyed; s++)
        {
            engine.Grid.FireIntensity[padCell] = 1.0f;
            engine.Grid.AnomalyHazard[padCell] = 1.0f;
            engine.Step(0.5f, simHoursPerSec: 0.02f);
        }

        Assert.Equal(EvacAircraftState.Destroyed, engine.Helipad.State);
        Assert.False(pax.IsBoardedEvacAircraft); // 强制下机，绝不变无敌掩体
        Assert.False(pax.HasEscapedRegion);
        Assert.True(pax.Health < 0.90f, $"毁机迫降应造成真实物理伤害，当前血量={pax.Health:F2}");
        Assert.Empty(engine.Helipad.BoardedNpcIds);
    }

    [Fact]
    public async Task HelipadSeatVoting_ActivatesLateWhenUnresolved_ReservesTop8Seats_AndAllowsLastCallFallback()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 6105, maxKols: 3);
        var engine = new SimulationEngine(cfg, new IDisasterModule[] { new FireDisasterModule() });

        // 1. 开局倒计时 > 8h 时不自动开启船票投票
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(engine.RemainingCountdownHours > EvacuationHelipad.SeatVotingCountdownThresholdHours);
        Assert.False(engine.Helipad.SeatVotingActive);

        // 2. 推进至倒计时 <= 8h 且危机未化解：自动激活 8 座直升机全民投票！
        while (engine.RemainingCountdownHours > 7.5f)
            engine.Step(1.0f, simHoursPerSec: 4.0f);
        Assert.True(engine.Helipad.SeatVotingActive);
        Assert.Contains("🗳️", engine.Helipad.GetShortHudLabel());

        // 3. 验证 DualTrackLLMClient 可正确解析 voteHeliSeatNpcId（并把 votingActive 透传进 user 载荷）
        var mockHandler = new VoteSeatMockHandler(nomineeNpcId: 3);
        var client = new DualTrackLLMClient(
            new LLMTrackEndpoint { BaseUrl = "http://mock.local/v1", Model = "mock-local", Timeout = TimeSpan.FromSeconds(5) },
            new LLMTrackEndpoint(),
            mockHandler);
        var spatialBrief = new { evacHub = engine.Helipad.BuildBriefForAi(engine.RemainingCountdownHours, engine.Agents, 0) };
        var dir = await client.DecideSingleStreamingAsync(
            engine.Agents[0], "测试天灾", engine.ElapsedSimHours, LLMTrack.LocalHighFreq,
            spatialBrief, null, null, null, null, null, engine.RemainingCountdownHours, 16, 3, null);
        Assert.NotNull(dir);
        Assert.Equal(3, dir!.VoteHeliSeatNpcId);
        Assert.Contains("voteHeliSeatNpcId", mockHandler.LastRequestBody);

        // 4. 模拟多位市民民主投票选出 8 位公选席位（ID 0 获得 2 票稳居榜首，ID 1..7 各获 1 票，ID 8..15 为 0 票未当选）
        Assert.True(engine.ApplyHelipadSeatVote(engine.Agents[0], 0, "自荐并愿带队撤离"));
        Assert.True(engine.ApplyHelipadSeatVote(engine.Agents[8], 0, "推举年轻学生坐直升机"));
        for (int i = 1; i < 8; i++)
            Assert.True(engine.ApplyHelipadSeatVote(engine.Agents[8 + i], i, $"推举 #{i} 上机"));

        Assert.True(engine.Helipad.HasActiveElectionOrder);
        Assert.Equal(8, engine.Helipad.ElectedSeatNpcIds.Count);
        Assert.Equal(0, engine.Helipad.ElectedSeatNpcIds[0]); // 2 票稳居榜首
        Assert.Equal(2, engine.Helipad.GetVotesFor(0));
        for (int i = 0; i < 8; i++)
            Assert.True(engine.Helipad.IsElectedForSeat(i));
        Assert.False(engine.Helipad.IsElectedForSeat(10));

        // 5. 常规登机期（非最后 0.45h 紧迫起飞窗口）：油满检毕但 8 位当选者都还在赶来途中，
        //    未当选市民 #10 抢先冲到停机坪时应遵守公选预留秩序（无法侵占留给 Top-8 的全部 8 个席位）
        engine.Helipad.FuelPercent = 100f;
        engine.Helipad.IsInspected = true;
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;

        var unelected = engine.Agents[10];
        unelected.VehicleId = null;
        unelected.X = engine.Helipad.X;
        unelected.Z = engine.Helipad.Z;
        engine.ApplyAiActionDecision(unelected, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "helipad"
        });
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.False(unelected.IsBoardedEvacAircraft, "常规登机期应为尚未到场的公选 Top-8 预留席位");

        // 公选当选者 #0 抵达停机坪 -> 立即优先登机！
        var elected0 = engine.Agents[0];
        elected0.VehicleId = null;
        elected0.X = engine.Helipad.X + 2f;
        elected0.Z = engine.Helipad.Z;
        engine.ApplyAiActionDecision(elected0, ActionType.Evacuate, "helipad", new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark, Landmark = "helipad"
        });
        engine.Step(0.2f, simHoursPerSec: 0.05f);
        Assert.True(elected0.IsBoardedEvacAircraft);
        Assert.False(unelected.IsBoardedEvacAircraft);

        // 6. 进入起飞预热最后 <= 0.45h 紧迫时刻：剩余当选者仍未赶到 -> 在坪现场市民 #10 允许递补防空飞！
        engine.Helipad.State = EvacAircraftState.WarmingUp;
        engine.Helipad.WarmupElapsedHours = engine.Helipad.WarmupRequiredHours - 0.30f;
        engine.Step(0.1f, simHoursPerSec: 0.02f);
        Assert.True(unelected.IsBoardedEvacAircraft, "起飞预热最后 0.45h 应允许停机坪现场市民递补空座，避免浪费运力空飞");
    }

    private sealed class VoteSeatMockHandler : HttpMessageHandler
    {
        private readonly int _nomineeNpcId;
        public string LastRequestBody { get; private set; } = string.Empty;

        public VoteSeatMockHandler(int nomineeNpcId) => _nomineeNpcId = nomineeNpcId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);

            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\\\"monologue\\\":\\\"危机暂无解，投票推举年轻专家上直升机\\\",\\\"speech\\\":\\\"我把船票投给3号！\\\",\\\"chosenAction\\\":\\\"HelpOthers\\\",\\\"followKolId\\\":-1,\\\"voteHeliSeatNpcId\\\":" +
                _nomineeNpcId +
                ",\\\"sticker\\\":\\\"rally_speech\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"hold\\\",\\\"style\\\":\\\"road_orderly\\\",\\\"reason\\\":\\\"参与船票公决\\\"}}\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
