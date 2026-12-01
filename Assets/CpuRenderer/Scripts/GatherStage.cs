using System;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

public struct MeshInstance
{
    public MeshEntry Mesh;
    public float4x4 ModelViewProjection;
    public float3 LocalCameraPosition;
    public int FirstClipVertex;
}

public class GatherStage : IDisposable
{
    private static readonly ProfilerMarker marker = new ProfilerMarker("CpuRenderer.Gather");
    private NativeList<MeshInstance> meshInstances;
    private readonly Camera camera;
    private readonly float aspectRatio;

    public GatherStage(Camera camera, float aspectRatio)
    {
        meshInstances = new NativeList<MeshInstance>(Allocator.Persistent);
        this.camera = camera;
        this.aspectRatio = aspectRatio;
    }

    public NativeArray<MeshInstance> Run(MeshLibrary meshLibrary)
    {
        using (marker.Auto())
        {
            Matrix4x4 viewProjection = ComputeViewProjection();
            GatherInstances(viewProjection, meshLibrary);
            return meshInstances.AsArray();
        }
    }

    public void Dispose()
    {
        if (meshInstances.IsCreated)
        {
            meshInstances.Dispose();
        }
    }

    private Matrix4x4 ComputeViewProjection()
    {
        //Unity uses forward = Z, but Matrix4x4.Perspective expects forward = -Z, so we need to flip the Z axis in the view matrix.
        Matrix4x4 view = Matrix4x4.Scale(new Vector3(1, 1, -1)) * Matrix4x4.TRS(camera.transform.position, camera.transform.rotation, Vector3.one).inverse;
        Matrix4x4 perspective = Matrix4x4.Perspective(camera.fieldOfView, aspectRatio, camera.nearClipPlane, 1000f);
        Matrix4x4 viewProjection = perspective * view;
        return viewProjection;
    }

    private void GatherInstances(Matrix4x4 viewProjection, MeshLibrary meshLibrary)
    {
        meshInstances.Clear();
        int clipVertexCount = 0;

        MeshRenderer[] renderers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.InstanceID);
        for (int i = 0; i < renderers.Length; ++i)
        {
            MeshRenderer renderer = renderers[i];
            if (!renderer.enabled) continue;
            Bounds bounds = renderer.bounds;
            if (Geometry.IsBoxOffScreen(viewProjection, bounds.center, bounds.extents, camera.nearClipPlane))
            {
                continue;
            }
            MeshInstance meshInstance = default;
            meshInstance.Mesh = meshLibrary.GetOrAdd(GetMesh(renderer));
            meshInstance.ModelViewProjection = viewProjection * renderer.transform.localToWorldMatrix;
            meshInstance.LocalCameraPosition = math.mul(math.inverse(renderer.transform.localToWorldMatrix), new float4(camera.transform.position, 1f)).xyz;
            meshInstance.FirstClipVertex = clipVertexCount;
            meshInstances.Add(meshInstance);

            clipVertexCount += meshInstance.Mesh.VertexCount;
        }
    }

    private static Mesh GetMesh(MeshRenderer renderer)
    {
        renderer.TryGetComponent(out MeshFilter filter);
        Debug.Assert(filter != null && filter.sharedMesh != null, $"{renderer.name} has a MeshRenderer but no mesh.", renderer);
        Debug.Assert(filter.sharedMesh.isReadable, $"{filter.sharedMesh.name} needs Read/Write enabled.", renderer);
        Debug.Assert(!renderer.isPartOfStaticBatch, $"{renderer.name} was static-batched. Turn off Static Batching in Player Settings.", renderer);
        return filter.sharedMesh;
    }
}
