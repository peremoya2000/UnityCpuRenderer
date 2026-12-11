using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using static Geometry;
using static Rasterizer;

public class SetupTrianglesStage : IDisposable
{
    private const int BATCH_SIZE = 64;
    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.Setup");

    private readonly int2 renderSize;
    private NativeList<TriangleSetup> setups;

    public SetupTrianglesStage(int2 renderSize)
    {
        this.renderSize = renderSize;
        setups = new NativeList<TriangleSetup>(Allocator.Persistent);
    }

    public NativeArray<TriangleSetup> Run(NativeArray<ClippedTriangle> clippedTriangles)
    {
        using (marker.Auto())
        {
            setups.Resize(clippedTriangles.Length, NativeArrayOptions.UninitializedMemory);
            new SetupTrianglesJob
            {
                ClippedTriangles = clippedTriangles,
                Setups = setups.AsArray(),
                RenderSize = renderSize,
            }.Schedule(clippedTriangles.Length, BATCH_SIZE).Complete();
            return setups.AsArray();
        }
    }

    public void Dispose()
    {
        if (setups.IsCreated)
        {
            setups.Dispose();
        }
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct SetupTrianglesJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<ClippedTriangle> ClippedTriangles;
    [WriteOnly] public NativeArray<TriangleSetup> Setups;
    public int2 RenderSize;

    public void Execute(int i)
    {
        ClippedTriangle triangle = ClippedTriangles[i];
        Setups[i] = Rasterizer.SetupTriangle(triangle.V0, triangle.V1, triangle.V2, triangle.Color, RenderSize);
    }
}
