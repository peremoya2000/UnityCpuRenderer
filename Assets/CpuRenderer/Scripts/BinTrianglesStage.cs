using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using static Rasterizer;

public struct Bins
{
    [ReadOnly] public NativeArray<int> Starts;
    [ReadOnly] public NativeArray<int> Counts;
    [ReadOnly] public NativeArray<int> TriangleIndices;
}

public class BinTrianglesStage : IDisposable
{
    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.Bin");
    private int2 tileCount;
    private NativeArray<int> binCounts, binStarts;
    private NativeList<int> binnedTriangles;

    public BinTrianglesStage(int2 tileCount)
    {
        this.tileCount = tileCount;
        binCounts = new NativeArray<int>(tileCount.x * tileCount.y, Allocator.Persistent);
        binStarts = new NativeArray<int>(tileCount.x * tileCount.y, Allocator.Persistent);
        binnedTriangles = new NativeList<int>(Allocator.Persistent);
    }

    public Bins Run(NativeArray<TriangleSetup> setups)
    {
        using (marker.Auto())
        {
            new BinTrianglesJob
            {
                Setups = setups,
                TileCount = tileCount,
                BinCounts = binCounts,
                BinStarts = binStarts,
                BinnedTriangles = binnedTriangles,
            }.Run();
            return new Bins()
            {
                Starts = binStarts,
                Counts = binCounts,
                TriangleIndices = binnedTriangles.AsArray()
            };
        }
    }

    public void Dispose()
    {
        if (binnedTriangles.IsCreated)
        {
            binnedTriangles.Dispose();
        }
        if (binCounts.IsCreated)
        {
            binCounts.Dispose();
        }
        if (binStarts.IsCreated)
        {
            binStarts.Dispose();
        }
    }
}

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
