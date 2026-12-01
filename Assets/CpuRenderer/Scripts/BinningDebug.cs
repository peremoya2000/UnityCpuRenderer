using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using static Rasterizer;

public static class BinningDebug
{
    private const float HEATMAP_FULL_LOG2 = 10f;
    private const float HEATMAP_OPACITY = 0.5f;

    private static readonly Color32 coldColor = new Color32(0, 64, 255, 255);
    private static readonly Color32 hotColor = new Color32(255, 0, 0, 255);

    public static void DrawHeatmap(Framebuffer framebuffer, int2 tileCount, Bins bins)
    {
        for (int tileIndex = 0; tileIndex < bins.Counts.Length; ++tileIndex)
        {
            int count = bins.Counts[tileIndex];
            if (count == 0) continue;

            float heat = math.saturate(math.log2(1 + count) / HEATMAP_FULL_LOG2);
            Color32 tint = Color32.Lerp(coldColor, hotColor, heat);
            int4 tileRect = GetTileRect(tileIndex, tileCount);
            for (int y = tileRect.y; y <= tileRect.w; ++y)
            {
                for (int x = tileRect.x; x <= tileRect.z; ++x)
                {
                    int index = y * framebuffer.BufferWidth + x;
                    framebuffer.Color[index] = Color32.Lerp(framebuffer.Color[index], tint, HEATMAP_OPACITY);
                }
            }
        }
    }

    public static void LogReport(NativeArray<TriangleSetup> setups, int2 tileCount, Bins bins)
    {
        string error = FindBinningError(setups, tileCount, bins);
        if (error != null)
        {
            Debug.LogError($"Binning is invalid: {error}");
        }
        Debug.Log(BuildSummary(bins.Counts, bins.TriangleIndices.Length));
    }

    private static string FindBinningError(NativeArray<TriangleSetup> setups, int2 tileCount, Bins bins)
    {
        int totalTiles = tileCount.x * tileCount.y;
        int expectedStart = 0;
        for (int tileIndex = 0; tileIndex < totalTiles; ++tileIndex)
        {
            int start = bins.Starts[tileIndex];
            int end = start + bins.Counts[tileIndex];
            if (start != expectedStart) return $"tile {tileIndex} starts at slot {start}, but the previous tile ends at {expectedStart}.";
            if (end > bins.TriangleIndices.Length) return $"tile {tileIndex} ends at slot {end}, past the list length {bins.TriangleIndices.Length}.";

            int4 tileRect = GetTileRect(tileIndex, tileCount);
            for (int slot = start; slot < end; ++slot)
            {
                int triangleIndex = bins.TriangleIndices[slot];
                if (triangleIndex < 0 || triangleIndex >= setups.Length) return $"tile {tileIndex}, slot {slot} holds {triangleIndex}, which is not a triangle index.";
                if (slot > start && bins.TriangleIndices[slot - 1] >= triangleIndex) return $"tile {tileIndex} is not strictly ascending at slot {slot}.";
                if (!Overlaps(setups[triangleIndex].Bounds, tileRect)) return $"tile {tileIndex} lists triangle {triangleIndex}, whose bounds miss the tile.";
            }

            int overlapping = 0;
            for (int i = 0; i < setups.Length; ++i)
            {
                if (Overlaps(setups[i].Bounds, tileRect)) overlapping++;
            }
            if (overlapping != bins.Counts[tileIndex]) return $"tile {tileIndex} lists {bins.Counts[tileIndex]} triangles, but {overlapping} overlap it.";

            expectedStart = end;
        }
        if (expectedStart != bins.TriangleIndices.Length) return $"the bins end at slot {expectedStart}, but the list holds {bins.TriangleIndices.Length}.";
        return null;
    }

    private static string BuildSummary(NativeArray<int> binCounts, int totalPairs)
    {
        int maxCount = 0;
        int maxTile = 0;
        int nonEmptyTiles = 0;
        for (int tileIndex = 0; tileIndex < binCounts.Length; ++tileIndex)
        {
            int count = binCounts[tileIndex];
            if (count > 0) nonEmptyTiles++;
            if (count > maxCount)
            {
                maxCount = count;
                maxTile = tileIndex;
            }
        }

        float mean = nonEmptyTiles > 0 ? (float)totalPairs / nonEmptyTiles : 0f;
        float imbalance = mean > 0f ? maxCount / mean : 0f;
        return $"Binning: {totalPairs} pairs | {nonEmptyTiles}/{binCounts.Length} tiles non-empty | max {maxCount} (tile {maxTile}) | mean of non-empty {mean:F1} | max/mean {imbalance:F1}";
    }

    private static int4 GetTileRect(int tileIndex, int2 tileCount)
    {
        int2 min = new int2(tileIndex % tileCount.x, tileIndex / tileCount.x) * TILE_SIZE;
        return new int4(min, min + TILE_SIZE - 1);
    }

    private static bool Overlaps(int4 bounds, int4 tileRect)
    {
        return math.all(math.max(bounds.xy, tileRect.xy) <= math.min(bounds.zw, tileRect.zw));
    }
}
