using System.Collections.Concurrent;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.World;

namespace Core.LLMBridge;

public enum LLMRunMode
{
    LocalOllama = 0, // 本地 Ollama (http://localhost:11434/v1)
    CloudApi = 1,    // 云端 OpenAI-Compatible API (读取环境变量密钥)
    DemoMock = 2     // 离线演示规则台词（用于无本地模型时快速验收 3D 气泡与策略偏置）
}

public sealed record PublicChatEntry(
    int SpeakerId,
    string SpeakerName,
    string Occupation,
    bool IsKol,
    string DoctrineTitle,
    int? ReplyToId,
    string ReplyToName,
    string Speech,
    string StickerId,
    string VisualNote,
    float SimHour,
    float X,
    float Z
);

public sealed record SpeechEventArgs(
    int NpcId,
    string NpcName,
    AgentRole Role,
    string SpeechBubble,
    string InnerMonologue,
    TriggerPriority SourcePriority,
    bool IsMockFallback,
    bool IsKol = false,
    bool IsPlayerAppointedKol = false,
    KolIdeology Ideology = KolIdeology.None,
    int FollowerCount = 0,
    string Occupation = "市民",
    string DoctrineTitle = "",
    int? ReplyToNpcId = null,
    string ReplyToName = "",
    string StickerId = "",
    string VisualObservation = ""
);

/// <summary>
/// 按需局部多模态视觉请求类型（只在纯文字无法表达的局部特写或物证图像时才看图，严禁盲目全屏抓图！）
/// </summary>
public enum TargetedVisionKind : byte
{
    None = 0,
    CrisisEvidenceArtifact = 1, // 神秘视觉物证图（异常波形/显微镜切片/管网热力图等文字难述细节）
    LocalHazardOrItemRoi = 2    // NPC 周边 224×224 无 UI 局部现场/自制物品特写裁剪
}

public sealed record TargetedVisionPayload(
    TargetedVisionKind Kind,
    string Base64Jpeg,
    string Caption
);

/// <summary>
/// 单人真 SSE 流式思考实时增量事件（驱动 3D 气泡、底部流式思考条与右侧面板逐字呈现）
/// </summary>
public sealed record StreamThinkingArgs(
    int NpcId,
    string NpcName,
    string Occupation,
    bool IsKol,
    string PartialMonologue,
    string PartialSpeech,
    bool IsFinished
);

/// <summary>
/// 异步 LLM 桥接调度器（零阻塞主线程）：
/// - 自动筛选 P1（领袖/医生/警员）与 P2（信念跃迁/危机事件市民）入队 TriggerGate；
/// - 响应玩家点击触发 P0 立即发言；
/// - 在后台线程批量发送 4~6 人请求，主线程每帧无锁回收决策写入 NPCAgent.ActiveDirective，
///   并令关键角色的喊话自动广播影响周边 45m 市民的灾难信念。
/// </summary>
public sealed class LLMScheduler : IDisposable
{
    public TriggerGate Gate { get; }
    public DualTrackLLMClient Client { get; }
    public LLMRunMode Mode { get; set; } = LLMRunMode.LocalOllama;
    /// <summary>
    /// 是否开启按需局部多模态看图（仅在遇到文字难述的神秘物证图或局部险境/物品特写时附带 224×224 小图，日常 0 图片极速流式！）
    /// </summary>
    public bool EnableVision { get; set; } = true;
    /// <summary>
    /// 是否启用严格单人真 SSE 流式思考模式（告别批量调用与批量涌现！）
    /// </summary>
    public bool UseStreamingSingleMode { get; set; } = true;
    /// <summary>
    /// 是否在开局自动调用本地大模型动态生成本局随机隐藏危机化解蓝图（默认 false 保持无额外 HTTP 副作用，表现层显式开启）
    /// </summary>
    public bool AutoGenerateCrisisPlan { get; set; } = false;
    /// <summary>
    /// 按需局部视觉提供器（由表现层在主线程注入）：仅当某 NPC 确实需要看神秘物证图或局部 224×224 ROI 特写时才被调用！
    /// </summary>
    public Func<NPCAgent, TargetedVisionKind, string, TargetedVisionPayload?>? TargetedVisionProvider { get; set; }
    /// <summary>
    /// 保留兼容字段（已升级为优先由 TargetedVisionProvider 按需局部供图）
    /// </summary>
    public string? LatestSceneImageBase64 { get; set; }
    /// <summary>
    /// 全城近期公开交流与 @回复动态流（最多保留 24 条）
    /// </summary>
    public IReadOnlyList<PublicChatEntry> RecentChats => _recentChats;

    public event Action<SpeechEventArgs>? OnSpeechGenerated;
    public event Action<StreamThinkingArgs>? OnStreamThinkingUpdated;
    public event Action<int, TargetedVisionPayload?>? OnTargetedVisionUsed;

    private readonly ConcurrentQueue<(int NpcId, LLMDirective Directive, TriggerPriority Priority, bool IsMock)> _completed = new();
    private readonly ConcurrentQueue<StreamThinkingArgs> _streamUpdates = new();
    private readonly ConcurrentQueue<CrisisSolutionPlan> _generatedCrisisPlans = new();
    private readonly ConcurrentQueue<(int ActorId, string Approach, CrisisEvaluationResult Eval)> _completedCrisisEvals = new();
    private readonly List<TriggerRequest> _dequeueBuf = new(8);
    private readonly List<PublicChatEntry> _recentChats = new(24);
    private readonly List<int> _diverseAwakeningOrder = new(64);
    private readonly HashSet<int> _evidenceViewedNpcIds = new();
    private readonly float[] _lastConfidenceSnapshot = new float[4096];
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Random _diplomacyRng = new(2026);

    private double _clockSec;
    private float _p1ScanTimerSec;
    private float _p2ScanTimerSec;
    private float _roundRobinTimerSec;
    private int _p1Cursor;
    private int _roundRobinCursor;
    private int _kolDiplomacyCursor;
    private int _deliveredCount;
    private int _lastRoiVisionTurn = -99;
    private int _streamTurnCounter;
    private bool _crisisPlanRequested;
    private bool _crisisPlanGenerating;
    private int _crisisEvalInFlight;

    public int DeliveredCount => _deliveredCount;
    public string StatusSummary =>
        Mode == LLMRunMode.DemoMock
            ? $"演示Mock | 已生成:{_deliveredCount} | 排队:{Gate.PendingCount}"
            : $"{(Mode == LLMRunMode.LocalOllama ? "本地Ollama" : "云端API")} | {Client.LastStatus} | 成功:{Client.SucceededRequests} 熔断:{Client.TimedOutRequests}";

    public LLMScheduler(
        DualTrackLLMClient? client = null,
        TriggerGateOptions? gateOptions = null)
    {
        Client = client ?? new DualTrackLLMClient();
        Gate = new TriggerGate(gateOptions);
    }

    public void ResetForNewSimulation(SimulationEngine engine)
    {
        Gate.Reset();
        while (_completed.TryDequeue(out _)) { }
        while (_streamUpdates.TryDequeue(out _)) { }
        while (_generatedCrisisPlans.TryDequeue(out _)) { }
        while (_completedCrisisEvals.TryDequeue(out _)) { }
        _recentChats.Clear();
        _clockSec = 0;
        _p1ScanTimerSec = 0;
        _p2ScanTimerSec = 0;
        _roundRobinTimerSec = 0;
        _p1Cursor = 0;
        _roundRobinCursor = 0;
        _kolDiplomacyCursor = 0;
        _deliveredCount = 0;
        _streamTurnCounter = 0;
        _lastRoiVisionTurn = -99;
        _evidenceViewedNpcIds.Clear();
        _crisisPlanRequested = false;
        _crisisPlanGenerating = false;
        Volatile.Write(ref _crisisEvalInFlight, 0);

        BuildDiverseAwakeningOrder(engine);

        int n = Math.Min(engine.Agents.Count, _lastConfidenceSnapshot.Length);
        for (int i = 0; i < n; i++)
            _lastConfidenceSnapshot[i] = engine.Agents[i].DisasterConfidence;
    }

    /// <summary>
    /// 构建纯 AI 性格多元化首轮唤醒序列：
    /// 优先交错唤醒不同极端性格（秩序领袖 / 高怀疑反权威 / 极度利己野心 / 独立固守工程 / 易从众听众），
    /// 彻底打破原下标顺序导致前 10 人全是温和社区领袖的同质化瓶颈，开局快速分化出多派系竞争格局！
    /// </summary>
    private void BuildDiverseAwakeningOrder(SimulationEngine engine)
    {
        _diverseAwakeningOrder.Clear();
        var agents = engine.Agents;
        int n = agents.Count;
        if (n == 0) return;

        var used = new bool[n];
        void PickBest(Func<NPCAgent, float> scoreFn)
        {
            int bestIdx = -1;
            float bestVal = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (used[i] || !agents[i].IsAlive) continue;
                float s = scoreFn(agents[i]);
                if (s > bestVal) { bestVal = s; bestIdx = i; }
            }
            if (bestIdx >= 0)
            {
                used[bestIdx] = true;
                _diverseAwakeningOrder.Add(bestIdx);
            }
        }

