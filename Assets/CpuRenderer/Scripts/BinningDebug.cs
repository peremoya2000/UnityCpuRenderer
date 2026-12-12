using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using static Rasterizer;

public static class BinningDebug
{
    private const float HEATMAP_FULL_LOG2 = 10f;
    private const float HEATMAP_COLD_HUE = 240f / 360f;
    private const float HEATMAP_MIN_BRIGHTNESS = 0.35f;

    private static readonly float3 lumaWeights = new float3(0.2126f, 0.7152f, 0.0722f);

    public static void DrawHeatmap(Framebuffer framebuffer, int2 tileCount, Bins bins)
    {
        for (int tileIndex = 0; tileIndex < bins.Counts.Length; ++tileIndex)
        {
            int count = bins.Counts[tileIndex];
            if (count == 0) continue;

            float heat = math.saturate(math.log2(1 + count) / HEATMAP_FULL_LOG2);
            Color hue = Color.HSVToRGB(math.lerp(HEATMAP_COLD_HUE, 0f, heat), 1f, 1f);
            int4 tileRect = GetTileRect(tileIndex, tileCount);
            for (int y = tileRect.y; y <= tileRect.w; ++y)
            {
                for (int x = tileRect.x; x <= tileRect.z; ++x)
                {
                    int index = y * framebuffer.BufferWidth + x;
                    Color32 pixel = framebuffer.Color[index];
                    float luma = math.dot(new float3(pixel.r, pixel.g, pixel.b), lumaWeights) / 255f;
                    float brightness = math.lerp(HEATMAP_MIN_BRIGHTNESS, 1f, luma);
                    framebuffer.Color[index] = new Color(hue.r * brightness, hue.g * brightness, hue.b * brightness);
                }
            }
        }
    }

    public static void LogReport(Bins bins)
    {
        Debug.Log(BuildSummary(bins.Counts, bins.TriangleIndices.Length));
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
}
