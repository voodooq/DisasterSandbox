using System.Collections.Concurrent;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;

namespace Core.LLMBridge;

public enum LLMRunMode
{
    LocalOllama = 0, // 本地 Ollama (http://localhost:11434/v1)
    CloudApi = 1,    // 云端 OpenAI-Compatible API (读取环境变量密钥)
    DemoMock = 2     // 离线演示规则台词（用于无本地模型时快速验收 3D 气泡与策略偏置）
}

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
    int FollowerCount = 0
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

    public event Action<SpeechEventArgs>? OnSpeechGenerated;

    private readonly ConcurrentQueue<(int NpcId, LLMDirective Directive, TriggerPriority Priority, bool IsMock)> _completed = new();
    private readonly List<TriggerRequest> _dequeueBuf = new(8);
    private readonly float[] _lastConfidenceSnapshot = new float[4096];
    private readonly CancellationTokenSource _lifetimeCts = new();

    private double _clockSec;
    private float _p1ScanTimerSec;
    private float _p2ScanTimerSec;
    private int _p1Cursor;
    private int _deliveredCount;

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
        _clockSec = 0;
        _p1ScanTimerSec = 0;
        _p2ScanTimerSec = 0;
        _p1Cursor = 0;
        _deliveredCount = 0;

        int n = Math.Min(engine.Agents.Count, _lastConfidenceSnapshot.Length);
        for (int i = 0; i < n; i++)
            _lastConfidenceSnapshot[i] = engine.Agents[i].DisasterConfidence;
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

        // 1. 线程安全回收后台已返回的 LLMDirective
        DrainCompletedDirectives(engine);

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
                IsKol = src.IsKol,
                IsPlayerAppointedKol = src.IsPlayerAppointedKol,
                Ideology = src.Ideology,
                KolManifesto = src.KolManifesto,
                FollowerCount = src.FollowerCount,
                Health = src.Health,
                Panic = src.Panic,
                DisasterConfidence = src.DisasterConfidence,
                CurrentAction = src.CurrentAction,
                InSafeZone = src.InSafeZone,
                Traits = src.Traits
            };
            for (int m = 0; m < Math.Min(3, src.Memories.Count); m++)
                snap.Memories.Add(src.Memories[m]);

            batchSnapshots.Add((snap, req.Priority));
        }

        if (batchSnapshots.Count == 0)
        {
            Gate.NotifyRequestCompleted();
            return;
        }

        float simHour = engine.ElapsedSimHours;
        LLMRunMode modeSnapshot = Mode;

        _ = Task.Run(async () =>
        {
            try
            {
                if (modeSnapshot == LLMRunMode.DemoMock)
                {
                    // 模拟轻度异步延迟，演示 100% 离线气泡与策略偏置链路
                    await Task.Delay(120, _lifetimeCts.Token);
                    foreach (var (snap, prio) in batchSnapshots)
                    {
                        var dir = BuildDeterministicDemoDirective(snap, disasterName, simHour);
                        _completed.Enqueue((snap.Id, dir, prio, true));
                    }
                    return;
                }

                var track = modeSnapshot == LLMRunMode.LocalOllama
                    ? LLMTrack.LocalHighFreq
                    : LLMTrack.CloudHighQuality;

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
                    _lifetimeCts.Token);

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

            if (!string.IsNullOrWhiteSpace(item.Directive.InnerMonologue))
                npc.PushMemory(engine.ElapsedSimHours, $"[思考] {item.Directive.InnerMonologue}", 0.7f);

            // 活跃 KOL / 社区领袖 / 医生 / 警员的公开喊话自动向周边市民传播信念
            if ((npc.IsKol || npc.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police)
                && item.Directive.BroadcastConfidence > 0.05f)
            {
                PropagateLeaderShout(engine, npc, item.Directive.BroadcastConfidence);
            }

            if (!string.IsNullOrWhiteSpace(item.Directive.SpeechBubble))
            {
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
                    npc.FollowerCount));
            }
        }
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

    private static LLMDirective BuildDeterministicDemoDirective(NPCAgent npc, string disasterName, float simHour)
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
            speech = $"大家别抢道！按人行道往北山营地有序撤离！";
            monologue = $"面对{disasterName}，如果主干道死锁就完了，我得尽量稳住周边街坊。";
            goal = "组织社区撤离";
            biases[ActionType.HelpOthers] = 0.35f;
            biases[ActionType.Evacuate] = 0.30f;
            broadcastConf = 0.88f;
        }
        else if (npc.Role == AgentRole.Doctor)
        {
            speech = "戴好口罩保持距离，伤员跟紧医疗队往北走！";
            monologue = "医院附近人流太密，必须一边预警一边向安全高地转移。";
            goal = "医疗预警撤离";
            biases[ActionType.HelpOthers] = 0.30f;
            biases[ActionType.Evacuate] = 0.25f;
            broadcastConf = 0.86f;
        }
        else if (npc.Role == AgentRole.Police)
        {
            speech = "前方道路即将管制，请立刻向北山通道疏散！";
            monologue = "车流压力正在逼近临界点，再不疏散出城高速就要彻底瘫痪。";
            goal = "交通疏导";
            biases[ActionType.HelpOthers] = 0.28f;
            biases[ActionType.Evacuate] = 0.22f;
            broadcastConf = 0.90f;
        }
        else if (npc.Traits.Skepticism > 0.65f && npc.DisasterConfidence < 0.50f)
        {
            speech = "别自己吓自己了，网上全是谣言，该上班上班。";
            monologue = "每次警报都是雷声大雨点小，现在跟着挤高速才是最蠢的。";
            goal = "观望日常";
            biases[ActionType.LiveNormally] = 0.28f;
            broadcastConf = 0.15f;
        }
        else if (npc.Traits.Altruism < 0.28f && npc.Panic > 0.45f)
        {
            speech = "谁也别挡路！超市物资先抢到手再说！";
            monologue = "等秩序彻底崩盘就晚了，我必须先替自己囤够活命的东西。";
            goal = "抢囤物资";
            biases[ActionType.LootSupplies] = 0.32f;
            biases[ActionType.HoardSupplies] = 0.25f;
            broadcastConf = 0.80f;
        }
        else if (npc.DisasterConfidence >= 0.45f || npc.Traits.RiskAversion > 0.60f)
        {
            speech = $"情况不对劲！趁高速还没堵死赶紧往北山走！";
            monologue = $"听到{disasterName}的消息心里发毛，宁可白跑一趟也绝不留城里赌命。";
            goal = "提前北撤";
            biases[ActionType.Evacuate] = 0.40f;
            broadcastConf = 0.78f;
        }
        else
        {
            speech = "街上气氛有点怪，先去超市买点水和干粮吧。";
            monologue = "还不确定会不会真爆发，但家里多备几天口粮总归安心。";
            goal = "谨慎囤货";
            biases[ActionType.HoardSupplies] = 0.30f;
            broadcastConf = 0.52f;
        }

        return new LLMDirective
        {
            ActiveUntilHour = simHour + 6.0f,
            GoalTag = goal,
            SpeechBubble = speech,
            InnerMonologue = monologue,
            BroadcastConfidence = broadcastConf,
            ActionBiases = biases
        };
    }

    public void Dispose()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        Client.Dispose();
    }
}
