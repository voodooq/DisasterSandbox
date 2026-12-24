using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;

namespace Core.Simulation.UtilityAI;

public static class UtilityEvaluator
{
    public static ActionType Evaluate(
        NPCAgent npc,
        float localHazard,
        float socialChaos,
        float currentSimHour,
        KolIdeology activeIdeology = KolIdeology.None,
        float ideologyWeight = 0f,
        IReadOnlyDictionary<ActionType, float>? customKolBiases = null)
    {
        if (!npc.IsAlive) return ActionType.Dead;

        if (localHazard > 0.22f)
        {
            npc.Panic = Math.Clamp(npc.Panic + 0.30f, 0f, 1f);
            return ActionType.FleeDanger;
        }

        float b = npc.DisasterConfidence;
        float s = npc.PerceivedSeverity;
        float p = npc.Panic;
        float threat = b * s;
        float supplyNeed = Math.Clamp(1f - npc.SuppliesDays / 7f, 0f, 1f);
        var t = npc.Traits;

        float roleLeaderBoost = npc.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police ? 1.35f : 0.85f;

        Span<(ActionType Action, float Score)> scores = stackalloc (ActionType, float)[]
        {
            // 高怀疑论者在未亲临险境前具有强“正常生活”锚定惯性，高风险厌恶者在预警期（b >= 0.35）即可率先触发撤离
            (ActionType.LiveNormally,   (1f - b) * (1f - p) * 0.46f + t.Skepticism * (1f - localHazard) * 0.45f),
            (ActionType.HoardSupplies,  threat * (0.40f + 0.60f * t.RiskAversion) * supplyNeed * 0.95f),
            (ActionType.Evacuate,       (b * 1.25f + p * 0.45f) * (0.20f + 1.40f * t.RiskAversion) * (1f - 0.65f * t.Skepticism) + (npc.InSafeZone ? 0.70f : 0f)),
            (ActionType.FortifyShelter, threat * (1f - supplyNeed) * (1f - t.Conformity * 0.35f) * 0.75f),
            (ActionType.HelpOthers,     threat * t.Altruism * (1f - p * 0.65f) * roleLeaderBoost * 0.85f),
            (ActionType.LootSupplies,   (1f - t.Altruism) * supplyNeed * (0.50f * p + 0.50f * socialChaos) * (npc.InSafeZone ? 0.1f : 1.05f))
        };

        var directive = npc.ActiveDirective;
        bool hasDirective = directive != null && currentSimHour <= directive.ActiveUntilHour;

        ActionType bestAction = ActionType.LiveNormally;
        float bestScore = float.MinValue;

        for (int i = 0; i < scores.Length; i++)
        {
            var (action, score) = scores[i];

            // 叠加双轨 LLM 下发的策略偏置
            if (hasDirective && directive!.ActionBiases.TryGetValue(action, out float bias))
                score += bias;

            // 叠加自身或所追随 KOL 的开放式原创主张偏置（优先使用 AI 原创偏置，无自定义时回退基础模板）
            if (ideologyWeight > 0.01f)
            {
                if (customKolBiases != null && customKolBiases.Count > 0)
                {
                    if (customKolBiases.TryGetValue(action, out float customBias))
                        score += customBias * ideologyWeight;
                }
                else if (activeIdeology != KolIdeology.None)
                {
                    score += KolSystem.GetIdeologyActionBias(activeIdeology, action) * ideologyWeight;
                }
            }

            // 防抖迟滞（Hysteresis）：避免 NPC 每帧在两个动作间抽搐
            if (action == npc.CurrentAction)
                score += 0.12f;

            if (score > bestScore)
            {
                bestScore = score;
                bestAction = action;
            }
        }

        return bestAction;
    }
}
