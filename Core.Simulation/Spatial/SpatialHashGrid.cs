using Core.Simulation.Agents;

namespace Core.Simulation.Spatial;

public sealed class SpatialHashGrid
{
    private readonly float _bucketSize;
    private readonly Dictionary<long, List<NPCAgent>> _buckets = new(512);

    public SpatialHashGrid(float bucketSize)
    {
        _bucketSize = MathF.Max(1f, bucketSize);
    }

    public void Rebuild(IReadOnlyList<NPCAgent> agents)
    {
        foreach (var list in _buckets.Values)
            list.Clear();

        for (int i = 0; i < agents.Count; i++)
        {
            var a = agents[i];
            if (!a.IsAlive) continue;
            long key = KeyFor(a.X, a.Z);
            if (!_buckets.TryGetValue(key, out var list))
            {
                list = new List<NPCAgent>(16);
                _buckets[key] = list;
            }
            list.Add(a);
        }
    }

    public void QueryRadius(NPCAgent self, float radius, List<NPCAgent> results)
    {
        results.Clear();
        int bx = (int)MathF.Floor(self.X / _bucketSize);
        int bz = (int)MathF.Floor(self.Z / _bucketSize);
        int span = (int)MathF.Ceiling(radius / _bucketSize);
        float r2 = radius * radius;

        for (int dx = -span; dx <= span; dx++)
        {
            for (int dz = -span; dz <= span; dz++)
            {
                long key = Pack(bx + dx, bz + dz);
                if (!_buckets.TryGetValue(key, out var list)) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    var other = list[i];
                    if (other.Id == self.Id) continue;
                    float ddx = other.X - self.X;
                    float ddz = other.Z - self.Z;
                    if (ddx * ddx + ddz * ddz <= r2)
                        results.Add(other);
                }
            }
        }
    }

    private long KeyFor(float x, float z) =>
        Pack((int)MathF.Floor(x / _bucketSize), (int)MathF.Floor(z / _bucketSize));

    private static long Pack(int x, int z) => ((long)x << 32) | (uint)z;
}
