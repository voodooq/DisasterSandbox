using Core.Simulation.Agents;
using Core.Simulation.Config;
using Core.Simulation.Disasters;
using Core.Simulation.Spatial;

namespace Core.Simulation.BeliefSystem;

/// <summary>
/// 意见领袖（KOL）差异化拉拢、势力物资经济学与外交权谋系统：
/// 1. 四大思想阵营精准拉拢不同性格/职业受众，彼此存在天然心理抗性，打破单一派系一锅端垄断；
/// 2. 真实物资消耗与势力公共粮仓：拉拢过多追随者却缺乏囤货/掠夺补给会掏空公粮，引发大批断粮叛逃甚至饿死；
/// 3. KOL 阵营外交权谋：为了己方势力活到最后，可自动结盟共享余粮，也可互相造谣策反、暗夜劫粮、祸水东引甚至绝境背刺盟友！
/// </summary>
public sealed class KolSystem
{
    private readonly int _maxAutoKols;
    private readonly List<NPCAgent> _queryBuf = new(128);
    private readonly List<NPCAgent> _aliveKolBuf = new(24);

    public Queue<int> NewlyEmergedKolIds { get; } = new();
    public int MaxKols => _maxAutoKols;
    public int TotalAlliancesFormed { get; private set; }
    public int TotalSabotagesExecuted { get; private set; }
    public int TotalStarvationDefections { get; private set; }
    public int TotalToolsCrafted { get; private set; }
    public int TotalToolSaves { get; private set; }
    public List<CraftedTool> NotableInventions { get; } = new(24);

    private float _influenceTimerSec;
    private float _emergenceTimerSec;
    private float _diplomacyTimerSec;

    public KolSystem(WorldScaleConfig config)
    {
        // 严格遵守每局可配置的 KOL 数量上限（默认 <= 5）
        _maxAutoKols = Math.Clamp(config.MaxKols, 1, 15);
    }

    public void RecordInvention(CraftedTool tool)
    {
        TotalToolsCrafted++;
        if (NotableInventions.Count < 24 && !NotableInventions.Exists(t => t.Name == tool.Name && t.CreatorName == tool.CreatorName))
            NotableInventions.Add(tool);
    }

    public void RecordToolSave() => TotalToolSaves++;

    /// <summary>
    /// 获取 KOL 展示用主张名称：优先展示 AI 结合职业与性格自由原创的主张名，未设定时回退基础派系名
    /// </summary>
    public static string GetKolDoctrineTitle(NPCAgent kol) =>
        !string.IsNullOrWhiteSpace(kol.CustomDoctrineName)
            ? kol.CustomDoctrineName
            : GetIdeologyName(kol.Ideology);

    /// <summary>
    /// 结合职业、性格与基础路线，在 KOL 觉醒瞬间先生成贴合身份的原创主张（后续由高智商 LLM 进一步自由演化）
    /// </summary>
    public static string GenerateOccupationDoctrineName(NPCAgent npc, KolIdeology fallback)
    {
        return npc.Occupation switch
        {
            "急诊科医生" or "外科主任" or "社区护士" or "疾控研究员" or "药剂师"
                => fallback == KolIdeology.Denialist ? "医学实证辟谣会" : "战地生命互助团",
            "交警队长" or "刑警" or "消防指挥员" or "社区片警" or "特警队员" or "退伍军人"
                => fallback == KolIdeology.AnarchistLooter ? "铁血强权自卫军" : "秩序铁壁护卫队",
            "结构工程师" or "电网调度员" or "通信维修工" or "退伍工兵" or "建筑设计师"
                => "工程防灾堡垒社",
            "超市老板" or "餐馆老板" or "药店老板" or "便利店店员"
                => fallback == KolIdeology.AnarchistLooter ? "黑市物资掠夺帮" : "物资统筹互济社",
            "自媒体博主" or "财经记者"
                => fallback == KolIdeology.Denialist ? "现场真相查证盟" : "全城情报播报团",
            "外卖骑手" or "网约车司机" or "货车司机" or "户外领队"
                => "机动突围车队盟",
            "大学教授" or "高中教师" or "退休老校长" or "心理咨询师"
                => "理性自救互助会",
            _ => GetIdeologyName(fallback)
        };
    }

