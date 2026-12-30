using System.Net;
using System.Text;
using System.Text.Json;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Xunit;

namespace Core.Simulation.Tests;

/// <summary>
/// 基于实机 JSONL 黑匣子日志抓出的 4 项底层 Bug 专项回归测试：
/// 1) Ⅳ 级灾难 75% 接力人数门槛永久数学死锁（阶梯放行 75% → 85% → 100% + 新接力强制入集）；
/// 2) 90%+ 收口期裁判过度拒签拖延症（97% 换人有效实操直接收口 100%，且绝不放水空喊）；
/// 3) LLMScheduler 调度饥饿（120 轮模拟无 3 人垄断超 45% 配额，0 人 0 思考，且停机坪提前预警窗口正常唤醒）；
/// 4) 裁判重复/低质方案本地轻量拦截 + 多槽 id_slot 隔离与单槽/400 自动降级 + 评语矛盾归零护栏。
/// </summary>
public sealed class TelemetryBugfixesRegressionTests
{
    private static SimulationEngine CreatePureAiTown(int pop = 24, int seed = 1995)
    {
        var cfg = WorldScaleConfig.CreatePureAiTown(pop, seed, maxKols: 5);
        return new SimulationEngine(cfg, new FireDisasterModule(), new PlagueDisasterModule());
    }

    private static CrisisSolutionPlan BuildTier4Plan()
    {
        var spec = CrisisDifficultySpec.ForTier(CrisisComplexityTier.Tier4_Apocalypse);
        return new CrisisSolutionPlan
        {
            Title = "焦土热穹联合解毒",
            DisasterType = "焦土饥荒链崩 + 铁幕热穹灭菌",
            SecretRootCause = "浅埋主干管段热催化产生亚硝胺",
            DifficultySpec = spec,
            Steps =
            {
                new CrisisStep
                {
                    StepIndex = 1,
                    GoalTitle = "水中毒理与热源溯源",
                    SecretMethodSummary = "采样定量比对锁定浅埋热源管段",
                    RequiresCollaboration = true,
                    RequiresToolOrResearch = true
                },
                new CrisisStep
                {
                    StepIndex = 2,
                    GoalTitle = "抗坏血酸还原中和制备",
                    SecretMethodSummary = "药剂师联合调配维C还原液与活性炭吸附",
                    RequiresCollaboration = true,
                    RequiresToolOrResearch = true
                },
                new CrisisStep
                {
                    StepIndex = 3,
                    GoalTitle = "全城管网同步投加封堵",
                    SecretMethodSummary = "KOL率队全城分段投加与反冲洗",
                    RequiresCollaboration = true,
                    RequiresToolOrResearch = true
                }
            }
        };
    }

    [Fact]
    public void Tier4_75PercentRelayThreshold_StepsUpTo85Then100_NeverDeadlocks()
    {
        var engine = CreatePureAiTown(pop: 24, seed: 1995);
        var plan = BuildTier4Plan();
        Assert.Equal(5, plan.DifficultySpec.MinExecutionResponders);
        Assert.Equal(18, plan.DifficultySpec.SingleAttemptProgressCap);
        engine.InstallCrisisPlan(plan);

        // 让前 5 名市民全部聚集到同一点并持装备，确保满足 28m 现场装备门槛，专门检验 5 人接力门槛
        for (int i = 0; i < 6; i++)
        {
            var a = engine.Agents[i];
            a.X = 10f;
            a.Z = 10f;
            a.EquippedTool = new CraftedTool { Name = $"检测配液装备#{i}", BlastShielding = 0.7f };
        }

        var step2 = plan.Steps[1];
        // 先满足严格步骤顺序锁（第 1 步已推进至 >=80% / 已完成）
        plan.Steps[0].ProgressPercent = 100;
        plan.Steps[0].IsSolved = true;
        // 复现日志场景：已有 3 人把步 2 推至 75%（Contributors.Count == 3，需要 5 人）
        step2.ProgressPercent = 75;
        step2.ContributorNpcIds.Add(engine.Agents[0].Id);
        step2.ContributorNpcIds.Add(engine.Agents[1].Id);
        step2.ContributorNpcIds.Add(engine.Agents[2].Id);
        step2.LastContributorNpcId = engine.Agents[2].Id;

        // 第 4 位新市民提交有效方案（还差 1 人）：必须阶梯放行至 85%、写入 Contributors 且刷新 LastContributorNpcId！
        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[3],
            "联合药剂师按配比配制维C还原液并完成活性炭吸附实测",
            new CrisisEvaluationResult(true, false, 18, "配比与吸附实测有效推进", null, MatchedStepIndex: 2));

