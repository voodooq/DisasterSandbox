using System.Security.Cryptography;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 任务分散执行、主动使用载具抵达任务点与现场任务演出专项单元测试：
/// 1. 中心广场(center)与资料馆(library)物理分离，各灾种默认危机步骤分散至不同地标，同地标同行者黄金角扇形分散站位；
/// 2. 小镇车队战略覆盖各核心地标，成年人前往远距任务站点时主动走近 36m~95m 外空车上车并驾往目的地；未成年人严禁自驾或走向空车；
/// 3. 抵达医院/资料馆/超市/停机坪/任务站点或触发 TriggerTaskPerformance 时正确进入 Working 演出与对应 NpcTaskKind，零污染逻辑坐标；
/// 4. StaticSingleStreamingSystemPrompt 字节级 SHA-256 严格零变动。
/// </summary>
public sealed class TaskSpreadVehicleAndPerformanceTests
{
    private const string LockedStaticPromptSha256 = "FD59E1AB42E1A8D0BBF7DD30E17988FD941FE74AE1417EE2A4E3FC33BE92761D";

    private static SimulationEngine CreatePureAiEngine(int pop = 24, int seed = 2027)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5);
        return new SimulationEngine(cfg, new FireDisasterModule());
    }

    [Fact]
    public void LandmarksAndFallbackSteps_ArePhysicallyDispersedAcrossCity()
    {
        var engine = CreatePureAiEngine();

        Assert.True(engine.Layout.TryResolveLandmarkPoint("library", out float libX, out float libZ));
        Assert.True(engine.Layout.TryResolveLandmarkPoint("center", out float ctrX, out float ctrZ));
        float sep = MathF.Sqrt((ctrX - libX) * (ctrX - libX) + (ctrZ - libZ) * (ctrZ - libZ));
        Assert.True(sep >= 18f, $"center 与 library 应物理分离，当前间距仅 {sep:F1}m");

        // 同地标 12 名市民经黄金角分散后不应叠站成一团，且均不在深水区
        var pts = new List<(float X, float Z)>(12);
        for (int i = 0; i < 12; i++)
        {
            var pt = engine.ComputeDispersedLandmarkPoint(i, ctrX, ctrZ, "center");
            Assert.False(engine.Layout.IsInDeepWater(pt.X, pt.Z));
            pts.Add(pt);
        }
        float minPairDist = float.MaxValue;
        for (int i = 0; i < pts.Count; i++)
        {
            for (int j = i + 1; j < pts.Count; j++)
            {
                float d = MathF.Sqrt((pts[i].X - pts[j].X) * (pts[i].X - pts[j].X) + (pts[i].Z - pts[j].Z) * (pts[i].Z - pts[j].Z));
                if (d < minPairDist) minPairDist = d;
            }
        }
        Assert.True(minPairDist >= 3.5f, $"同地标分散站位最小间距过近：{minPairDist:F2}m");

        // 验证各类灾种兜底危机步骤至少分散到 3 个不同场地，禁止全部挤在 center
        string[] disasters = { "特大城市火灾", "超级海啸倒灌", "变异瘟疫病毒", "全面战争轰炸", "外星舰队降临", "丧尸狂潮围城" };
        foreach (string dn in disasters)
        {
            var plan = CrisisSolutionPlan.CreateRandomizedFallback(dn, engine.Agents, seed: 101);
            int distinctVenues = plan.Steps.Select(s => s.VenueHint.Trim().ToLowerInvariant()).Distinct().Count();
            Assert.True(distinctVenues >= 3, $"灾种【{dn}】的危机步骤场地过于集中，仅 {distinctVenues} 个不同场地");
        }
    }

    [Fact]
    public void StrategicVehicleSpawn_CoversMajorTaskHubs()
    {
        var engine = CreatePureAiEngine(pop: 24, seed: 42);
        Assert.True(engine.Config.VehicleCount >= 14, $"24人纯AI小镇应至少配备 14 辆车，当前为 {engine.Config.VehicleCount}");
        Assert.Equal(engine.Config.VehicleCount, engine.Vehicles.Count);

        string[] hubs = { "library", "hospital", "supermarket", "center", "west_suburb", "south_gate" };
        foreach (string hub in hubs)
        {
            Assert.True(engine.Layout.TryResolveLandmarkPoint(hub, out float hx, out float hz));
            float nearest = engine.Vehicles.Min(v =>
                MathF.Sqrt((v.X - hx) * (v.X - hx) + (v.Z - hz) * (v.Z - hz)));
            Assert.True(nearest <= 85f, $"核心任务节点 {hub} 附近 85m 内缺少待命载具（最近 {nearest:F1}m）");
        }
    }

    [Fact]
    public void AdultProactivelyApproachesAndDrivesCar_WhileMinorNeverDrivesEmptyCar()
    {
        SimulationEngine? engine = null;
        for (int s = 1; s < 500; s++)
        {
            var cand = CreatePureAiEngine(pop: 24, seed: s);
            if (cand.Agents.Any(a => a.IsAlive && a.Age < 18))
            {
                engine = cand;
                break;
            }
        }
        Assert.NotNull(engine);
        var veh = engine.Vehicles[0];
        // 停用其他车辆以便精准验证主动寻车接近 54m 外目标空车（避免被更近的预置车抢走注意力）
        for (int vi = 1; vi < engine.Vehicles.Count; vi++)
            engine.Vehicles[vi].IsAbandoned = true;
        veh.IsAbandoned = false;
        veh.IsDestroyed = false;
        veh.Fuel = veh.MaxFuel;
        veh.PassengerIds.Clear();
        veh.ClearDestination();

        // 1. 成年人置于距空车约 55m（超过原 36m 即时登车半径，但在 95m 主动寻车半径内），目标为远端 south_gate
        var adult = engine.Agents.First(a => a.IsAlive && a.Age >= 22);
        adult.IsBleeding = false;
        adult.IsTrapped = false;
        adult.IsShockFrozen = false;
        adult.VehicleId = null;
        adult.InSafeZone = false;
        adult.LastVehicleDisembarkSimHour = -99f;
        // 选定距 veh 恰好 54m 的无建筑空地起点，避免出生点嵌在楼内
        float sx = veh.X, sz = veh.Z - 54f;
        (sx, sz) = engine.Layout.PushOutOfBuildings(sx, sz, radius: 1.0f);
        adult.X = sx;
        adult.Z = sz;
        adult.MovePlan = new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark,
            Landmark = "south_gate",
            Style = RouteStyle.ShortcutOffroad
        };

        // 防止其他市民抢先开走此车
        foreach (var other in engine.Agents)
        {
            if (other.Id != adult.Id)
                other.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold };
        }
        // 确保目标距离远大于人到车距离（>= 120m）
        Assert.True(engine.Layout.TryResolveLandmarkPoint("south_gate", out float sgX, out float sgZ));
        float goalDist = MathF.Sqrt((sgX - adult.X) * (sgX - adult.X) + (sgZ - adult.Z) * (sgZ - adult.Z));
        if (goalDist <= 120f)
        {
            adult.MovePlan = new AutonomousMovePlan
            {
                Mode = MoveMode.GotoLandmark,
                Landmark = "north_camp",
                Style = RouteStyle.ShortcutOffroad
            };
        }

        bool boarded = false;
        for (int step = 0; step < 60; step++)
        {
            engine.Step(0.5f, 0.01f);
            if (adult.VehicleId == veh.Id)
            {
                boarded = true;
                break;
            }
        }
        float finalVehDist = MathF.Sqrt((veh.X - adult.X) * (veh.X - adult.X) + (veh.Z - adult.Z) * (veh.Z - adult.Z));
        Assert.True(boarded, $"成年市民前往远距任务地点时，应主动走近 36m~95m 内空车并上车驾驶（最终距车={finalVehDist:F1}m，adult.VehicleId={adult.VehicleId}，adultPos=({adult.X:F0},{adult.Z:F0})，vehPos=({veh.X:F0},{veh.Z:F0})，goalDist={goalDist:F0}m）");
        Assert.Equal(adult.Id, veh.PassengerIds[0]);

        // 2. 清空车辆后换未成年人紧挨空车（仅 15m），严禁自己开空车或坐进驾驶位
        veh.PassengerIds.Clear();
        veh.ClearDestination();
        veh.CurrentSpeedMps = 0f;
        adult.VehicleId = null;
        adult.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold };

        var minor = engine.Agents.First(a => a.IsAlive && a.Age < 18);
        minor.VehicleId = null;
        minor.InSafeZone = false;
        minor.LastVehicleDisembarkSimHour = -99f;
        minor.X = veh.X + 12f;
        minor.Z = veh.Z;
        minor.MovePlan = new AutonomousMovePlan
        {
            Mode = MoveMode.GotoLandmark,
            Landmark = "south_gate",
            Style = RouteStyle.ShortcutOffroad
        };

        for (int step = 0; step < 10; step++)
            engine.Step(0.5f, 0.01f);

        Assert.Null(minor.VehicleId);
        Assert.Empty(veh.PassengerIds);
        Assert.Equal(0f, veh.CurrentSpeedMps);
    }

    [Fact]
    public void WorkingPose_ActivatesAtTaskSitesAndTimer_WithoutPollutingLogicPosition()
    {
        var engine = CreatePureAiEngine(pop: 12, seed: 55);
        var rng = new Random(9);

        var doc = engine.Agents[0];
        var nurse = engine.Agents[1];
        doc.VelX = doc.VelZ = 0f;
        nurse.VelX = nurse.VelZ = 0f;
        doc.X = engine.Layout.HospitalPoint.X;
        doc.Z = engine.Layout.HospitalPoint.Z;
        nurse.X = engine.Layout.HospitalPoint.X + 4f;
        nurse.Z = engine.Layout.HospitalPoint.Z;

        var researcher = engine.Agents[2];
        researcher.VelX = researcher.VelZ = 0f;
        researcher.X = engine.Layout.LibraryPoint.X;
        researcher.Z = engine.Layout.LibraryPoint.Z;

        var farNpc = engine.Agents[3];
        farNpc.VelX = farNpc.VelZ = 0f;
        farNpc.X = -180f;
        farNpc.Z = -180f;
        farNpc.MovePlan = new AutonomousMovePlan { Mode = MoveMode.GotoLandmark, Landmark = "hospital" };

        var taskActor = engine.Agents[4];
        taskActor.VelX = taskActor.VelZ = 0f;
        taskActor.X = 180f;
        taskActor.Z = -180f;
        float origX = taskActor.X, origZ = taskActor.Z;
        taskActor.TriggerTaskPerformance(NpcTaskKind.Repair, 10.0f);

        engine.Liveliness.UpdateIdlePerformance(
            engine.Agents, engine.Layout, enabled: true, remainingCountdownHours: 20f, engine.Helipad, dtSec: 0.5f, rng);

        // 即使彼此相距仅 4m，在医院仍应优先表现 Medical Working 演出而非站着发呆 Chatting
        Assert.Equal(NpcVisualPose.Working, doc.VisualPose);
        Assert.Equal(NpcTaskKind.Medical, doc.ActiveTaskKind);
        Assert.Equal(NpcVisualPose.Working, nurse.VisualPose);
        Assert.Equal(NpcTaskKind.Medical, nurse.ActiveTaskKind);

        Assert.Equal(NpcVisualPose.Working, researcher.VisualPose);
        Assert.Equal(NpcTaskKind.Research, researcher.ActiveTaskKind);

        // 远在城外尚未抵达医院的市民，不可误判为 Working
        Assert.NotEqual(NpcVisualPose.Working, farNpc.VisualPose);

        // 主动触发任务演出计时器期间保持 Working + Repair，且严格不污染逻辑坐标
        Assert.Equal(NpcVisualPose.Working, taskActor.VisualPose);
        Assert.Equal(NpcTaskKind.Repair, taskActor.ActiveTaskKind);
        Assert.Equal(origX, taskActor.X);
        Assert.Equal(origZ, taskActor.Z);
        Assert.InRange(taskActor.TaskWorkAnimTimerSec, 9.0f, 9.9f);
    }

    [Fact]
    public void CityWideCelebration_SwitchesLivingAgentsToCheeringAndCelebrating_WithoutPollutingLogicPosition()
    {
        var engine = CreatePureAiEngine(pop: 12, seed: 77);
        var rng = new Random(13);
        var a0 = engine.Agents[0];
        a0.Panic = 0.80f;
        float ox = a0.X, oz = a0.Z;

        // 1. 单条线索突破 -> 全员欢呼(Cheering)且恐慌回落、逻辑坐标零污染
        engine.TriggerCityWideCelebration(isGrandVictory: false, durationSec: 9.0f);
        engine.Liveliness.UpdateIdlePerformance(engine.Agents, engine.Layout, enabled: true, 18f, engine.Helipad, dtSec: 0.5f, rng);
        Assert.Equal(NpcVisualPose.Cheering, a0.VisualPose);
        Assert.False(a0.IsGrandCelebration);
        Assert.True(a0.Panic < 0.70f);
        Assert.Equal(ox, a0.X);
        Assert.Equal(oz, a0.Z);

        // 2. 全部破解大捷 -> 全员盛大欢庆(Celebrating)
        engine.TriggerCityWideCelebration(isGrandVictory: true, durationSec: 45.0f);
        engine.Liveliness.UpdateIdlePerformance(engine.Agents, engine.Layout, enabled: true, 18f, engine.Helipad, dtSec: 0.5f, rng);
        Assert.Equal(NpcVisualPose.Celebrating, a0.VisualPose);
        Assert.True(a0.IsGrandCelebration);
        Assert.True(a0.Panic < 0.20f);
        Assert.Equal(ox, a0.X);
        Assert.Equal(oz, a0.Z);
    }

    [Fact]
    public void LibraryHall_PushesCitizensOutsideWalls_AndAutoDirectorPrefersOutdoorTaskPerformers()
    {
        var engine = CreatePureAiEngine(pop: 16, seed: 91);
        float lx = engine.Layout.LibraryPoint.X;
        float lz = engine.Layout.LibraryPoint.Z;

        // 1. 资料馆中心与立柱区域必须把市民推到建筑墙外，严禁穿进白墙圆顶建筑
        var (px, pz) = engine.Layout.PushOutOfBuildings(lx, lz, radius: 0.75f);
        Assert.True(MathF.Abs(px - lx) >= 6.8f || MathF.Abs(pz - lz) >= 6.7f,
            $"资料馆中心未推出建筑外墙：({px:F1},{pz:F1}) vs 资料馆({lx:F1},{lz:F1})");

        // library 分散站位必须落在广场光环外圈（距中心 >= 11m）
        var libPt = engine.ComputeDispersedLandmarkPoint(0, lx, lz, "library");
        float libDist = MathF.Sqrt((libPt.X - lx) * (libPt.X - lx) + (libPt.Z - lz) * (libPt.Z - lz));
        Assert.True(libDist >= 11.0f, $"library 分散工位距离过近（易穿模）：{libDist:F1}m");

        // 2. 自动导播挑人时，必须优先室外正在执行任务(Working)的市民，而非卡在资料馆内或原地发呆者
        var director = new Core.Simulation.Broadcast.AutoDirector();
        var stuckNpc = engine.Agents[0];
        stuckNpc.X = lx;
        stuckNpc.Z = lz;
        stuckNpc.VelX = stuckNpc.VelZ = 0f;
        stuckNpc.VisualPose = NpcVisualPose.Normal;

        var worker = engine.Agents[1];
        worker.X = engine.Layout.HospitalPoint.X + 12f;
        worker.Z = engine.Layout.HospitalPoint.Z + 12f;
        worker.VelX = worker.VelZ = 0f;
        worker.TriggerTaskPerformance(NpcTaskKind.Medical, 20f);

        for (int i = 2; i < engine.Agents.Count; i++)
        {
            engine.Agents[i].X = -150f - i;
            engine.Agents[i].Z = -150f;
            engine.Agents[i].VelX = engine.Agents[i].VelZ = 0f;
            engine.Agents[i].VisualPose = NpcVisualPose.Normal;
        }

        // 先触发一次导播选人（即使 stuckNpc 是 preferredSpeaker，也应让位给室外干活的 worker）
        Assert.True(director.Tick(engine, 2.0f, preferredSpeakerNpcId: stuckNpc.Id, out var shot));
        Assert.NotNull(shot);
        Assert.Equal(worker.Id, shot!.TargetNpcId);
        Assert.Contains("医疗", shot.ReasonLabel);
    }

    [Theory]
    [InlineData(5, 10)]
    [InlineData(10, 10)]
    [InlineData(33, 33)]
    [InlineData(50, 50)]
    public void PureAiTown_SupportsCustomPopulationFrom10To50(int requestedPop, int expectedPop)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(requestedPop, seed: 101);
        Assert.Equal(expectedPop, cfg.PopulationCount);
        var engine = new SimulationEngine(cfg, new FireDisasterModule());
        Assert.Equal(expectedPop, engine.Agents.Count);
        Assert.True(engine.PreDisasterThoughtBudget >= expectedPop * 3);
    }

    [Fact]
    public void FreeThinkingPrompt_RemovesFewShotClone_AndGeneratesDistinctVoiceStyles()
    {
        string p = DualTrackLLMClient.StaticSingleStreamingSystemPrompt;
        Assert.DoesNotContain("@老周", p);
        Assert.DoesNotContain("次声谐振", p);
        Assert.DoesNotContain("两项同等重要的核心目标", p);
        Assert.Contains("严禁照抄", p);

        var elder = new NPCAgent { Id = 1, Age = 68, Occupation = "退休大爷", Traits = new AgentTraits { Skepticism = 0.85f } };
        var teen = new NPCAgent { Id = 2, Age = 15, Occupation = "高中生", Traits = new AgentTraits { RiskAversion = 0.82f } };
        var boss = new NPCAgent { Id = 3, Age = 42, Occupation = "超市老板", Traits = new AgentTraits { Altruism = 0.18f } };

        string v1 = DualTrackLLMClient.BuildNpcVoiceStyle(elder);
        string v2 = DualTrackLLMClient.BuildNpcVoiceStyle(teen);
        string v3 = DualTrackLLMClient.BuildNpcVoiceStyle(boss);
        Assert.NotEqual(v1, v2);
        Assert.NotEqual(v2, v3);
        Assert.Contains("长者", v1);
        Assert.Contains("少年", v2);
        Assert.Contains("市井", v3);
    }

    private sealed class PenaltyFallbackStubHandler : HttpMessageHandler
    {
        public readonly List<string> CapturedBodies = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            CapturedBodies.Add(body);

            if (body.Contains("presence_penalty", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"unsupported presence_penalty\"}", Encoding.UTF8, "application/json")
                };
            }

            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\\\"monologue\\\":\\\"先看看周边情况\\\",\\\"speech\\\":\\\"这事真玄乎\\\",\\\"chosenAction\\\":\\\"LiveNormally\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"skeptic_eye\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"hold\\\",\\\"reason\\\":\\\"观望\\\"}}\"}}]}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public async Task SamplingGuardrails_IsolatesMainThoughtAndCrisisEval_AndFallsBackOnPenalty400()
    {
        // 1. 参数常量护栏校验
        Assert.Equal(0.62, DualTrackLLMClient.MainThoughtTemperature);
        Assert.Equal(0.08, DualTrackLLMClient.MainThoughtPresencePenalty);
        Assert.Equal(0.02, DualTrackLLMClient.MainThoughtFrequencyPenalty);
        Assert.True(DualTrackLLMClient.CrisisEvalTemperature <= 0.20);

        Assert.Contains("monologue(<=36字", DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        Assert.Contains("speech(<=28字", DualTrackLLMClient.StaticSingleStreamingSystemPrompt);

        // 2. 模拟后端拒绝 penalty 返回 400 -> 自动降级去掉 penalty 重试成功
        var handler = new PenaltyFallbackStubHandler();
        var client = new DualTrackLLMClient(
            local: new LLMTrackEndpoint { BaseUrl = "http://127.0.0.1:9999/v1", ApiKey = "local", Model = "mock-local", Timeout = TimeSpan.FromSeconds(5) },
            messageHandler: handler);

        var npc = new NPCAgent { Id = 0, Name = "陈大爷", Age = 65, Occupation = "退休大爷", Traits = new AgentTraits { Skepticism = 0.85f } };
        var dir = await client.DecideSingleStreamingAsync(
            npc, "极寒暴雪", 2.0f, LLMTrack.LocalHighFreq, new { myPos = new[] { 0, 0 } },
            crisisBoard: null, activeKolIntel: null, recentChats: null, recentEvents: null,
            sceneImageBase64: null, remainingCountdownHours: 24f, unaffiliatedCount: 10, maxKols: 5, archiveCatalogHint: null,
            avoidRepeatHint: "勿重复你上句「别吓自己」及广场高频词「核对参数」");

        Assert.NotNull(dir);
        Assert.True(handler.CapturedBodies.Count >= 2);
        Assert.Contains("\"temperature\":0.62", handler.CapturedBodies[0]);
        Assert.Contains("\"presence_penalty\":0.08", handler.CapturedBodies[0]);
        Assert.Contains("\"frequency_penalty\":0.02", handler.CapturedBodies[0]);
        Assert.Contains("voiceStyle", handler.CapturedBodies[0]);
        Assert.Contains("avoidRepeat", handler.CapturedBodies[0]);
        Assert.DoesNotContain("presence_penalty", handler.CapturedBodies[^1]);

        // 3. 验证危机裁判低温且零惩罚
        var engine = CreatePureAiEngine(pop: 12, seed: 33);
        var plan = Core.Simulation.Crises.CrisisSolutionPlan.CreateRandomizedFallback("特大城市火灾", engine.Agents, 33);
        int beforeEval = handler.CapturedBodies.Count;
        await client.EvaluateCrisisAttemptAsync(plan, plan.Steps.Take(1).ToList(), npc, "排查主阀", "test", LLMTrack.LocalHighFreq);
        Assert.True(handler.CapturedBodies.Count > beforeEval);
        string evalBody = handler.CapturedBodies[^1];
        Assert.Contains("\"temperature\":0.15", evalBody);
        Assert.DoesNotContain("presence_penalty", evalBody);
        Assert.DoesNotContain("frequency_penalty", evalBody);
    }

    [Fact]
    public void RecentChatsFilter_PrefersNeighbors_DedupesSimilarLines_AndBuildsAvoidRepeat()
    {
        var actor = new NPCAgent { Id = 10, Name = "林峰", X = 0f, Z = 0f };
        var chats = new List<PublicChatEntry>
        {
            new(1, "甲", "工程师", false, "", null, "", "大家快去核对参数一起合作", "craft_idea", "", 1f, 200f, 200f),
            new(2, "乙", "医生", false, "", null, "", "大家快去核对参数一起合作吧", "craft_idea", "", 1f, 190f, 190f),
            new(3, "丙", "超市老板", false, "", null, "", "别抢了，我的货架先锁门！", "angry_fight", "", 1f, 18f, 10f),
            new(10, "林峰", "司机", false, "", null, "", "先把面包搬上车再走", "car_go", "", 0.8f, 0f, 0f)
        };

        var filtered = LLMScheduler.BuildFilteredRecentChats(actor, chats, maxTake: 5);
        Assert.Equal(2, filtered.Count); // 排除了本人发言 + 去重了相似的“核对参数”
        var relaxed = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string firstJson = System.Text.Json.JsonSerializer.Serialize(filtered[0], relaxed);
        Assert.Contains("别抢了", firstJson); // 邻近(18m,10m)的超市老板优先排第一！

        string? avoid = LLMScheduler.BuildAvoidRepeatForNpc(actor, chats);
        Assert.NotNull(avoid);
        Assert.Contains("先把面包搬上车再走", avoid);
        Assert.True(avoid.Contains("大家快去") || avoid.Contains("核对参数"), $"实际 avoidRepeat: {avoid}");
    }

    [Fact]
    public void StaticSingleStreamingSystemPrompt_Sha256RemainsLocked()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        Assert.Equal(LockedStaticPromptSha256, hash);
    }
}
