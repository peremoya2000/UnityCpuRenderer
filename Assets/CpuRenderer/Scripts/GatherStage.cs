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
        Vector3 cameraPosition = camera.transform.position;
        float nearClipPlane = camera.nearClipPlane;

        MeshRenderer[] renderers = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.InstanceID);
        for (int i = 0; i < renderers.Length; ++i)
        {
            MeshRenderer renderer = renderers[i];
            if (!renderer.enabled) continue;
            Bounds bounds = renderer.bounds;
            if (Geometry.IsBoxOffScreen(viewProjection, bounds.center, bounds.extents, nearClipPlane))
            {
                continue;
            }
            MeshInstance meshInstance;
            meshInstance.Mesh = meshLibrary.GetOrAdd(GetMesh(renderer));
            Matrix4x4 localToWorldMatrix = renderer.transform.localToWorldMatrix;
            meshInstance.ModelViewProjection = viewProjection * localToWorldMatrix;
            meshInstance.LocalCameraPosition = math.mul(math.inverse(localToWorldMatrix), new float4(cameraPosition, 1f)).xyz;
            meshInstance.FirstClipVertex = clipVertexCount;
            meshInstances.Add(meshInstance);

            clipVertexCount += meshInstance.Mesh.VertexCount;
        }
    }

    private static Mesh GetMesh(MeshRenderer renderer)
    {
        renderer.TryGetComponent(out MeshFilter filter);
        Debug.Assert(filter != null && filter.sharedMesh != null, "MeshRenderer has no mesh.", renderer);
        Debug.Assert(!renderer.isPartOfStaticBatch, "Found a static-batched mesh. Turn off Static Batching in Player Settings.", renderer);
        return filter.sharedMesh;
    }
}
