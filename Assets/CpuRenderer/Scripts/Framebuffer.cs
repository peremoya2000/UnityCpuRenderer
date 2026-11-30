using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

public struct Framebuffer
{
    [NativeDisableParallelForRestriction]
    public NativeArray<Color32> Color;
    [NativeDisableParallelForRestriction]
    public NativeArray<float> InvDepth;
    public int BufferWidth;
    public int2 RenderSize;
}