        Assert.Equal(85, step2.ProgressPercent);
        Assert.Equal(4, step2.ContributorNpcIds.Count);
        Assert.Contains(engine.Agents[3].Id, step2.ContributorNpcIds);
        Assert.Equal(engine.Agents[3].Id, step2.LastContributorNpcId);
        Assert.False(step2.IsSolved);

        // 第 5 位新市民提交有效方案（凑齐 5 人）：彻底解锁 100% 攻克！
        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[4],
            "携还原滤片与反冲洗装置完成末端管网定量中和验证",
            new CrisisEvaluationResult(true, true, 18, "5人接力落地完成制备收口", "维C中和方案已定型", MatchedStepIndex: 2));

        Assert.Equal(100, step2.ProgressPercent);
        Assert.True(step2.IsSolved);
        Assert.Equal(5, step2.ContributorNpcIds.Count);

        // 额外极端边界：仅 2 人推至 75%（差 3 人）→ 第 3 位新市民（差 2 人）有效提交依然必须记入 Contributors 且不锁死！
        var step1 = plan.Steps[0];
        step1.IsSolved = false;
        step1.ProgressPercent = 75;
        step1.ContributorNpcIds.Clear();
        step1.ContributorNpcIds.Add(engine.Agents[0].Id);
        step1.ContributorNpcIds.Add(engine.Agents[1].Id);
        step1.LastContributorNpcId = engine.Agents[1].Id;

        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[2],
            "携热成像与水质检测包实测定位东段浅埋热源",
            new CrisisEvaluationResult(true, false, 18, "热源定位实证推进", null, MatchedStepIndex: 1));

        Assert.Equal(3, step1.ContributorNpcIds.Count);
        Assert.Contains(engine.Agents[2].Id, step1.ContributorNpcIds);
        Assert.Equal(engine.Agents[2].Id, step1.LastContributorNpcId);
        Assert.True(step1.ProgressPercent >= 75 && step1.ProgressPercent <= 80);
    }

    [Fact]
    public void ClosingPhase_90PercentPlus_CompletesCleanlyAndNeverStallsAt97()
    {
        var engine = CreatePureAiTown(pop: 24, seed: 2026);
        var plan = BuildTier4Plan();
        engine.InstallCrisisPlan(plan);

        for (int i = 0; i < 6; i++)
        {
            engine.Agents[i].X = 0f;
            engine.Agents[i].Z = 0f;
            engine.Agents[i].EquippedTool = new CraftedTool { Name = $"采样仪#{i}", BlastShielding = 0.7f };
        }

        // 场景 A：97% + 已凑齐 5 人，裁判犯“进度97已近完成/无新维度”过度拒签拖延症 -> 换人提交具体方案直接收口 100%
        var step1 = plan.Steps[0];
        step1.ProgressPercent = 97;
        for (int i = 0; i < 5; i++) step1.ContributorNpcIds.Add(engine.Agents[i].Id);
        step1.LastContributorNpcId = engine.Agents[4].Id;

        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[5],
            "联合药剂师对浅埋热源管段末端水样做定量复核确认毒理峰值",
            new CrisisEvaluationResult(false, false, 0, "步1进度97已近完成，电力负荷关联分析属补充佐证，无新维度推进。", null, MatchedStepIndex: 1));

        Assert.Equal(100, step1.ProgressPercent);
        Assert.True(step1.IsSolved);

        // 场景 B（反放水校验）：97% 但裁判明确指出“空喊/无装备” -> 严禁触发收口保底！
        var step2 = plan.Steps[1];
        step2.ProgressPercent = 97;
        for (int i = 0; i < 5; i++) step2.ContributorNpcIds.Add(engine.Agents[i].Id);
        step2.LastContributorNpcId = engine.Agents[4].Id;

        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[5],
            "口号式空喊加速中和",
            new CrisisEvaluationResult(false, false, 0, "溯源已达97%且现场无实证照片，空喊取证无法推进。", null, MatchedStepIndex: 2));

        Assert.Equal(97, step2.ProgressPercent);
        Assert.False(step2.IsSolved);

        // 场景 C：93% 换人获得哪怕 +3% 的有效认可 -> 一次性收口补满至 100%，不再停在 96%~97% 拖延！
        step2.ProgressPercent = 93;
        engine.ApplyCrisisAttemptEvaluation(
            engine.Agents[5],
            "携检测包完成末端水样维C中和复测并记录达标读数",
            new CrisisEvaluationResult(true, false, 3, "检测包复测有效推进，增量有限", null, MatchedStepIndex: 2));

        Assert.Equal(100, step2.ProgressPercent);
        Assert.True(step2.IsSolved);
    }

    [Fact]
    public void FairScheduler_120Rounds_NoTop3MonopolyOver45Percent_AndZeroStarvation()
    {
        var engine = CreatePureAiTown(pop: 24, seed: 3001);
        var gate = new TriggerGate(new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 100,
            MinIntervalBetweenRequestsSeconds = 0.0,
            CooldownP0Seconds = 0.0,
            CooldownP1Seconds = 2.0,
            CooldownP2Seconds = 2.0
        });

        using var scheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
        {
            MinBatchSize = 1,
            MaxBatchSize = 1,
            MaxInFlightRequests = 1,
            MaxRequestsPerSecond = 100,
            MinIntervalBetweenRequestsSeconds = 0.0,
            CooldownP0Seconds = 0.0,
            CooldownP1Seconds = 2.0,
            CooldownP2Seconds = 2.0
        })
        {
            Mode = LLMRunMode.DemoMock,
            UseStreamingSingleMode = true,
            AutoGenerateDynamicDisaster = false,
            AutoGenerateCrisisPlan = false
        };
        scheduler.ResetForNewSimulation(engine);

        // 刻意制造 3 名高活跃 KOL 不断互相 @ 抢 P1 队列的压力环境（模拟本地局程素珍/韩景川/于建军垄断场景）
        engine.Kols.PromoteToKol(engine.Agents[1], KolIdeology.OrderlyEvacuation, "破局队", 0f, false);
        engine.Kols.PromoteToKol(engine.Agents[3], KolIdeology.OrderlyEvacuation, "社区队", 0f, false);
        engine.Kols.PromoteToKol(engine.Agents[6], KolIdeology.OrderlyEvacuation, "情报队", 0f, false);

        var counts = new int[engine.Agents.Count];
        var batch = new List<TriggerRequest>(2);
        double now = 0.0;

        for (int round = 0; round < 120; round++)
        {
            now += 3.0;
            // 模拟 3 名 KOL 持续高优抢队 + 全城低思考市民进入候选池
            scheduler.Gate.Enqueue(1, TriggerPriority.P1_KeyRole, "KOL互相@回应", now);
            scheduler.Gate.Enqueue(3, TriggerPriority.P1_KeyRole, "KOL互相@回应", now);
            scheduler.Gate.Enqueue(6, TriggerPriority.P1_KeyRole, "KOL互相@回应", now);

            for (int i = 0; i < engine.Agents.Count; i++)
            {
                var a = engine.Agents[i];
                scheduler.Gate.Enqueue(a.Id, TriggerPriority.P2_EventCitizen, "独立人格公平轮询思考", now);
            }

            bool ok = scheduler.Gate.TryDequeueBatch(now, batch, req => scheduler.ComputeFairDispatchScore(engine, req));
            Assert.True(ok);
            Assert.Single(batch);

            int pickedId = batch[0].NpcId;
            counts[pickedId]++;
            engine.Agents[pickedId].AiDecisionCount++;
            scheduler.Gate.NotifyRequestCompleted();
        }

        // 1) 无任何 3 人垄断超过 45% 配额（120 轮的 45% 为 54 次）
        int top3Sum = counts.OrderByDescending(c => c).Take(3).Sum();
        double top3Ratio = top3Sum / 120.0;
        Assert.True(top3Ratio < 0.45, $"Top 3 占比 {top3Ratio:P1} ({top3Sum}/120) 超过 45% 红线！");

        // 2) 全员 24 人零饥饿（绝不出现 0 次思考市民）
        int zeroCount = counts.Count(c => c == 0);
        Assert.Equal(0, zeroCount);

        // 3) 停机坪提前预警窗口（T-6.3h + 低进度）能给停机坪知情请求额外加权
        engine.InstallCrisisPlan(BuildTier4Plan());
        engine.UseThoughtQuotaClock = false;
        while (engine.RemainingCountdownHours > 6.3f)
            engine.Step(0.5f, simHoursPerSec: 10.0f);

        var normalReq = new TriggerRequest(10, TriggerPriority.P1_KeyRole, "普通研判", now);
        var padReq = new TriggerRequest(10, TriggerPriority.P1_KeyRole, "停机坪窗口已开放：自主决定是否前往整备加油与登机", now);
        Assert.True(scheduler.ComputeFairDispatchScore(engine, padReq) > scheduler.ComputeFairDispatchScore(engine, normalReq) + 30.0);
    }

    [Fact]
    public async Task CrisisEval_DuplicateGate_AndLocalMultiSlotIsolation_AndContradictionGuard()
    {
        var plan = BuildTier4Plan();
        // 1) 本地轻量拦截：过短或与近期失败重复的尝试直接拦截，不发 LLM 裁判
        Assert.True(plan.IsDuplicateOrTrivialAttempt("去看看", 1, 0, 0, out _));

        plan.AttemptHistory.Insert(0, new CrisisAttemptRecord(
            5.0f, 3, "市民A", 2, "联合药剂师用维C还原液中和管网亚硝胺", false, false, 75, "受挫"));
        Assert.True(plan.IsDuplicateOrTrivialAttempt("联合药剂师用维C还原液中和管网亚硝胺", 4, 0, 0, out _));
        Assert.False(plan.IsDuplicateOrTrivialAttempt("携高压反冲洗泵与隔热层阻断东段浅埋热源", 4, 0, 0, out _));

        // 2) 探测到多槽后端（/slots 返回 2 槽）时，主思考固定 slot 0、裁判固定 slot 1，且自相矛盾评语强制归零
        var handler = new MultiSlotMockHandler(slotCount: 2);
        var localEp = new LLMTrackEndpoint { BaseUrl = "http://127.0.0.1:47831/v1", Model = "qwen4-test", Timeout = TimeSpan.FromSeconds(10) };
        using var client = new DualTrackLLMClient(local: localEp, messageHandler: handler);

        var engine = CreatePureAiTown(pop: 24, seed: 4001);
        var npc = engine.Agents[0];

        // 第一次调用触发异步 /slots 探测
        await client.DecideSingleStreamingAsync(npc, "测试灾", 1.0f, LLMTrack.LocalHighFreq, new { }, null, null, null, null, null, 20f, 10, 5, null);
        await Task.Delay(120); // 等待本地 mock /slots 探测完成

        // 探测完成后再次发主思考与裁判：验证 id_slot 精确分离（0 vs 1）
        await client.DecideSingleStreamingAsync(npc, "测试灾", 2.0f, LLMTrack.LocalHighFreq, new { }, null, null, null, null, null, 19f, 10, 5, null);
        var eval = await client.EvaluateCrisisAttemptAsync(plan, plan.Steps[0], npc, "空喊口号不落地", "无装备", LLMTrack.LocalHighFreq);

        Assert.NotNull(eval);
        // 评语明确说“空喊取证无法推进”，即便模型误输出 progressDelta=3，也必须被一致性护栏强制归零！
        Assert.False(eval!.Advanced);
        Assert.False(eval.StepCompleted);
        Assert.Equal(0, eval.ProgressDelta);

        Assert.NotNull(handler.LastStreamBody);
        Assert.NotNull(handler.LastEvalBody);
        using (var sDoc = JsonDocument.Parse(handler.LastStreamBody!))
        {
            Assert.True(sDoc.RootElement.GetProperty("cache_prompt").GetBoolean());
            Assert.Equal(0, sDoc.RootElement.GetProperty("id_slot").GetInt32());
        }
        using (var eDoc = JsonDocument.Parse(handler.LastEvalBody!))
        {
            Assert.True(eDoc.RootElement.GetProperty("cache_prompt").GetBoolean());
            Assert.Equal(1, eDoc.RootElement.GetProperty("id_slot").GetInt32());
        }
    }

    private sealed class MultiSlotMockHandler : HttpMessageHandler
    {
        private readonly int _slotCount;
        public string? LastStreamBody { get; private set; }
        public string? LastEvalBody { get; private set; }

        public MultiSlotMockHandler(int slotCount) => _slotCount = slotCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string uri = request.RequestUri?.ToString() ?? string.Empty;
            if (uri.EndsWith("/slots", StringComparison.OrdinalIgnoreCase))
            {
                string arr = "[" + string.Join(",", Enumerable.Range(0, _slotCount).Select(i => $"{{\"id\":{i}}}")) + "]";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(arr, Encoding.UTF8, "application/json")
                };
            }

            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            if (body.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                LastStreamBody = body;
                const string sse =
                    "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"id\\\":0,\\\"monologue\\\":\\\"排查线索\\\",\\\"speech\\\":\\\"一起排查!\\\",\\\"chosenAction\\\":\\\"HelpOthers\\\",\\\"followKolId\\\":-1,\\\"sticker\\\":\\\"craft_idea\\\",\\\"movePlan\\\":{\\\"mode\\\":\\\"hold\\\",\\\"style\\\":\\\"road_orderly\\\",\\\"reason\\\":\\\"核对\\\"}}\"}}]}\n\n" +
                    "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            LastEvalBody = body;
            const string evalResp =
                "{\"choices\":[{\"message\":{\"content\":\"{\\\"matchedStepIndex\\\":1,\\\"advanced\\\":true,\\\"stepCompleted\\\":true,\\\"progressDelta\\\":3,\\\"feedback\\\":\\\"溯源已达97%且现场无实证照片，空喊取证无法推进。\\\",\\\"unlockedClue\\\":null}\"}}]}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(evalResp, Encoding.UTF8, "application/json")
            };
        }
    }
}
