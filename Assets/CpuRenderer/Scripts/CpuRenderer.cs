using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using static Rasterizer;

public class CpuRenderer : MonoBehaviour
{
    private const int CACHE_LINE_PADDING = 16;

    private static readonly ProfilerMarker rasterMarker = new ProfilerMarker("CpuRenderer.Raster");
    private static readonly ProfilerMarker applyMarker = new ProfilerMarker("CpuRenderer.Apply");

    public Vector2 RenderResolution = new Vector2(640, 360);
    public RawImage RawImage;
    public Camera Camera;

    private Vector2Int paddedResolution;
    private int2 tileCount;
    private Texture2D colorBuffer;
    private NativeArray<float> depthBuffer;
    private Vector2Int lastScreenSize;
    private FrameTimeStatistics frameTimeStatistics;
    private StageTimings stageTimings;
    private MeshLibrary meshLibrary;
    private GatherStage gatherStage;
    private WorldToClipStage worldToClipStage;
    private CullClipStage cullClipStage;
    private SetupTrianglesStage setupStage;
    private BinTrianglesStage binningStage;

    public int GetIntegerScaling()
    {
        int xRenderScale = Screen.width / (int)RenderResolution.x;
        int yRenderScale = Screen.height / (int)RenderResolution.y;
        return Mathf.Max(1, Mathf.Min(xRenderScale, yRenderScale));
    }

    public void UpdateRenderRectScale()
    {
        int scale = GetIntegerScaling();

        RawImage.rectTransform.sizeDelta = new Vector2(RenderResolution.x * scale, RenderResolution.y * scale);
        RawImage.rectTransform.anchoredPosition = new Vector2((Screen.width - (int)RenderResolution.x * scale) / 2, (Screen.height - (int)RenderResolution.y * scale) / 2);
        lastScreenSize = new Vector2Int(Screen.width, Screen.height);
    }

    private void Start()
    {
        paddedResolution.x = (int)(Mathf.Ceil(RenderResolution.x / TILE_SIZE) * TILE_SIZE + CACHE_LINE_PADDING);
        paddedResolution.y = (int)(Mathf.Ceil(RenderResolution.y / TILE_SIZE) * TILE_SIZE);
        Rasterizer.AssertEdgeValuesFitInt32(new int2((int)RenderResolution.x, (int)RenderResolution.y));

        colorBuffer = new Texture2D(paddedResolution.x, paddedResolution.y, TextureFormat.RGBA32, false, false);
        colorBuffer.filterMode = FilterMode.Point;
        colorBuffer.wrapMode = TextureWrapMode.Clamp;
        Debug.Assert(RawImage != null, "RawImage is not assigned.", this);
        RawImage.uvRect = new Rect(0, 0, RenderResolution.x / paddedResolution.x, RenderResolution.y / paddedResolution.y);
        RawImage.texture = colorBuffer;
        RawImage.rectTransform.anchorMin = Vector2.zero;
        RawImage.rectTransform.anchorMax = Vector2.zero;
        RawImage.rectTransform.pivot = Vector2.zero;

        int2 renderSize = new int2((int)RenderResolution.x, (int)RenderResolution.y);
        tileCount = (renderSize + TILE_SIZE - 1) / TILE_SIZE;
        UpdateRenderRectScale();

        Debug.Assert(Camera != null, "Camera is not assigned.", this);
        Camera.enabled = false;
        meshLibrary = new MeshLibrary();
        gatherStage = new GatherStage(Camera, RenderResolution.x / RenderResolution.y);
        worldToClipStage = new WorldToClipStage();
        cullClipStage = new CullClipStage();
        setupStage = new SetupTrianglesStage(renderSize);
        binningStage = new BinTrianglesStage(tileCount);
        depthBuffer = new NativeArray<float>(paddedResolution.x * paddedResolution.y, Allocator.Persistent);

        frameTimeStatistics = new FrameTimeStatistics();
        stageTimings = new StageTimings();

#if UNITY_EDITOR
        GeometryTests.Run();
#endif
    }

    void LateUpdate()
    {
        if (lastScreenSize.x != Screen.width || lastScreenSize.y != Screen.height)
        {
            UpdateRenderRectScale();
        }

        if (Keyboard.current.f12Key.wasPressedThisFrame)
        {
            ScreenCapture.CaptureScreenshot($"Screenshot_{Screen.width}x{Screen.height}_{DateTime.Now.ToString("dd_HH-mm-ss")}.png");
        }

        frameTimeStatistics.StartMeasuringFrame();
        NativeArray<Color32> pixels = colorBuffer.GetRawTextureData<Color32>();

        Framebuffer framebuffer = new Framebuffer
        {
            Color = pixels,
            InvDepth = depthBuffer,
            BufferWidth = paddedResolution.x,
            RenderSize = new int2((int)RenderResolution.x, (int)RenderResolution.y),
        };

        NativeArray<MeshInstance> meshInstances = gatherStage.Run(meshLibrary);

        NativeArray<float4> clipVertices = worldToClipStage.Run(meshInstances, meshLibrary);

        NativeArray<Geometry.ClippedTriangle> clippedTriangles = cullClipStage.Run(meshInstances, meshLibrary, clipVertices, Camera.nearClipPlane);

        NativeArray<TriangleSetup> triangleSetups = setupStage.Run(clippedTriangles);

        Bins bins = binningStage.Run(triangleSetups);

        using (rasterMarker.Auto())
        {
            new RasterJob
            {
                Setups = triangleSetups,
                ClearColor = new Color32(32, 32, 32, 255),
                TileCount = tileCount,
                Bins = bins,
                Framebuffer = framebuffer,
            }.Schedule(tileCount.x * tileCount.y, 1).Complete();
        }

        if (Keyboard.current.hKey.isPressed)
        {
            BinningDebug.DrawHeatmap(framebuffer, tileCount, bins);
        }
        if (Keyboard.current.bKey.wasPressedThisFrame)
        {
            BinningDebug.LogReport(triangleSetups, tileCount, bins);
        }

        if (Keyboard.current.ctrlKey.isPressed)
        {
            for (int i = 0; i < pixels.Length; ++i)
            {
                byte grey = (byte)(math.saturate(depthBuffer[i] * 3f) * 255);
                pixels[i] = new Color32(grey, grey, grey, 255);
            }
        }

        using (applyMarker.Auto())
        {
            colorBuffer.Apply(false, false);
        }

        frameTimeStatistics.FinishMeasuringFrame();
        if (Time.realtimeSinceStartup % 1f < Time.deltaTime)
        {
            Debug.Log(frameTimeStatistics.GetDetailedStats());
            Debug.Log(stageTimings.GetStats());
        }
    }

    private void OnDestroy()
    {
        if (colorBuffer != null)
        {
            Destroy(colorBuffer);
            colorBuffer = null;
        }
        if (depthBuffer.IsCreated)
        {
            depthBuffer.Dispose();
        }
        meshLibrary?.Dispose();
        gatherStage?.Dispose();
        worldToClipStage?.Dispose();
        cullClipStage?.Dispose();
        setupStage?.Dispose();
        binningStage?.Dispose();
        stageTimings?.Dispose();
    }

    private void OnValidate()
    {
        RenderResolution.x = Mathf.Round(RenderResolution.x);
        RenderResolution.y = Mathf.Round(RenderResolution.y);
    }
}
