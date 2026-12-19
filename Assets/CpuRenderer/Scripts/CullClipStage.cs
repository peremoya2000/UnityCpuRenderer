using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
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

    public bool TryGetVisibleTriangle(MeshInstance instance, int triangle, out float4 c0, out float4 c1, out float4 c2)
    {
        int i0 = IndexBuffer[triangle * 3 + 0];
        int i1 = IndexBuffer[triangle * 3 + 1];
        int i2 = IndexBuffer[triangle * 3 + 2];

        if (math.dot(FaceNormals[triangle], VertexBuffer[instance.Mesh.FirstVertex + i0] - instance.LocalCameraPosition) > 0f)
        {
            c0 = c1 = c2 = default;
            return false;
        }

        c0 = ClipVertices[instance.FirstClipVertex + i0];
        c1 = ClipVertices[instance.FirstClipVertex + i1];
        c2 = ClipVertices[instance.FirstClipVertex + i2];
        return !Geometry.IsOffScreen(c0, c1, c2);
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
            if (!Input.TryGetVisibleTriangle(instance, t, out float4 v0, out float4 v1, out float4 v2)) continue;

            if (Geometry.NeedsClipping(v0, v1, v2, Input.Near, Rasterizer.GUARD_BAND_SCALE))
            {
                FixedList512Bytes<float4> polygon = Geometry.ClipTriangle(v0, v1, v2, Input.Near, Rasterizer.GUARD_BAND_SCALE);
                count += math.max(polygon.Length - 2, 0);
            }
            else
            {
                count++;
            }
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
            if (!Input.TryGetVisibleTriangle(instance, t, out float4 v0, out float4 v1, out float4 v2)) continue;
            Color32 color = Geometry.HashedColor(1 + t);

            if (Geometry.NeedsClipping(v0, v1, v2, Input.Near, Rasterizer.GUARD_BAND_SCALE))
            {
                FixedList512Bytes<float4> polygon = Geometry.ClipTriangle(v0, v1, v2, Input.Near, Rasterizer.GUARD_BAND_SCALE);
                for (int j = 0; j < polygon.Length - 2; ++j)
                {
                    AddClippedTriangle(ref outputIndex, polygon[0], polygon[j + 1], polygon[j + 2], color);
                }
            }
            else
            {
                AddClippedTriangle(ref outputIndex, v0, v1, v2, color);
            }
        }
    }

    private void AddClippedTriangle(ref int outputIndex, float4 v0, float4 v1, float4 v2, Color32 color)
    {
        ClippedTriangles[outputIndex] = new ClippedTriangle
        {
            V0 = v0,
            V1 = v1,
            V2 = v2,
            Color = color
        };
        outputIndex++;
    }
}