        // 前 8 位覆盖跨世老兵与全城最具张力的多种人格原型，立刻引爆“多世老兵预警带队 vs 初生新人观望争辩”！
        PickBest(a => (a.SurvivedGenerations > 0 ? 3.0f + a.SurvivedGenerations * 0.5f : 0f) + a.Traits.Altruism + (1f - a.Traits.Conformity));
        PickBest(a => (a.SurvivedGenerations == 0 ? 1.0f : 0f) + a.Traits.Skepticism * 1.6f + (1f - a.Traits.Conformity) * 1.2f + (1f - a.Traits.AuthorityTrust));
        PickBest(a => (1f - a.Traits.Altruism) * 1.8f + (1f - a.Traits.Conformity) * 1.1f + (1f - a.Traits.RiskAversion) * 0.7f);
        PickBest(a => (a.SurvivedGenerations > 0 ? 2.2f : 0f) + (a.Role == AgentRole.Engineer ? 1.2f : 0f) + (1f - a.Traits.Conformity) * 1.2f + a.Traits.RiskAversion);
        PickBest(a => a.Traits.Conformity * 1.5f + a.Traits.RiskAversion * 0.8f); // 首位易响应站队市民
        PickBest(a => (a.Role is AgentRole.Doctor or AgentRole.Police ? 1.4f : 0f) + a.Traits.Altruism + (1f - a.Traits.Conformity));
        PickBest(a => a.Traits.Conformity * 1.4f + a.Traits.Skepticism * 0.7f);   // 次位易响应/摇摆市民
        PickBest(a => (1f - a.Traits.Altruism) * 1.2f + a.Traits.Skepticism * 1.1f + (1f - a.Traits.Conformity));

