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
public struct SliceTileTable
{
    [NativeDisableParallelForRestriction] public NativeArray<int> Values;
    public int TileCount;

    public SliceTileTable(NativeArray<int> values, int2 tileCount)
    {
        Values = values;
        TileCount = tileCount.x * tileCount.y;
    }

    public int this[int slice, int tile]
    {
        get => Values[slice * TileCount + tile];
        set => Values[slice * TileCount + tile] = value;
    }
}

public class BinTrianglesStage : IDisposable
{
    public const int SLICE_SIZE = 256;

    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.Bin");
    private int2 tileCount;
    private NativeArray<int> binStarts, binCounts;
    private NativeList<int> sliceStarts, sliceCounts;
    private NativeList<int> binnedTriangles;

    public BinTrianglesStage(int2 tileCount)
    {
        this.tileCount = tileCount;
        binCounts = new NativeArray<int>(tileCount.x * tileCount.y, Allocator.Persistent);
        binStarts = new NativeArray<int>(tileCount.x * tileCount.y, Allocator.Persistent);
        sliceStarts = new NativeList<int>(Allocator.Persistent);
        sliceCounts = new NativeList<int>(Allocator.Persistent);
        binnedTriangles = new NativeList<int>(Allocator.Persistent);
    }

    public Bins Run(NativeArray<TriangleSetup> setups)
    {
        using (marker.Auto())
        {
            int sliceCount = (setups.Length + SLICE_SIZE - 1) / SLICE_SIZE;
            sliceStarts.Resize(sliceCount * tileCount.x * tileCount.y, NativeArrayOptions.UninitializedMemory);
            sliceCounts.Resize(sliceCount * tileCount.x * tileCount.y, NativeArrayOptions.UninitializedMemory);

            new BinTrianglesCountJob()
            {
                Setups = setups,
                TileCount = tileCount,
                SliceCounts = new SliceTileTable(sliceCounts.AsArray(), tileCount)
            }.Schedule(sliceCount, 1).Complete();

            new BinTrianglesOffsetJob()
            {
                SliceCounts = new SliceTileTable(sliceCounts.AsArray(), tileCount),
                SliceStarts = new SliceTileTable(sliceStarts.AsArray(), tileCount),
                SliceCount = sliceCount,
                BinnedTriangles = binnedTriangles,
                BinCounts = binCounts,
                BinStarts = binStarts
            }.Run();

            new BinTrianglesScatterJob()
            {
                Setups = setups,
                TileCount = tileCount,
                SliceStarts = new SliceTileTable(sliceStarts.AsArray(), tileCount),
                BinnedTriangles = binnedTriangles.AsArray()
            }.Schedule(sliceCount, 1).Complete();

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
        if (sliceCounts.IsCreated)
        {
            sliceCounts.Dispose();
        }
        if (sliceStarts.IsCreated)
        {
            sliceStarts.Dispose();
        }
    }

    public static bool TryGetTileRange(int4 bounds, out int4 tileRange)
    {
        if (math.any(bounds.xy > bounds.zw))
        {
            tileRange = default;
            return false;
        }
        tileRange = bounds / TILE_SIZE;
        return true;
    }
}


[BurstCompile(CompileSynchronously = true)]
public struct BinTrianglesCountJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<TriangleSetup> Setups;
    public int2 TileCount;
    public SliceTileTable SliceCounts;
    public void Execute(int sliceIndex)
    {
        for (int tile = 0; tile < SliceCounts.TileCount; ++tile)
        {
            SliceCounts[sliceIndex, tile] = 0;
        }

        int start = sliceIndex * BinTrianglesStage.SLICE_SIZE;
        int end = math.min(start + BinTrianglesStage.SLICE_SIZE, Setups.Length);

        for (int i = start; i < end; ++i)
        {
            int4 bounds = Setups[i].Bounds;
            if (!BinTrianglesStage.TryGetTileRange(bounds, out int4 tileRange)) continue;
            for (int ty = tileRange.y; ty <= tileRange.w; ++ty)
            {
                for (int tx = tileRange.x; tx <= tileRange.z; ++tx)
                {
                    SliceCounts[sliceIndex, ty * TileCount.x + tx]++;
                }
            }
        }
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct BinTrianglesOffsetJob : IJob
{
    [ReadOnly] public SliceTileTable SliceCounts;
    public int SliceCount;
    public SliceTileTable SliceStarts;
    public NativeList<int> BinnedTriangles;
    public NativeArray<int> BinStarts, BinCounts;
    public void Execute()
    {
        int totalTiles = SliceCounts.TileCount;
        int total = 0;
        for (int tileIndex = 0; tileIndex < totalTiles; ++tileIndex)
        {
            BinStarts[tileIndex] = total;

            for (int sliceIndex = 0; sliceIndex < SliceCount; ++sliceIndex)
            {
                SliceStarts[sliceIndex, tileIndex] = total;
                total += SliceCounts[sliceIndex, tileIndex];
            }

            BinCounts[tileIndex] = total - BinStarts[tileIndex];
        }
        BinnedTriangles.Resize(total, NativeArrayOptions.UninitializedMemory);
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct BinTrianglesScatterJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<TriangleSetup> Setups;
    public int2 TileCount;
    public SliceTileTable SliceStarts;
    [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<int> BinnedTriangles;
    public void Execute(int sliceIndex)
    {
        int start = sliceIndex * BinTrianglesStage.SLICE_SIZE;
        int end = math.min(start + BinTrianglesStage.SLICE_SIZE, Setups.Length);
        for (int i = start; i < end; ++i)
        {
            int4 bounds = Setups[i].Bounds;
            if (!BinTrianglesStage.TryGetTileRange(bounds, out int4 tileRange)) continue;
            for (int ty = tileRange.y; ty <= tileRange.w; ++ty)
            {
                for (int tx = tileRange.x; tx <= tileRange.z; ++tx)
                {
                    int tileIndex = ty * TileCount.x + tx;
                    int slot = SliceStarts[sliceIndex, tileIndex];
                    BinnedTriangles[slot] = i;
                    SliceStarts[sliceIndex, tileIndex]++;
                }
            }
        }
    }
}
