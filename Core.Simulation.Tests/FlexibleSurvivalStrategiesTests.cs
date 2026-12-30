using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Xunit;

namespace Core.Simulation.Tests;

public sealed class FlexibleSurvivalStrategiesTests
{
    private sealed class ShelterStreamHandler : HttpMessageHandler
    {
        public string LastUserText { get; private set; } = string.Empty;
        private readonly string _reply;

        public ShelterStreamHandler(string reply) => _reply = reply;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                string body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var outer = JsonDocument.Parse(body);
                LastUserText = outer.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
            }

            string sse = "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = _reply } } }
            }) + "\n\ndata: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void BuildShelter_RequiresSufficientFoodOrTool_AndShieldsOccupantsWhileWearingIntegrity()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 960, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var poor = engine.Agents[0];
        var builder = engine.Agents[1];
        var exposed = engine.Agents[2];

        // 1. 缺粮又无工具不能凭空建造防空洞
        poor.SuppliesDays = 0.9f;
        poor.EquippedTool = null;
        poor.IsKol = false;
        Assert.False(engine.ApplyShelterAction(poor, new ShelterActionOrder("build", "空手套白狼洞", ShelterKind.Bunker, null, 0f)));
        Assert.Empty(engine.BuiltShelters);

        // 2. 充足物资储备或自制工具可成功建成真实防空洞，且可存粮和加固
        builder.SuppliesDays = 4.2f;
        builder.X = 20f; builder.Z = 40f;
        Assert.True(engine.ApplyShelterAction(builder, new ShelterActionOrder("build", "地铁口加固防空洞", ShelterKind.FirebreakFort, null, 0f)));
        Assert.Single(engine.BuiltShelters);

        var shelter = engine.BuiltShelters[0];
        Assert.True(shelter.IsOperational);
        Assert.Equal(ShelterKind.FirebreakFort, shelter.Kind);
        Assert.True(builder.SuppliesDays < 4.0f, "建造防空洞必须真实消耗物资");

        // 存入公共粮仓
        Assert.True(engine.ApplyShelterAction(builder, new ShelterActionOrder("stock_food", null, ShelterKind.FirebreakFort, shelter.Id, 1.2f)));
        Assert.True(shelter.StoredFoodDays >= 1.0f);

        // 3. 在同等烈火中，处于防火防空洞内的 builder 掉血显著少于外部无庇护的 exposed，且防空洞耐久会真实磨损
        exposed.X = shelter.X + 45f; exposed.Z = shelter.Z;
        exposed.Health = 1.0f; exposed.SuppliesDays = 4.0f;
        builder.Health = 1.0f; builder.SuppliesDays = 3.0f;

        // 点燃火灾并覆盖两处格网
        engine.Disasters[0].OnIgnite(engine.Grid, engine.Agents, 0f);
        engine.Grid.FireIntensity[engine.Grid.ToCellIndex(shelter.X, shelter.Z)] = 0.90f;
        engine.Grid.FireIntensity[engine.Grid.ToCellIndex(exposed.X, exposed.Z)] = 0.90f;

        float integrityBefore = shelter.Integrity;
        for (int i = 0; i < 12; i++)
        {
            engine.Grid.FireIntensity[engine.Grid.ToCellIndex(shelter.X, shelter.Z)] = 0.90f;
            engine.Grid.FireIntensity[engine.Grid.ToCellIndex(exposed.X, exposed.Z)] = 0.90f;
            engine.Step(dtSec: 0.5f, simHoursPerSec: 0.02f);
        }

        Assert.True(builder.Health > exposed.Health + 0.08f,
            $"自建防火掩体内承伤应大幅低于外部暴露者：掩体内HP={builder.Health:F2}, 暴露HP={exposed.Health:F2}");
        Assert.True(shelter.Integrity < integrityBefore, "掩体替避难者抗火时结构耐久必须真实损耗");
    }

    [Fact]
    public void BuiltShelter_WithoutFoodStillStarvesOccupants()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 12, seed: 961, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var builder = engine.Agents[0];
        builder.SuppliesDays = 2.0f;
        Assert.True(engine.ApplyShelterAction(builder, new ShelterActionOrder("build", "无粮地下掩体", ShelterKind.Bunker, null, 0f)));
        var shelter = engine.BuiltShelters[0];

        // 掏空个人粮与掩体公粮，按真实昼夜断粮生理速率推进约 12 模拟小时验证无粮仍会饿死
        shelter.StoredFoodDays = 0f;
        builder.SuppliesDays = 0.0f;
        builder.Health = 0.25f;

        for (int i = 0; i < 60; i++)
            engine.Step(dtSec: 1.0f, simHoursPerSec: 0.2f);

        Assert.False(builder.IsAlive);
        Assert.Equal(DeathCause.Starvation, builder.CauseOfDeath);
    }

    [Fact]
    public void BuiltShelter_PlacedInSuburbanOpenLand_HoldsOccupantsInside_AndEvacuatesOnlyWhenIntegrityDepleted()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 965, maxKols: 3);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 1. 即使建造者站在城中心马路上发起建地堡，地堡必须自动选址在郊区空旷草地，绝不占道、不穿建筑、不侵占停机坪！
        var builder = engine.Agents[0];
        builder.SuppliesDays = 4.5f;
        builder.X = 0f;
        builder.Z = engine.Layout.UrbanCenterZ + CityLayout.RoadTileSize * 2f; // 正处中央广场环道马路上
        Assert.True(engine.ApplyShelterAction(builder, new ShelterActionOrder("build", "城郊地下掩体", ShelterKind.Bunker, null, 0f)));
        Assert.Single(engine.BuiltShelters);

        var sh = engine.BuiltShelters[0];
        var zone = engine.Layout.ClassifyZone(sh.X, sh.Z);
        Assert.True(zone is ZoneType.SuburbanRural or ZoneType.Wilderness, $"地堡应建在郊区/旷野空地，实际落区={zone}");
        Assert.False(engine.Layout.IsNearAnyRoad(sh.X, sh.Z, extraPadding: 5.5f), "地堡绝不能建在马路或紧贴路缘上");
        Assert.False(engine.Layout.IsInsideAnyBuilding(sh.X, sh.Z, padding: 5.5f), "地堡绝不能与建筑穿模");
        Assert.Equal(sh.Id, builder.ShelteredInId);
        Assert.Equal(sh.X, builder.X, precision: 2);
        Assert.Equal(sh.Z, builder.Z, precision: 2);

        // 2. 另一名市民进入地堡后，人就在内部空间里；只要地堡耐久未耗尽，即使室外着火且步进多帧，人员始终稳守内部不跑出来！
        var guest = engine.Agents[1];
        guest.VehicleId = null;
        guest.SuppliesDays = 4.0f;
        guest.Health = 1.0f;
        guest.X = sh.X + 4.0f;
        guest.Z = sh.Z;
        Assert.True(engine.ApplyShelterAction(guest, new ShelterActionOrder("enter", null, ShelterKind.Bunker, sh.Id, 0f)));
        Assert.Equal(sh.Id, guest.ShelteredInId);

        int shCell = engine.Grid.ToCellIndex(sh.X, sh.Z);
        for (int i = 0; i < 8; i++)
        {
            engine.Grid.FireIntensity[shCell] = 0.65f;
            engine.Step(dtSec: 0.5f, simHoursPerSec: 0.02f);
        }
        Assert.True(sh.IsOperational);
        Assert.Equal(sh.Id, builder.ShelteredInId);
        Assert.Equal(sh.Id, guest.ShelteredInId);
        Assert.Equal(sh.X, guest.X, precision: 2);
        Assert.Equal(sh.Z, guest.Z, precision: 2);

        // 3. 只有当地堡耐久被打空坍塌（Integrity <= 0.05），里面的所有人立刻被迫撤出到地堡废墟外围寻找新出路！
        sh.Integrity = 0.06f;
        for (int i = 0; i < 20 && sh.IsOperational; i++)
        {
            engine.Grid.FireIntensity[shCell] = 1.0f;
            engine.Step(dtSec: 0.5f, simHoursPerSec: 0.02f);
        }
        Assert.False(sh.IsOperational);
        Assert.Null(builder.ShelteredInId);
        Assert.Null(guest.ShelteredInId);
        float distOut = MathF.Sqrt((guest.X - sh.X) * (guest.X - sh.X) + (guest.Z - sh.Z) * (guest.Z - sh.Z));
        Assert.True(distOut >= 3.0f, $"地堡坍塌后避难者应撤出废墟外围，当前距中心仅 {distOut:F2}m");
        Assert.Equal(ActionType.Evacuate, guest.CurrentAction);
    }

    [Fact]
    public void RegionalEscape_RequiresDedicatedHelipadAircraft_NoFreeBorderEscape()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 962, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        float half = cfg.MapSizeMeters * 0.5f;
        var borderWalker = engine.Agents[0];
        borderWalker.VehicleId = null;
        borderWalker.X = 0f; borderWalker.Z = half * 0.94f;
        borderWalker.SuppliesDays = 4.0f;
        borderWalker.CurrentAction = ActionType.Evacuate;
        borderWalker.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "south_gate" };

        engine.Step(dtSec: 0.25f, simHoursPerSec: 0.01f);
        Assert.False(borderWalker.HasEscapedRegion, "已取消四边免费自动脱离，必须前往城郊停机坪乘应急直升机脱离");

        // 安排 8 名市民前往满油检毕的停机坪登机并起飞脱离
        engine.Helipad.FuelPercent = 100f;
        engine.Helipad.IsInspected = true;
        engine.Helipad.State = EvacAircraftState.ReadyBoarding;
        for (int i = 0; i < 8; i++)
        {
            var a = engine.Agents[i];
            a.VehicleId = null;
            a.X = engine.Helipad.X;
            a.Z = engine.Helipad.Z;
            engine.ApplyAiActionDecision(a, ActionType.Evacuate, "helipad", new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "helipad" });
        }
        for (int s = 0; s < 35 && engine.Helipad.State != EvacAircraftState.Departed; s++)
            engine.Step(0.5f, simHoursPerSec: 0.25f);

        Assert.Equal(EvacAircraftState.Departed, engine.Helipad.State);
        Assert.Equal(8, engine.EscapedRegionCount);
        var report = engine.GenerateReport();
        Assert.Equal(8, report.EscapedRegionSurvivors);
    }

    [Fact]
    public void DynamicEscape_AvoidsBurningNorthAndChoosesSafeSouthOrEastInstead()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 963, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        float half = cfg.MapSizeMeters * 0.5f;
        // 将整个北部区域覆盖烈火与高危异变（模拟北方来灾/北山失守）
        for (int idx = 0; idx < engine.Grid.FireIntensity.Length; idx++)
        {
            var (_, wz) = engine.Grid.CellToWorldCenter(idx);
            if (wz < -half * 0.20f)
            {
                engine.Grid.FireIntensity[idx] = 0.92f;
                engine.Grid.AnomalyHazard[idx] = 0.88f;
            }
        }

        string brief = engine.BuildSectorHazardBrief();
        Assert.Contains("北:高危", brief);
        Assert.Contains("南:安全", brief);

        var (_, targetZ) = engine.FindSafestEscapeTarget(0f, 0f);
        Assert.True(targetZ > 0f, $"北方高危时动态避险目标应自动放弃北山转向南/东/西，实际 targetZ={targetZ:F1}");
    }

    [Fact]
    public async Task LLMScheduler_InjectsSectorHazard_AndExecutesAiShelterBuildAction()
    {
        string reply = "{\"id\":0,\"monologue\":\"北面着火但我粮足,就在原地修一座加固防空洞囤粮活下去\",\"speech\":\"别死磕北山了!我就在这挖了加固防空洞,有粮的一起守!\",\"chosenAction\":\"FortifyShelter\",\"followKolId\":-1,\"sticker\":\"craft_idea\",\"movePlan\":{\"mode\":\"hold\",\"style\":\"road_orderly\",\"reason\":\"修筑防空洞\"},\"shelterAction\":{\"type\":\"build\",\"name\":\"中心地下防空洞\",\"kind\":\"bunker\"}}";
        var handler = new ShelterStreamHandler(reply);
        using var client = new DualTrackLLMClient(messageHandler: handler);
        using var scheduler = new LLMScheduler(client, new TriggerGateOptions { MinBatchSize = 1, MaxBatchSize = 1, MaxInFlightRequests = 1 })
        {
            Mode = LLMRunMode.LocalOllama,
            UseStreamingSingleMode = true
        };

        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 964, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        scheduler.ResetForNewSimulation(engine);

        var actor = engine.Agents[0];
        actor.SuppliesDays = 4.0f;

        scheduler.RequestPlayerFocusedNpc(actor.Id, "测试自主建防空洞", forceBypassCooldown: true);
        int before = actor.AiDecisionCount;
        for (int i = 0; i < 40 && actor.AiDecisionCount == before; i++)
        {
            scheduler.Tick(engine, "战争与城区轰炸", 0.05f);
            await Task.Delay(15);
        }

        Assert.Contains("sectorHazard", handler.LastUserText);
        Assert.Contains("helipad", handler.LastUserText);
        Assert.Single(engine.BuiltShelters);
        Assert.Equal("中心地下防空洞", engine.BuiltShelters[0].Name);
        Assert.Equal(actor.Id, engine.BuiltShelters[0].BuilderNpcId);
        Assert.Equal(engine.BuiltShelters[0].Id, actor.ShelteredInId);
    }

    [Fact]
    public void Agent_DrivesVehicleToAssignedLandmark_AndDisembarksOnArrival()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 971, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var actor = engine.Agents[0];
        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0);
        // 把市民放在城东超市旁，车辆放在他身边 4 米处；市民目标设为城西医院（非撤离动作 HelpOthers）
        int startEdge = engine.Roads.FindNearestEdgeId(engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, allowOffRoad: false);
        var (vx, vz, hdx, hdz) = engine.Roads.SampleVehiclePose(startEdge, 0.5f, 0);
        car.CurrentEdgeId = startEdge;
        car.EdgeProgress = 0.5f;
        car.X = vx;
        car.Z = vz;
        car.HeadingX = hdx;
        car.HeadingZ = hdz;
        car.Fuel = car.MaxFuel;

        actor.X = vx + 3f;
        actor.Z = vz + 3f;
        actor.InSafeZone = false;
        actor.CurrentAction = ActionType.HelpOthers;
        actor.MovePlan = new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark,
            Landmark = "hospital",
            Style = RouteStyle.RoadOrderly,
            Reason = "驾车赶往西区医院协作"
        };

        bool everBoarded = false;
        bool disembarkedNearHospital = false;
        for (int step = 0; step < 900; step++)
        {
            engine.Step(0.05f);
            if (actor.VehicleId == car.Id)
            {
                everBoarded = true;
                Assert.True(car.HasAssignedDestination);
                Assert.Contains("医院", car.DestinationLabel);
                Assert.False(car.IsEvacuating, "城内办事专车不应被强行标记为北山撤离车");
            }

            float dx = actor.X - engine.Layout.HospitalPoint.X;
            float dz = actor.Z - engine.Layout.HospitalPoint.Z;
            if (everBoarded && actor.VehicleId == null && dx * dx + dz * dz <= 32f * 32f)
            {
                disembarkedNearHospital = true;
                break;
            }
        }

        Assert.True(everBoarded, "市民远距离赶往西区医院时应就近上车驾驶，而不是徒步浪费时间");
        Assert.True(disembarkedNearHospital, $"市民应驾车直达西区医院附近并自动下车操作，当前坐标=({actor.X:F1},{actor.Z:F1})，医院=({engine.Layout.HospitalPoint.X:F1},{engine.Layout.HospitalPoint.Z:F1})");
        Assert.Null(actor.VehicleId);
        Assert.False(car.HasAssignedDestination, "全部乘客下车后车辆应清除目的地恢复空车待命");
    }

    [Fact]
    public void Agent_DrivesVehicleToMeetFarPeer_AndDisembarksForInteraction()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 972, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var actor = engine.Agents[0];
        var peer = engine.Agents[1];
        // 让目标同伴原地等待在西区医院附近，市民在东区超市附近准备驾车去找他面谈
        peer.X = engine.Layout.HospitalPoint.X;
        peer.Z = engine.Layout.HospitalPoint.Z;
        peer.CurrentAction = ActionType.FortifyShelter;
        peer.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = "原地等待同伴" };

        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0);
        // 仅保留这一辆测试车，避免附近其他停泊空车被成年司机优先开走干扰定向断言
        engine.Vehicles.Clear();
        engine.Vehicles.Add(car);
        int startEdge = engine.Roads.FindNearestEdgeId(engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, allowOffRoad: false);
        var (vx, vz, hdx, hdz) = engine.Roads.SampleVehiclePose(startEdge, 0.5f, 0);
        car.CurrentEdgeId = startEdge;
        car.EdgeProgress = 0.5f;
        car.X = vx;
        car.Z = vz;
        car.HeadingX = hdx;
        car.HeadingZ = hdz;
        car.Fuel = car.MaxFuel;

        actor.X = vx + 2f;
        actor.Z = vz + 2f;
        actor.InSafeZone = false;
        actor.CurrentAction = ActionType.HelpOthers;
        actor.MovePlan = new AutonomousMovePlan
        {
            Mode = MoveMode.GotoNpc,
            TargetNpcId = peer.Id,
            Style = RouteStyle.RoadOrderly,
            Reason = "开车去找同伴交换线索"
        };

        bool everBoarded = false;
        bool arrivedAndDisembarked = false;
        for (int step = 0; step < 900; step++)
        {
            engine.Step(0.05f);
            if (actor.VehicleId == car.Id) everBoarded = true;

            float dx = actor.X - peer.X;
            float dz = actor.Z - peer.Z;
            if (everBoarded && actor.VehicleId == null && dx * dx + dz * dz <= 30f * 30f)
            {
                arrivedAndDisembarked = true;
                break;
            }
        }

        Assert.True(everBoarded, "远距离寻访同伴（GotoNpc）也应允许就近驾车提速");
        Assert.True(arrivedAndDisembarked, "驾车抵达目标同伴附近后应自动安全下车，以便进行面对面交流与协作");
    }

    [Fact]
    public void MinorAgent_CannotDriveEmptyVehicle_ButCanRideWithAdultDriver()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 973, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var minor = engine.Agents.First(a => a.Age < 18);
        var adult = engine.Agents.First(a => a.CanDriveVehicle && a.Id != minor.Id);

        var car = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0);
        // 仅保留这一辆测试车，避免附近其他停泊空车被成年司机优先开走干扰定向断言
        engine.Vehicles.Clear();
        engine.Vehicles.Add(car);
        int startEdge = engine.Roads.FindNearestEdgeId(engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, allowOffRoad: false);
        var (vx, vz, hdx, hdz) = engine.Roads.SampleVehiclePose(startEdge, 0.5f, 0);
        car.CurrentEdgeId = startEdge;
        car.EdgeProgress = 0.5f;
        car.X = vx;
        car.Z = vz;
        car.HeadingX = hdx;
        car.HeadingZ = hdz;
        car.Fuel = car.MaxFuel;

        // 1. 仅未成年人站在空车旁且想去远方医院：严禁未成年人自己开车！
        minor.X = vx + 2f;
        minor.Z = vz + 2f;
        minor.InSafeZone = false;
        minor.CurrentAction = ActionType.HelpOthers;
        minor.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "hospital", Reason = "未成年人去医院" };

        // 先把其他人都放到远处，只测未成年人面对空车
        for (int i = 0; i < engine.Agents.Count; i++)
        {
            if (engine.Agents[i].Id == minor.Id) continue;
            engine.Agents[i].X = engine.Layout.HospitalPoint.X;
            engine.Agents[i].Z = engine.Layout.HospitalPoint.Z;
            engine.Agents[i].CurrentAction = ActionType.FortifyShelter;
            engine.Agents[i].MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold };
        }

        for (int s = 0; s < 15; s++)
            engine.Step(0.05f);

        Assert.Null(minor.VehicleId);
        Assert.DoesNotContain(minor.Id, car.PassengerIds);

        // 2. 成年人司机上车开往西区医院，同向的未成年人可以搭乘顺风车共同前往！
        car.CurrentEdgeId = startEdge;
        car.EdgeProgress = 0.5f;
        car.X = vx;
        car.Z = vz;
        adult.X = vx + 2f;
        adult.Z = vz + 2f;
        adult.InSafeZone = false;
        adult.CurrentAction = ActionType.HelpOthers;
        adult.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "hospital", Reason = "成年人开车送同伴去医院" };
        minor.X = vx + 3f;
        minor.Z = vz + 3f;

        bool minorRodeWithAdult = false;
        for (int s = 0; s < 40; s++)
        {
            engine.Step(0.05f);
            if (minor.VehicleId == car.Id && adult.VehicleId == car.Id && car.PassengerIds.Count >= 2 && car.PassengerIds[0] == adult.Id)
            {
                minorRodeWithAdult = true;
                break;
            }
        }
        Assert.True(minorRodeWithAdult, "车上有成年人驾驶去同目的地时，未成年人应可作为乘客安全搭车");

        // 3. 若成年司机改为原地停留并下车，车内剩下的未成年人必须立刻靠边下车，绝不允许未成年人独自开走车辆！
        adult.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = "司机停车下车" };
        for (int s = 0; s < 5; s++)
            engine.Step(0.05f);

        Assert.Null(minor.VehicleId);
        Assert.Empty(car.PassengerIds);
    }

    [Fact]
    public void AdultRescuer_CanDriveRoundTripFromSafeZoneToRescue_AndShuttleBackToSafeZone()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 24, seed: 974, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var rescuer = engine.Agents.First(a => a.CanDriveVehicle);
        var injured = engine.Agents.First(a => a.Id != rescuer.Id && a.Age < 18); // 流血的未成年人：无法自己开车，急需救援接驳

        // 伤员流血待援于城东超市附近
        injured.X = engine.Layout.SupermarketPoint.X;
        injured.Z = engine.Layout.SupermarketPoint.Z;
        injured.InSafeZone = false;
        injured.IsBleeding = true;
        injured.BleedingSeverity = 0.002f;
        injured.Health = 0.85f;
        injured.CurrentAction = ActionType.Evacuate;
        injured.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "north_camp", Reason = "流血伤员急盼回北山安全区" };

        // 成年救援者初始已在北山安全区，决定开车下山前往城东救助伤员
        int northExitNode = engine.Roads.Nodes.First(n => n.IsSafeZoneExit).Id;
        int northEdge = engine.Roads.Edges.First(e => e.FromNodeId == northExitNode || e.ToNodeId == northExitNode).Id;
        var (nvx, nvz, nhx, nhz) = engine.Roads.SampleVehiclePose(northEdge, 0.5f, 0);

        var rescueCar = engine.Vehicles.First(v => !v.IsAbandoned && !v.IsDestroyed && v.PassengerIds.Count == 0);
        rescueCar.CurrentEdgeId = northEdge;
        rescueCar.EdgeProgress = 0.5f;
        rescueCar.X = nvx;
        rescueCar.Z = nvz;
        rescueCar.HeadingX = nhx;
        rescueCar.HeadingZ = nhz;
        rescueCar.Fuel = rescueCar.MaxFuel;

        rescuer.X = nvx + 4f;
        rescuer.Z = MathF.Min(nvz - 4f, engine.Layout.SafeZoneZ - 2f);
        rescuer.InSafeZone = true;
        rescuer.CurrentAction = ActionType.HelpOthers;
        rescuer.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoNpc, TargetNpcId = injured.Id, Reason = "从北山安全区开车下山救人" };

        bool droveDownToRescue = false;
        bool reachedInjuredAndDisembarked = false;
        for (int s = 0; s < 1000; s++)
        {
            engine.Step(0.05f);
            if (rescuer.VehicleId == rescueCar.Id) droveDownToRescue = true;

            float dx = rescuer.X - injured.X;
            float dz = rescuer.Z - injured.Z;
            if (droveDownToRescue && rescuer.VehicleId == null && dx * dx + dz * dz <= 32f * 32f)
            {
                reachedInjuredAndDisembarked = true;
                break;
            }
        }

        Assert.True(droveDownToRescue, "位于北山安全区的成年救援者应能取车下山前往城区救人");
        Assert.True(reachedInjuredAndDisembarked, "救援者应驾车抵达伤员附近自动下车实施救助");

        // 施救后，救援者驾车带流血/未成年同伴快速返程送回北山安全区！
        rescuer.LastVehicleDisembarkSimHour = -99f;
        rescuer.CurrentAction = ActionType.Evacuate;
        rescuer.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "north_camp", Reason = "接上同伴驾车返回北山安全区" };

        int returnEdge = engine.Roads.FindNearestEdgeId(injured.X, injured.Z, allowOffRoad: false);
        var (rvx, rvz, rhx, rhz) = engine.Roads.SampleVehiclePose(returnEdge, 0.5f, 0);
        rescueCar.CurrentEdgeId = returnEdge;
        rescueCar.EdgeProgress = 0.5f;
        rescueCar.X = rvx;
        rescueCar.Z = rvz;
        rescueCar.HeadingX = rhx;
        rescueCar.HeadingZ = rhz;
        rescueCar.PassengerIds.Clear();
        rescueCar.ClearDestination();
        rescuer.X = rvx + 2f;
        rescuer.Z = rvz + 2f;
        injured.X = rvx + 3f;
        injured.Z = rvz + 3f;
        injured.LastVehicleDisembarkSimHour = -99f;

        bool shuttledTogether = false;
        bool bothBackInSafeZone = false;
        for (int s = 0; s < 1000; s++)
        {
            engine.Step(0.05f);
            if (rescuer.VehicleId == rescueCar.Id && injured.VehicleId == rescueCar.Id)
                shuttledTogether = true;
            if (shuttledTogether && rescuer.InSafeZone && injured.InSafeZone)
            {
                bothBackInSafeZone = true;
                break;
            }
        }

        Assert.True(shuttledTogether, "成年救援者驾车返程时应可顺路接上流血伤员/未成年同伴同乘回安全区");
        Assert.True(bothBackInSafeZone, "救援车应将救援者与被接同伴高速送达北山安全区");
    }

    [Fact]
    public void AgentInSafeZone_WithDetourSafePointRoute_MovesSmoothlyWithoutGettingStuck()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 975, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var actor = engine.Agents[0];
        // 精准复现截图场景：NPC 身处北山安全区，AI 规划了安全绕行前往 (70, -182) 郊区地堡的路线，绝不可原地卡死！
        actor.X = -12f;
        actor.Z = engine.Layout.SafeZoneZ - 14f;
        actor.TargetX = actor.X;
        actor.TargetZ = actor.Z;
        actor.InSafeZone = true;
        actor.CurrentAction = ActionType.HelpOthers;
        actor.MovePlan = new AutonomousMovePlan
        {
            Mode = MoveMode.GotoPoint,
            TargetX = 70f,
            TargetZ = -182f,
            Style = RouteStyle.DetourSafe,
            Reason = "前往郊区掩体红梅窖协调补给"
        };

        float startDist = MathF.Sqrt((70f - actor.X) * (70f - actor.X) + (-182f - actor.Z) * (-182f - actor.Z));
        for (int s = 0; s < 400; s++)
            engine.Step(0.05f);

        float endDist = MathF.Sqrt((70f - actor.X) * (70f - actor.X) + (-182f - actor.Z) * (-182f - actor.Z));
        Assert.True(endDist < startDist - 25f, $"安全区内规划了 DetourSafe 自由坐标路线后应立即持续移动而非原地卡死（起始距={startDist:F1}m，当前距={endDist:F1}m）");
    }

    [Fact]
    public void UnmannedVehicle_NeverMovesOrConsumesFuel_UntilAdultDriverBoards()
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 976, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        // 把所有市民置为原地驻守，确保没有任何人上车
        foreach (var a in engine.Agents)
        {
            a.CurrentAction = ActionType.FortifyShelter;
            a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold };
        }

        var v = engine.Vehicles[0];
        float initX = v.X;
        float initZ = v.Z;
        float initFuel = v.Fuel;

        for (int s = 0; s < 120; s++)
            engine.Step(0.1f);

        Assert.Equal(initX, v.X, precision: 3);
        Assert.Equal(initZ, v.Z, precision: 3);
        Assert.Equal(initFuel, v.Fuel, precision: 3);
        Assert.Equal(0f, v.CurrentSpeedMps);

        // 一旦成年司机上车，车辆立刻发动并消耗汽油正常行驶
        var driver = engine.Agents.First(a => a.CanDriveVehicle);
        driver.CurrentAction = ActionType.Evacuate;
        driver.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "north_camp" };
        v.TryBoardPassenger(driver.Id);
        driver.VehicleId = v.Id;

        for (int s = 0; s < 20; s++)
            engine.Step(0.1f);

        float movedDist = MathF.Sqrt((v.X - initX) * (v.X - initX) + (v.Z - initZ) * (v.Z - initZ));
        Assert.True(movedDist > 5f, $"成年司机上车后车辆应正常发动前进，实际移动={movedDist:F2}m");
        Assert.True(v.Fuel < initFuel, "有人驾驶行驶后应消耗汽油");
    }

    [Fact]
    public void VehicleCapacity_IsAutomaticallyDeterminedByModel_AndStrictlyEnforced()
    {
        // 验证按真实车辆型号自动核定最大乘坐人数上限
        Assert.Equal(2, VehicleModelCatalog.GetMaxCapacityForModel("sedan-sports"));
        Assert.Equal(3, VehicleModelCatalog.GetMaxCapacityForModel("truck"));
        Assert.Equal(4, VehicleModelCatalog.GetMaxCapacityForModel("ambulance"));
        Assert.Equal(4, VehicleModelCatalog.GetMaxCapacityForModel("police"));
        Assert.Equal(5, VehicleModelCatalog.GetMaxCapacityForModel("sedan"));
        Assert.Equal(5, VehicleModelCatalog.GetMaxCapacityForModel("taxi"));
        Assert.Equal(6, VehicleModelCatalog.GetMaxCapacityForModel("firetruck"));
        Assert.Equal(7, VehicleModelCatalog.GetMaxCapacityForModel("suv"));
        Assert.Equal(9, VehicleModelCatalog.GetMaxCapacityForModel("van"));

        // 实战严守上限：2 座双门跑车最多只允许坐 2 人（1 司机 + 1 乘客），第 3 人绝不能挤上去超载！
        var cfg = WorldScaleConfig.CreatePureAiTown(populationCount: 16, seed: 977, maxKols: 5);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());

        var sportsCar = VehicleAgent.CreateByModel(999, "sedan-sports", engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z);
        int edgeId = engine.Roads.FindNearestEdgeId(engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z, allowOffRoad: false);
        var (vx, vz, hx, hz) = engine.Roads.SampleVehiclePose(edgeId, 0.5f, 0);
        sportsCar.CurrentEdgeId = edgeId;
        sportsCar.EdgeProgress = 0.5f;
        sportsCar.X = vx;
        sportsCar.Z = vz;
        sportsCar.HeadingX = hx;
        sportsCar.HeadingZ = hz;
        engine.Vehicles.Clear();
        engine.Vehicles.Add(sportsCar);

        var adults = engine.Agents.Where(a => a.CanDriveVehicle).Take(4).ToList();
        foreach (var a in engine.Agents)
        {
            a.X = engine.Layout.HospitalPoint.X;
            a.Z = engine.Layout.HospitalPoint.Z;
            a.CurrentAction = ActionType.FortifyShelter;
            a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold };
        }

        // 4 位成年人同时在双门跑车旁都要去西区医院，最多只能上 2 人！
        foreach (var a in adults)
        {
            a.X = vx + 2f;
            a.Z = vz + 2f;
            a.InSafeZone = false;
            a.CurrentAction = ActionType.HelpOthers;
            a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "hospital" };
        }

        for (int s = 0; s < 10; s++)
            engine.Step(0.05f);

        Assert.Equal(2, sportsCar.Capacity);
        Assert.Equal(2, sportsCar.PassengerIds.Count);
        Assert.Equal(0, sportsCar.RemainingSeats);
        Assert.Equal(2, adults.Count(a => a.VehicleId == sportsCar.Id));
    }
}
