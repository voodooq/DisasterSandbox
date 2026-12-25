using Core.Simulation.Agents;

namespace Core.Simulation.World;

/// <summary>
/// 城郊固定停机坪应急直升机运行状态（每局仅 1 架次，8 座）
/// </summary>
public enum EvacAircraftState : byte
{
    StandbyRefueling = 0, // 待补给燃油 / 待检修（油量 < 100% 或未检修）
    ReadyBoarding = 1,    // 油满且检修就绪，等待满员 8/8 或临爆(<=4h)/险情触发起飞
    WarmingUp = 2,        // 引擎预热 1.2h 倒计时中（仍允许未满员同伴赶来登机）
    Departed = 3,         // 已起飞脱离受灾城市，停机坪永久清空
    Destroyed = 4         // 起飞前遭极端打击/重灾损毁报废，舱内乘客被迫负伤下机
}

/// <summary>
/// 城郊固定停机坪与 8 座应急直升机实体：
/// - 彻底取代旧的四边自由跨线脱离，成为唯一可彻底离开受灾城市的固定特殊载具枢纽；
/// - 具备稀缺核载（8 座）、增量燃油/检修准备、防早期 1 人误飞护栏、1.2h 真实预热倒计时与极端打击损毁迫降；
/// - 在大家一筹莫展的最后时刻（临爆 <=8h 且危机未化解，或已灾爆），开启「8 座诺亚方舟全民投票」，由全城 50 位独立 AI 投票决定谁获得宝贵的 8 个登机席位！
/// </summary>
public sealed class EvacuationHelipad
{
    public const int DefaultCapacity = 8;
    public const float DefaultInitialFuelPercent = 35f;
    public const float DefaultWarmupHours = 1.2f;
    public const float EarlyLaunchCountdownThresholdHours = 4.0f;
    public const float SeatVotingCountdownThresholdHours = 8.0f;

    public float X { get; init; }
    public float Z { get; init; }
    public float BaseY { get; init; }
    public int Capacity { get; init; } = DefaultCapacity;

    public float FuelPercent { get; set; } = DefaultInitialFuelPercent;
    public bool IsInspected { get; set; }
    public float Integrity { get; set; } = 1.0f;
    public float WarmupRequiredHours { get; set; } = DefaultWarmupHours;
    public float WarmupElapsedHours { get; set; }
    public EvacAircraftState State { get; set; } = EvacAircraftState.StandbyRefueling;

    /// <summary>
    /// 当前已在机舱内等待起飞的乘客 NPC ID（上限 8 人）
    /// </summary>
    public List<int> BoardedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 本架次最终成功乘机脱离城市的乘客 NPC ID
    /// </summary>
    public List<int> DepartedNpcIds { get; } = new(DefaultCapacity);

    /// <summary>
    /// 为直升机加油或完成起飞前检修的功臣摘要
    /// </summary>
    public List<string> Contributors { get; } = new(8);

    /// <summary>
    /// 记录每位 NPC 上次为停机坪加油的模拟时间（防同帧刷满，支持多人协作增量加油）
    /// </summary>
    public Dictionary<int, float> LastRefuelSimHourByNpc { get; } = new();

    // =========================================================================
    // 最后时刻 · 8 座方舟全民投票账本（100% 由 AI 自主投票决定让谁坐直升机离开）
    // =========================================================================
    public bool SeatVotingActive { get; set; }
    /// <summary>
    /// 投票记录：voterNpcId -> nomineeNpcId（每人 1 票，可改投，支持推举他人或自私投自己）
    /// </summary>
    public Dictionary<int, int> SeatVotesByVoter { get; } = new();
    public Dictionary<int, string> SeatVoteReasonsByVoter { get; } = new();
    /// <summary>
    /// 实时按得票数降序决出的前 8 名当选者（剔除已遇难者，享有优先登机预留席位权）
    /// </summary>
    public List<int> ElectedSeatNpcIds { get; } = new(DefaultCapacity);

    public int TotalVotesCast => SeatVotesByVoter.Count;
    public bool HasActiveElectionOrder => SeatVotingActive && TotalVotesCast >= 3 && ElectedSeatNpcIds.Count > 0;

    public bool IsOperational => State is EvacAircraftState.StandbyRefueling or EvacAircraftState.ReadyBoarding or EvacAircraftState.WarmingUp;
    public bool IsFuelAndCheckReady => FuelPercent >= 99.9f && IsInspected;
    public int SeatsRemaining => IsOperational ? Math.Max(0, Capacity - BoardedNpcIds.Count) : 0;

