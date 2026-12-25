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
}
