using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using static Geometry;

public class CullClipStage : IDisposable
{
    private const int BATCH_SIZE = 1;
    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.CullClip");
    private NativeList<ClippedTriangle> clippedTriangles;
    private NativeList<int> clippedStarts, clippedCounts;

    public CullClipStage()
    {
        clippedTriangles = new NativeList<ClippedTriangle>(Allocator.Persistent);
        clippedStarts = new NativeList<int>(Allocator.Persistent);
        clippedCounts = new NativeList<int>(Allocator.Persistent);
    }

    public NativeArray<ClippedTriangle> Run(NativeArray<MeshInstance> instances, MeshLibrary meshLibrary, NativeArray<float4> clipVertices, float near)
    {
        using (marker.Auto())
        {
            clippedStarts.Resize(instances.Length, NativeArrayOptions.UninitializedMemory);
            clippedCounts.Resize(instances.Length, NativeArrayOptions.UninitializedMemory);

            CullClipInput input = new CullClipInput
            {
                Instances = instances,
                VertexBuffer = meshLibrary.VertexBuffer.AsArray(),
                IndexBuffer = meshLibrary.IndexBuffer.AsArray(),
                FaceNormals = meshLibrary.FaceNormals.AsArray(),
                ClipVertices = clipVertices,
                Near = near
            };
            new CullClipCountJob
            {
                Input = input,
                ClippedCounts = clippedCounts.AsArray()
            }.Schedule(instances.Length, BATCH_SIZE).Complete();

            int totalClippedTriangles = 0;
            for (int i = 0; i < instances.Length; ++i)
            {
                clippedStarts[i] = totalClippedTriangles;
                totalClippedTriangles += clippedCounts[i];
            }
            clippedTriangles.Resize(totalClippedTriangles, NativeArrayOptions.UninitializedMemory);

            new CullClipScatterJob
            {
                Input = input,
                ClippedStarts = clippedStarts.AsArray(),
                ClippedTriangles = clippedTriangles.AsArray()
            }.Schedule(instances.Length, BATCH_SIZE).Complete();

            return clippedTriangles.AsArray();
        }
    }

    public void Dispose()
    {
        if (clippedTriangles.IsCreated)
        {
            clippedTriangles.Dispose();
        }
        if (clippedStarts.IsCreated)
        {
            clippedStarts.Dispose();
        }
        if (clippedCounts.IsCreated)
        {
            clippedCounts.Dispose();
        }
    }
}

public struct CullClipInput
{
    [ReadOnly] public NativeArray<MeshInstance> Instances;
    [ReadOnly] public NativeArray<float3> VertexBuffer;
    [ReadOnly] public NativeArray<int> IndexBuffer;
    [ReadOnly] public NativeArray<float3> FaceNormals;
    [ReadOnly] public NativeArray<float4> ClipVertices;
    public float Near;

    public FixedList512Bytes<float4> CullAndClip(MeshInstance instance, int triangle)
    {
        int i0 = IndexBuffer[triangle * 3 + 0];
        int i1 = IndexBuffer[triangle * 3 + 1];
        int i2 = IndexBuffer[triangle * 3 + 2];

        if (math.dot(FaceNormals[triangle], VertexBuffer[instance.Mesh.FirstVertex + i0] - instance.LocalCameraPosition) > 0f) return default;

        return Geometry.ClipTriangle(ClipVertices[instance.FirstClipVertex + i0], ClipVertices[instance.FirstClipVertex + i1], ClipVertices[instance.FirstClipVertex + i2], Near, Rasterizer.GUARD_BAND_SCALE);
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct CullClipCountJob : IJobParallelFor
{
    public CullClipInput Input;
    [WriteOnly] public NativeArray<int> ClippedCounts;

    public void Execute(int instanceIndex)
    {
        MeshInstance instance = Input.Instances[instanceIndex];
        int count = 0;
        for (int t = instance.Mesh.FirstTriangle; t < instance.Mesh.FirstTriangle + instance.Mesh.TriangleCount; ++t)
        {
            FixedList512Bytes<float4> polygon = Input.CullAndClip(instance, t);
            count += math.max(polygon.Length - 2, 0);
        }
        ClippedCounts[instanceIndex] = count;
    }
}

[BurstCompile(CompileSynchronously = true)]
public struct CullClipScatterJob : IJobParallelFor
{
    public CullClipInput Input;
    [ReadOnly] public NativeArray<int> ClippedStarts;
    [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<ClippedTriangle> ClippedTriangles;

    public void Execute(int instanceIndex)
    {
        MeshInstance instance = Input.Instances[instanceIndex];
        int outputIndex = ClippedStarts[instanceIndex];
        for (int t = instance.Mesh.FirstTriangle; t < instance.Mesh.FirstTriangle + instance.Mesh.TriangleCount; ++t)
        {
            FixedList512Bytes<float4> polygon = Input.CullAndClip(instance, t);
            for (int j = 0; j < polygon.Length - 2; ++j)
            {
                ClippedTriangles[outputIndex++] = new ClippedTriangle
                {
                    V0 = polygon[0],
                    V1 = polygon[j + 1],
                    V2 = polygon[j + 2],
                    Color = HashedColor(1 + t)
                };
            }
        }
    }
}