    public int GetVotesFor(int nomineeNpcId)
    {
        int cnt = 0;
        foreach (var kv in SeatVotesByVoter)
            if (kv.Value == nomineeNpcId) cnt++;
        return cnt;
    }

    public bool IsElectedForSeat(int npcId) => ElectedSeatNpcIds.Contains(npcId);

    /// <summary>
    /// 记录或更新某位 AI 的船票投票，并实时重算前 8 名当选名单
    /// </summary>
    public bool CastSeatVote(int voterNpcId, int nomineeNpcId, string? reason, IReadOnlyList<NPCAgent> agents)
    {
        if (!SeatVotingActive || !IsOperational) return false;
        if (voterNpcId < 0 || voterNpcId >= agents.Count || !agents[voterNpcId].IsAlive) return false;
        if (nomineeNpcId < 0 || nomineeNpcId >= agents.Count || !agents[nomineeNpcId].IsAlive || agents[nomineeNpcId].HasEscapedRegion) return false;

        SeatVotesByVoter[voterNpcId] = nomineeNpcId;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            string clean = reason.Trim();
            if (clean.Length > 34) clean = clean[..34];
            SeatVoteReasonsByVoter[voterNpcId] = clean;
        }
        RecomputeElectedTop8(agents);
        return true;
    }

    /// <summary>
    /// 按真实得票数实时重算前 8 名当选席位（自动剔除已遇难/已离城者；平票时优先已登机 > 整备功臣 > 救人多 > 年龄更小）
    /// </summary>
    public void RecomputeElectedTop8(IReadOnlyList<NPCAgent> agents)
    {
        ElectedSeatNpcIds.Clear();
        if (SeatVotesByVoter.Count == 0) return;

        var tally = new Dictionary<int, int>(16);
        foreach (var kv in SeatVotesByVoter)
        {
            int nid = kv.Value;
            if (nid < 0 || nid >= agents.Count) continue;
            if (!agents[nid].IsAlive || agents[nid].HasEscapedRegion) continue;
            tally[nid] = tally.TryGetValue(nid, out int c) ? c + 1 : 1;
        }

        if (tally.Count == 0) return;

        var ranked = tally.OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => BoardedNpcIds.Contains(kv.Key) ? 1 : 0)
            .ThenByDescending(kv => LastRefuelSimHourByNpc.ContainsKey(kv.Key) ? 1 : 0)
            .ThenByDescending(kv => agents[kv.Key].TimesHelpedOthers)
            .ThenBy(kv => agents[kv.Key].Age)
            .ThenBy(kv => kv.Key)
            .Take(Capacity);

        foreach (var kv in ranked)
            ElectedSeatNpcIds.Add(kv.Key);
    }

    /// <summary>
    /// 计算当前已当选 Top-8 中仍在城外等待赶来登机的存活人数（用于为公选当选者预留席位）
    /// </summary>
    public int CountUnboardedElectedAlive(IReadOnlyList<NPCAgent> agents)
    {
        int pending = 0;
        for (int i = 0; i < ElectedSeatNpcIds.Count; i++)
        {
            int id = ElectedSeatNpcIds[i];
            if (id < 0 || id >= agents.Count) continue;
            var a = agents[id];
            if (a.IsAlive && !a.HasEscapedRegion && !a.IsBoardedEvacAircraft)
                pending++;
        }
        return pending;
    }

    public string GetShortHudLabel()
    {
        string voteTag = SeatVotingActive && IsOperational ? $"·🗳️{TotalVotesCast}票" : string.Empty;
        return State switch
        {
            EvacAircraftState.Departed      => $"🚁 已起飞({DepartedNpcIds.Count}人)",
            EvacAircraftState.Destroyed     => "🚁 坠毁报废",
            EvacAircraftState.WarmingUp     => $"🚁 预热({BoardedNpcIds.Count}/{Capacity}·剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h{voteTag})",
            EvacAircraftState.ReadyBoarding => $"🚁 待飞({BoardedNpcIds.Count}/{Capacity}·油满{voteTag})",
            _                               => $"🚁 机坪({BoardedNpcIds.Count}/{Capacity}·油{FuelPercent:F0}%{(IsInspected ? "✓" : "待检")}{voteTag})"
        };
    }

    /// <summary>
    /// 为 AI 构建客观中性的停机坪地理与投票情报（未开启投票时绝不鼓吹逃跑；最后关头一筹莫展开启投票后如实播报 8 座票情供 AI 自主民主抉择！）
    /// </summary>
    public object BuildBriefForAi(float remainingCountdownHours, IReadOnlyList<NPCAgent>? agents = null, int viewerNpcId = -1)
    {
        string status = State switch
        {
            EvacAircraftState.Departed  => $"直升机已载{DepartedNpcIds.Count}人飞走，停机坪已空",
            EvacAircraftState.Destroyed => "直升机已损毁报废",
            EvacAircraftState.WarmingUp => $"引擎预热中(剩{MathF.Max(0f, WarmupRequiredHours - WarmupElapsedHours):F1}h，余{SeatsRemaining}座)",
            EvacAircraftState.ReadyBoarding => $"油满检毕(仅{Capacity}座，余{SeatsRemaining}座，满员或临爆<=4h起飞)",
            _ => $"仅{Capacity}座(远容不下全城50人)，当前油{FuelPercent:F0}%{(IsInspected ? "已检" : "未检修")}，需大量整备"
        };

        string[]? electedTop8 = null;
        string[]? notableCandidates = null;
        bool amIElected = false;
        int myVotes = 0;

        if (SeatVotingActive && IsOperational && agents != null)
        {
            if (viewerNpcId >= 0)
            {
                amIElected = IsElectedForSeat(viewerNpcId);
                myVotes = GetVotesFor(viewerNpcId);
            }

            if (ElectedSeatNpcIds.Count > 0)
            {
                var list = new List<string>(ElectedSeatNpcIds.Count);
                for (int i = 0; i < ElectedSeatNpcIds.Count; i++)
                {
                    int eid = ElectedSeatNpcIds[i];
                    if (eid < 0 || eid >= agents.Count) continue;
                    var a = agents[eid];
                    string bTag = a.IsBoardedEvacAircraft ? "已登机" : "待登机";
                    list.Add($"#{eid}{a.Name}({a.Age}岁{a.Occupation},{GetVotesFor(eid)}票,{bTag})");
                }
                electedTop8 = list.ToArray();
            }

            // 客观展示部分城中典型代表（年少市民、专业人士、救人功臣、停机坪整备功臣），帮助 AI 知道投票对象的 ID，绝不强制倾向
            var cands = new List<string>(8);
            var picked = new HashSet<int>();
            void TryAddCand(NPCAgent a, string tag)
            {
                if (cands.Count >= 8 || !a.IsAlive || a.HasEscapedRegion || !picked.Add(a.Id)) return;
                cands.Add($"#{a.Id}{a.Name}({a.Age}岁{a.Occupation},{tag})");
            }

            // 1. 停机坪整备功臣
            foreach (int cid in LastRefuelSimHourByNpc.Keys)
                if (cid >= 0 && cid < agents.Count) TryAddCand(agents[cid], "机坪整备功臣");
            // 2. 年龄最小的少年/青年
            foreach (var y in agents.Where(a => a.IsAlive && !a.HasEscapedRegion).OrderBy(a => a.Age).Take(2))
                TryAddCand(y, "年少希望");
            // 3. 救人最多或 KOL 或持遗物/知识老兵
            foreach (var h in agents.Where(a => a.IsAlive && !a.HasEscapedRegion && (a.TimesHelpedOthers > 0 || a.IsKol)).OrderByDescending(a => a.TimesHelpedOthers + (a.IsKol ? 3 : 0)).Take(2))
                TryAddCand(h, h.IsKol ? "KOL领袖" : $"施救{h.TimesHelpedOthers}次");
            // 4. 医疗/工程专业或老兵
            foreach (var sp in agents.Where(a => a.IsAlive && !a.HasEscapedRegion && (a.Role is AgentRole.Doctor or AgentRole.Engineer || a.SurvivedGenerations > 0)).Take(3))
                TryAddCand(sp, sp.SurvivedGenerations > 0 ? $"第{sp.SurvivedGenerations + 1}世老兵" : "专业人才");

            if (cands.Count > 0) notableCandidates = cands.ToArray();
        }

        return new
        {
            landmark = "helipad",
            pos = new[] { MathF.Round(X, 0), MathF.Round(Z, 0) },
            state = State.ToString(),
            seats = $"{BoardedNpcIds.Count}/{Capacity}",
            fuel = $"{FuelPercent:F0}%",
            inspected = IsInspected,
            hp = $"{Integrity * 100f:F0}%",
            votingActive = SeatVotingActive && IsOperational,
            totalVotes = SeatVotingActive ? TotalVotesCast : (int?)null,
            amIElected = SeatVotingActive ? amIElected : (bool?)null,
            myVotes = SeatVotingActive && myVotes > 0 ? myVotes : (int?)null,
            electedTop8,
            notableCandidates,
            note = status
        };
    }
}
