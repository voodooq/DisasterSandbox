namespace Core.Simulation.Agents;

/// <summary>
/// 确定性批量生成全体 NPC 的外观基因（不修改 SimulationEngine.cs 签名，避免覆盖本地自定义调优）
/// </summary>
public static class AppearanceGeneHelper
{
    public static AppearanceGene[] GenerateAll(int worldSeed, IReadOnlyList<NPCAgent> agents)
    {
        var rng = new Random(worldSeed ^ 0x5A3C19);
        var genes = new AppearanceGene[agents.Count];
        for (int i = 0; i < agents.Count; i++)
            genes[i] = AppearanceGene.Generate(rng, agents[i].Role);
        return genes;
    }
}
