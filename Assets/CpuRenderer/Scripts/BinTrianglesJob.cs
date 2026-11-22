using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using static Rasterizer;

[BurstCompile(CompileSynchronously = true)]
public struct BinTrianglesJob : IJob
{
    [ReadOnly] public NativeArray<TriangleSetup> Setups;
    public int2 TileCount;
    public NativeArray<int> BinCounts, BinStarts;
    public NativeList<int> BinnedTriangles;

    public void Execute()
    {
        for (int i = 0; i < BinCounts.Length; ++i)
        {
            BinCounts[i] = 0;
        }


        for (int i = 0; i < Setups.Length; ++i)
        {
            int4 bounds = Setups[i].Bounds;
            if (math.any(bounds.xy > bounds.zw)) continue;
            int4 tileRange = GetTileRange(bounds);

            for (int ty = tileRange.y; ty <= tileRange.w; ++ty)
            {
                for (int tx = tileRange.x; tx <= tileRange.z; ++tx)
                {
                    BinCounts[ty * TileCount.x + tx]++;
                }
            }
        }

        int total = 0;
        int totalTileCount = TileCount.x * TileCount.y;
        for (int i = 0; i < totalTileCount; ++i)
        {
            BinStarts[i] = total;
            total += BinCounts[i];
            BinCounts[i] = 0;
        }
        BinnedTriangles.Resize(total, NativeArrayOptions.UninitializedMemory);

        for (int i = 0; i < Setups.Length; ++i)
        {
            int4 bounds = Setups[i].Bounds;
            if (math.any(bounds.xy > bounds.zw)) continue;
            int4 tileRange = GetTileRange(bounds);

            for (int ty = tileRange.y; ty <= tileRange.w; ++ty)
            {
                for (int tx = tileRange.x; tx <= tileRange.z; ++tx)
                {
                    int tileIndex = ty * TileCount.x + tx;
                    int slot = BinStarts[tileIndex] + BinCounts[tileIndex];
                    BinnedTriangles[slot] = i;
                    BinCounts[tileIndex]++;
                }
            }
        }
    }

    private static int4 GetTileRange(int4 bounds)
    {
        return bounds / TILE_SIZE;
    }
}
