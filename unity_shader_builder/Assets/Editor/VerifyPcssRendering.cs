using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Run with the Unity editor in batch mode on D3D11 after building the shader bundle:
// -executeMethod VerifyPcssRendering.Run
public static class VerifyPcssRendering
{
    private const int Size = 256;
    private const int Width = 513;
    private const int Height = 129;

    public static void Run()
    {
        string path = Path.Combine(Application.dataPath, "../../assets/bundles/tsdynamicfov_shaders.bundle");
        var bundle = AssetBundle.LoadFromFile(Path.GetFullPath(path));
        var effect = new Material(bundle.LoadAllAssets<Shader>()[0]);
        var cube = new CubemapArray(Size, 1, TextureFormat.RGBAFloat, false, true) { filterMode = FilterMode.Point };
        var target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var pixels = new Texture2D(Width, Height, TextureFormat.RGBA32, false, true);
        var camera = new GameObject("FoV test camera").AddComponent<Camera>();
        var receiver = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var command = new CommandBuffer();
        try
        {
            camera.enabled = false;
            camera.orthographic = true;
            camera.renderingPath = RenderingPath.Forward;
            camera.depthTextureMode = DepthTextureMode.Depth;
            camera.targetTexture = target;
            camera.cullingMask = 1 << 30;
            receiver.layer = 30;
            effect.EnableKeyword("FOV_PCSS");
            effect.SetInt("_FoVSourceCount", 1);
            effect.SetTexture("_FoVCubeArray", cube);
            effect.SetFloat("_FoVCubeSize", Size);
            effect.SetFloat("_FoVPcssSourceRadius", 0.50f);
            effect.SetFloat("_FoVDepthBias", 0.30f);
            effect.SetFloat("_FoVSlopeBias", 0.015f);
            effect.SetFloat("_FoVShadowDarkness", 1);
            effect.SetFloat("_FoVEnabledWeight", 1);
            effect.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0, 1, 0, 1) });

            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, command);
            foreach (var halfResolution in new[] { false, true })
            {
                ConfigureCommand(command, effect, halfResolution);
                CheckMotionAndPenumbra(halfResolution);
            }

            void CheckMotionAndPenumbra(bool halfResolution)
            {
                // A blocker at five tiles hides the entire receiver. Even a receiver plane
                // almost passing through the moving eye must never open a hole in it.
                var depths = new Color[Size * Size];
                for (int i = 0; i < depths.Length; ++i) depths[i].r = 25f;
                for (int face = 0; face < 6; ++face) cube.SetPixels(depths, (CubemapFace)face, 0);
                cube.Apply(false);
                receiver.transform.position = new Vector3(0, 0, 26);
                receiver.transform.localScale = new Vector3(0.01f, 4, 16);
                camera.transform.SetPositionAndRotation(new Vector3(-5, 0, 26), Quaternion.LookRotation(Vector3.right));
                camera.orthographicSize = 1;
                for (int frame = 0; frame < 18; ++frame)
                {
                    effect.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4((frame - 8.5f) * 0.003f, 0, 0, 60) });
                    foreach (var value in Render(camera, effect, pixels))
                        if (value.r > 2) throw new InvalidOperationException("Light leak behind a solid blocker in frame " + frame);
                }

                // At the same angular scale a single blocker edge must broaden with separation.
                for (int y = 0; y < Size; ++y)
                    for (int x = Size / 2; x < Size; ++x)
                        depths[y * Size + x].r = 10801f;
                cube.SetPixels(depths, CubemapFace.PositiveZ, 0);
                cube.Apply(false);
                effect.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(0, 0, 0, 60) });
                receiver.transform.localScale = new Vector3(25, 10, 0.01f);
                int contact = EdgeWidth(5.42f);
                int distant = EdgeWidth(30f);
                if (contact < 1 || distant <= 1.5f * contact)
                    throw new InvalidOperationException($"Unexpected contact/distant widths {contact}/{distant}");
                Debug.Log($"PCSS GPU checks passed at {(halfResolution ? "half" : "full")} resolution, 18 closed frames, edge widths {contact}/{distant} px.");

                int EdgeWidth(float z)
                {
                    receiver.transform.position = new Vector3(0, 0, z);
                    camera.transform.SetPositionAndRotation(new Vector3(0, 0, z - 2), Quaternion.identity);
                    camera.orthographicSize = 0.03f * z;
                    var row = Render(camera, effect, pixels);
                    int start = Height / 2 * Width, soft = 0;
                    if (row[start].r > 2 || row[start + Width - 1].r < 253)
                        throw new InvalidOperationException("Missing shadow or lit plateau");
                    for (int x = 1; x < Width; ++x)
                    {
                        int current = row[start + x].r;
                        if (current + 2 < row[start + x - 1].r) throw new InvalidOperationException("Split shadow edge");
                        if (current > 13 && current < 242) ++soft;
                    }
                    return soft;
                }
            }
        }
        finally
        {
            camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, command);
            command.Dispose();
            Object.DestroyImmediate(camera.gameObject);
            Object.DestroyImmediate(receiver);
            Object.DestroyImmediate(effect);
            Object.DestroyImmediate(cube);
            Object.DestroyImmediate(pixels);
            Object.DestroyImmediate(target);
            bundle.Unload(true);
        }
    }

    private static void ConfigureCommand(CommandBuffer command, Material effect, bool halfResolution)
    {
        int color = Shader.PropertyToID("_FoVTestColor");
        command.Clear();
        command.GetTemporaryRT(color, Width, Height, 0, FilterMode.Point, RenderTextureFormat.ARGB32);
        command.Blit(Texture2D.whiteTexture, color);
        if (halfResolution)
        {
            int width = (Width + 1) / 2;
            int height = (Height + 1) / 2;
            int mask = Shader.PropertyToID("_FoVMask");
            effect.SetVector("_FoVMaskSize", new Vector4(width, height, 1f / width, 1f / height));
            command.GetTemporaryRT(mask, width, height, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            command.Blit(color, mask, effect, 1);
            command.Blit(color, BuiltinRenderTextureType.CameraTarget, effect, 2);
            command.ReleaseTemporaryRT(mask);
        }
        else
        {
            command.Blit(color, BuiltinRenderTextureType.CameraTarget, effect, 0);
        }
        command.ReleaseTemporaryRT(color);
    }

    private static Color32[] Render(Camera camera, Material effect, Texture2D pixels)
    {
        effect.SetMatrix("_FoVInvProj", camera.projectionMatrix.inverse);
        effect.SetMatrix("_FoVCamToWorld", camera.cameraToWorldMatrix);
        camera.Render();
        var previous = RenderTexture.active;
        RenderTexture.active = camera.targetTexture;
        pixels.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
        RenderTexture.active = previous;
        return pixels.GetPixels32();
    }
}