    /// <summary>
    /// 接收大模型为 KOL 自由创造的原创主张、口号与行动倾向向量
    /// </summary>
    public void ApplyAiDoctrine(
        NPCAgent kol,
        string? doctrineName,
        string? manifesto,
        Dictionary<ActionType, float>? actionBiases,
        float simHour,
        WorldGridState grid)
    {
        if (!kol.IsAlive || !kol.IsKol || kol.IsPlayerAppointedKol) return;

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(doctrineName))
        {
            string trimmed = doctrineName.Trim();
            if (trimmed.Length > 16) trimmed = trimmed[..16];
            if (trimmed != kol.CustomDoctrineName)
            {
                kol.CustomDoctrineName = trimmed;
                changed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(manifesto))
            kol.KolManifesto = manifesto.Trim();

        if (actionBiases != null && actionBiases.Count > 0)
        {
            kol.CustomActionBiases = new Dictionary<ActionType, float>(actionBiases);
            // 同步映射视觉色彩分类（仅用于 3D 光环与排行着色，不限制其行动向量）
            ActionType topAct = ActionType.Evacuate;
            float maxBias = float.MinValue;
            foreach (var kv in actionBiases)
            {
                if (kv.Value > maxBias) { maxBias = kv.Value; topAct = kv.Key; }
            }
            kol.Ideology = topAct switch
            {
                ActionType.Evacuate or ActionType.HelpOthers => KolIdeology.OrderlyEvacuation,
                ActionType.HoardSupplies or ActionType.FortifyShelter => KolIdeology.FortifyAndHoard,
                ActionType.LootSupplies => KolIdeology.AnarchistLooter,
                _ => KolIdeology.Denialist
            };
        }

        if (changed)
        {
            string msg = $"💡 原创主张：{kol.Occupation} {kol.Name} 结合自身经历提出【{kol.CustomDoctrineName}】——「{kol.KolManifesto}」";
            kol.PushMemory(simHour, msg, 0.92f);
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, msg, kol.X, kol.Z));
        }
    }

    /// <summary>
    /// 执行大模型为 KOL 自主拍板的外交或权谋指令（结盟 / 暗夜劫粮 / 舆论抹黑 / 祸水东引 / 背刺盟友）
    /// </summary>
    public bool ApplyAiDiplomacyOrder(
        NPCAgent actor,
        AIDiplomacyOrder order,
        IReadOnlyList<NPCAgent> agents,
        WorldGridState grid,
        float simHour,
        Random rng)
    {
        if (!actor.IsAlive || !actor.IsKol) return false;
        string act = (order.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(act) || act == "none") return false;
        if (order.TargetKolId < 0 || order.TargetKolId >= agents.Count || order.TargetKolId == actor.Id) return false;

        var target = agents[order.TargetKolId];
        if (!target.IsAlive || !target.IsKol) return false;

        string reasonTail = string.IsNullOrWhiteSpace(order.Reason) ? "" : $"（{order.Reason.Trim()}）";

        if (act == "ally")
        {
            if (actor.AlliedKolId == target.Id) return false;
            // 解除旧盟约
            if (actor.AlliedKolId is int oldA && oldA >= 0 && oldA < agents.Count) agents[oldA].AlliedKolId = null;
            if (target.AlliedKolId is int oldB && oldB >= 0 && oldB < agents.Count) agents[oldB].AlliedKolId = null;

            actor.AlliedKolId = target.Id;
            target.AlliedKolId = actor.Id;
            TotalAlliancesFormed++;

            float avgPool = (actor.FactionSupplies + target.FactionSupplies) * 0.5f;
            actor.FactionSupplies = MathF.Max(actor.FactionSupplies * 0.72f, avgPool);
            target.FactionSupplies = MathF.Max(target.FactionSupplies * 0.72f, avgPool);

            string msg = $"🤝 AI战略结盟：{actor.Name}[{GetKolDoctrineTitle(actor)}] 主动联合 {target.Name}[{GetKolDoctrineTitle(target)}]{reasonTail}";
            actor.PushMemory(simHour, msg, 0.90f);
            target.PushMemory(simHour, msg, 0.90f);
            grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, msg, actor.X, actor.Z));
            return true;
        }

        // 敌对权谋行动
        bool isBackstab = act == "backstab" || actor.AlliedKolId == target.Id;
        if (isBackstab)
        {
            actor.AlliedKolId = null;
            if (target.AlliedKolId == actor.Id) target.AlliedKolId = null;
        }

        actor.SabotageCount++;
        target.BetrayedCount++;
        TotalSabotagesExecuted++;

        string headline;
        if (act is "steal_supplies" or "backstab" && target.FactionSupplies > 1.5f)
        {
            float stolen = target.FactionSupplies * 0.36f;
            target.FactionSupplies = MathF.Max(0f, target.FactionSupplies - stolen);
            actor.FactionSupplies += stolen * 0.85f;
            string tag = isBackstab ? "🗡️ AI盟友背刺" : "🗡️ AI暗夜劫粮";
            headline = $"{tag}：{actor.Name} 劫走 {target.Name} 势力 {stolen:F0} 份公粮{reasonTail}";
        }
        else if (act == "smear")
        {
            int defected = 0;
            for (int i = 0; i < agents.Count; i++)
            {
                var c = agents[i];
                if (!c.IsAlive || c.FollowingKolId != target.Id) continue;
                if (rng.NextDouble() < 0.34)
                {
                    c.FollowingKolId = null;
                    c.Allegiance = 0f;
                    c.Panic = Math.Clamp(c.Panic + 0.22f, 0f, 1f);
                    c.PushMemory(simHour, $"受 {actor.Name} 舆论揭露影响，脱离 {target.Name} 阵营！", 0.82f);
                    defected++;
                }
            }
            target.FollowerCount = Math.Max(0, target.FollowerCount - defected);
            headline = $"🗡️ AI舆论攻势：{actor.Name} 针对性瓦解 {target.Name} 阵营 {defected} 名追随者{reasonTail}";
        }
        else
        {
            int vCell = grid.ToCellIndex(target.X, target.Z);
            grid.NoiseDensity[vCell] = 1.0f;
            grid.ThermalDensity[vCell] += 18.0f;
            grid.FireIntensity[vCell] = MathF.Min(1f, grid.FireIntensity[vCell] + 0.55f);
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, target.X, target.Z, grid.CellSize * 0.9f, 0.75f));
            headline = $"🗡️ AI祸水东引：{actor.Name} 向 {target.Name} 营地引火/制造噪音热源{reasonTail}";
        }

        actor.PushMemory(simHour, headline, 0.92f);
        target.PushMemory(simHour, headline, 0.95f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, headline, target.X, target.Z));
        return true;
    }

    public static string GetIdeologyName(KolIdeology ideology) => ideology switch
    {
        KolIdeology.OrderlyEvacuation => "秩序撤离派",
        KolIdeology.FortifyAndHoard   => "囤货固守派",
        KolIdeology.Denialist         => "否认辟谣派",
        KolIdeology.AnarchistLooter   => "末日掠夺派",
        _                             => "无阵营"
    };

    public static string GetDefaultManifesto(KolIdeology ideology) => ideology switch
    {
        KolIdeology.OrderlyEvacuation => "听我指挥，别乱挤！立刻沿通道有序撤往北山安全营地！",
        KolIdeology.FortifyAndHoard   => "高速肯定堵死！先去超市囤足干粮和水，回家加固门窗死守！",
        KolIdeology.Denialist         => "全是媒体和谣言贩子制造的恐慌！大家冷静，照常生活上班！",
        KolIdeology.AnarchistLooter   => "旧秩序已经完了！趁现在先抢够物资和车才是活命的唯一法则！",
        _                             => string.Empty
    };

    public static float GetIdeologyActionBias(KolIdeology ideology, ActionType action) => ideology switch
    {
        KolIdeology.OrderlyEvacuation => action switch
        {
            ActionType.Evacuate     =>  0.50f,
            ActionType.HelpOthers   =>  0.24f,
            ActionType.LiveNormally => -0.35f,
            ActionType.LootSupplies => -0.30f,
            _                       =>  0f
        },
        KolIdeology.FortifyAndHoard => action switch
        {
            ActionType.HoardSupplies  =>  0.46f,
            ActionType.FortifyShelter =>  0.44f,
            ActionType.Evacuate       => -0.28f,
            ActionType.LiveNormally   => -0.20f,
            _                         =>  0f
        },
        KolIdeology.Denialist => action switch
        {
            ActionType.LiveNormally  =>  0.54f,
            ActionType.Evacuate      => -0.48f,
            ActionType.HoardSupplies => -0.30f,
            ActionType.LootSupplies  => -0.25f,
            _                        =>  0f
        },
        KolIdeology.AnarchistLooter => action switch
        {
            ActionType.LootSupplies  =>  0.56f,
            ActionType.HoardSupplies =>  0.26f,
            ActionType.HelpOthers    => -0.42f,
            ActionType.LiveNormally  => -0.35f,
            _                        =>  0f
        },
        _ => 0f
    };

    public bool PromoteToKol(
        NPCAgent npc,
        KolIdeology ideology,
        string? customManifesto,
        float simHour,
        bool isPlayerAppointed)
    {
        if (!npc.IsAlive || ideology == KolIdeology.None) return false;

        npc.IsKol = true;
        npc.IsPlayerAppointedKol = isPlayerAppointed;
        npc.Ideology = ideology;
        npc.CustomDoctrineName = isPlayerAppointed
            ? GetIdeologyName(ideology)
            : GenerateOccupationDoctrineName(npc, ideology);
        npc.KolManifesto = string.IsNullOrWhiteSpace(customManifesto)
            ? GetDefaultManifesto(ideology)
            : customManifesto.Trim();
        npc.KolInfluenceRadius = isPlayerAppointed ? 66f : 48f;
        // 初始势力公共粮仓（囤货派起步储备更厚，其余派系需靠成员补给否则拉人过多必然断粮）
        npc.FactionSupplies = MathF.Max(npc.FactionSupplies, ideology == KolIdeology.FortifyAndHoard ? 38f : (isPlayerAppointed ? 32f : 22f));
        npc.FollowingKolId = null;
        npc.Allegiance = 1.0f;
        npc.ActionLockTimer = 0f;

        SyncBeliefToIdeology(npc, ideology, strength: 0.85f);

        string tag = isPlayerAppointed ? "接受天命启示成为" : "结合自身经历觉醒为";
        npc.PushMemory(simHour, $"{tag}【{GetKolDoctrineTitle(npc)}】KOL：{npc.KolManifesto}", 0.95f);

        NewlyEmergedKolIds.Enqueue(npc.Id);
        return true;
    }

    /// <summary>
    /// 纯 AI 模式下由 NPC 自己的 AI 大脑自主觉醒站出来成为 KOL（严格遵守 MaxKols 上限）
    /// </summary>
    public bool TryPromoteByAiWill(
        NPCAgent npc,
        string? doctrineName,
        string? manifesto,
        Dictionary<ActionType, float>? actionBiases,
        IReadOnlyList<NPCAgent> agents,
        float simHour,
        WorldGridState grid)
    {
        if (!npc.IsAlive || npc.IsKol) return false;

        int aliveKols = 0;
        for (int i = 0; i < agents.Count; i++)
            if (agents[i].IsAlive && agents[i].IsKol) aliveKols++;
        if (aliveKols >= _maxAutoKols) return false;

        // 按 AI 给出的行动倾向自动归类视觉色系
        KolIdeology colorIdeology = KolIdeology.OrderlyEvacuation;
        if (actionBiases != null && actionBiases.Count > 0)
        {
            ActionType topAct = ActionType.Evacuate;
            float maxB = float.MinValue;
            foreach (var kv in actionBiases)
                if (kv.Value > maxB) { maxB = kv.Value; topAct = kv.Key; }
            colorIdeology = topAct switch
            {
                ActionType.Evacuate or ActionType.HelpOthers => KolIdeology.OrderlyEvacuation,
                ActionType.HoardSupplies or ActionType.FortifyShelter => KolIdeology.FortifyAndHoard,
                ActionType.LootSupplies => KolIdeology.AnarchistLooter,
                _ => KolIdeology.Denialist
            };
        }

        if (!PromoteToKol(npc, colorIdeology, manifesto, simHour, isPlayerAppointed: false))
            return false;

        if (!string.IsNullOrWhiteSpace(doctrineName))
        {
            string trimmed = doctrineName.Trim();
            npc.CustomDoctrineName = trimmed.Length > 16 ? trimmed[..16] : trimmed;
        }
        if (actionBiases != null && actionBiases.Count > 0)
            npc.CustomActionBiases = new Dictionary<ActionType, float>(actionBiases);

        string headline = $"👑 AI自主崛起：{npc.Occupation} {npc.Name} 决定站出来号召全城，创立【{GetKolDoctrineTitle(npc)}】——「{npc.KolManifesto}」";
        npc.PushMemory(simHour, headline, 0.96f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, npc.X, npc.Z));
        return true;
    }

    /// <summary>
    /// 交互共决路径结果：仅倡议等待响应 / 仅累计推举票 / 共识达成正式诞生 KOL / 无变化
    /// </summary>
    public enum LeadershipConsensusOutcome : byte
    {
        None = 0,
        ProposalRegistered = 1,
        EndorsementRecorded = 2,
        EmergedAsKolByConsensus = 3,
        JoinedExistingKol = 4
    }

    /// <summary>
    /// 【交互共决 KOL — 路径 A：发起公开倡议】
    /// 单人不得空手套白狼自封 KOL：先登记为公开倡议候选人等待同伴交互响应；
    /// 仅当已有至少 1 位存活同伴推举/支持他时，才立即达成共识正式加冕 KOL！
    /// </summary>
    public LeadershipConsensusOutcome RegisterInitiativeProposal(
        NPCAgent candidate,
        string? doctrineName,
        string? manifesto,
        Dictionary<ActionType, float>? actionBiases,
        IReadOnlyList<NPCAgent> agents,
        float simHour,
        WorldGridState grid)
    {
        if (!candidate.IsAlive || candidate.IsKol) return LeadershipConsensusOutcome.None;

        int aliveKols = CountAliveKols(agents);
        if (aliveKols >= _maxAutoKols) return LeadershipConsensusOutcome.None;

        candidate.DeclinedLeadership = false;
        string title = !string.IsNullOrWhiteSpace(doctrineName)
            ? doctrineName.Trim()
            : GenerateOccupationDoctrineName(candidate, KolIdeology.OrderlyEvacuation);
        if (title.Length > 16) title = title[..16];

        string slogan = !string.IsNullOrWhiteSpace(manifesto)
            ? manifesto.Trim()
            : "大家齐心协力，互帮互助共度难关！";

        bool alreadyProposed = !string.IsNullOrWhiteSpace(candidate.ProposedInitiativeTitle);
        candidate.ProposedInitiativeTitle = title;
        candidate.ProposedInitiativeManifesto = slogan;
        if (actionBiases != null && actionBiases.Count > 0)
            candidate.CustomActionBiases = new Dictionary<ActionType, float>(actionBiases);

        // 清理无效/阵亡推举人，检查是否已经获得至少 1 位存活同伴的支持
        int validSupporters = PruneAndCountValidEndorsers(candidate, agents);
        if (validSupporters >= 1)
        {
            PromoteByConsensusLocked(candidate, agents, simHour, grid, $"倡议获 {validSupporters} 位同伴交互响应");
            return LeadershipConsensusOutcome.EmergedAsKolByConsensus;
        }

        if (!alreadyProposed)
            candidate.PushMemory(simHour, $"向全城发起自救倡议【{title}】：「{slogan}」，等待同伴交互回应", 0.86f);
        return LeadershipConsensusOutcome.ProposalRegistered;
    }

    /// <summary>
    /// 【交互共决 KOL — 路径 B：同伴主动推举 / 响应支持】
    /// - 若对方已是现役 KOL：直接转为加入其阵营；
    /// - 若对方已发起倡议：只要获得 >= 1 位存活同伴交互响应即达成共识成立 KOL；
    /// - 若对方从未自荐（低调专家）：获得 >= 2 位不同存活同伴推举（且本人未婉拒）即众望所归诞生 KOL！
    /// </summary>
    public LeadershipConsensusOutcome RecordPeerEndorsement(
        NPCAgent supporter,
        NPCAgent candidate,
        IReadOnlyList<NPCAgent> agents,
        float simHour,
        WorldGridState grid)
    {
        if (!supporter.IsAlive || !candidate.IsAlive || supporter.Id == candidate.Id)
            return LeadershipConsensusOutcome.None;

        // 对方已是现役 KOL：直接响应加入
        if (candidate.IsKol)
        {
            if (!supporter.IsKol && ApplyAiFollowChoice(supporter, candidate.Id, agents, simHour))
                return LeadershipConsensusOutcome.JoinedExistingKol;
            return LeadershipConsensusOutcome.None;
        }

        // 若对方明确声明只愿单打独斗婉拒带队，尊重其意愿
        if (candidate.DeclinedLeadership)
            return LeadershipConsensusOutcome.None;

        bool newlyAdded = candidate.EndorserNpcIds.Add(supporter.Id);
        int validCount = PruneAndCountValidEndorsers(candidate, agents);

        if (newlyAdded)
        {
            supporter.PushMemory(simHour, $"交互后认可 {candidate.Occupation}{candidate.Name}，推举/支持其带队共度难关", 0.84f);
            candidate.PushMemory(simHour, $"获得 {supporter.Occupation}{supporter.Name} 交互推举支持带队（当前 {validCount} 票）", 0.86f);
        }

        bool hasInitiative = !string.IsNullOrWhiteSpace(candidate.ProposedInitiativeTitle);
        int requiredVotes = hasInitiative ? 1 : 2;
        if (validCount >= requiredVotes && CountAliveKols(agents) < _maxAutoKols)
        {
            string reason = hasInitiative
                ? $"自救倡议获 {supporter.Name} 等 {validCount} 人交互响应"
                : $"获 {validCount} 位同伴众望所归联合推举";
            PromoteByConsensusLocked(candidate, agents, simHour, grid, reason);
            return LeadershipConsensusOutcome.EmergedAsKolByConsensus;
        }

        return newlyAdded ? LeadershipConsensusOutcome.EndorsementRecorded : LeadershipConsensusOutcome.None;
    }

    /// <summary>
    /// 允许现役 KOL 经自主思考后卸任解散队伍、回归单打独斗（追随者恢复自由身）
    /// </summary>
    public bool StepDownKol(NPCAgent kol, IReadOnlyList<NPCAgent> agents, float simHour, WorldGridState grid)
    {
        if (!kol.IsAlive || !kol.IsKol) return false;
        string oldTitle = GetKolDoctrineTitle(kol);

        kol.IsKol = false;
        kol.IsPlayerAppointedKol = false;
        kol.DeclinedLeadership = true;
        kol.ProposedInitiativeTitle = string.Empty;
        kol.ProposedInitiativeManifesto = string.Empty;
        kol.EndorserNpcIds.Clear();

        if (kol.AlliedKolId is int aid && aid >= 0 && aid < agents.Count)
            agents[aid].AlliedKolId = null;
        kol.AlliedKolId = null;

        int released = 0;
        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.FollowingKolId != kol.Id) continue;
            a.FollowingKolId = null;
            a.Allegiance = 0f;
            a.PushMemory(simHour, $"{kol.Name} 宣布解散【{oldTitle}】卸任单干，恢复独立求生", 0.84f);
            released++;
        }

        kol.FollowerCount = 0;
        kol.FactionSupplies = 0f;
        kol.PushMemory(simHour, $"经过研判决定解散【{oldTitle}】卸任带队，转为单打独斗", 0.88f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🚶 领袖卸任：{kol.Occupation} {kol.Name} 解散【{oldTitle}】转为单打独斗（{released}名原成员恢复独立）",
            kol.X, kol.Z));
        return true;
    }

    /// <summary>
    /// 获取当前城中正在发起倡议或已获得同伴推举的候选人列表（供全城 AI 在交流中决定是否支持或无视单干）
    /// </summary>
    public static List<NPCAgent> GetActiveCandidates(IReadOnlyList<NPCAgent> agents, int maxCount = 4)
    {
        var list = new List<NPCAgent>();
        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.IsKol || a.DeclinedLeadership) continue;
            if (!string.IsNullOrWhiteSpace(a.ProposedInitiativeTitle) || a.EndorserNpcIds.Count > 0)
                list.Add(a);
        }
        list.Sort(static (x, y) =>
        {
            int c = y.EndorserNpcIds.Count.CompareTo(x.EndorserNpcIds.Count);
            return c != 0 ? c : (!string.IsNullOrWhiteSpace(y.ProposedInitiativeTitle)).CompareTo(!string.IsNullOrWhiteSpace(x.ProposedInitiativeTitle));
        });
        if (list.Count > maxCount) list.RemoveRange(maxCount, list.Count - maxCount);
        return list;
    }

    private void PromoteByConsensusLocked(
        NPCAgent candidate,
        IReadOnlyList<NPCAgent> agents,
        float simHour,
        WorldGridState grid,
        string consensusReason)
    {
        KolIdeology colorIdeology = KolIdeology.OrderlyEvacuation;
        if (candidate.CustomActionBiases != null && candidate.CustomActionBiases.Count > 0)
        {
            ActionType topAct = ActionType.Evacuate;
            float maxB = float.MinValue;
            foreach (var kv in candidate.CustomActionBiases)
                if (kv.Value > maxB) { maxB = kv.Value; topAct = kv.Key; }
            colorIdeology = topAct switch
            {
                ActionType.Evacuate or ActionType.HelpOthers => KolIdeology.OrderlyEvacuation,
                ActionType.HoardSupplies or ActionType.FortifyShelter => KolIdeology.FortifyAndHoard,
                ActionType.LootSupplies => KolIdeology.AnarchistLooter,
                _ => KolIdeology.Denialist
            };
        }

        string title = !string.IsNullOrWhiteSpace(candidate.ProposedInitiativeTitle)
            ? candidate.ProposedInitiativeTitle
            : GenerateOccupationDoctrineName(candidate, colorIdeology);
        string manifesto = !string.IsNullOrWhiteSpace(candidate.ProposedInitiativeManifesto)
            ? candidate.ProposedInitiativeManifesto
            : $"响应同伴信任，由{candidate.Occupation}带队互助共度难关！";

        candidate.IsKol = true;
        candidate.IsPlayerAppointedKol = false;
        candidate.Ideology = colorIdeology;
        candidate.CustomDoctrineName = title;
        candidate.KolManifesto = manifesto;
        candidate.KolInfluenceRadius = 48f;
        candidate.FollowingKolId = null;
        candidate.Allegiance = 1.0f;
        candidate.ActionLockTimer = 0f;

        // 真实协作筹粮：不再凭空送 22 份魔法粮！由候选人与首批支持者共同筹集起步公粮（4.5 协作基础 + 各自少量余粮贡献）
        float pooled = 4.5f;
        if (candidate.SuppliesDays > 1.8f)
        {
            candidate.SuppliesDays -= 0.5f;
            pooled += 0.9f;
        }

        int initialFollowers = 0;
        foreach (int eid in candidate.EndorserNpcIds)
        {
            if (eid < 0 || eid >= agents.Count || eid == candidate.Id) continue;
            var sup = agents[eid];
            if (!sup.IsAlive || sup.IsKol) continue;
            if (sup.FollowingKolId is int prevK && prevK >= 0 && prevK < agents.Count)
                agents[prevK].FollowerCount = Math.Max(0, agents[prevK].FollowerCount - 1);

            sup.FollowingKolId = candidate.Id;
            sup.Allegiance = 0.88f;
            initialFollowers++;
            if (sup.SuppliesDays > 1.6f)
            {
                sup.SuppliesDays -= 0.45f;
                pooled += 1.2f;
            }
            sup.PushMemory(simHour, $"共同推举 {candidate.Occupation}{candidate.Name} 正式组建【{title}】，成为首批核心成员", 0.92f);
        }

        candidate.FollowerCount = initialFollowers;
        candidate.FactionSupplies = MathF.Max(candidate.FactionSupplies, pooled);
        candidate.ProposedInitiativeTitle = string.Empty;
        candidate.ProposedInitiativeManifesto = string.Empty;
        candidate.EndorserNpcIds.Clear();

        NewlyEmergedKolIds.Enqueue(candidate.Id);
        string headline = $"👑 众望所归：{candidate.Occupation} {candidate.Name}（{consensusReason}）正式成为【{title}】KOL，凝聚 {initialFollowers} 名首批同伴！";
        candidate.PushMemory(simHour, headline, 0.96f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, candidate.X, candidate.Z));
    }

    private static int CountAliveKols(IReadOnlyList<NPCAgent> agents)
    {
        int c = 0;
        for (int i = 0; i < agents.Count; i++)
            if (agents[i].IsAlive && agents[i].IsKol) c++;
        return c;
    }

    private static int PruneAndCountValidEndorsers(NPCAgent candidate, IReadOnlyList<NPCAgent> agents)
    {
        candidate.EndorserNpcIds.RemoveWhere(id => id < 0 || id >= agents.Count || id == candidate.Id || !agents[id].IsAlive || agents[id].IsKol);
        return candidate.EndorserNpcIds.Count;
    }

    /// <summary>
    /// 纯 AI 模式下由市民自己的 AI 大脑亲自决定投靠哪位 KOL 或脱离独立（彻底取代概率洗脑公式）
    /// </summary>
    public bool ApplyAiFollowChoice(NPCAgent citizen, int targetKolId, IReadOnlyList<NPCAgent> agents, float simHour)
    {
        if (!citizen.IsAlive || citizen.IsKol) return false;

        if (targetKolId < 0)
        {
            if (citizen.FollowingKolId is int prevId && prevId >= 0 && prevId < agents.Count)
            {
                agents[prevId].FollowerCount = Math.Max(0, agents[prevId].FollowerCount - 1);
                citizen.FollowingKolId = null;
                citizen.Allegiance = 0f;
                citizen.PushMemory(simHour, $"经过独立思考，决定脱离 {agents[prevId].Name} 阵营自行求生", 0.85f);
                return true;
            }
            return false;
        }

        if (targetKolId >= agents.Count || targetKolId == citizen.Id) return false;
        var kol = agents[targetKolId];
        if (!kol.IsAlive || !kol.IsKol || citizen.FollowingKolId == kol.Id) return false;

        if (citizen.FollowingKolId is int oldId && oldId >= 0 && oldId < agents.Count)
            agents[oldId].FollowerCount = Math.Max(0, agents[oldId].FollowerCount - 1);

        citizen.FollowingKolId = kol.Id;
        citizen.Allegiance = 0.85f;
        kol.FollowerCount++;

        if (citizen.SuppliesDays > 2.2f)
        {
            citizen.SuppliesDays -= 0.4f;
            kol.FactionSupplies += 0.4f;
        }
        citizen.PushMemory(simHour, $"经过独立思考，决定追随 {kol.Occupation}{kol.Name}（{GetKolDoctrineTitle(kol)}）", 0.85f);
        return true;
    }

    public void Step(
        IReadOnlyList<NPCAgent> agents,
        SpatialHashGrid spatial,
        WorldGridState grid,
        float socialChaos,
        float elapsedSimHours,
        float dtSec,
        float dtHours,
        Random rng,
        bool pureAiMode = false)
    {
        // 1. 客观物理法则：所有人持续消耗物资、补给上缴、公粮配给与彻底断粮饿死
        StepSuppliesAndStarvation(agents, grid, elapsedSimHours, dtSec, dtHours, rng, pureAiMode);

        // 始终维护已阵亡 KOL/盟友清理与实时追随人数计数
        SyncFollowerCountsOnly(agents, elapsedSimHours);

        // 纯 AI 模式下彻底关闭系统概率拉人、自动刷 KOL 与随机骰子外交——一切社会关系与权谋 100% 由 AI 亲自决策！
        if (pureAiMode) return;

        // 2. 定期执行 KOL 差异化受众布道、马太效应与缺粮叛逃
        _influenceTimerSec += dtSec;
        if (_influenceTimerSec >= 2.5f)
        {
            _influenceTimerSec = 0f;
            UpdateFollowersAndBroadcast(agents, spatial, grid, elapsedSimHours, rng);
        }

        // 3. 定期自动涌现多元派系草根 KOL
        _emergenceTimerSec += dtSec;
        if (_emergenceTimerSec >= 7.0f)
        {
            _emergenceTimerSec = 0f;
            TryEmergeNewKol(agents, spatial, socialChaos, elapsedSimHours, rng);
        }

        // 4. 定期演化 KOL 阵营外交（结盟互济 / 造谣策反 / 暗夜偷粮 / 祸水东引 / 绝境背刺）
        _diplomacyTimerSec += dtSec;
        if (_diplomacyTimerSec >= 13.0f)
        {
            _diplomacyTimerSec = 0f;
            StepDiplomacyAndSabotage(agents, grid, socialChaos, elapsedSimHours, rng);
        }
    }

    private static void SyncFollowerCountsOnly(IReadOnlyList<NPCAgent> agents, float simHour)
    {
        for (int i = 0; i < agents.Count; i++)
            agents[i].FollowerCount = 0;

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive) continue;

            if (a.IsKol && a.AlliedKolId is int aid && (aid < 0 || aid >= agents.Count || !agents[aid].IsAlive))
                a.AlliedKolId = null;

            if (a.IsKol || a.FollowingKolId == null) continue;

            int kid = a.FollowingKolId.Value;
            if (kid < 0 || kid >= agents.Count || !agents[kid].IsAlive || !agents[kid].IsKol)
            {
                a.FollowingKolId = null;
                a.Allegiance = 0f;
                a.Panic = Math.Clamp(a.Panic + 0.22f, 0f, 1f);
                a.PushMemory(simHour, "追随的意见领袖已遇难失联，必须重新独立思考出路", 0.85f);
            }
            else
            {
                agents[kid].FollowerCount++;
            }
        }
    }

    public NPCAgent? ForceEmergeOneKol(
        IReadOnlyList<NPCAgent> agents,
        SpatialHashGrid spatial,
        float socialChaos,
        float elapsedSimHours,
        Random rng)
    {
        return TryEmergeNewKol(agents, spatial, socialChaos, elapsedSimHours, rng, ignoreCap: true);
    }

    /// <summary>
    /// 真实物资经济学：所有人随时间消耗口粮，囤货/掠夺上缴势力公粮；拉拢过多人口掏空粮仓将引发断粮叛逃与饿死！
    /// </summary>
    private void StepSuppliesAndStarvation(
        IReadOnlyList<NPCAgent> agents,
        WorldGridState grid,
        float simHour,
        float dtSec,
        float dtHours,
        Random rng,
        bool pureAiMode = false)
    {
        // 按真实生理昼夜单位校准：正常人 24 模拟小时消耗 1.0 天口粮（约 0.0417 天/小时），彻底消除 8.7 小时吃光一天粮的单位畸变
        float baseConsume = (1f / 24f) * dtHours;

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive || a.HasEscapedRegion) continue;

            // 奔跑逃难耗能略高(1.20x)；安全区或完好掩体静守省能(0.85x)；叠加性别/年龄/体型代谢率
            float localHazard = grid.SampleHazardAt(a.X, a.Z);
            float mul = a.InSafeZone && localHazard < 0.12f
                ? 0.85f
                : a.ShelteredInId.HasValue
                    ? 0.85f
                    : (a.CurrentAction is ActionType.FleeDanger or ActionType.Evacuate ? 1.20f : 1.0f);
            a.SuppliesDays = MathF.Max(0f, a.SuppliesDays - baseConsume * mul * a.FoodConsumptionMultiplier);

            // 囤货或掠夺动作可获取物资，余粮自动上缴所属 KOL 势力公共粮仓！
            // 注意：纯 AI 模式下彻底取消“随地凭空印粮”，改由 SimulationEngine.StepSupermarketSupplies 从有限库存超市实地限量领取、或通过 StepLootConflicts/互助转移现有存粮！
            if (!pureAiMode && a.CurrentAction is ActionType.HoardSupplies or ActionType.LootSupplies)
            {
                float gatherRate = a.CurrentAction == ActionType.LootSupplies ? 0.55f : 0.42f;
                float gained = gatherRate * dtHours;
                if (a.SuppliesDays < 5.5f)
                {
                    a.SuppliesDays += gained;
                }
                else
                {
                    if (a.IsKol)
                        a.FactionSupplies += gained * 1.4f;
                    else if (a.FollowingKolId is int kid && kid >= 0 && kid < agents.Count && agents[kid].IsAlive)
                        agents[kid].FactionSupplies += gained * 1.2f;
                }
            }

            // 若个人口粮紧张（< 0.65），优先向己方 KOL 公粮仓或盟友粮仓申领配给
            if (a.SuppliesDays < 0.65f)
            {
                NPCAgent? provider = null;
                if (a.IsKol && a.FactionSupplies >= 0.8f)
                {
                    provider = a;
                }
                else if (a.FollowingKolId is int kid && kid >= 0 && kid < agents.Count && agents[kid].IsAlive)
                {
                    var leader = agents[kid];
                    if (leader.FactionSupplies >= 0.8f)
                        provider = leader;
                    else if (leader.AlliedKolId is int aid && aid >= 0 && aid < agents.Count && agents[aid].IsAlive && agents[aid].FactionSupplies >= 4.0f)
                        provider = agents[aid]; // 结盟互济：盟友共享余粮救命！
                }

                if (provider != null)
                {
                    provider.FactionSupplies = MathF.Max(0f, provider.FactionSupplies - 0.8f);
                    a.SuppliesDays += 0.9f;
                }
                else if (!pureAiMode && a.FollowingKolId is int starvingKolId && starvingKolId >= 0 && starvingKolId < agents.Count && a.SuppliesDays < 0.35f)
                {
                    // 非纯 AI 模式下的自动断粮叛逃规则（纯 AI 模式下交由 NPC 自己的 AI 看到断粮记忆后亲自决定是否叛逃！）
                    a.Allegiance = MathF.Max(0f, a.Allegiance - 0.22f * dtSec);
                    if (a.Allegiance <= 0.15f && rng.NextDouble() < 0.35f * dtSec)
                    {
                        var oldLeader = agents[starvingKolId];
                        oldLeader.FollowerCount = Math.Max(0, oldLeader.FollowerCount - 1);
                        a.FollowingKolId = null;
                        a.Allegiance = 0f;
                        a.Panic = Math.Clamp(a.Panic + 0.18f, 0f, 1f);
                        a.ActionLockTimer = 0f;
                        a.PushMemory(simHour, $"KOL {oldLeader.Name} 拉拢太多人把物资吃光，断粮叛逃另寻生路！", 0.88f);
                        TotalStarvationDefections++;

                        if (TotalStarvationDefections % 25 == 1)
                        {
                            grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                                NewsAlertSeverity.Warning,
                                $"🍞 断粮叛逃：KOL {oldLeader.Name} 势力人数超载掏空物资池，大批追随者饥饿叛逃！",
                                oldLeader.X, oldLeader.Z));
                        }
                    }
                }
            }

            // 彻底断粮（SuppliesDays <= 0）：先触发低体力移速衰减（StepAgents 中 0.62x），再按模拟小时缓慢生理衰竭（约 30 模拟小时致死，不再 4 小时凭空暴毙）
            if (a.SuppliesDays <= 0.001f)
            {
                float starveMul = a.AgeGroup is AgeGroup.Senior or AgeGroup.Youth ? 1.15f : 1.00f;
                a.Health -= 0.032f * starveMul * dtHours;
                if (a.Health <= 0f)
                {
                    a.Health = 0f;
                    a.CurrentAction = ActionType.Dead;
                    a.CauseOfDeath = DeathCause.Starvation;
                    a.PushMemory(simHour, "长时间断水断粮且未能补给，最终体力耗竭身亡", 1.0f);
                }
            }
        }
    }

    private void UpdateFollowersAndBroadcast(
        IReadOnlyList<NPCAgent> agents,
        SpatialHashGrid spatial,
        WorldGridState grid,
        float simHour,
        Random rng)
    {
        for (int i = 0; i < agents.Count; i++)
            agents[i].FollowerCount = 0;

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive) continue;

            // 清理已遇难盟友关系
            if (a.IsKol && a.AlliedKolId is int aid && (aid < 0 || aid >= agents.Count || !agents[aid].IsAlive))
                a.AlliedKolId = null;

            if (a.IsKol || a.FollowingKolId == null) continue;

            int kid = a.FollowingKolId.Value;
            if (kid < 0 || kid >= agents.Count || !agents[kid].IsAlive || !agents[kid].IsKol)
            {
                a.FollowingKolId = null;
                a.Allegiance = 0f;
                a.Panic = Math.Clamp(a.Panic + 0.22f, 0f, 1f);
                a.PushMemory(simHour, "追随的意见领袖已失联/遇难，陷入迷茫与恐慌", 0.8f);
            }
            else
            {
                agents[kid].FollowerCount++;
            }
        }

        // 每位存活 KOL 按受众精准画像拉拢对应人群（不同 KOL 吸引不同人！）
        for (int i = 0; i < agents.Count; i++)
        {
            var kol = agents[i];
            if (!kol.IsAlive || !kol.IsKol) continue;

            float baseR = kol.IsPlayerAppointedKol ? 66f : 48f;
            kol.KolInfluenceRadius = MathF.Min(88f, baseR + kol.FollowerCount * 0.35f);
            int softCap = kol.IsPlayerAppointedKol ? 130 : 75;

            // 势力极度缺粮时对外吸引力大跌，防止继续盲目吸人
            float supplyFactor = kol.FactionSupplies > 2.0f ? 1.0f : 0.25f;
            float capFactor = kol.FollowerCount >= softCap ? 0.12f : MathF.Max(0.25f, 1f - (float)kol.FollowerCount / (softCap * 1.25f));

            spatial.QueryRadius(kol, kol.KolInfluenceRadius, _queryBuf);
            float herdBonus = MathF.Min(0.24f, kol.FollowerCount * 0.006f);
            float playerBoost = kol.IsPlayerAppointedKol ? 0.25f : 0f;

            for (int j = 0; j < _queryBuf.Count; j++)
            {
                var citizen = _queryBuf[j];
                if (!citizen.IsAlive || citizen.IsKol) continue;

                // 若当前已追随自己：同步强化信念（若脚下突然遇火或危险，否认派信徒会动摇倒戈！）
                if (citizen.FollowingKolId == kol.Id)
                {
                    float localHazard = grid.SampleHazardAt(citizen.X, citizen.Z);
                    if (kol.Ideology == KolIdeology.Denialist && localHazard > 0.25f)
                    {
                        citizen.FollowingKolId = null;
                        citizen.Allegiance = 0f;
                        citizen.PushMemory(simHour, "亲身陷入险境，彻底看穿辟谣派KOL的谎言并脱离！", 0.9f);
                        continue;
                    }

                    citizen.Allegiance = MathF.Min(1f, citizen.Allegiance + 0.08f);
                    SyncBeliefToIdeology(citizen, kol.Ideology, strength: 0.25f);
                    continue;
                }

                // 同盟护栏：绝不挖盟友的墙脚！
                if (citizen.FollowingKolId is int curKolId && kol.AlliedKolId == curKolId)
                    continue;

                // 核心：按性格/职业受众画像评估契合度（返回 < 0 表示该人群对此思想天然排斥免疫！）
                float audienceFit = EvaluateAudienceFit(citizen, kol.Ideology, kol.IsPlayerAppointedKol);
                if (audienceFit <= 0f) continue;

                float persuasion = (0.12f + 0.32f * citizen.Traits.Conformity + 0.42f * audienceFit + herdBonus + playerBoost)
                                   * supplyFactor * capFactor
                                   * (1f - 0.30f * citizen.Traits.Skepticism);

                // 如果对方正在追随一个余粮更充裕的 KOL，挖角更难；若对方原势力已断粮，极易策反！
                if (citizen.FollowingKolId is int prevId && prevId >= 0 && prevId < agents.Count)
                {
                    var prevKol = agents[prevId];
                    float loyaltyBar = prevKol.FactionSupplies < 1.0f ? citizen.Allegiance * 0.35f : citizen.Allegiance * 0.90f;
                    if (persuasion < loyaltyBar) continue;
                }

                if (rng.NextDouble() < Math.Clamp(persuasion, 0.03f, 0.85f))
                {
                    if (citizen.FollowingKolId is int oldId && oldId >= 0 && oldId < agents.Count)
                        agents[oldId].FollowerCount = Math.Max(0, agents[oldId].FollowerCount - 1);

                    citizen.FollowingKolId = kol.Id;
                    citizen.Allegiance = Math.Clamp(0.50f + audienceFit * 0.38f + playerBoost * 0.4f, 0.42f, 1.0f);
                    citizen.ActionLockTimer = MathF.Min(citizen.ActionLockTimer, 0.5f);
                    kol.FollowerCount++;

                    // 新信徒自带一点余粮时象征性上缴 0.4 单位入公库
                    if (citizen.SuppliesDays > 2.2f)
                    {
                        citizen.SuppliesDays -= 0.4f;
                        kol.FactionSupplies += 0.4f;
                    }

                    SyncBeliefToIdeology(citizen, kol.Ideology, strength: 0.52f);
                    citizen.PushMemory(simHour, $"认同KOL {kol.Name}（{GetKolDoctrineTitle(kol)}）的主张，加入其阵营", 0.72f);
                }
            }
        }
    }

    /// <summary>
    /// 差异化受众匹配：不同 KOL 精准拉拢不同人群，对立性格人群产生强烈排斥免疫（返回 <= 0）
    /// </summary>
    public static float EvaluateAudienceFit(NPCAgent citizen, KolIdeology ideology, bool isPlayerKol = false)
    {
        var t = citizen.Traits;
        switch (ideology)
        {
            case KolIdeology.OrderlyEvacuation:
                // 极端怀疑论者（尚未确信）和极端利己反社会者排斥秩序撤离号召
                if (!isPlayerKol && t.Skepticism >= 0.70f && citizen.DisasterConfidence < 0.65f) return -1f;
                if (!isPlayerKol && t.Altruism <= 0.22f && t.RiskAversion < 0.45f) return -1f;
                float evacRole = citizen.Role is AgentRole.Doctor or AgentRole.Police or AgentRole.CommunityLeader ? 0.28f : 0f;
                return Math.Clamp(t.RiskAversion * 0.55f + t.AuthorityTrust * 0.35f + evacRole - t.Skepticism * 0.25f, isPlayerKol ? 0.15f : -0.5f, 1f);

            case KolIdeology.FortifyAndHoard:
                // 极度盲从者倾向随大流逃跑而非独立固守；独立务实派与工程师最吃这套
                if (!isPlayerKol && t.Conformity >= 0.80f) return -1f;
                float engBonus = citizen.Role == AgentRole.Engineer ? 0.35f : 0f;
                return Math.Clamp((1f - t.Conformity) * 0.55f + t.RiskAversion * 0.35f + engBonus, isPlayerKol ? 0.15f : -0.5f, 1f);

            case KolIdeology.Denialist:
                // 已经深信灾难（亲眼目击或高确信度）的人对辟谣派免疫；高怀疑论者与低权威信任者是精准受众
                if (citizen.DisasterConfidence >= 0.76f) return -1f;
                if (!isPlayerKol && t.Skepticism < 0.44f && t.AuthorityTrust > 0.58f) return -1f;
                return Math.Clamp(t.Skepticism * 0.68f + (1f - t.AuthorityTrust) * 0.38f, isPlayerKol ? 0.15f : -0.5f, 1f);

            case KolIdeology.AnarchistLooter:
                // 高利他市民与医生/警员/社区领袖对末日掠夺派绝对免疫；低利他、缺粮或极度恐慌者极易被煽动
                if (citizen.Role is AgentRole.Doctor or AgentRole.Police or AgentRole.CommunityLeader) return -1f;
                if (t.Altruism >= 0.60f) return -1f;
                float hungerPush = citizen.SuppliesDays < 2.2f ? 0.32f : 0f;
                if (!isPlayerKol && t.Altruism > 0.44f && hungerPush <= 0f) return -1f;
                return Math.Clamp((1f - t.Altruism) * 0.65f + citizen.Panic * 0.25f + hungerPush, isPlayerKol ? 0.12f : -0.5f, 1f);

            default:
                return 0f;
        }
    }

    /// <summary>
    /// KOL 阵营外交与权谋循环：结盟共享余粮 vs 造谣策反 / 暗夜偷粮 / 祸水东引 / 缺粮背刺盟友
    /// </summary>
    private void StepDiplomacyAndSabotage(
        IReadOnlyList<NPCAgent> agents,
        WorldGridState grid,
        float socialChaos,
        float simHour,
        Random rng)
    {
        _aliveKolBuf.Clear();
        for (int i = 0; i < agents.Count; i++)
            if (agents[i].IsAlive && agents[i].IsKol) _aliveKolBuf.Add(agents[i]);

        if (_aliveKolBuf.Count < 2) return;

        // 每次外交周期随机挑一位活跃 KOL 做出一项外交决策（结盟或陷害竞争对手）
        var actor = _aliveKolBuf[rng.Next(_aliveKolBuf.Count)];
        bool actorStarving = actor.FactionSupplies < MathF.Max(4f, actor.FollowerCount * 0.22f);

        // 1. 尝试寻找相容派系结盟（共享余粮共渡难关）
        if (actor.AlliedKolId == null && rng.NextDouble() < 0.45)
        {
            NPCAgent? partner = null;
            for (int i = 0; i < _aliveKolBuf.Count; i++)
            {
                var cand = _aliveKolBuf[i];
                if (cand.Id == actor.Id || cand.AlliedKolId != null) continue;
                if (AreIdeologiesCompatible(actor.Ideology, cand.Ideology))
                {
                    partner = cand;
                    break;
                }
            }

            if (partner != null)
            {
                actor.AlliedKolId = partner.Id;
                partner.AlliedKolId = actor.Id;
                TotalAlliancesFormed++;

                // 缔约瞬间先互济一笔应急粮
                float avgPool = (actor.FactionSupplies + partner.FactionSupplies) * 0.5f;
                actor.FactionSupplies = MathF.Max(actor.FactionSupplies * 0.7f, avgPool);
                partner.FactionSupplies = MathF.Max(partner.FactionSupplies * 0.7f, avgPool);

                string msg = $"🤝 势力结盟：{actor.Name}[{GetKolDoctrineTitle(actor)}] 与 {partner.Name}[{GetKolDoctrineTitle(partner)}] 缔结同盟，共享物资互不挖角！";
                actor.PushMemory(simHour, msg, 0.85f);
                partner.PushMemory(simHour, msg, 0.85f);
                grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, msg, actor.X, actor.Z));
                return;
            }
        }

        // 2. 发动互相陷害 / 暗算（敌对派系常态互掐；若极度缺粮甚至可能背刺盟友夺粮！）
        NPCAgent? victim = null;
        bool isBackstab = false;

        if (actorStarving && actor.AlliedKolId is int allyId && allyId >= 0 && allyId < agents.Count && agents[allyId].IsAlive && agents[allyId].FactionSupplies > 8f && rng.NextDouble() < 0.35)
        {
            victim = agents[allyId];
            isBackstab = true;
            // 撕毁盟约！
            actor.AlliedKolId = null;
            victim.AlliedKolId = null;
        }
        else
        {
            for (int i = 0; i < _aliveKolBuf.Count; i++)
            {
                var cand = _aliveKolBuf[i];
                if (cand.Id == actor.Id || cand.Id == actor.AlliedKolId) continue;
                if (!AreIdeologiesCompatible(actor.Ideology, cand.Ideology) || actorStarving || socialChaos > 0.30f)
                {
                    victim = cand;
                    if (rng.NextDouble() < 0.5) break;
                }
            }
        }

        if (victim == null) return;

        actor.SabotageCount++;
        victim.BetrayedCount++;
        TotalSabotagesExecuted++;

        int tactic = isBackstab ? 0 : rng.Next(0, 3);
        string alertHeadline;

        if (tactic == 0 && victim.FactionSupplies > 2.0f)
        {
            // 权谋 1：暗夜劫粮 / 破坏对手物资池
            float stolen = victim.FactionSupplies * (0.30f + (float)rng.NextDouble() * 0.18f);
            victim.FactionSupplies = MathF.Max(0f, victim.FactionSupplies - stolen);
            actor.FactionSupplies += stolen * 0.85f;
            string prefix = isBackstab ? "🗡️ 盟友背刺" : "🗡️ 互相陷害";
            alertHeadline = $"{prefix}：{actor.Name} 趁乱劫走 {victim.Name} 势力 {stolen:F0} 份公粮，对手陷入断粮危机！";
        }
        else if (tactic == 1)
        {
            // 权谋 2：定向散播黑料谣言，瓦解并策反对手追随者
            int defected = 0;
            for (int i = 0; i < agents.Count; i++)
            {
                var c = agents[i];
                if (!c.IsAlive || c.FollowingKolId != victim.Id) continue;
                if (rng.NextDouble() < 0.32)
                {
                    c.FollowingKolId = null;
                    c.Allegiance = 0f;
                    c.Panic = Math.Clamp(c.Panic + 0.25f, 0f, 1f);
                    c.PushMemory(simHour, $"听到 {actor.Name} 揭露 {victim.Name} 阵营黑幕，决定脱离！", 0.82f);
                    defected++;
                }
            }
            victim.FollowerCount = Math.Max(0, victim.FollowerCount - defected);
            alertHeadline = $"🗡️ 舆论暗算：{actor.Name} 向对手散布针对性黑料，瞬间瓦解 {victim.Name} 阵营 {defected} 名信徒！";
        }
        else
        {
            // 权谋 3：祸水东引（在对手聚集点制造高噪音/高热源与局部纵火，引灾祸扑向对手！）
            int vCell = grid.ToCellIndex(victim.X, victim.Z);
            grid.NoiseDensity[vCell] = 1.0f;
            grid.ThermalDensity[vCell] += 18.0f;
            grid.FireIntensity[vCell] = MathF.Min(1f, grid.FireIntensity[vCell] + 0.55f);
            grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, victim.X, victim.Z, grid.CellSize * 0.9f, 0.75f));
            alertHeadline = $"🗡️ 祸水东引：{actor.Name} 暗中向 {victim.Name} 聚集地引火/制造噪音热源，企图借灾灭敌！";
        }

        actor.PushMemory(simHour, alertHeadline, 0.90f);
        victim.PushMemory(simHour, alertHeadline, 0.95f);
        grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, alertHeadline, victim.X, victim.Z));
    }

    private static bool AreIdeologiesCompatible(KolIdeology a, KolIdeology b)
    {
        if (a == b) return true;
        // 秩序撤离派与囤货固守派可临时结盟互济物资；掠夺派与否认派与其他派系天然敌对
        return (a == KolIdeology.OrderlyEvacuation && b == KolIdeology.FortifyAndHoard)
            || (a == KolIdeology.FortifyAndHoard && b == KolIdeology.OrderlyEvacuation);
    }

    private NPCAgent? TryEmergeNewKol(
        IReadOnlyList<NPCAgent> agents,
        SpatialHashGrid spatial,
        float socialChaos,
        float simHour,
        Random rng,
        bool ignoreCap = false)
    {
        int aliveKols = 0;
        var ideologyCounts = new int[5];
        for (int i = 0; i < agents.Count; i++)
        {
            if (agents[i].IsAlive && agents[i].IsKol)
            {
                aliveKols++;
                ideologyCounts[(int)agents[i].Ideology]++;
            }
        }

        if (!ignoreCap && aliveKols >= _maxAutoKols) return null;

        NPCAgent? bestCandidate = null;
        float bestScore = 0.55f;
        int stride = Math.Max(1, agents.Count / 60);
        int offset = rng.Next(stride);

        for (int i = offset; i < agents.Count; i += stride)
        {
            var a = agents[i];
            if (!a.IsAlive || a.IsKol || a.VehicleId != null) continue;

            spatial.QueryRadius(a, 58f, _queryBuf);
            bool kolNearby = false;
            int nearbyPeople = 0;
            for (int j = 0; j < _queryBuf.Count; j++)
            {
                if (_queryBuf[j].IsKol) { kolNearby = true; break; }
                if (_queryBuf[j].IsAlive) nearbyPeople++;
            }
            if (kolNearby || nearbyPeople < 3) continue;

            float roleBonus = a.Role switch
            {
                AgentRole.CommunityLeader => 0.52f,
                AgentRole.Doctor or AgentRole.Police or AgentRole.Engineer => 0.28f,
                _ => 0.14f
            };
            float opinionated = 1.0f - a.Traits.Conformity;
            float polarization = MathF.Abs(a.DisasterConfidence - 0.5f) * 0.65f + a.Traits.Skepticism * 0.25f;
            float crowdBonus = MathF.Min(0.45f, nearbyPeople * 0.04f);

            float score = roleBonus + opinionated * 0.45f + polarization + crowdBonus;
            if (score > bestScore)
            {
                bestScore = score;
                bestCandidate = a;
            }
        }

        if (bestCandidate == null) return null;

        KolIdeology chosen = PickBalancedIdeology(bestCandidate, socialChaos, ideologyCounts);
        PromoteToKol(bestCandidate, chosen, customManifesto: null, simHour, isPlayerAppointed: false);
        return bestCandidate;
    }

    /// <summary>
    /// 稀缺派系优先均衡孵化：确保全城涌现四大不同派系（而非清一色撤离派）
    /// </summary>
    private static KolIdeology PickBalancedIdeology(NPCAgent c, float socialChaos, int[] counts)
    {
        // 先找当前数量最少的阵营，避免同一派系扎堆垄断
        int minCount = int.MaxValue;
        for (int k = 1; k <= 4; k++)
        {
            if (k == (int)KolIdeology.AnarchistLooter && socialChaos < 0.12f && counts[k] >= 1) continue;
            if (counts[k] < minCount) minCount = counts[k];
        }

        if (counts[(int)KolIdeology.AnarchistLooter] == minCount && (c.Traits.Altruism <= 0.48f || socialChaos >= 0.18f))
            return KolIdeology.AnarchistLooter;
        if (counts[(int)KolIdeology.FortifyAndHoard] == minCount)
            return KolIdeology.FortifyAndHoard;
        if (counts[(int)KolIdeology.Denialist] == minCount && c.DisasterConfidence < 0.75f)
            return KolIdeology.Denialist;
        if (counts[(int)KolIdeology.OrderlyEvacuation] == minCount)
            return KolIdeology.OrderlyEvacuation;

        return c.Traits.Skepticism > 0.60f ? KolIdeology.Denialist
            : c.Traits.Altruism < 0.35f ? KolIdeology.AnarchistLooter
            : c.Traits.Conformity < 0.45f ? KolIdeology.FortifyAndHoard
            : KolIdeology.OrderlyEvacuation;
    }

    private static void SyncBeliefToIdeology(NPCAgent npc, KolIdeology ideology, float strength)
    {
        switch (ideology)
        {
            case KolIdeology.OrderlyEvacuation:
                npc.DisasterConfidence = Math.Clamp(npc.DisasterConfidence + (0.92f - npc.DisasterConfidence) * strength, 0f, 1f);
                npc.Panic = Math.Clamp(npc.Panic * (1f - 0.15f * strength), 0f, 1f);
                break;
            case KolIdeology.FortifyAndHoard:
                npc.DisasterConfidence = Math.Clamp(npc.DisasterConfidence + (0.78f - npc.DisasterConfidence) * strength, 0f, 1f);
                break;
            case KolIdeology.Denialist:
                npc.DisasterConfidence = Math.Clamp(npc.DisasterConfidence + (0.08f - npc.DisasterConfidence) * strength, 0f, 1f);
                npc.Panic = Math.Clamp(npc.Panic * (1f - 0.40f * strength), 0f, 1f);
                break;
            case KolIdeology.AnarchistLooter:
                npc.DisasterConfidence = Math.Clamp(npc.DisasterConfidence + (0.85f - npc.DisasterConfidence) * strength, 0f, 1f);
                npc.Panic = Math.Clamp(npc.Panic + 0.22f * strength, 0f, 1f);
                break;
        }
    }

    public static List<NPCAgent> GetTopKols(IReadOnlyList<NPCAgent> agents, int maxCount = 5)
    {
        var list = new List<NPCAgent>(16);
        for (int i = 0; i < agents.Count; i++)
            if (agents[i].IsAlive && agents[i].IsKol) list.Add(agents[i]);

        list.Sort(static (a, b) =>
        {
            int p = b.IsPlayerAppointedKol.CompareTo(a.IsPlayerAppointedKol);
            return p != 0 ? p : b.FollowerCount.CompareTo(a.FollowerCount);
        });

        if (list.Count > maxCount)
            list.RemoveRange(maxCount, list.Count - maxCount);
        return list;
    }
}