        // 其余市民按素数步长穿插排布，避免按职业分段扎堆
        int stride = n > 7 ? 7 : 1;
        for (int start = 0; start < stride; start++)
        {
            for (int i = start; i < n; i += stride)
            {
                if (!used[i])
                {
                    used[i] = true;
                    _diverseAwakeningOrder.Add(i);
                }
            }
        }
    }

    /// <summary>
    /// 玩家点击或聚焦指定 NPC 时以最高优先级 P0 触发大模型思考与喊话
    /// </summary>
    public bool RequestPlayerFocusedNpc(int npcId, string reason = "玩家聚焦观察", bool forceBypassCooldown = false)
    {
        return Gate.Enqueue(npcId, TriggerPriority.P0_PlayerSelected, reason, _clockSec, bypassCooldown: forceBypassCooldown);
    }

    /// <summary>
    /// 主动触发一批关键角色（社区领袖 / 医生 / 警员）发言以观察社会传染效果
    /// </summary>
    public int TriggerKeyRolesNow(SimulationEngine engine, int maxCount = 4)
    {
        int added = 0;
        var agents = engine.Agents;
        for (int i = 0; i < agents.Count && added < maxCount; i++)
        {
            var a = agents[i];
            if (!a.IsAlive) continue;
            if (a.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police)
            {
                if (Gate.Enqueue(a.Id, TriggerPriority.P1_KeyRole, "关键角色主动表态", _clockSec, bypassCooldown: true))
                    added++;
            }
        }
        return added;
    }

    /// <summary>
    /// 每帧在主线程调用（耗时 < 0.05ms，纯非阻塞）：回收已完成决策 + 扫描新事件 + 派发异步批次
    /// </summary>
    public void Tick(SimulationEngine engine, string disasterName, float deltaSec)
    {
        _clockSec += deltaSec;

        // 0. 消费实时 SSE 流式增量（驱动 3D 气泡与底部流式思考条逐字浮现）
        while (_streamUpdates.TryDequeue(out var sEvt))
            OnStreamThinkingUpdated?.Invoke(sEvt);

        // 0.2 接收开局动态生成的本局随机隐藏危机化解蓝图并秘密分发初始碎片线索
        while (_generatedCrisisPlans.TryDequeue(out var genPlan))
        {
            _crisisPlanGenerating = false;
            if (engine.CrisisPlan == null)
            {
                engine.InstallCrisisPlan(genPlan);
                // 把拿到初始碎片线索的 NPC 适度提前进队列，让线索自然开始发酵交流
                for (int i = 0; i < engine.Agents.Count; i++)
                {
                    if (engine.Agents[i].IsAlive && engine.Agents[i].KnownClues.Count > 0)
                        Gate.Enqueue(engine.Agents[i].Id, TriggerPriority.P1_KeyRole, "发现私下异常线索开始分析", _clockSec, bypassCooldown: true);
                }
            }
        }

        // 0.4 消费危机破解尝试的客观裁决结果
        while (_completedCrisisEvals.TryDequeue(out var evalItem))
        {
            if (evalItem.ActorId >= 0 && evalItem.ActorId < engine.Agents.Count)
                engine.ApplyCrisisAttemptEvaluation(engine.Agents[evalItem.ActorId], evalItem.Approach, evalItem.Eval);
        }

        // 0.6 纯 AI 模式下按配置开局自动触发一次动态危机蓝图生成（绝不写死剧本！）
        if (AutoGenerateCrisisPlan && engine.Config.PureAiMode && engine.CrisisPlan == null && !_crisisPlanRequested)
        {
            _crisisPlanRequested = true;
            RequestDynamicCrisisPlanGeneration(engine, disasterName);
        }

        // 1. 线程安全回收后台已返回的 LLMDirective
        DrainCompletedDirectives(engine);

        // 等待开局危机蓝图就绪（最多 2~3 秒）再发出首个单人流式思考，避免本地单卡同时争抢
        if (_crisisPlanGenerating) return;

        // 1.5 监听新自动涌现或刚被玩家册封的 KOL，立即高优触发首次布道喊话
        while (engine.Kols.NewlyEmergedKolIds.Count > 0)
        {
            int newKolId = engine.Kols.NewlyEmergedKolIds.Dequeue();
            if (newKolId >= 0 && newKolId < engine.Agents.Count)
            {
                var k = engine.Agents[newKolId];
                var prio = k.IsPlayerAppointedKol ? TriggerPriority.P0_PlayerSelected : TriggerPriority.P1_KeyRole;
                Gate.Enqueue(newKolId, prio, "新晋意见领袖布道", _clockSec, bypassCooldown: true);
            }
        }

        if (engine.Config.PureAiMode)
        {
            // 纯 AI 独立人格模式：全员公平连续轮询！让全城 50 位独立灵魂人人平等地持续由大模型思考做决定
            _roundRobinTimerSec += deltaSec;
            if (_roundRobinTimerSec >= 1.2f && Gate.PendingCount < 6)
            {
                _roundRobinTimerSec = 0f;
                ScanPureAiRoundRobin(engine);
            }
        }
        else
        {
            // 2. 低频省钱扫描 P1 关键角色与活跃 KOL（每 11 秒扫描一次）
            _p1ScanTimerSec += deltaSec;
            if (_p1ScanTimerSec >= 11.0f)
            {
                _p1ScanTimerSec = 0f;
                ScanKeyRoles(engine);
            }

            // 3. 低频省钱扫描 P2 重大事件市民（每 9 秒扫描一次）
            _p2ScanTimerSec += deltaSec;
            if (_p2ScanTimerSec >= 9.0f)
            {
                _p2ScanTimerSec = 0f;
                ScanEventCitizens(engine);
            }
        }

        // 4. 询问 TriggerGate 是否放行下一批（4~6 人，或含 P0 立即放行）
        if (!Gate.TryDequeueBatch(_clockSec, _dequeueBuf)) return;

        // 拷贝本批 NPC 轻量快照用于后台安全读取（避免跨线程读写 SimulationEngine）
        var batchSnapshots = new List<(NPCAgent Snapshot, TriggerPriority Priority)>(_dequeueBuf.Count);
        for (int i = 0; i < _dequeueBuf.Count; i++)
        {
            var req = _dequeueBuf[i];
            if (req.NpcId < 0 || req.NpcId >= engine.Agents.Count) continue;
            var src = engine.Agents[req.NpcId];
            if (!src.IsAlive) continue;

            var snap = new NPCAgent
            {
                Id = src.Id,
                Name = src.Name,
                Role = src.Role,
                Occupation = src.Occupation,
                PersonaBio = src.PersonaBio,
                IsKol = src.IsKol,
                IsPlayerAppointedKol = src.IsPlayerAppointedKol,
                Ideology = src.Ideology,
                CustomDoctrineName = src.CustomDoctrineName,
                KolManifesto = src.KolManifesto,
                FollowingKolId = src.FollowingKolId,
                FollowerCount = src.FollowerCount,
                FactionSupplies = src.FactionSupplies,
                AlliedKolId = src.AlliedKolId,
                EquippedTool = src.EquippedTool,
                HasStudiedArchive = src.HasStudiedArchive,
                RequestedStudyCaseCode = src.RequestedStudyCaseCode,
                StudiedArchiveCode = src.StudiedArchiveCode,
                StudiedArchiveTitle = src.StudiedArchiveTitle,
                StudiedArchiveBrief = src.StudiedArchiveBrief,
                PendingArchiveDigestText = src.PendingArchiveDigestText,
                TimesTaughtOthers = src.TimesTaughtOthers,
                SurvivedGenerations = src.SurvivedGenerations,
                VeteranBestToolHint = src.VeteranBestToolHint,
                X = src.X,
                Z = src.Z,
                SuppliesDays = src.SuppliesDays,
                Health = src.Health,
                Panic = src.Panic,
                DisasterConfidence = src.DisasterConfidence,
                CurrentAction = src.CurrentAction,
                InSafeZone = src.InSafeZone,
                Traits = src.Traits
            };
            for (int m = 0; m < Math.Min(3, src.Memories.Count); m++)
                snap.Memories.Add(src.Memories[m]);
            for (int v = 0; v < Math.Min(2, src.VeteranLessons.Count); v++)
                snap.VeteranLessons.Add(src.VeteranLessons[v]);
            for (int c = 0; c < Math.Min(3, src.KnownClues.Count); c++)
                snap.KnownClues.Add(src.KnownClues[c]);
            for (int ins = 0; ins < Math.Min(2, src.PersonalInsights.Count); ins++)
                snap.PersonalInsights.Add(src.PersonalInsights[ins]);

            batchSnapshots.Add((snap, req.Priority));
        }

        if (batchSnapshots.Count == 0)
        {
            Gate.NotifyRequestCompleted();
            return;
        }

        // 收集全城存活 KOL 战略情报摘要（含派系宣言与当前行动），供市民清晰选边站队、供 KOL 权衡结盟与暗算！
        var activeKolIntel = new List<object>(8);
        var topKols = KolSystem.GetTopKols(engine.Agents, maxCount: 10);
        for (int k = 0; k < topKols.Count; k++)
        {
            var tk = topKols[k];
            string shortManifesto = string.IsNullOrWhiteSpace(tk.KolManifesto)
                ? string.Empty
                : (tk.KolManifesto.Length > 28 ? tk.KolManifesto[..28] : tk.KolManifesto);
            activeKolIntel.Add(new
            {
                id = tk.Id,
                name = tk.Name,
                job = tk.Occupation,
                doctrine = KolSystem.GetKolDoctrineTitle(tk),
                manifesto = shortManifesto,
                action = tk.CurrentAction.ToString(),
                followers = tk.FollowerCount,
                supplies = MathF.Round(tk.FactionSupplies, 1),
                alliedKolId = tk.AlliedKolId
            });
        }

        // 收集最近 6 条公开聊天记录（供 NPC/KOL 互相 @回复、反驳、附和与表情互动）
        var recentChatPayload = new List<object>(6);
        int chatTake = Math.Min(6, _recentChats.Count);
        for (int c = 0; c < chatTake; c++)
        {
            var ch = _recentChats[c];
            recentChatPayload.Add(new
            {
                speakerId = ch.SpeakerId,
                speakerName = ch.SpeakerName,
                occupation = ch.Occupation,
                isKol = ch.IsKol,
                doctrine = ch.DoctrineTitle,
                replyTo = ch.ReplyToName,
                speech = ch.Speech,
                sticker = ch.StickerId
            });
        }

        // 收集全城最新死讯（含死因）与帮派争斗/结盟事件（硬截断最多 5 条，严守 8K 预算，让所有 AI 及时知情趋利避害！）
        var recentEventPayload = new List<string>(5);
        int evtTake = Math.Min(5, engine.RecentWorldEvents.Count);
        for (int e = 0; e < evtTake; e++)
        {
            string txt = engine.RecentWorldEvents[e].Text;
            recentEventPayload.Add(txt.Length > 48 ? txt[..48] : txt);
        }

        // 【按需局部精准看图门控】：平时 0 图片极速纯文本流式！仅当该 NPC 真正遇到文字无法表达的神秘物证图或局部险境/物品特写时才看 224×224 小图！
        bool singleStreaming = UseStreamingSingleMode && batchSnapshots.Count == 1;
        string? visionFrame = null;
        string? visionCaption = null;
        TargetedVisionPayload? targetedVision = null;

        if (EnableVision && Mode != LLMRunMode.DemoMock && singleStreaming)
        {
            var realNpc = engine.Agents[batchSnapshots[0].Snapshot.Id];
            TargetedVisionKind needKind = DetermineTargetedVisionNeed(engine, realNpc);
            if (needKind != TargetedVisionKind.None && TargetedVisionProvider != null)
            {
                targetedVision = TargetedVisionProvider(realNpc, needKind, disasterName);
                if (targetedVision != null && !string.IsNullOrWhiteSpace(targetedVision.Base64Jpeg))
                {
                    visionFrame = targetedVision.Base64Jpeg;
                    visionCaption = targetedVision.Caption;
                    if (needKind == TargetedVisionKind.CrisisEvidenceArtifact)
                        _evidenceViewedNpcIds.Add(realNpc.Id);
                    else
                        _lastRoiVisionTurn = _streamTurnCounter;
                }
            }
            OnTargetedVisionUsed?.Invoke(realNpc.Id, targetedVision);
        }
        else if (EnableVision && !string.IsNullOrWhiteSpace(LatestSceneImageBase64) && !singleStreaming)
        {
            visionFrame = LatestSceneImageBase64;
            LatestSceneImageBase64 = null;
        }

        if (singleStreaming)
            _streamTurnCounter++;

        int unaffiliatedCount = 0;
        for (int a = 0; a < engine.Agents.Count; a++)
            if (engine.Agents[a].IsAlive && !engine.Agents[a].IsKol && engine.Agents[a].FollowingKolId == null)
                unaffiliatedCount++;

        float remainingHours = engine.RemainingCountdownHours;
        float simHour = engine.ElapsedSimHours;
        int maxKols = engine.Kols.MaxKols;
        string? archiveCatalogHint = engine.ArchiveLibrary?.GetCatalogHintForDisaster(disasterName);
        IReadOnlyList<ArchiveIndexEntry>? archiveIndex = singleStreaming
            ? engine.ArchiveLibrary?.BuildCompactIndexForAi(disasterName, maxEntries: 6)
            : null;
        object? crisisBoard = engine.CrisisPlan?.BuildNonSpoilerBoardForAi();
        object? singleSpatialContext = singleStreaming
            ? BuildSpatialContextForNpc(engine, batchSnapshots[0].Snapshot)
            : null;
        LLMRunMode modeSnapshot = Mode;

        _ = Task.Run(async () =>
        {
            try
            {
                if (modeSnapshot == LLMRunMode.DemoMock)
                {
                    await Task.Delay(120, _lifetimeCts.Token);
                    PublicChatEntry? latestChat = _recentChats.Count > 0 ? _recentChats[0] : null;
                    foreach (var (snap, prio) in batchSnapshots)
                    {
                        var dir = BuildDeterministicDemoDirective(snap, disasterName, simHour, latestChat);
                        _streamUpdates.Enqueue(new StreamThinkingArgs(snap.Id, snap.Name, snap.Occupation, snap.IsKol, dir.InnerMonologue, dir.SpeechBubble, IsFinished: true));
                        _completed.Enqueue((snap.Id, dir, prio, true));
                    }
                    return;
                }

                var track = modeSnapshot == LLMRunMode.LocalOllama
                    ? LLMTrack.LocalHighFreq
                    : LLMTrack.CloudHighQuality;

                if (singleStreaming)
                {
                    var (snap, prio) = batchSnapshots[0];
                    _streamUpdates.Enqueue(new StreamThinkingArgs(snap.Id, snap.Name, snap.Occupation, snap.IsKol, "正在独立研判局势与路线...", string.Empty, IsFinished: false));

                    var dir = await Client.DecideSingleStreamingAsync(
                        snap,
                        disasterName,
                        simHour,
                        track,
                        singleSpatialContext!,
                        crisisBoard,
                        activeKolIntel,
                        recentChatPayload,
                        recentEventPayload,
                        visionFrame,
                        remainingHours,
                        unaffiliatedCount,
                        maxKols,
                        archiveCatalogHint,
                        onStreamPartial: (id, mono, sp) =>
                        {
                            _streamUpdates.Enqueue(new StreamThinkingArgs(snap.Id, snap.Name, snap.Occupation, snap.IsKol, mono, sp, IsFinished: false));
                        },
                        externalCt: _lifetimeCts.Token,
                        visionCaption: visionCaption,
                        archiveIndex: archiveIndex);

                    if (dir != null)
                    {
                        _streamUpdates.Enqueue(new StreamThinkingArgs(snap.Id, snap.Name, snap.Occupation, snap.IsKol, dir.InnerMonologue, dir.SpeechBubble, IsFinished: true));
                        _completed.Enqueue((snap.Id, dir, prio, false));
                    }
                    else
                    {
                        _streamUpdates.Enqueue(new StreamThinkingArgs(snap.Id, snap.Name, snap.Occupation, snap.IsKol, string.Empty, string.Empty, IsFinished: true));
                    }
                    return;
                }

                var npcsOnly = new List<NPCAgent>(batchSnapshots.Count);
                var prioMap = new Dictionary<int, TriggerPriority>(batchSnapshots.Count);
                foreach (var (snap, prio) in batchSnapshots)
                {
                    npcsOnly.Add(snap);
                    prioMap[snap.Id] = prio;
                }

                var directives = await Client.DecideBatchAsync(
                    npcsOnly,
                    disasterName,
                    simHour,
                    track,
                    _lifetimeCts.Token,
                    activeKolIntel,
                    recentChatPayload,
                    visionFrame,
                    remainingHours,
                    unaffiliatedCount,
                    maxKols,
                    archiveCatalogHint,
                    recentEventPayload);

                foreach (var kv in directives)
                {
                    var prio = prioMap.TryGetValue(kv.Key, out var p) ? p : TriggerPriority.P2_EventCitizen;
                    _completed.Enqueue((kv.Key, kv.Value, prio, false));
                }
            }
            catch (OperationCanceledException)
            {
                // 生命周期取消，静默退出
            }
            finally
            {
                Gate.NotifyRequestCompleted();
            }
        });
    }

    /// <summary>
    /// 按需视觉门控判定：仅在纯文字无法完整表达的 2 类高价值场景下才触发 224×224 局部视觉分析，其余全部纯文本极速流式！
    /// 1) 神秘视觉物证图（持有危机碎片线索 / 已进资料馆 / 身处医院或资料馆调查的专业人士，且尚未读过物证图）；
    /// 2) 局部险境/物品特写 ROI（身处烈火浓烟/险境或刚自造新工具，且距上次局部特写至少间隔 4 轮以控速省流）。
    /// </summary>
    public TargetedVisionKind DetermineTargetedVisionNeed(SimulationEngine engine, NPCAgent npc)
    {
        // 1. 优先触发：解读文字无法表达的神秘视觉物证图（频谱波形/显微镜切片/管网热力图）
        if (engine.CrisisPlan != null && !engine.CrisisPlan.IsFullySolved && !_evidenceViewedNpcIds.Contains(npc.Id))
        {
            bool hasClueOrArchive = npc.KnownClues.Count > 0 || npc.HasStudiedArchive;
            bool nearResearchVenue = IsNearPoint(npc.X, npc.Z, engine.Layout.LibraryPoint.X, engine.Layout.LibraryPoint.Z, 42f)
                                     || IsNearPoint(npc.X, npc.Z, engine.Layout.HospitalPoint.X, engine.Layout.HospitalPoint.Z, 42f);
            bool specialistAtVenue = nearResearchVenue && npc.Role is AgentRole.Doctor or AgentRole.Engineer or AgentRole.Police or AgentRole.CommunityLeader;

            if (hasClueOrArchive || specialistAtVenue)
                return TargetedVisionKind.CrisisEvidenceArtifact;
        }

        // 2. 次优触发：身处局部火海/危机现场或持有自制特殊物品时，仅裁取 224×224 无 UI 局部特写（至少间隔 4 轮防频繁看图）
        if (_streamTurnCounter - _lastRoiVisionTurn >= 4)
        {
            float localHazard = engine.Grid.SampleHazardAt(npc.X, npc.Z);
            if (localHazard > 0.14f || npc.EquippedTool != null)
                return TargetedVisionKind.LocalHazardOrItemRoi;
        }

        return TargetedVisionKind.None;
    }

    private static bool IsNearPoint(float x, float z, float tx, float tz, float radius)
    {
        float dx = x - tx;
        float dz = z - tz;
        return dx * dx + dz * dz <= radius * radius;
    }

    private void RequestDynamicCrisisPlanGeneration(SimulationEngine engine, string disasterName)
    {
        if (Mode == LLMRunMode.DemoMock)
        {
            engine.InstallCrisisPlan(CrisisSolutionPlan.CreateRandomizedFallback(disasterName, engine.Agents, engine.Config.Seed));
            return;
        }

        _crisisPlanGenerating = true;
        var occupations = engine.Agents.Select(a => a.Occupation).Distinct().Take(20).ToList();
        int seed = engine.Config.Seed;
        var track = Mode == LLMRunMode.LocalOllama ? LLMTrack.LocalHighFreq : LLMTrack.CloudHighQuality;
        var fallbackPlan = CrisisSolutionPlan.CreateRandomizedFallback(disasterName, engine.Agents, seed);

        _ = Task.Run(async () =>
        {
            try
            {
                var llmPlan = await Client.GenerateCrisisPlanAsync(disasterName, occupations, seed, track, _lifetimeCts.Token);
                _generatedCrisisPlans.Enqueue(llmPlan ?? fallbackPlan);
            }
            catch (OperationCanceledException)
            {
                _generatedCrisisPlans.Enqueue(fallbackPlan);
            }
        });
    }

    /// <summary>
    /// 为单个 AI 构建极简空间地图认知（自身位置、城市关键方位坐标与 5 位附近/不同专业同行坐标），赋能自主自由寻路！
    /// </summary>
    private static object BuildSpatialContextForNpc(SimulationEngine engine, NPCAgent me)
    {
        var layout = engine.Layout;
        string zoneName = layout.ClassifyZone(me.X, me.Z) switch
        {
            ZoneType.CentralPark      => "中心资料馆广场",
            ZoneType.UrbanCore        => "城市核心区",
            ZoneType.SuburbanRural    => "郊区乡村",
            ZoneType.Wilderness       => "北部旷野高速",
            ZoneType.MountainSafeZone => "北山安全区",
            _                         => "城区"
        };

        // 挑选最多 5 位关键同行（优先：最近 2 位活人 + 1 位活跃 KOL + 2 位不同专业如医生/工程师/通信工）
        var peers = new List<object>(5);
        var picked = new HashSet<int> { me.Id };

        void TryAddPeer(NPCAgent other)
        {
            if (peers.Count >= 5 || !other.IsAlive || !picked.Add(other.Id)) return;
            float dist = MathF.Sqrt((other.X - me.X) * (other.X - me.X) + (other.Z - me.Z) * (other.Z - me.Z));
            peers.Add(new
            {
                id = other.Id,
                name = other.Name,
                job = other.Occupation,
                isKol = other.IsKol ? (bool?)true : null,
                dist = MathF.Round(dist, 0),
                pos = new[] { MathF.Round(other.X, 0), MathF.Round(other.Z, 0) }
            });
        }

        // 1. 距离最近 2 位活人
        var nearest = engine.Agents
            .Where(a => a.IsAlive && a.Id != me.Id)
            .OrderBy(a => (a.X - me.X) * (a.X - me.X) + (a.Z - me.Z) * (a.Z - me.Z))
            .Take(2)
            .ToList();
        foreach (var n in nearest) TryAddPeer(n);

        // 2. 城中代表性专业人士与 KOL（便于 AI 自主决定 goto_npc 找专家协作破解灾难！）
        var specialists = engine.Agents
            .Where(a => a.IsAlive && a.Id != me.Id && (a.IsKol || a.Role is AgentRole.Doctor or AgentRole.Engineer or AgentRole.Police or AgentRole.CommunityLeader))
            .Take(6)
            .ToList();
        foreach (var sp in specialists) TryAddPeer(sp);

        return new
        {
            myPos = new[] { MathF.Round(me.X, 0), MathF.Round(me.Z, 0) },
            myZone = zoneName,
            landmarks = $"北山(0,{layout.SafeZoneZ:F0}) 资料馆({layout.LibraryPoint.X:F0},{layout.LibraryPoint.Z:F0}) 超市({layout.SupermarketPoint.X:F0},{layout.SupermarketPoint.Z:F0}) 医院({layout.HospitalPoint.X:F0},{layout.HospitalPoint.Z:F0})",
            knownPeers = peers
        };
    }

    private void DrainCompletedDirectives(SimulationEngine engine)
    {
        var agents = engine.Agents;
        while (_completed.TryDequeue(out var item))
        {
            if (item.NpcId < 0 || item.NpcId >= agents.Count) continue;
            var npc = agents[item.NpcId];
            if (!npc.IsAlive) continue;

            npc.ActiveDirective = item.Directive;
            // 重置锁计时器，使 LLM 下发的新策略偏置在下一个 AI 切片迅速生效
            npc.ActionLockTimer = MathF.Min(npc.ActionLockTimer, 0.5f);
            _deliveredCount++;

            if (!string.IsNullOrWhiteSpace(item.Directive.ProposedPersona) && string.IsNullOrWhiteSpace(npc.PersonaBio))
                npc.PersonaBio = item.Directive.ProposedPersona;

            if (!string.IsNullOrWhiteSpace(item.Directive.InnerMonologue))
                npc.PushMemory(engine.ElapsedSimHours, $"[思考] {item.Directive.InnerMonologue}", 0.7f);
            if (!string.IsNullOrWhiteSpace(item.Directive.VisualObservation))
                npc.PushMemory(engine.ElapsedSimHours, $"[目击] {item.Directive.VisualObservation}", 0.78f);

            // 0. 纯 AI 直接行动执行：完全由该 NPC 自己的大模型亲口拍板动作、自由路线规划与去向（零数学公式干涉！）
            ActionType prevAction = npc.CurrentAction;
            if (item.Directive.ChosenAction is ActionType aiChosen)
            {
                engine.ApplyAiActionDecision(npc, aiChosen, item.Directive.TargetIntent, item.Directive.MovePlan);
            }
            else if (engine.Config.PureAiMode)
            {
                if (item.Directive.MovePlan != null)
                    engine.ApplyAiActionDecision(npc, npc.CurrentAction, item.Directive.TargetIntent, item.Directive.MovePlan);
                else
                    npc.AiDecisionCount++;
            }

            // 0.1 资料馆自主选卷、一次性消化心得卸卷与主动知识传授（O(1) 上下文闭环！）
            if (!string.IsNullOrWhiteSpace(item.Directive.RequestedStudyCaseCode))
            {
                npc.RequestedStudyCaseCode = item.Directive.RequestedStudyCaseCode;
                // 若 AI 指定了想学的卷号且正身处资料馆附近，立刻借阅对应卷宗
                if (engine.ArchiveLibrary != null && engine.ArchiveLibrary.Count > 0)
                    engine.TryStudyAtArchiveLibrary(npc, bypassDistanceCheck: false);
            }

            if (!string.IsNullOrWhiteSpace(item.Directive.StudyInsight))
            {
                engine.ApplyNpcStudyInsight(npc, item.Directive.StudyInsight);
            }
            else if (!string.IsNullOrWhiteSpace(npc.PendingArchiveDigestText))
            {
                // 即使模型未单独填 studyInsight，读完当次思考后也立即浓缩或卸下原卷正文，严防原文滞留撑爆 8K 上下文！
                string autoDigest = !string.IsNullOrWhiteSpace(item.Directive.InnerMonologue)
                    ? item.Directive.InnerMonologue
                    : string.Empty;
                engine.ApplyNpcStudyInsight(npc, autoDigest);
            }

            if (item.Directive.TeachTargetNpcId is int studentId
                && studentId >= 0 && studentId < agents.Count && studentId != npc.Id
                && agents[studentId].IsAlive)
            {
                engine.ApplyKnowledgeTeaching(npc, agents[studentId], item.Directive.StudyInsight, viaFaceToFace: false);
            }

            // 0.2 线索公开分享与自主灾前危机化解尝试（异步由本地 LLM 客观裁决推进！）
            if (engine.CrisisPlan != null && !engine.CrisisPlan.IsFullySolved)
            {
                if (!string.IsNullOrWhiteSpace(item.Directive.SharedClue)
                    && engine.CrisisPlan.TryAddPublicClue(item.Directive.SharedClue))
                {
                    engine.PushWorldFeedEvent(
                        WorldFeedKind.Milestone,
                        "craft_idea",
                        $"🔎 公开线索：{npc.Occupation}{npc.Name} 分享发现「{item.Directive.SharedClue}」",
                        npc.Id, npc.X, npc.Z);
                }

                if (item.Directive.CrisisAction is CrisisAttemptOrder cOrder
                    && !string.IsNullOrWhiteSpace(cOrder.Approach))
                {
                    DispatchCrisisAttemptEvaluation(engine, npc, cOrder);
                }
            }

            // 当 KOL 亲自判断撤离时机已到、首次改选 Evacuate/FleeDanger 时，立刻向全阵营发送集结撤离号令并唤醒追随者思考跟随！
            if (npc.IsKol && prevAction != npc.CurrentAction && npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
            {
                engine.RecordTimelineStep("总撤离", $"KOL {npc.Occupation}{npc.Name}【{KolSystem.GetKolDoctrineTitle(npc)}】判断时机成熟，下令率众撤离");
                int notified = 0;
                for (int fi = 0; fi < agents.Count; fi++)
                {
                    var f = agents[fi];
                    if (!f.IsAlive || f.FollowingKolId != npc.Id) continue;
                    f.PushMemory(engine.ElapsedSimHours, $"领袖 {npc.Name} 判断时机已到，下令全阵营立刻开始撤离！", 0.94f);
                    if (notified < 4)
                    {
                        Gate.Enqueue(f.Id, TriggerPriority.P1_KeyRole, "响应领袖撤离总动员", _clockSec, bypassCooldown: true);
                        notified++;
                    }
                }
            }

            // 0.5 纯 AI 模式下由 NPC 自己决定是否站出来成为 KOL，或自己决定追随哪位 KOL / 独立
            bool becameNewKol = false;
            if (item.Directive.WantBecomeKol && !npc.IsKol)
            {
                becameNewKol = engine.Kols.TryPromoteByAiWill(
                    npc,
                    item.Directive.ProposedDoctrineName,
                    item.Directive.ProposedManifesto,
                    item.Directive.ActionBiases,
                    engine.Agents,
                    engine.ElapsedSimHours,
                    engine.Grid);
                if (becameNewKol)
                {
                    string docTitle = KolSystem.GetKolDoctrineTitle(npc);
                    engine.RecordTimelineStep("KOL崛起", $"{npc.Occupation}{npc.Name}自主创立【{docTitle}】：{npc.KolManifesto}");
                    engine.PushWorldFeedEvent(
                        Core.Simulation.Disasters.WorldFeedKind.Milestone,
                        "salute_rally",
                        $"👑 建派：{npc.Occupation}{npc.Name} 创立【{docTitle}】——「{npc.KolManifesto}」",
                        npc.Id, npc.X, npc.Z);
                }
            }
            else if (!npc.IsKol && item.Directive.WantFollowKolId is int desiredKol)
            {
                int? beforeKol = npc.FollowingKolId;
                if (engine.Kols.ApplyAiFollowChoice(npc, desiredKol, engine.Agents, engine.ElapsedSimHours))
                {
                    if (desiredKol >= 0 && desiredKol < agents.Count)
                    {
                        var leader = agents[desiredKol];
                        engine.PushWorldFeedEvent(
                            Core.Simulation.Disasters.WorldFeedKind.Alliance,
                            "salute_rally",
                            $"🚩 入伙：{npc.Occupation}{npc.Name} 加入 {leader.Name}【{KolSystem.GetKolDoctrineTitle(leader)}】(现有{leader.FollowerCount}人)",
                            npc.Id, npc.X, npc.Z);
                    }
                    else if (beforeKol is int oldId && oldId >= 0 && oldId < agents.Count)
                    {
                        engine.PushWorldFeedEvent(
                            Core.Simulation.Disasters.WorldFeedKind.Conflict,
                            "angry_fight",
                            $"💔 脱离：{npc.Occupation}{npc.Name} 脱离 {agents[oldId].Name} 阵营自行求生",
                            npc.Id, npc.X, npc.Z);
                    }
                }
            }

            // 1. 开放式 KOL 原创主张与行动偏置应用（不限死 4 派系，由大模型结合职业与性格自由演化！）
            if (npc.IsKol && !npc.IsPlayerAppointedKol &&
                (!string.IsNullOrWhiteSpace(item.Directive.ProposedDoctrineName) || !string.IsNullOrWhiteSpace(item.Directive.ProposedManifesto)))
            {
                engine.Kols.ApplyAiDoctrine(
                    npc,
                    item.Directive.ProposedDoctrineName,
                    item.Directive.ProposedManifesto,
                    item.Directive.ActionBiases,
                    engine.ElapsedSimHours,
                    engine.Grid);
            }

            // 2. 开放式自由发明武器与工具落地（不限制类型，只要尚无工具或耐久低于 30% 即装备并生效）
            if (item.Directive.InventedTool != null && (npc.EquippedTool == null || npc.EquippedTool.Durability < 0.30f))
            {
                var rawTool = item.Directive.InventedTool;
                var boundTool = new CraftedTool
                {
                    Name = rawTool.Name,
                    Description = rawTool.Description,
                    CreatorName = npc.Name,
                    CreatorOccupation = npc.Occupation,
                    FireSuppression = rawTool.FireSuppression,
                    MedicalProtection = rawTool.MedicalProtection,
                    CombatPower = rawTool.CombatPower,
                    BlastShielding = rawTool.BlastShielding,
                    MobilityUtility = rawTool.MobilityUtility,
                    Durability = 1.0f
                };
                engine.EquipAndBroadcastTool(npc, boundTool);
            }

            // 3. 大模型驱动 KOL 自主外交与权谋暗算
            if (npc.IsKol && item.Directive.DiplomacyOrder is AIDiplomacyOrder dip)
            {
                if (engine.Kols.ApplyAiDiplomacyOrder(npc, dip, engine.Agents, engine.Grid, engine.ElapsedSimHours, _diplomacyRng))
                {
                    string targetName = dip.TargetKolId >= 0 && dip.TargetKolId < agents.Count ? agents[dip.TargetKolId].Name : $"#{dip.TargetKolId}";
                    bool isAlly = dip.Action.Equals("ally", StringComparison.OrdinalIgnoreCase);
                    string dipLabel = dip.Action.ToLowerInvariant() switch
                    {
                        "ally"           => "战略结盟",
                        "steal_supplies" => "暗夜劫粮",
                        "smear"          => "舆论抹黑",
                        "lure_hazard"    => "祸水东引",
                        "backstab"       => "背刺盟友",
                        _                => $"权谋({dip.Action})"
                    };
                    engine.RecordTimelineStep("阵营外交", $"{npc.Name}对{targetName}发动{dipLabel}：{dip.Reason}");
                    engine.PushWorldFeedEvent(
                        isAlly ? Core.Simulation.Disasters.WorldFeedKind.Alliance : Core.Simulation.Disasters.WorldFeedKind.Conflict,
                        isAlly ? "ally_shake" : "knife_betray",
                        isAlly
                            ? $"🤝 结盟：{npc.Name} 与 {targetName} 结成同盟共享物资（{dip.Reason}）"
                            : $"🗡️ 争斗：{npc.Name} 对 {targetName} 发动【{dipLabel}】（{dip.Reason}）",
                        npc.Id, npc.X, npc.Z);
                }
            }

            // 4. 处理 NPC 与 KOL 之间的 @回复真实社交互动（写入对方记忆并双向影响信念）
            int? replyToId = item.Directive.ReplyToNpcId;
            string replyToName = string.Empty;
            if (replyToId is int targetId && targetId >= 0 && targetId < agents.Count && targetId != npc.Id && agents[targetId].IsAlive)
            {
                var target = agents[targetId];
                replyToName = target.Name;
                if (!string.IsNullOrWhiteSpace(item.Directive.SpeechBubble))
                {
                    target.PushMemory(engine.ElapsedSimHours, $"收到 {npc.Occupation}{npc.Name} @回复：「{item.Directive.SpeechBubble}」", 0.72f);
                    if (item.Directive.BroadcastConfidence > 0.05f)
                        BeliefPropagator.ApplyMessage(target, InfoSourceType.SocialChat, item.Directive.BroadcastConfidence, engine.ElapsedSimHours, npc.IsKol ? 0.65f : 0.45f);
                    // 语义一致性对齐：若非 KOL 市民明确 @回复了一位存活 KOL 且话语表达支持/协同入伙，但模型漏填了 followKolId（null，而非明确拒绝的 -1），自动同步落入其阵营
                    if (!npc.IsKol && target.IsKol && !item.Directive.WantBecomeKol
                        && item.Directive.WantFollowKolId == null
                        && npc.FollowingKolId != target.Id
                        && npc.CurrentAction != ActionType.LootSupplies
                        && IsAffirmativeKolReply(item.Directive.SpeechBubble, item.Directive.StickerId))
                    {
                        if (engine.Kols.ApplyAiFollowChoice(npc, target.Id, engine.Agents, engine.ElapsedSimHours))
                        {
                            engine.PushWorldFeedEvent(
                                Core.Simulation.Disasters.WorldFeedKind.Alliance,
                                "salute_rally",
                                $"🚩 入伙：{npc.Occupation}{npc.Name} 响应加入 {target.Name}【{KolSystem.GetKolDoctrineTitle(target)}】(现有{target.FollowerCount}人)",
                                npc.Id, npc.X, npc.Z);
                        }
                    }
                    // 若是普通市民主动响应某位 KOL，且该 KOL 不是对手，略微增强追随好感
                    if (!npc.IsKol && target.IsKol && npc.FollowingKolId == target.Id)
                        npc.Allegiance = MathF.Min(1f, npc.Allegiance + 0.08f);
                }
            }
            else
            {
                replyToId = null;
            }

            // 纯 AI 互动拉锯闭环：当 KOL 刚崛起或公开发声号召时，立即邀请周边/散人听众进入思考队列自主表态（站队 / 反驳 / 另立山头）
            if (engine.Config.PureAiMode && npc.IsKol && (becameNewKol || !string.IsNullOrWhiteSpace(item.Directive.SpeechBubble)))
            {
                QueueAudienceReactionsToKol(engine, npc, item.Directive.SpeechBubble, maxListeners: becameNewKol ? 2 : 1);
            }

            // 活跃 KOL / 社区领袖 / 医生 / 警员的公开喊话自动向周边市民传播信念
            if ((npc.IsKol || npc.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police)
                && item.Directive.BroadcastConfidence > 0.05f)
            {
                PropagateLeaderShout(engine, npc, item.Directive.BroadcastConfidence);
            }

            string stickerId = ResolveFallbackSticker(npc, item.Directive);
            string doctrineTitle = npc.IsKol ? KolSystem.GetKolDoctrineTitle(npc) : string.Empty;

            if (!string.IsNullOrWhiteSpace(item.Directive.SpeechBubble))
            {
                _recentChats.Insert(0, new PublicChatEntry(
                    npc.Id, npc.Name, npc.Occupation, npc.IsKol, doctrineTitle,
                    replyToId, replyToName, item.Directive.SpeechBubble, stickerId,
                    item.Directive.VisualObservation, engine.ElapsedSimHours, npc.X, npc.Z));
                if (_recentChats.Count > 24)
                    _recentChats.RemoveAt(_recentChats.Count - 1);

                OnSpeechGenerated?.Invoke(new SpeechEventArgs(
                    npc.Id,
                    npc.Name,
                    npc.Role,
                    item.Directive.SpeechBubble,
                    item.Directive.InnerMonologue,
                    item.Priority,
                    item.IsMock,
                    npc.IsKol,
                    npc.IsPlayerAppointedKol,
                    npc.Ideology,
                    npc.FollowerCount,
                    npc.Occupation,
                    doctrineTitle,
                    replyToId,
                    replyToName,
                    stickerId,
                    item.Directive.VisualObservation));
            }
        }
    }

    /// <summary>
    /// 异步派发 NPC 危机化解尝试的客观裁决（本地大模型严格评估，Mock 或离线时走客观条件规则兜底）
    /// </summary>
    private void DispatchCrisisAttemptEvaluation(SimulationEngine engine, NPCAgent actor, CrisisAttemptOrder order)
    {
        var plan = engine.CrisisPlan;
        if (plan == null || plan.IsFullySolved) return;
        var currentStep = plan.GetCurrentActiveStep();
        if (currentStep == null) return;

        // 限制同时仅 1 个裁决在途，避免多请求竞争本地显存
        if (Interlocked.CompareExchange(ref _crisisEvalInFlight, 1, 0) != 0) return;

        string partnerNote = "独自尝试";
        bool hasPartner = false;
        if (order.PartnerNpcId is int pid && pid >= 0 && pid < engine.Agents.Count && engine.Agents[pid].IsAlive)
        {
            var p = engine.Agents[pid];
            float dist = MathF.Sqrt((p.X - actor.X) * (p.X - actor.X) + (p.Z - actor.Z) * (p.Z - actor.Z));
            partnerNote = $"协作伙伴:{p.Occupation}{p.Name}(相距{dist:F0}m)";
            hasPartner = true;
        }
        else if (actor.LastMetNpcId is int mid && engine.ElapsedSimHours - actor.LastMetSimHour <= 6f)
        {
            partnerNote = $"近期已与同行#{mid}会面交换线索";
            hasPartner = true;
        }
        else if (actor.AlliedKolId.HasValue || actor.FollowerCount >= 2 || actor.FollowingKolId.HasValue)
        {
            partnerNote = "处于阵营/同盟协作状态";
            hasPartner = true;
        }

        string zoneName = engine.Layout.ClassifyZone(actor.X, actor.Z).ToString();
        string actorContext = $"区域:{zoneName} | {partnerNote} | 持有工具:{actor.EquippedTool?.Name ?? "无"} | 公开线索数:{plan.DiscoveredClues.Count}";

        var actorSnap = new NPCAgent
        {
            Id = actor.Id, Name = actor.Name, Occupation = actor.Occupation,
            IsKol = actor.IsKol, AlliedKolId = actor.AlliedKolId, EquippedTool = actor.EquippedTool
        };
        foreach (string cl in actor.KnownClues) actorSnap.KnownClues.Add(cl);

        var modeSnap = Mode;
        var track = modeSnap == LLMRunMode.LocalOllama ? LLMTrack.LocalHighFreq : LLMTrack.CloudHighQuality;

        _ = Task.Run(async () =>
        {
            try
            {
                CrisisEvaluationResult? eval = null;
                if (modeSnap != LLMRunMode.DemoMock)
                {
                    eval = await Client.EvaluateCrisisAttemptAsync(plan, currentStep, actorSnap, order.Approach, actorContext, track, _lifetimeCts.Token);
                }

                eval ??= EvaluateCrisisAttemptDeterministically(currentStep, actorSnap, order.Approach, hasPartner);
                _completedCrisisEvals.Enqueue((actorSnap.Id, order.Approach, eval));
            }
            catch (OperationCanceledException)
            {
                // 静默取消
            }
            finally
            {
                Volatile.Write(ref _crisisEvalInFlight, 0);
            }
        });
    }

    private static CrisisEvaluationResult EvaluateCrisisAttemptDeterministically(
        CrisisStep step,
        NPCAgent actor,
        string approach,
        bool hasPartner)
    {
        int score = 20;
        if (!string.IsNullOrWhiteSpace(step.SuggestedProfessions)
            && step.SuggestedProfessions.Contains(actor.Occupation[..Math.Min(2, actor.Occupation.Length)], StringComparison.Ordinal))
            score += 35;

        if (!step.RequiresCollaboration || hasPartner) score += 20;
        if (!step.RequiresToolOrResearch || actor.EquippedTool != null || approach.Contains("药") || approach.Contains("装置") || approach.Contains("工具") || approach.Contains("修"))
            score += 20;
        if (!step.RequiresDiplomacy || actor.IsKol || actor.AlliedKolId.HasValue || approach.Contains("谈判") || approach.Contains("停火") || approach.Contains("和平") || approach.Contains("共识"))
            score += 20;

        if (score >= 75)
            return new CrisisEvaluationResult(true, true, 100, "方案精准且协同到位，成功攻克本阶段难题！", step.UnlockClueOnComplete);
        if (score >= 45)
            return new CrisisEvaluationResult(true, false, 40, "方向接近，但还需跨专业同伴协作或更针对性的工具/沟通", null);
        return new CrisisEvaluationResult(false, false, 0, "缺乏关键线索支撑或专业配合，未能推动危机破解", null);
    }

    private static void PropagateLeaderShout(SimulationEngine engine, NPCAgent speaker, float claimedConfidence)
    {
        const float radiusSq = 45f * 45f;
        float trust = speaker.Role == AgentRole.CommunityLeader ? 0.80f : 0.72f;
        var agents = engine.Agents;
        for (int i = 0; i < agents.Count; i++)
        {
            var other = agents[i];
            if (!other.IsAlive || other.Id == speaker.Id) continue;
            float dx = other.X - speaker.X;
            float dz = other.Z - speaker.Z;
            if (dx * dx + dz * dz <= radiusSq)
            {
                BeliefPropagator.ApplyMessage(other, InfoSourceType.SocialChat, claimedConfidence, engine.ElapsedSimHours, trust);
            }
        }
    }

    /// <summary>
    /// 检测市民对 KOL 的 @回复是否表达了明确支持/协同入伙意愿（仅在模型漏填 followKolId==null 时用于语义对齐，绝不覆盖显式拒绝）
    /// </summary>
    private static bool IsAffirmativeKolReply(string speech, string stickerId)
    {
        if (string.IsNullOrWhiteSpace(speech)) return false;

        // 只要出现明确反对、质疑、嘲讽或拒绝词，一律视为不加入
        string[] rejectTokens =
        {
            "不信", "胡说", "骗", "滚", "别听", "反对", "不跟", "各走各", "自己走",
            "少来", "蠢", "疯了", "瞎", "没用", "才不", "凭什么", "别忽悠", "闭嘴"
        };
        for (int i = 0; i < rejectTokens.Length; i++)
            if (speech.Contains(rejectTokens[i], StringComparison.Ordinal)) return false;

        string[] joinTokens =
        {
            "跟你", "加入", "算我", "听你", "听指挥", "我来负责", "我开车", "我帮", "一起",
            "入伙", "追随", "支持你", "有我一份", "我带", "我出", "配合", "跟紧", "抱团", "同盟"
        };
        for (int i = 0; i < joinTokens.Length; i++)
            if (speech.Contains(joinTokens[i], StringComparison.Ordinal)) return true;

        return stickerId is "salute_rally" or "ally_shake";
    }

    /// <summary>
    /// 当 KOL 刚崛起或公开发声号召时，挑选周边（或全城未站队）听众注入听见号召的记忆并推入队列，由听众自己的 AI 决定追随、反驳或自立门户！
    /// </summary>
    private void QueueAudienceReactionsToKol(SimulationEngine engine, NPCAgent kol, string speech, int maxListeners)
    {
        if (maxListeners <= 0) return;
        var agents = engine.Agents;
        string doctrine = KolSystem.GetKolDoctrineTitle(kol);
        string msgText = string.IsNullOrWhiteSpace(speech) ? kol.KolManifesto : speech;
        if (string.IsNullOrWhiteSpace(msgText)) return;

        // 优先从 160m 内挑选未站队市民，若不足再补充全城散人
        var candidates = new List<(int Id, float DistSq)>(16);
        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.IsKol || a.FollowingKolId != null || a.Id == kol.Id) continue;
            float dx = a.X - kol.X;
            float dz = a.Z - kol.Z;
            candidates.Add((a.Id, dx * dx + dz * dz));
        }

        if (candidates.Count == 0) return;
        candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));

        int added = 0;
        int inspectLimit = Math.Min(candidates.Count, 12);
        for (int i = 0; i < inspectLimit && added < maxListeners; i++)
        {
            var listener = agents[candidates[i].Id];
            if (Gate.Enqueue(listener.Id, TriggerPriority.P1_KeyRole, $"听见KOL {kol.Name} 号召后自主表态", _clockSec))
            {
                listener.PushMemory(
                    engine.ElapsedSimHours,
                    $"听到 {kol.Occupation}{kol.Name}【{doctrine}】公开号召：「{msgText}」",
                    0.78f);
                added++;
            }
        }
    }

    /// <summary>
    /// 纯 AI 独立人格全员轮询调度：
    /// 1) 优先按性格多元化序列唤醒未觉醒灵魂（开局即引爆多派系崛起与立场分化）；
    /// 2) 场上 >= 2 名 KOL 时保障 KOL 定期重新研判局势发动结盟、权谋与撤离号令；
    /// 3) 脚下着火或断粮的灵魂危机插队；
    /// 4) 全城公平循环轮询。
    /// </summary>
    private void ScanPureAiRoundRobin(SimulationEngine engine)
    {
        var agents = engine.Agents;
        int count = agents.Count;
        if (count == 0) return;

        if (_diverseAwakeningOrder.Count != count)
            BuildDiverseAwakeningOrder(engine);

        int queued = 0;

        // 0. 刚在抗灾资料馆借到卷宗的灵魂优先消化所学知识，提炼出个人心得后立即卸卷释放上下文！
        for (int i = 0; i < count && queued < 2; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || (!a.ArchiveStudyPendingAiDigest && string.IsNullOrWhiteSpace(a.PendingArchiveDigestText))) continue;
            if (Gate.Enqueue(a.Id, TriggerPriority.P1_KeyRole, "消化资料馆借阅卷宗并提炼心得", _clockSec, bypassCooldown: true))
            {
                a.ArchiveStudyPendingAiDigest = false;
                queued++;
            }
        }

        // 1. 多 KOL 权谋保活：只要场上已有 >= 2 名 KOL，每轮优先让 1 名冷却就绪的 KOL 重新研判竞争对手、发动结盟/陷害或决定撤离
        var aliveKols = KolSystem.GetTopKols(agents, maxCount: 12);
        if (aliveKols.Count >= 2)
        {
            for (int k = 0; k < aliveKols.Count; k++)
            {
                var kol = aliveKols[(_kolDiplomacyCursor + k) % aliveKols.Count];
                if (Gate.Enqueue(kol.Id, TriggerPriority.P1_KeyRole, "多派系KOL博弈与外交决策", _clockSec))
                {
                    _kolDiplomacyCursor = (_kolDiplomacyCursor + k + 1) % aliveKols.Count;
                    queued++;
                    break;
                }
            }
        }

        // 2. 按性格多元化序列优先唤醒尚未拥有独立人格与首次 AI 决策的灵魂（每轮最多凑 3 人一批）
        for (int idx = 0; idx < _diverseAwakeningOrder.Count && queued < 3; idx++)
        {
            var a = agents[_diverseAwakeningOrder[idx]];
            if (!a.IsAlive || a.AiDecisionCount > 0) continue;
            if (Gate.Enqueue(a.Id, TriggerPriority.P1_KeyRole, "首次独立人格觉醒与抉择", _clockSec, bypassCooldown: true))
                queued++;
        }
        if (queued >= 3) return;

        // 3. 危机插队：脚下着火或断粮的灵魂优先重新思考自救
        for (int i = 0; i < count && queued < 3; i++)
        {
            var a = agents[i];
            if (!a.IsAlive) continue;
            float hazard = engine.Grid.SampleHazardAt(a.X, a.Z);
            if (hazard > 0.16f || a.SuppliesDays < 0.65f)
            {
                if (Gate.Enqueue(a.Id, TriggerPriority.P1_KeyRole, hazard > 0.16f ? "身陷火海/险境自主决策" : "面临断粮自主决策", _clockSec))
                    queued++;
            }
        }
        if (queued >= 3) return;

        // 4. 公平循环轮询全城所有存活灵魂，人人平等获得持续独立 AI 思考
        int scanned = 0;
        while (scanned < count && queued < 3)
        {
            var a = agents[_roundRobinCursor % count];
            _roundRobinCursor = (_roundRobinCursor + 1) % count;
            scanned++;
            if (!a.IsAlive) continue;
            if (Gate.Enqueue(a.Id, a.IsKol ? TriggerPriority.P1_KeyRole : TriggerPriority.P2_EventCitizen, "独立人格持续思考", _clockSec))
                queued++;
        }
    }

    private void ScanKeyRoles(SimulationEngine engine)
    {
        var agents = engine.Agents;
        int count = agents.Count;
        if (count == 0) return;

        int scanned = 0;
        int queued = 0;
        while (scanned < count && queued < 3)
        {
            var a = agents[_p1Cursor % count];
            _p1Cursor = (_p1Cursor + 1) % count;
            scanned++;

            if (!a.IsAlive) continue;
            if (a.IsKol || a.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police)
            {
                if (Gate.Enqueue(a.Id, TriggerPriority.P1_KeyRole, a.IsKol ? "KOL思想布道" : "关键职业态势研判", _clockSec))
                    queued++;
            }
        }
    }

    private void ScanEventCitizens(SimulationEngine engine)
    {
        var agents = engine.Agents;
        int n = Math.Min(agents.Count, _lastConfidenceSnapshot.Length);
        int queued = 0;

        for (int i = 0; i < n; i++)
        {
            var a = agents[i];
            float prevConf = _lastConfidenceSnapshot[i];
            _lastConfidenceSnapshot[i] = a.DisasterConfidence;

            if (!a.IsAlive || queued >= 3) continue;

            // 信念刚跨过 0.55 警觉临界点，或恐慌度极高时触发 P2 事件市民发言
            bool crossedBelief = prevConf < 0.55f && a.DisasterConfidence >= 0.55f;
            bool extremePanic = a.Panic > 0.78f && a.CurrentAction == ActionType.FleeDanger;

            if (crossedBelief || extremePanic)
            {
                string reason = crossedBelief ? "灾难确信度跃迁" : "极度恐慌逃生";
                if (Gate.Enqueue(a.Id, TriggerPriority.P2_EventCitizen, reason, _clockSec))
                    queued++;
            }
        }
    }

    private static string ResolveFallbackSticker(NPCAgent npc, LLMDirective dir)
    {
        if (!string.IsNullOrWhiteSpace(dir.StickerId))
            return dir.StickerId;
        if (dir.InventedTool != null) return "craft_idea";
        if (dir.DiplomacyOrder is AIDiplomacyOrder dip)
            return dip.Action.Equals("ally", StringComparison.OrdinalIgnoreCase) ? "ally_shake" : "knife_betray";
        if (npc.SuppliesDays < 0.7f) return "hungry_cry";
        if (npc.VehicleId != null) return "car_go";
        if (npc.Role == AgentRole.Doctor) return "medic_heart";
        if (npc.CurrentAction == ActionType.LootSupplies) return "angry_fight";
        if (npc.CurrentAction == ActionType.FleeDanger || npc.Panic > 0.72f) return "fire_panic";
        if (npc.Traits.Skepticism > 0.65f && npc.DisasterConfidence < 0.5f) return "skeptic_eye";
        if (npc.IsKol) return "salute_rally";
        return "sos_help";
    }

    private static LLMDirective BuildDeterministicDemoDirective(NPCAgent npc, string disasterName, float simHour, PublicChatEntry? latestChat = null)
    {
        var biases = new Dictionary<ActionType, float>();
        string speech;
        string monologue;
        string goal;
        float broadcastConf;

        if (npc.IsKol)
        {
            speech = !string.IsNullOrWhiteSpace(npc.KolManifesto)
                ? npc.KolManifesto
                : KolSystem.GetDefaultManifesto(npc.Ideology);
            monologue = $"我是【{KolSystem.GetIdeologyName(npc.Ideology)}】意见领袖，已有{npc.FollowerCount}人追随，必须扩大号召力！";
            goal = KolSystem.GetIdeologyName(npc.Ideology);
            foreach (ActionType act in Enum.GetValues<ActionType>())
            {
                float b = KolSystem.GetIdeologyActionBias(npc.Ideology, act);
                if (MathF.Abs(b) > 0.01f) biases[act] = Math.Clamp(b, -0.55f, 0.55f);
            }
            broadcastConf = npc.Ideology == KolIdeology.Denialist ? 0.10f : 0.90f;
        }
        else if (npc.InSafeZone)
        {
            speech = "终于爬上北山营地了，大家先清点物资！";
            monologue = "总算脱离城区火线和拥堵，必须守住现有口粮。";
            goal = "营地整顿";
            biases[ActionType.HelpOthers] = 0.25f;
            broadcastConf = 0.85f;
        }
        else if (npc.Role == AgentRole.CommunityLeader)
        {
            speech = $"街坊们别挤！我是{npc.Occupation}，按人行道有序往北山撤！";
            monologue = $"作为{npc.Occupation}面对{disasterName}，如果主干道死锁就完了，我得尽量稳住大家。";
            goal = "组织社区撤离";
            biases[ActionType.HelpOthers] = 0.35f;
            biases[ActionType.Evacuate] = 0.30f;
            broadcastConf = 0.88f;
        }
        else if (npc.Role == AgentRole.Doctor)
        {
            speech = $"戴好口罩别扎堆！伤员跟紧我这名{npc.Occupation}往北转移！";
            monologue = $"医院急诊快超负荷了，必须一边提醒防护一边把人带往高地。";
            goal = "医疗预警撤离";
            biases[ActionType.HelpOthers] = 0.30f;
            biases[ActionType.Evacuate] = 0.25f;
            broadcastConf = 0.86f;
        }
        else if (npc.Role == AgentRole.Police)
        {
            speech = $"{npc.Occupation}现场指挥：前方即将管制，立刻走北山通道！";
            monologue = "车流压力逼近临界点，再不果断疏导整条出城动脉就会瘫痪。";
            goal = "交通疏导";
            biases[ActionType.HelpOthers] = 0.28f;
            biases[ActionType.Evacuate] = 0.22f;
            broadcastConf = 0.90f;
        }
        else if (npc.Role == AgentRole.Engineer)
        {
            speech = $"听{npc.Occupation}一句：别躲玻璃幕墙下，找开阔地或加固承重墙！";
            monologue = $"面对{disasterName}，水电和建筑结构随时可能失效，必须按工程常识自保。";
            goal = "工程避险";
            biases[ActionType.FortifyShelter] = 0.25f;
            biases[ActionType.Evacuate] = 0.22f;
            broadcastConf = 0.80f;
        }
        else if (npc.Traits.Skepticism > 0.65f && npc.DisasterConfidence < 0.50f)
        {
            speech = npc.Occupation switch
            {
                "自媒体博主" => "家人们我就在现场直播！根本没网上传得那么夸张，全是博眼球！",
                "退休大爷"   => "我活了七十年啥风浪没见过？年轻人少听网上瞎忽悠！",
                "财经记者"   => "消息源根本没核实，盲目踩踏撤离比灾害本身还危险！",
                _            => "别自己吓自己了，网上全是谣言，该干嘛干嘛吧。"
            };
            monologue = $"作为{npc.Occupation}，我觉得每次警报都是雷声大雨点小，现在跟着挤高速才蠢。";
            goal = "观望日常";
            biases[ActionType.LiveNormally] = 0.28f;
            broadcastConf = 0.15f;
        }
        else if (npc.Traits.Altruism < 0.28f && npc.Panic > 0.45f)
        {
            speech = npc.Occupation switch
            {
                "超市老板" => "货架是我自己的！谁也别想白拿，全部给我封仓锁门！",
                "货车司机" => "老子有车有劲，先装满整车干粮和水再说，挡路别怪我！",
                _          => "谁也别挡路！超市物资先抢到手才活得下去！"
            };
            monologue = "等秩序彻底崩盘就晚了，我必须先替自己囤够活命的东西。";
            goal = "抢囤物资";
            biases[ActionType.LootSupplies] = 0.32f;
            biases[ActionType.HoardSupplies] = 0.25f;
            broadcastConf = 0.80f;
        }
        else if (npc.DisasterConfidence >= 0.45f || npc.Traits.RiskAversion > 0.60f)
        {
            speech = npc.Occupation switch
            {
                "外卖骑手"   => "我刚跑完主干道全红了！大家跟我抄小路往北山走！",
                "网约车司机" => "外环已经开始大面积堵死，别开车了赶紧步行北撤！",
                "户外领队"   => "北山有水源和开阔坡地，背好水和干粮跟我上山！",
                "自媒体博主" => "兄弟们真的出大事了！快点扩散，趁现在赶紧撤离城区！",
                "高中教师"   => "同学们和家长保持冷静，排好队靠人行道向北撤离！",
                "退伍军人"   => "情况已经恶化！别回头，保持体力迅速向高地转移！",
                _            => "情况不对劲！趁高速还没彻底堵死赶紧往北山走！"
            };
            monologue = $"我是{npc.Occupation}，亲眼见到{disasterName}的征兆心里发毛，绝不留城里赌命。";
            goal = "提前北撤";
            biases[ActionType.Evacuate] = 0.40f;
            broadcastConf = 0.78f;
        }
        else
        {
            speech = npc.Occupation switch
            {
                "超市老板" => "来店里抢矿泉水和泡面的人暴增，我得先给自己留足底货！",
                "药店老板" => "口罩和消炎药全卖空了，看来真得早做准备！",
                "程序员"   => "看热搜和实时路况数据曲线不对劲，先囤够一周压缩饼干再说。",
                "餐馆老板" => "今天不营业了，先把后厨的米面粮油全部打包带走！",
                _          => "街上气氛有点怪，先去超市买点水和干粮备着吧。"
            };
            monologue = $"以我{npc.Occupation}的直觉，不管真假先多备几天口粮总归安心。";
            goal = "谨慎囤货";
            biases[ActionType.HoardSupplies] = 0.30f;
            broadcastConf = 0.52f;
        }

        // 离线演示模式下同样支持按职业与灾情自发发明贴合身份的防灾工具（零 API 时也可体验）
        CraftedTool? mockTool = null;
        if (npc.EquippedTool == null && (npc.IsKol || npc.DisasterConfidence >= 0.45f))
        {
            mockTool = npc.Occupation switch
            {
                "急诊科医生" or "外科主任" or "社区护士" or "药剂师" or "疾控研究员" => new CraftedTool
                {
                    Name = "活性炭急救防护包", Description = "纱布+活性炭滤芯与应急抗菌药剂",
                    MedicalProtection = 0.85f, FireSuppression = 0.20f
                },
                "消防指挥员" or "建筑工人" or "餐馆老板" => new CraftedTool
                {
                    Name = "加压苏打干粉灭火罐", Description = "利用厨房干粉与耐压瓶改装的应急灭火器",
                    FireSuppression = 0.88f, BlastShielding = 0.25f
                },
                "退伍军人" or "刑警" or "特警队员" or "健身教练" or "物业保安" => new CraftedTool
                {
                    Name = "焊管强化防身长矛", Description = "脚手架钢管绑扎刃口制成的近战防尸武器",
                    CombatPower = 0.88f, BlastShielding = 0.20f
                },
                "结构工程师" or "退伍工兵" or "建筑设计师" => new CraftedTool
                {
                    Name = "折叠钢板防爆盾", Description = "工地复合钢板加铆钉加固的便携防破片护盾",
                    BlastShielding = 0.90f, CombatPower = 0.30f
                },
                "货车司机" or "网约车司机" or "外卖骑手" or "电网调度员" => new CraftedTool
                {
                    Name = "应急虹吸补油套件", Description = "耐油软管配便携储备油壶，可抢救抛锚车辆",
                    MobilityUtility = 0.90f, FireSuppression = 0.15f
                },
                _ => null
            };
        }

        int? mockReplyTo = null;
        if (latestChat != null && latestChat.SpeakerId != npc.Id && !npc.IsPlayerAppointedKol)
        {
            // 离线演示模式下也模拟真实的 @回复交流互动（附和、质疑或呼应）
            mockReplyTo = latestChat.SpeakerId;
            if (npc.Traits.Skepticism > 0.65f && latestChat.IsKol && npc.DisasterConfidence < 0.55f)
                speech = $"@{latestChat.SpeakerName} 别光喊口号，你手里真有足够物资养活大家吗？";
            else if (npc.FollowingKolId == latestChat.SpeakerId)
                speech = $"@{latestChat.SpeakerName} 收到！我这就带上物资紧跟队伍走！";
        }

        string mockSticker = mockTool != null ? "craft_idea"
            : npc.SuppliesDays < 0.8f ? "hungry_cry"
            : npc.Role == AgentRole.Doctor ? "medic_heart"
            : npc.CurrentAction == ActionType.LootSupplies ? "angry_fight"
            : npc.Traits.Skepticism > 0.65f && npc.DisasterConfidence < 0.5f ? "skeptic_eye"
            : npc.Panic > 0.65f ? "fire_panic"
            : npc.IsKol ? "salute_rally" : "sos_help";

        ActionType demoAction = npc.InSafeZone ? ActionType.HelpOthers
            : npc.Traits.Skepticism > 0.65f && npc.DisasterConfidence < 0.5f ? ActionType.LiveNormally
            : npc.Traits.Altruism < 0.28f && npc.Panic > 0.45f ? ActionType.LootSupplies
            : (npc.DisasterConfidence >= 0.45f || npc.Traits.RiskAversion > 0.60f) ? ActionType.Evacuate
            : ActionType.HoardSupplies;

        string demoIntent = demoAction switch
        {
            ActionType.Evacuate or ActionType.FleeDanger => "north_camp",
            ActionType.HoardSupplies or ActionType.LootSupplies => "supermarket",
            ActionType.FortifyShelter => "stay",
            ActionType.HelpOthers => npc.Role == AgentRole.Doctor ? "hospital" : "roam",
            _ => "roam"
        };

        string demoPersona = string.IsNullOrWhiteSpace(npc.PersonaBio)
            ? $"性格鲜明的{npc.Occupation}，遇事凭直觉与职业经验独立判断，绝不盲从。"
            : npc.PersonaBio;

        bool demoBecomeKol = !npc.IsKol && npc.Role == AgentRole.CommunityLeader && npc.Id % 5 == 0;
        int? demoFollowKol = (!npc.IsKol && !demoBecomeKol && latestChat != null && latestChat.IsKol && npc.Traits.Conformity > 0.55f)
            ? latestChat.SpeakerId
            : null;

        return new LLMDirective
        {
            ActiveUntilHour = simHour + 6.0f,
            GoalTag = goal,
            SpeechBubble = speech,
            InnerMonologue = monologue,
            BroadcastConfidence = broadcastConf,
            ActionBiases = biases,
            ProposedPersona = demoPersona,
            ChosenAction = demoAction,
            TargetIntent = demoIntent,
            WantBecomeKol = demoBecomeKol,
            WantFollowKolId = demoFollowKol,
            InventedTool = mockTool,
            ReplyToNpcId = mockReplyTo,
            StickerId = mockSticker
        };
    }

    public void Dispose()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        Client.Dispose();
    }
}
