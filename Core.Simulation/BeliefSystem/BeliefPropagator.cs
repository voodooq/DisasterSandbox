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

        // 年龄段对外界信息的认知分化：
        // - 少年/青年对社交传言与同伴喊话响应更快；
        // - 长者阅历深厚，对街头流言怀疑阻尼更强，但相对更看重官方广播与亲身经验。
        float cognitiveFactor = (sourceType, npc.AgeGroup) switch
        {
            (InfoSourceType.SocialChat, AgeGroup.Youth)             => 1.24f,
            (InfoSourceType.SocialChat, AgeGroup.YoungAdult)        => 1.12f,
            (InfoSourceType.SocialChat, AgeGroup.MiddleAged)        => 0.96f,
            (InfoSourceType.SocialChat, AgeGroup.Senior)            => 0.74f,
            (InfoSourceType.OfficialBroadcast, AgeGroup.Senior)     => 1.16f,
            (InfoSourceType.OfficialBroadcast, AgeGroup.MiddleAged) => 1.08f,
            (InfoSourceType.OfficialBroadcast, AgeGroup.Youth)      => 0.92f,
            (InfoSourceType.DirectWitness, AgeGroup.Youth)          => 1.08f,
            (InfoSourceType.DirectWitness, AgeGroup.YoungAdult)     => 1.05f,
            _                                                       => 1.00f
        };

        float alpha = Math.Clamp(sourceWeight * cognitiveFactor * (1f - 0.60f * npc.Traits.Skepticism), 0.02f, 0.92f);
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
        // 少年更易受灾情紧迫感与周边恐慌感染，长者阅历更沉稳（仅调制正向恐慌增幅，避免负差值反向加速少年“冷静”）
        float panicSensitivity = npc.AgeGroup switch
        {
            AgeGroup.Youth      => 1.22f,
            AgeGroup.YoungAdult => 1.04f,
            AgeGroup.MiddleAged => 0.93f,
            _                   => 0.84f
        };
        float socialDiff = avgLocalPanic - npc.Panic;
        float socialTerm = socialDiff > 0f
            ? 0.50f * npc.Traits.Conformity * panicSensitivity * socialDiff
            : 0.50f * npc.Traits.Conformity * socialDiff;
        float delta = (0.40f * npc.DisasterConfidence * urgency * panicSensitivity
                     + socialTerm
                     - 0.15f * npc.Traits.Resilience) * dtSec * 0.25f;

        npc.Panic = Math.Clamp(npc.Panic + delta, 0f, 1f);
    }
}
