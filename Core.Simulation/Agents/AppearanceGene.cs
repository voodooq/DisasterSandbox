namespace Core.Simulation.Agents;

[Flags]
public enum AccessoryFlags : byte
{
    None      = 0,
    Glasses   = 1 << 0,
    Backpack  = 1 << 1, // 囤货/撤离时动态激活
    FaceMask  = 1 << 2, // 瘟疫/火灾浓烟期动态激活
    HardHat   = 1 << 3  // 工程师/警帽等职业头饰
}

public enum BodySilhouette : byte
{
    AdultMale   = 0,
    AdultFemale = 1,
    Youth       = 2,
    Elder       = 3
}

/// <summary>
/// 16 字节紧凑外观基因：由 worldSeed 确定性生成，供 Godot 4 MultiMeshInstance3D 的 INSTANCE_CUSTOM 零开销换肤换装
/// </summary>
public struct AppearanceGene
{
    public BodySilhouette Silhouette;
    public float HeightScale;        // 0.84 ~ 1.12
    public float WidthScale;         // 0.88 ~ 1.15
    public byte SkinToneIndex;       // 0..7  (8 档自然肤色)
    public byte HairStyleIndex;      // 0..7  (8 种低模发型)
    public byte HairColorIndex;      // 0..5  (黑/深棕/栗/金/银白/灰)
    public byte TopColorIndex;       // 0..15 (0..11 市民日常衣色, 12 医生白大褂, 13 警服深蓝, 14 工程橙马甲, 15 领袖风衣)
    public byte BottomColorIndex;    // 0..7  (8 种裤装/裙装色)
    public AccessoryFlags Accessories;

    public static AppearanceGene Generate(Random rng, AgentRole role)
    {
        var silhouette = (BodySilhouette)(rng.NextDouble() switch
        {
            < 0.40 => 0,
            < 0.80 => 1,
            < 0.90 => 2,
            _      => 3
        });

        float height = silhouette switch
        {
            BodySilhouette.Youth => 0.84f + (float)rng.NextDouble() * 0.08f,
            BodySilhouette.Elder => 0.90f + (float)rng.NextDouble() * 0.08f,
            BodySilhouette.AdultFemale => 0.93f + (float)rng.NextDouble() * 0.09f,
            _ => 0.98f + (float)rng.NextDouble() * 0.14f
        };

        byte topIdx = role switch
        {
            AgentRole.Doctor          => 12,
            AgentRole.Police          => 13,
            AgentRole.Engineer        => 14,
            AgentRole.CommunityLeader => 15,
            _                         => (byte)rng.Next(0, 12)
        };

        byte hairColor = silhouette == BodySilhouette.Elder
            ? (byte)(rng.NextDouble() < 0.75 ? 4 : 5) // 老人高概率银白/灰发
            : (byte)rng.Next(0, 4);

        var acc = AccessoryFlags.None;
        if (rng.NextDouble() < 0.22) acc |= AccessoryFlags.Glasses;
        if (role is AgentRole.Engineer or AgentRole.Police) acc |= AccessoryFlags.HardHat;

        return new AppearanceGene
        {
            Silhouette = silhouette,
            HeightScale = height,
            WidthScale = 0.88f + (float)rng.NextDouble() * 0.24f,
            SkinToneIndex = (byte)rng.Next(0, 8),
            HairStyleIndex = (byte)rng.Next(0, 8),
            HairColorIndex = hairColor,
            TopColorIndex = topIdx,
            BottomColorIndex = (byte)rng.Next(0, 8),
            Accessories = acc
        };
    }
}
