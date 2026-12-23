using Core.Simulation.Agents;

namespace Core.Simulation.BeliefSystem;

public enum InfoSourceType
{
    DirectWitness,
    OfficialBroadcast,
    SocialChat
}

public static class BeliefPropagator
{
    /// <summary>
    /// 带怀疑阻尼的加权信念更新：支持预警强化与官方辟谣回落
    /// </summary>
    public static void ApplyMessage(
        NPCAgent npc,
        InfoSourceType sourceType,
        float claimedConfidence,
        float simHour,
        float relationTrust = 0.35f)
    {
        if (!npc.IsAlive) return;

        float sourceWeight = sourceType switch
        {
            InfoSourceType.DirectWitness => 0.85f,
            InfoSourceType.OfficialBroadcast => npc.Traits.AuthorityTrust * 0.62f,
            _ => relationTrust * (0.30f + 0.50f * npc.Traits.Conformity)
        };

        float alpha = Math.Clamp(sourceWeight * (1f - 0.60f * npc.Traits.Skepticism), 0.02f, 0.90f);
        float oldConf = npc.DisasterConfidence;
        npc.DisasterConfidence = Math.Clamp(oldConf + alpha * (claimedConfidence - oldConf), 0f, 1f);

        if (oldConf < 0.60f && npc.DisasterConfidence >= 0.60f)
            npc.PushMemory(simHour, "确信重大灾难即将发生，决定采取预防行动", 0.85f);
        else if (oldConf >= 0.50f && npc.DisasterConfidence < 0.35f)
            npc.PushMemory(simHour, "相信辟谣消息，认为外界过度恐慌", 0.60f);
    }

    /// <summary>
    /// 群体恐慌传染公式：融合倒计时紧迫度、邻居恐慌均值与心理韧性衰减
    /// </summary>
    public static void UpdatePanic(NPCAgent npc, IReadOnlyList<NPCAgent> neighbors, float remainingHours, float dtSec)
    {
        if (!npc.IsAlive) return;

        float avgLocalPanic = npc.Panic;
        if (neighbors.Count > 0)
        {
            float sum = 0f;
            for (int i = 0; i < neighbors.Count; i++)
                sum += neighbors[i].Panic;
            avgLocalPanic = sum / neighbors.Count;
        }

        float urgency = remainingHours > 0f ? 1f / (1f + remainingHours / 24f) : 1.0f;
        float delta = (0.40f * npc.DisasterConfidence * urgency
                     + 0.50f * npc.Traits.Conformity * (avgLocalPanic - npc.Panic)
                     - 0.15f * npc.Traits.Resilience) * dtSec * 0.25f;

        npc.Panic = Math.Clamp(npc.Panic + delta, 0f, 1f);
    }
}
