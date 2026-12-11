using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

public class WorldToClipStage : IDisposable
{
    private const int BATCH_SIZE = 1;
    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.WorldToClip");
    private NativeList<float4> clipVertices;

    public WorldToClipStage()
    {
        clipVertices = new NativeList<float4>(Allocator.Persistent);
    }
    public NativeArray<float4> Run(NativeArray<MeshInstance> instances, MeshLibrary meshLibrary)
    {
        using (marker.Auto())
        {
            int vertCount = GetTotalVertexCount(instances);
            clipVertices.Resize(vertCount, NativeArrayOptions.UninitializedMemory);
            new WorldToClipJob
            {
                Instances = instances,
                VertexBuffer = meshLibrary.VertexBuffer.AsArray(),
                ClipVertices = clipVertices.AsArray()
            }.Schedule(instances.Length, BATCH_SIZE).Complete();
            return clipVertices.AsArray();
        }
    }
    public void Dispose()
    {
        if (clipVertices.IsCreated)
        {
            clipVertices.Dispose();
        }
    }

    private int GetTotalVertexCount(NativeArray<MeshInstance> instances)
    {
        int totalVertexCount = 0;
        for (int i = 0; i < instances.Length; ++i)
        {
            totalVertexCount += instances[i].Mesh.VertexCount;
        }
        return totalVertexCount;
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct WorldToClipJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<MeshInstance> Instances;
    [ReadOnly] public NativeArray<float3> VertexBuffer;
    [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float4> ClipVertices;

    public void Execute(int instanceIndex)
    {
        MeshInstance meshInstance = Instances[instanceIndex];
        float4x4 mvp = meshInstance.ModelViewProjection;
        for (int v = 0; v < meshInstance.Mesh.VertexCount; ++v)
        {
            ClipVertices[meshInstance.FirstClipVertex + v] = math.mul(mvp, new float4(VertexBuffer[meshInstance.Mesh.FirstVertex + v], 1f));
        }
    }
}
