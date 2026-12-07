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
    private const int RoofSize = 1024;
    private const int Width = 513;
    private const int Height = 129;

    public static void Run()
    {
        string path = Path.Combine(Application.dataPath, "../../assets/bundles/tsdynamicfov_shaders.bundle");
        var bundle = AssetBundle.LoadFromFile(Path.GetFullPath(path));
        var effect = new Material(bundle.LoadAllAssets<Shader>()[0]);
        var cube = new CubemapArray(Size, 1, TextureFormat.RGBAFloat, false, true) { filterMode = FilterMode.Point };
        var roofCube = new CubemapArray(RoofSize, 1, TextureFormat.RFloat, false, true) { filterMode = FilterMode.Point };
        var scratch1024 = new Cubemap(RoofSize, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        var lowScratch = new RenderTexture(Size, Size, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
        {
            dimension = TextureDimension.Cube,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        lowScratch.Create();
        var lowArrayDesc = new RenderTextureDescriptor(Size, Size, RenderTextureFormat.RFloat, 0)
        {
            dimension = TextureDimension.CubeArray,
            volumeDepth = 6,
            msaaSamples = 1,
            sRGB = false,
            useMipMap = false,
            autoGenerateMips = false
        };
        var lowCubeArray = new RenderTexture(lowArrayDesc) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        lowCubeArray.Create();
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
            effect.SetFloat("_FoVEnabledWeight", 1);
            effect.SetVector("_FoVShadowStyle", new Vector4(1, 0, 0, 0));
            effect.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0, 1, 0, 1) });

            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, command);
            foreach (var halfResolution in new[] { false, true })
            {
                ConfigureCommand(command, effect, halfResolution);
                effect.SetTexture("_FoVLowCubeArray", lowCubeArray);
                effect.SetFloat("_FoVLowSize", 0f);
                CheckMotionAndPenumbra(halfResolution);
                CheckTemporal(camera, effect, pixels, receiver, command, halfResolution);
                CheckGrazingRoof(camera, effect, pixels, receiver, command, roofCube, scratch1024, lowScratch, lowCubeArray, halfResolution);
                CheckFloorRelief(camera, effect, pixels, receiver, command, roofCube, scratch1024, lowScratch, lowCubeArray, halfResolution);
                effect.SetTexture("_FoVCubeArray", cube);
                effect.SetFloat("_FoVCubeSize", Size);
                effect.SetFloat("_FoVLowSize", 0f);
            }

            CheckCoarseAccelerationAndBenchmark(effect.shader);
            CheckPass8AndSeamAndDistantBlockerAndCubeArrayCmd(effect.shader);
            CheckNativeShadowPipeline(effect.shader);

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

                effect.SetVector("_FoVShadowStyle", new Vector4(0.5f, 0.5f, 1f, 0f));
                var colored = Render(camera, effect, pixels)[Width * Height / 2];
                if (colored.r == 0 || colored.r >= colored.g || colored.g >= colored.b || colored.b >= 250)
                    throw new InvalidOperationException("Custom preset failed to produce a partially lit, cool shadow.");
                effect.SetVector("_FoVShadowStyle", Vector4.zero);
                if (Render(camera, effect, pixels)[Width * Height / 2].r < 253)
                    throw new InvalidOperationException("Neutral preset still darkens the scene.");
                effect.SetVector("_FoVShadowStyle", new Vector4(1, 0, 0, 0));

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

                // Verify that distant penumbra width stays consistent between 256 and 1024 cubemaps.
                var hiDepths = new Color[RoofSize * RoofSize];
                for (int i = 0; i < hiDepths.Length; ++i) hiDepths[i].r = 25f;
                for (int face = 0; face < 6; ++face) roofCube.SetPixels(hiDepths, (CubemapFace)face, 0);
                for (int y = 0; y < RoofSize; ++y)
                    for (int x = RoofSize / 2; x < RoofSize; ++x)
                        hiDepths[y * RoofSize + x].r = 10801f;
                roofCube.SetPixels(hiDepths, CubemapFace.PositiveZ, 0);
                roofCube.Apply(false);
                BuildLowCubeArray(effect, roofCube, scratch1024, lowScratch, lowCubeArray, RoofSize, Size, 10800.5f);
                effect.SetTexture("_FoVCubeArray", roofCube);
                effect.SetFloat("_FoVCubeSize", RoofSize);
                effect.SetFloat("_FoVLowSize", Size);
                int distant1024 = EdgeWidth(30f);
                effect.SetTexture("_FoVCubeArray", cube);
                effect.SetFloat("_FoVCubeSize", Size);
                effect.SetFloat("_FoVLowSize", 0f);
                if (Math.Abs(distant1024 - distant) > Math.Max(12, distant / 3))
                    throw new InvalidOperationException($"Penumbra width drifted across resolutions: 256={distant}px vs 1024={distant1024}px");

                Debug.Log($"PCSS GPU checks passed at {(halfResolution ? "half" : "full")} resolution, 18 closed frames, edge widths {contact}/{distant} px (1024={distant1024} px).");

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
            Object.DestroyImmediate(roofCube);
            Object.DestroyImmediate(scratch1024);
            lowScratch.Release();
            Object.DestroyImmediate(lowScratch);
            lowCubeArray.Release();
            Object.DestroyImmediate(lowCubeArray);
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

    private static void CheckGrazingRoof(Camera camera, Material effect, Texture2D pixels, GameObject receiver,
        CommandBuffer command, CubemapArray cube, Cubemap scratch1024, RenderTexture lowScratch, RenderTexture lowCubeArray, bool halfResolution)
    {
        // The same inclined surface is present in the camera depth buffer and
        // the cubemap. A near-tangential ray may reach a different part of it first.
        var normal = new Vector3(0, 0.78f, -0.626f).normalized;
        receiver.transform.SetPositionAndRotation(-normal * 0.005f, Quaternion.FromToRotation(Vector3.up, normal));
        receiver.transform.localScale = new Vector3(160, 0.01f, 160);
        camera.transform.SetPositionAndRotation(new Vector3(0, 40, 28), Quaternion.Euler(90, 0, 0));
        camera.orthographicSize = 2;
        effect.SetFloat("_FoVDepthBias", 0.15f);
        ConfigureCommand(command, effect, halfResolution);
        effect.SetTexture("_FoVCubeArray", cube);
        effect.SetTexture("_FoVLowCubeArray", lowCubeArray);
        effect.SetFloat("_FoVCubeSize", RoofSize);
        effect.SetFloat("_FoVLowSize", Size);

        var clear = new Color[RoofSize * RoofSize];
        for (int idx = 0; idx < clear.Length; ++idx)
            clear[idx].r = 10801f;
        for (int face = 0; face < 6; ++face)
            cube.SetPixels(clear, (CubemapFace)face, 0);

        var faceDepths = new Color[RoofSize * RoofSize];
        int darkest = 255;
        for (int frame = 0; frame < 16; ++frame)
        {
            bool withWall = frame >= 8;
            int motionStep = frame % 8;
            float z = motionStep * 0.11f;
            var eye = new Vector3(motionStep * 0.027f, -normal.z / normal.y * z, z) + normal * (0.075f + motionStep * 0.024f);
            for (int y = 0; y < RoofSize; ++y)
            for (int x = 0; x < RoofSize; ++x)
            {
                var ray = new Vector3(2f * (x + 0.5f) / RoofSize - 1f, 1f - 2f * (y + 0.5f) / RoofSize, 1f);
                float alongRay = -Vector3.Dot(normal, eye) / Vector3.Dot(normal, ray);
                float squared = alongRay > 0f && alongRay <= 60f ? alongRay * alongRay * ray.sqrMagnitude : 10801f;

                float wallZ = 12f - eye.z;
                Vector3 hit = eye + wallZ * ray;
                if (withWall && Mathf.Abs(hit.x) < 1.55f && hit.y > 5f && hit.y < 15f)
                    squared = Mathf.Min(squared, wallZ * wallZ * ray.sqrMagnitude);
                faceDepths[y * RoofSize + x].r = squared;
            }
            cube.SetPixels(faceDepths, CubemapFace.PositiveZ, 0);
            cube.Apply(false);
            BuildLowCubeArray(effect, cube, scratch1024, lowScratch, lowCubeArray, RoofSize, Size, 10800.5f);
            effect.SetTexture("_FoVCubeArray", cube);
            effect.SetTexture("_FoVLowCubeArray", lowCubeArray);
            effect.SetFloat("_FoVCubeSize", RoofSize);
            effect.SetFloat("_FoVLowSize", Size);
            effect.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(eye.x, eye.y, eye.z, 60) });
            var result = Render(camera, effect, pixels);
            if (withWall)
            {
                int middle = Height / 2 * Width;
                int center = middle + Width / 2;
                int brightestShadow = 0;
                for (int y = -12; y <= 12; ++y)
                for (int x = -12; x <= 12; ++x)
                    brightestShadow = Math.Max(brightestShadow, result[center + y * Width + x].r);
                if (brightestShadow > 4 || result[middle + 4].r < 250)
                    throw new InvalidOperationException($"Roof shadow check failed at step {motionStep}: shadow maximum {brightestShadow}, open {result[middle + 4].r}.");
            }
            else
            {
                foreach (var sample in result)
                    darkest = Math.Min(darkest, sample.r);
            }
        }

        if (darkest < 248)
            throw new InvalidOperationException($"Roof generated spurious self-shadow, darkest value {darkest}/255");
        Debug.Log($"PCSS grazing roof GPU check {(halfResolution ? "half" : "full")}: minimum brightness {darkest}/255 and sheltered patch stable over 8 frames.");
        effect.SetFloat("_FoVDepthBias", 0.30f);
        receiver.transform.rotation = Quaternion.identity;
    }

    private static void CheckFloorRelief(Camera camera, Material effect, Texture2D pixels, GameObject receiver,
        CommandBuffer command, CubemapArray cube, Cubemap scratch1024, RenderTexture lowScratch, RenderTexture lowCubeArray, bool halfResolution)
    {
        // The visible tile has small triangular facets. The occluder capture
        // uses its nearly flat proxy plus a low fence between the eye and tile.
        const int side = 33;
        var points = new Vector3[side * side];
        var triangles = new System.Collections.Generic.List<int>();
        for (int z = 0; z < side; ++z)
        for (int x = 0; x < side; ++x)
        {
            int i = z * side + x;
            float height = x % 2 == 1 && z % 2 == 1 ? -0.027f : 0.021f;
            points[i] = new Vector3((x - 16) * 0.16f, height, 11f + (z - 16) * 0.16f);
            if (x < side - 1 && z < side - 1)
                triangles.AddRange(new[] { i, i + side, i + 1, i + 1, i + side, i + side + 1 });
        }
        var filter = receiver.GetComponent<MeshFilter>();
        var original = filter.sharedMesh;
        var floor = new Mesh { vertices = points, triangles = triangles.ToArray() };
        floor.RecalculateNormals();
        filter.sharedMesh = floor;
        receiver.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        receiver.transform.localScale = Vector3.one;
        camera.transform.SetPositionAndRotation(new Vector3(0, 8, 11), Quaternion.Euler(90, 0, 0));
        camera.orthographicSize = 0.6f;
        effect.SetTexture("_FoVCubeArray", cube);
        effect.SetTexture("_FoVLowCubeArray", lowCubeArray);
        effect.SetFloat("_FoVCubeSize", RoofSize);
        effect.SetFloat("_FoVLowSize", Size);
        ConfigureCommand(command, effect, halfResolution);
        try
        {
            var clear = new Color[RoofSize * RoofSize];
            for (int idx = 0; idx < clear.Length; ++idx)
                clear[idx].r = 10801f;
            for (int face = 0; face < 6; ++face)
                cube.SetPixels(clear, (CubemapFace)face, 0);

            var depth = new Color[RoofSize * RoofSize];
            foreach (bool fenced in new[] { false, true })
            {
                var eye = new Vector3(0.02f, 0.42f, 0);
                for (int y = 0; y < RoofSize; ++y)
                for (int x = 0; x < RoofSize; ++x)
                {
                    var dir = new Vector3(2f * (x + 0.5f) / RoofSize - 1f, 1f - 2f * (y + 0.5f) / RoofSize, 1f);
                    float floorZ = (0.035f - eye.y) / dir.y;
                    float hit = floorZ > 0 && floorZ < 60f ? floorZ : 104f;
                    Vector3 fence = eye + 4f * dir;
                    if (fenced && Mathf.Abs(fence.x) < 0.38f && fence.y > 0.095f && fence.y < 0.6f)
                        hit = Mathf.Min(hit, 4f);
                    depth[y * RoofSize + x].r = hit * hit * dir.sqrMagnitude;
                }
                cube.SetPixels(depth, CubemapFace.PositiveZ, 0);
                cube.Apply(false);
                BuildLowCubeArray(effect, cube, scratch1024, lowScratch, lowCubeArray, RoofSize, Size, 10800.5f);
                effect.SetTexture("_FoVCubeArray", cube);
                effect.SetTexture("_FoVLowCubeArray", lowCubeArray);
                effect.SetFloat("_FoVCubeSize", RoofSize);
                effect.SetFloat("_FoVLowSize", Size);
                effect.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(eye.x, eye.y, eye.z, 60) });
                foreach (float radius in new[] { 0.01f, 0.50f })
                foreach (float bias in new[] { 0.02f, 0.30f })
                {
                    effect.SetFloat("_FoVPcssSourceRadius", radius);
                    effect.SetFloat("_FoVDepthBias", bias);
                    var result = Render(camera, effect, pixels);
                    int litMin = 255, shadowMax = 0;
                    for (int y = 6; y < Height - 6; ++y)
                    {
                        int row = y * Width;
                        for (int x = 5; x < 55; ++x)
                            litMin = Math.Min(litMin, result[row + x].r);
                        for (int x = Width / 2 - 12; x <= Width / 2 + 12; ++x)
                        {
                            byte value = result[row + x].r;
                            if (fenced) shadowMax = Math.Max(shadowMax, value);
                            else litMin = Math.Min(litMin, value);
                        }
                    }
                    if (litMin < 245 || (fenced && shadowMax > 8))
                        throw new InvalidOperationException($"PCSS tile relief half={halfResolution}, fence={fenced}, r={radius}, bias={bias}: lit {litMin}, shadow {shadowMax}");
                }
            }
            Debug.Log($"PCSS triangulated floor test passed, half={halfResolution}, with and without a low fence.");
        }
        finally
        {
            filter.sharedMesh = original;
            Object.DestroyImmediate(floor);
            effect.SetFloat("_FoVPcssSourceRadius", 0.50f);
            effect.SetFloat("_FoVDepthBias", 0.30f);
        }
    }

    private static void CheckTemporal(Camera camera, Material effect, Texture2D pixels, GameObject receiver,
        CommandBuffer command, bool halfResolution)
    {
        // The current frame is dimmer while the old frame contains a sharp split
        // in visibility. The retained split should move with the board as the camera pans.
        receiver.transform.position = new Vector3(0, 0, 30);
        camera.transform.SetPositionAndRotation(new Vector3(0, 0, 28), Quaternion.identity);
        camera.orthographicSize = 1;
        var history = new RenderTexture(Width, Height, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        history.Create();
        int color = Shader.PropertyToID("_FoVTestColor");
        int mask = Shader.PropertyToID("_FoVMask");
        int result = Shader.PropertyToID("_FoVHistoryOutput");
        command.Clear();
        command.GetTemporaryRT(color, Width, Height, 0, FilterMode.Point, RenderTextureFormat.ARGB32);
        command.Blit(Texture2D.whiteTexture, color);
        int w = (Width + 1) / 2, h = (Height + 1) / 2;
        effect.SetVector("_FoVMaskSize", halfResolution ? new Vector4(w, h, 1f / w, 1f / h) : Vector4.zero);
        if (halfResolution)
        {
            command.GetTemporaryRT(mask, w, h, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
            command.Blit(color, mask, effect, 1);
        }
        command.SetGlobalTexture("_FoVHistory", history);
        command.GetTemporaryRT(result, Width, Height, 0, FilterMode.Point, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear);
        command.Blit(color, result, effect, 3);
        command.Blit(color, BuiltinRenderTextureType.CameraTarget, effect, 4);
        command.CopyTexture(new RenderTargetIdentifier(result), new RenderTargetIdentifier(history));
        command.ReleaseTemporaryRT(result);
        if (halfResolution)
            command.ReleaseTemporaryRT(mask);
        command.ReleaseTemporaryRT(color);

        int center = Height / 2 * Width + Width / 2;
        int lit = center + Width / 4;
        int dark = center - Width / 4;
        try
        {
            // A same-surface jump from 100% to 48% visibility should be damped.
            effect.SetVector("_FoVHistoryBlend", Vector4.zero);
            var first = Render(camera, effect, pixels);
            if (first[lit].r < 245 || first[dark].r > 10)
                throw new InvalidOperationException("Temporal history did not initialize from the current mask");
            SetPreviousView();
            effect.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0, 1, 0, 0.48f) });
            effect.SetVector("_FoVHistoryBlend", new Vector4(0.80f, 0.65f, 0, 0));
            if (halfResolution) effect.SetVector("_FoVMaskPhase", new Vector4(1, 1, 0, 0));

            // Old screen center looked into the penumbra. After panning right it must
            // reuse a formerly lit pixel well to the right of the original center.
            camera.transform.position += new Vector3(1.5f, 0, 0);
            var moved = Render(camera, effect, pixels);
            if (moved[center].r < 208 || moved[center].r > 242)
                throw new InvalidOperationException($"History did not follow the receiver, got {moved[center].r}");

            // Revealing a different surface along the same ray rejects its old depth.
            SetPreviousView();
            receiver.transform.position += new Vector3(0, 0, 0.45f);
            var revealed = Render(camera, effect, pixels);
            if (Mathf.Abs(revealed[center].r - 122) > 4)
                throw new InvalidOperationException($"Disoccluded pixel kept old visibility, got {revealed[center].r}");

            SetPreviousView();
            int low = 255;
            int high = 0;
            for (int frame = 0; frame < 16; ++frame)
            {
                float visibility = (frame & 1) == 0 ? 0.8f : 0.6f;
                effect.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0, 1, 0, visibility) });
                if (halfResolution)
                    effect.SetVector("_FoVMaskPhase", new Vector4(frame & 1, (frame >> 1) & 1, 0, 0));
                int value = Render(camera, effect, pixels)[center].r;
                if (frame >= 12)
                {
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
            }
            if (high - low > 8 || low < 166 || high > 190)
                throw new InvalidOperationException($"Temporal flicker was not damped, values {low} to {high}");

            Debug.Log($"PCSS temporal GPU check {(halfResolution ? "half" : "full")}: reprojected {moved[center].r}, new depth {revealed[center].r}, flicker span 51 to {high - low}/255.");
        }
        finally
        {
            command.Clear();
            effect.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0, 1, 0, 1) });
            effect.SetVector("_FoVMaskPhase", Vector4.zero);
            Object.DestroyImmediate(history);
        }

        void SetPreviousView()
        {
            Matrix4x4 view = camera.worldToCameraMatrix;
            effect.SetMatrix("_FoVPrevViewProjection", camera.projectionMatrix * view);
            effect.SetVector("_FoVPrevViewDepth", -view.GetRow(2));
        }
    }

    private static Color32[] Render(Camera camera, Material effect, Texture2D pixels)
    {
        effect.SetVector("_FoVFrameSize", new Vector4(Width, Height, 1f / Width, 1f / Height));
        effect.SetMatrix("_FoVInvProj", camera.projectionMatrix.inverse);
        effect.SetMatrix("_FoVCamToWorld", camera.cameraToWorldMatrix);
        effect.SetMatrix("_FoVViewProj", camera.projectionMatrix * camera.worldToCameraMatrix);
        camera.Render();
        var previous = RenderTexture.active;
        RenderTexture.active = camera.targetTexture;
        pixels.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
        RenderTexture.active = previous;
        return pixels.GetPixels32();
    }

    private static readonly Vector3[] FaceNormals = {
        Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
    };
    private static readonly Vector3[] FaceUs = {
        Vector3.back, Vector3.forward, Vector3.right, Vector3.right, Vector3.right, Vector3.left
    };
    private static readonly Vector3[] FaceVs = {
        Vector3.down, Vector3.down, Vector3.forward, Vector3.back, Vector3.down, Vector3.down
    };

    private static void BuildLowCube(Material mat, Texture fineScratchCube, RenderTexture lowCube, int fineSize, int lowSize, float clearSq = 3500f)
    {
        mat.SetTexture("_FoVScratchCube", fineScratchCube);
        mat.SetFloat("_FoVCubeSize", fineSize);
        mat.SetFloat("_FoVLowSize", lowSize);
        var prev = RenderTexture.active;
        try
        {
            for (int face = 0; face < 6; face++)
            {
                Vector3 fn = FaceNormals[face];
                mat.SetVector("_FoVCoarseFaceNormal", new Vector4(fn.x, fn.y, fn.z, clearSq));
                mat.SetVector("_FoVCoarseFaceU", FaceUs[face]);
                mat.SetVector("_FoVCoarseFaceV", FaceVs[face]);
                Graphics.SetRenderTarget(lowCube, 0, (CubemapFace)face);
                GL.PushMatrix();
                GL.LoadOrtho();
                mat.SetPass(9);
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0, 0); GL.Vertex3(0, 0, 0);
                GL.TexCoord2(0, 1); GL.Vertex3(0, 1, 0);
                GL.TexCoord2(1, 1); GL.Vertex3(1, 1, 0);
                GL.TexCoord2(1, 0); GL.Vertex3(1, 0, 0);
                GL.End();
                GL.PopMatrix();
            }
        }
        finally
        {
            RenderTexture.active = prev;
        }
    }

    private static void BuildLowCubeArray(Material mat, CubemapArray srcArray, Cubemap scratchFine, RenderTexture lowScratch, RenderTexture lowArray, int fineSize, int lowSize, float clearSq)
    {
        for (int face = 0; face < 6; face++)
            Graphics.CopyTexture(srcArray, face, 0, scratchFine, face, 0);
        BuildLowCube(mat, scratchFine, lowScratch, fineSize, lowSize, clearSq);
        for (int face = 0; face < 6; face++)
            Graphics.CopyTexture(lowScratch, face, 0, lowArray, face, 0);
    }

    private static void BuildCoarseCube(Material mat, Texture fineScratchCube, RenderTexture coarseCube, int fineSize, int coarseSize, float clearSq = 3500f)
    {
        mat.SetTexture("_FoVScratchCube", fineScratchCube);
        mat.SetFloat("_FoVCubeSize", fineSize);
        mat.SetFloat("_FoVCoarseSize", coarseSize);
        var prev = RenderTexture.active;
        try
        {
            for (int face = 0; face < 6; face++)
            {
                Vector3 fn = FaceNormals[face];
                mat.SetVector("_FoVCoarseFaceNormal", new Vector4(fn.x, fn.y, fn.z, clearSq));
                mat.SetVector("_FoVCoarseFaceU", FaceUs[face]);
                mat.SetVector("_FoVCoarseFaceV", FaceVs[face]);
                Graphics.SetRenderTarget(coarseCube, 0, (CubemapFace)face);
                GL.PushMatrix();
                GL.LoadOrtho();
                mat.SetPass(5);
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0, 0); GL.Vertex3(0, 0, 0);
                GL.TexCoord2(0, 1); GL.Vertex3(0, 1, 0);
                GL.TexCoord2(1, 1); GL.Vertex3(1, 1, 0);
                GL.TexCoord2(1, 0); GL.Vertex3(1, 0, 0);
                GL.End();
                GL.PopMatrix();
            }
        }
        finally
        {
            RenderTexture.active = prev;
        }
    }

    private static void CheckCoarseAccelerationAndBenchmark(Shader shader)
    {
        const int bw = 1920, bh = 1080;
        const int fineRes = 1024, lowRes = 256, coarseRes = 64;
        var mat = new Material(shader);
        var fineCube = new Cubemap(fineRes, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        var lowCube = new RenderTexture(lowRes, lowRes, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
        {
            dimension = TextureDimension.Cube,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        lowCube.Create();
        var coarseCube = new RenderTexture(coarseRes, coarseRes, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
        {
            dimension = TextureDimension.Cube,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        coarseCube.Create();
        var rt = new RenderTexture(bw, bh, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var readFull = new Texture2D(bw, bh, TextureFormat.RGBA32, false, true);
        var read1x1 = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
        var camObj = new GameObject("BenchCam");
        var cam = camObj.AddComponent<Camera>();
        var floorObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var cmd = new CommandBuffer();
        try
        {
            // Scene: top-down dungeon view at 1080p with lit floor, soft penumbra, and solid wall shadow.
            var depths = new Color[fineRes * fineRes];
            for (int i = 0; i < depths.Length; i++) depths[i].r = 3600f;
            for (int face = 0; face < 6; face++) fineCube.SetPixels(depths, (CubemapFace)face, 0);
            for (int y = 0; y < fineRes; y++)
            for (int x = 0; x < fineRes; x++)
            {
                // A wall spanning the right 40% of +Z face at z=5 tiles, open room on the left 60%.
                var dir = new Vector3(2f * (x + 0.5f) / fineRes - 1f, 1f - 2f * (y + 0.5f) / fineRes, 1f);
                float floorHit = (-1.25f) / Mathf.Min(-0.001f, dir.y);
                float hit = dir.y < -0.001f ? Mathf.Min(60f, floorHit) : 60f;
                if (x > fineRes * 6 / 10 && dir.y > -0.35f)
                    hit = Mathf.Min(hit, 5f);
                depths[y * fineRes + x].r = hit * hit * dir.sqrMagnitude;
            }
            fineCube.SetPixels(depths, CubemapFace.PositiveZ, 0);
            fineCube.Apply(false);

            BuildLowCube(mat, fineCube, lowCube, fineRes, lowRes);
            BuildCoarseCube(mat, fineCube, coarseCube, fineRes, coarseRes);

            floorObj.layer = 30;
            floorObj.transform.position = new Vector3(0, -0.5f, 14f);
            floorObj.transform.localScale = new Vector3(40f, 1f, 40f);

            cam.enabled = false;
            cam.renderingPath = RenderingPath.Forward;
            cam.depthTextureMode = DepthTextureMode.Depth;
            cam.targetTexture = rt;
            cam.cullingMask = 1 << 30;
            cam.fieldOfView = 35f;
            cam.transform.SetPositionAndRotation(new Vector3(0, 18f, 4f), Quaternion.Euler(58f, 0f, 0f));

            mat.EnableKeyword("FOV_PCSS");
            mat.EnableKeyword("FOV_SINGLE_CUBE");
            mat.SetInt("_FoVSourceCount", 1);
            mat.SetTexture("_FoVCube", fineCube);
            mat.SetTexture("_FoVLowCube", lowCube);
            mat.SetTexture("_FoVCoarseCube", coarseCube);
            mat.SetFloat("_FoVCubeSize", fineRes);
            mat.SetFloat("_FoVLowSize", lowRes);
            mat.SetFloat("_FoVPcssSourceRadius", 0.50f);
            mat.SetFloat("_FoVDepthBias", 0.02f);
            mat.SetFloat("_FoVSlopeBias", 0.015f);
            mat.SetFloat("_FoVEnabledWeight", 1f);
            mat.SetVector("_FoVShadowStyle", new Vector4(0.85f, 0.45f, 0.20f, 0f));
            mat.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(0f, 1.25f, 0f, 60f) });
            mat.SetVectorArray("_FoVSourceParams", new[] { new Vector4(0f, 2.5f, 0.65f, 1f) });
            mat.SetVectorArray("_FoVSourceLivePos", new[] { new Vector4(0f, 1.25f, 0f, 1f) });

            int tempColor = Shader.PropertyToID("_BenchTempColor");
            cmd.GetTemporaryRT(tempColor, bw, bh, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32);
            cmd.Blit(BuiltinRenderTextureType.CameraTarget, tempColor);
            cmd.Blit(tempColor, BuiltinRenderTextureType.CameraTarget, mat, 0);
            cmd.ReleaseTemporaryRT(tempColor);
            cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);

            mat.SetVector("_FoVFrameSize", new Vector4(bw, bh, 1f / bw, 1f / bh));
            mat.SetMatrix("_FoVInvProj", cam.projectionMatrix.inverse);
            mat.SetMatrix("_FoVCamToWorld", cam.cameraToWorldMatrix);
            mat.SetMatrix("_FoVViewProj", cam.projectionMatrix * cam.worldToCameraMatrix);

            // 1. Verify exact pixel equivalence between unaccelerated and coarse-accelerated 1024 PCSS.
            mat.SetFloat("_FoVCoarseSize", 0f);
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            readFull.ReadPixels(new Rect(0, 0, bw, bh), 0, 0, false);
            Color32[] refPixels = readFull.GetPixels32();

            mat.SetFloat("_FoVCoarseSize", coarseRes);
            cam.Render();
            readFull.ReadPixels(new Rect(0, 0, bw, bh), 0, 0, false);
            Color32[] fastPixels = readFull.GetPixels32();

            int maxDiff = 0;
            for (int i = 0; i < refPixels.Length; i++)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(refPixels[i].r - fastPixels[i].r));
                maxDiff = Math.Max(maxDiff, Math.Abs(refPixels[i].g - fastPixels[i].g));
                maxDiff = Math.Max(maxDiff, Math.Abs(refPixels[i].b - fastPixels[i].b));
            }
            RenderTexture.active = prev;
            if (maxDiff > 1)
                throw new InvalidOperationException($"Coarse min-max PCSS differed from reference by {maxDiff}/255!");

            // 2. Benchmark 1440p (2560x1440) on sculpted triangulated floor bevels (25-35 deg normals) + wall shadow!
            const int side = 65;
            var sculptedPts = new Vector3[side * side];
            var sculptedTris = new System.Collections.Generic.List<int>((side - 1) * (side - 1) * 6);
            for (int z = 0; z < side; ++z)
            for (int x = 0; x < side; ++x)
            {
                int idx = z * side + x;
                // Alternating +-0.04m relief over 0.18m cells gives ~25-30 deg triangle normals (floorWeight < 0.9999!),
                // reproducing real TaleSpire cobblestone/plank sculpted bevels that previously caused SIMT wavefront divergence.
                float hgt = ((x + z) & 1) == 1 ? -0.025f : 0.020f;
                sculptedPts[idx] = new Vector3((x - 32) * 0.55f, hgt, 14f + (z - 32) * 0.55f);
                if (x < side - 1 && z < side - 1)
                    sculptedTris.AddRange(new[] { idx, idx + side, idx + 1, idx + 1, idx + side, idx + side + 1 });
            }
            var sculptedMesh = new Mesh { vertices = sculptedPts, triangles = sculptedTris.ToArray() };
            sculptedMesh.RecalculateNormals();
            var mf = floorObj.GetComponent<MeshFilter>();
            var origMesh = mf.sharedMesh;
            mf.sharedMesh = sculptedMesh;
            floorObj.transform.position = Vector3.zero;
            floorObj.transform.localScale = Vector3.one;

            var qhdRt = new RenderTexture(2560, 1440, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var qhdRead = new Texture2D(2560, 1440, TextureFormat.RGBA32, false, true);
            try
            {
                cam.targetTexture = qhdRt;
                cmd.Clear();
                cmd.GetTemporaryRT(tempColor, 2560, 1440, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32);
                cmd.Blit(BuiltinRenderTextureType.CameraTarget, tempColor);
                cmd.Blit(tempColor, BuiltinRenderTextureType.CameraTarget, mat, 0);
                cmd.ReleaseTemporaryRT(tempColor);
                mat.SetVector("_FoVFrameSize", new Vector4(2560, 1440, 1f / 2560f, 1f / 1440f));
                mat.SetMatrix("_FoVInvProj", cam.projectionMatrix.inverse);
                mat.SetMatrix("_FoVCamToWorld", cam.cameraToWorldMatrix);
                mat.SetMatrix("_FoVViewProj", cam.projectionMatrix * cam.worldToCameraMatrix);

                mat.SetFloat("_FoVCoarseSize", 0f);
                cam.Render();
                RenderTexture.active = qhdRt;
                qhdRead.ReadPixels(new Rect(0, 0, 2560, 1440), 0, 0, false);
                Color32[] qhdRef = qhdRead.GetPixels32();

                mat.SetFloat("_FoVCoarseSize", coarseRes);
                cam.Render();
                qhdRead.ReadPixels(new Rect(0, 0, 2560, 1440), 0, 0, false);
                Color32[] qhdFast = qhdRead.GetPixels32();
                RenderTexture.active = prev;

                int sculptedDiff = 0;
                for (int i = 0; i < qhdRef.Length; i++)
                    sculptedDiff = Math.Max(sculptedDiff, Math.Abs(qhdRef[i].r - qhdFast[i].r));
                if (sculptedDiff > 2)
                    throw new InvalidOperationException($"Sculpted 1440p coarse PCSS differed from reference by {sculptedDiff}/255!");

                double msUnaccel = MeasureGpuMs(cam, qhdRt, read1x1, mat, 0f, 50);
                double msAccel = MeasureGpuMs(cam, qhdRt, read1x1, mat, coarseRes, 50);
                cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);
                double msSceneOnly = MeasureGpuMs(cam, qhdRt, read1x1, mat, 0f, 50);
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);
                double pureUnaccel = Math.Max(0.01, msUnaccel - msSceneOnly);
                double pureAccel = Math.Max(0.01, msAccel - msSceneOnly);
                Debug.Log($"PCSS 1440p (1024 cube, sculpted floor) check maxDiff={sculptedDiff}/255 | Pure FoV pass: {pureUnaccel:F3} ms -> {pureAccel:F3} ms ({pureUnaccel / pureAccel:F2}x speedup, scene base={msSceneOnly:F3} ms).");

                // 3. Benchmark Enclosed Tavern Scene (~70% shadowed exterior/rooms + 25% lit hall + pillars) at 512 and 1024!
                foreach (int testRes in new[] { 512, 1024 })
                {
                    int cRes = 64;
                    var tCube = new Cubemap(testRes, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                    var tCoarse = new RenderTexture(cRes, cRes, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                    {
                        dimension = TextureDimension.Cube,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    tCoarse.Create();
                    try
                    {
                        // Eye at (0, 1.35, 14) inside a 9x8m tavern hall (walls at +-4.5m X, +-4m Z) with a doorway gap,
                        // surrounded by vast exterior grounds visible to the top-down camera (matching user's screenshot!).
                        for (int face = 0; face < 6; face++)
                        {
                            var fData = new Color[testRes * testRes];
                            Vector3 fn = FaceNormals[face], fu = FaceUs[face], fv = FaceVs[face];
                            for (int y = 0; y < testRes; y++)
                            for (int x = 0; x < testRes; x++)
                            {
                                float u = 2f * (x + 0.5f) / testRes - 1f;
                                float v = 2f * (y + 0.5f) / testRes - 1f;
                                Vector3 d = (fn + fu * u + fv * v).normalized;
                                float hit = 60f;
                                if (d.y < -0.001f)
                                    hit = Mathf.Min(hit, -1.35f / d.y);
                                // 4 enclosing tavern walls with a doorway gap on -X
                                if (Mathf.Abs(d.x) > 0.001f)
                                {
                                    float tx = (d.x > 0 ? 4.5f : -4.5f) / d.x;
                                    float hy = 1.35f + d.y * tx;
                                    float hz = d.z * tx;
                                    bool doorway = d.x < 0 && Mathf.Abs(hz) < 0.8f && hy < 2.2f;
                                    if (tx > 0f && hy <= 3.2f && !doorway)
                                        hit = Mathf.Min(hit, tx);
                                }
                                if (Mathf.Abs(d.z) > 0.001f)
                                {
                                    float tz = (d.z > 0 ? 4.0f : -4.0f) / d.z;
                                    float hy = 1.35f + d.y * tz;
                                    if (tz > 0f && hy <= 3.2f)
                                        hit = Mathf.Min(hit, tz);
                                }
                                fData[y * testRes + x].r = hit * hit;
                            }
                            tCube.SetPixels(fData, (CubemapFace)face, 0);
                        }
                        tCube.Apply(false);
                        BuildLowCube(mat, tCube, lowCube, testRes, lowRes, 10800.5f);
                        BuildCoarseCube(mat, tCube, tCoarse, testRes, cRes, 10800.5f);

                        mat.SetTexture("_FoVCube", tCube);
                        mat.SetTexture("_FoVLowCube", lowCube);
                        mat.SetTexture("_FoVCoarseCube", tCoarse);
                        mat.SetFloat("_FoVCubeSize", testRes);
                        mat.SetFloat("_FoVLowSize", lowRes);
                        mat.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(0f, 1.35f, 14f, 60f) });
                        mat.SetVectorArray("_FoVSourceLivePos", new[] { new Vector4(0f, 1.35f, 14f, 1f) });

                        // Test Preset 2 (Desat > 0, Pass 0) AND Preset 1 (Desat == 0, Pass 8 direct multiply)
                        mat.SetVector("_FoVShadowStyle", new Vector4(0.70f, 1.0f, 1.0f, 0f));
                        double tavernPass0 = Math.Max(0.01, MeasureGpuMs(cam, qhdRt, read1x1, mat, cRes, 50) - msSceneOnly);

                        cmd.Clear();
                        cmd.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, mat, 8);
                        mat.SetVector("_FoVShadowStyle", new Vector4(0.85f, 0.0f, 0.20f, 0f));
                        double tavernMul = Math.Max(0.01, MeasureGpuMs(cam, qhdRt, read1x1, mat, cRes, 50) - msSceneOnly);

                        // Restore cmd for cleanup/subsequent iterations
                        cmd.Clear();
                        cmd.GetTemporaryRT(tempColor, 2560, 1440, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32);
                        cmd.Blit(BuiltinRenderTextureType.CameraTarget, tempColor);
                        cmd.Blit(tempColor, BuiltinRenderTextureType.CameraTarget, mat, 0);
                        cmd.ReleaseTemporaryRT(tempColor);

                        Debug.Log($"PCSS 1440p Enclosed Tavern (cube={testRes}): Pure FoV GPU cost = {tavernPass0:F3} ms (Desat preset) | {tavernMul:F3} ms (Direct multiply preset).");
                    }
                    finally
                    {
                        tCoarse.Release();
                        Object.DestroyImmediate(tCoarse);
                        Object.DestroyImmediate(tCube);
                    }
                }
            }
            finally
            {
                cam.targetTexture = rt;
                mf.sharedMesh = origMesh;
                Object.DestroyImmediate(sculptedMesh);
                Object.DestroyImmediate(qhdRead);
                qhdRt.Release();
                Object.DestroyImmediate(qhdRt);
            }
        }
        finally
        {
            cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);
            cmd.Dispose();
            Object.DestroyImmediate(camObj);
            Object.DestroyImmediate(floorObj);
            Object.DestroyImmediate(mat);
            Object.DestroyImmediate(fineCube);
            lowCube.Release();
            Object.DestroyImmediate(lowCube);
            coarseCube.Release();
            Object.DestroyImmediate(coarseCube);
            Object.DestroyImmediate(readFull);
            Object.DestroyImmediate(read1x1);
            rt.Release();
            Object.DestroyImmediate(rt);
        }
    }

    private static double MeasureGpuMs(Camera cam, RenderTexture rt, Texture2D sync1x1, Material mat, float coarseSize, int iterations)
    {
        mat.SetFloat("_FoVCoarseSize", coarseSize);
        for (int w = 0; w < 6; w++) cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        sync1x1.ReadPixels(new Rect(0, 0, 1, 1), 0, 0, false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++) cam.Render();
        sync1x1.ReadPixels(new Rect(0, 0, 1, 1), 0, 0, false);
        sw.Stop();
        RenderTexture.active = prev;
        return sw.Elapsed.TotalMilliseconds / iterations;
    }

    private static void CheckNativeShadowPipeline(Shader shader)
    {
        const int nw = 512, nh = 256;
        var mat = new Material(shader);
        var rt = new RenderTexture(nw, nh, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var maskRt = new RenderTexture(nw, nh, 0, RenderTextureFormat.R8, RenderTextureReadWrite.Linear);
        maskRt.Create();
        var readTex = new Texture2D(nw, nh, TextureFormat.RGBA32, false, true);
        var sync1x1 = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);

        var camObj = new GameObject("NativeTestCam");
        var cam = camObj.AddComponent<Camera>();
        var floorObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var wallObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var ambientLightObj = new GameObject("AmbientSun");
        var sun = ambientLightObj.AddComponent<Light>();
        var fovLightObj = new GameObject("FoVNativeLight1");
        var fovLight = fovLightObj.AddComponent<Light>();
        var fovLightObj2 = new GameObject("FoVNativeLight2");
        var fovLight2 = fovLightObj2.AddComponent<Light>();

        var beforeLightingCmd = new CommandBuffer { name = "ClearNativeMask" };
        var light1Cmd = new CommandBuffer { name = "AccumNativeLight1" };
        var light2Cmd = new CommandBuffer { name = "AccumNativeLight2" };
        var compositeCmd = new CommandBuffer { name = "CompositeNativeFoV" };
        try
        {
            QualitySettings.shadows = ShadowQuality.All;
            QualitySettings.shadowDistance = 80f;

            floorObj.layer = 30;
            floorObj.transform.position = new Vector3(0f, -0.5f, 10f);
            floorObj.transform.localScale = new Vector3(30f, 1f, 30f);

            wallObj.layer = 30;
            wallObj.transform.position = new Vector3(3f, 2f, 6f);
            wallObj.transform.localScale = new Vector3(4f, 4f, 0.6f);

            sun.type = LightType.Directional;
            sun.color = Color.white;
            sun.intensity = 1.2f;
            sun.shadows = LightShadows.None;
            sun.cullingMask = 1 << 30;
            ambientLightObj.transform.rotation = Quaternion.Euler(75f, 0f, 0f);

            cam.enabled = false;
            cam.renderingPath = RenderingPath.DeferredShading;
            cam.depthTextureMode = DepthTextureMode.Depth;
            cam.targetTexture = rt;
            cam.cullingMask = 1 << 30;
            cam.orthographic = false;
            cam.fieldOfView = 45f;
            cam.transform.SetPositionAndRotation(new Vector3(0f, 12f, 12f), Quaternion.Euler(85f, 0f, 0f));

            Vector3 eye1 = new Vector3(3f, 1.25f, 2f); // Blocked by wall at z=6 for x in [1..5], z > 6; open at x=-3!
            fovLightObj.transform.position = eye1;
            fovLight.type = LightType.Point;
            fovLight.range = 40f;
            fovLight.color = new Color(1f / 255f, 1f / 255f, 1f / 255f, 1f);
            fovLight.intensity = 0.004f;
            fovLight.shadows = LightShadows.Soft;
            fovLight.shadowNearPlane = 0.15f;
            fovLight.cullingMask = 1 << 30;

            fovLightObj2.transform.position = new Vector3(3f, 1.25f, 10f); // Behind the wall!
            fovLight2.type = LightType.Point;
            fovLight2.range = 40f;
            fovLight2.color = new Color(1f / 255f, 1f / 255f, 1f / 255f, 1f);
            fovLight2.intensity = 0.004f;
            fovLight2.shadows = LightShadows.Soft;
            fovLight2.shadowNearPlane = 0.15f;
            fovLight2.cullingMask = 1 << 30;
            fovLight2.enabled = false;

            mat.SetFloat("_FoVEnabledWeight", 1f);
            mat.SetVector("_FoVShadowStyle", new Vector4(0.90f, 0.50f, 0.20f, 0f));
            mat.SetTexture("_FoVNativeMask", maskRt);

            beforeLightingCmd.SetRenderTarget(maskRt);
            beforeLightingCmd.ClearRenderTarget(false, true, Color.black);
            cam.AddCommandBuffer(CameraEvent.BeforeLighting, beforeLightingCmd);

            light1Cmd.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.CompareDepths);
            light1Cmd.SetGlobalTexture("_FoVNativeShadowCube", BuiltinRenderTextureType.CurrentActive);
            light1Cmd.SetGlobalVector("_FoVNativeSourcePosRange", new Vector4(eye1.x, eye1.y, eye1.z, 35f));
            light1Cmd.SetGlobalVector("_FoVNativeSourceParams", new Vector4(0.15f, 40f, 2.5f, 0.65f));
            light1Cmd.SetGlobalVector("_FoVNativeSourceLivePos", new Vector4(eye1.x, eye1.y, eye1.z, 1f));
            light1Cmd.Blit(Texture2D.whiteTexture, maskRt, mat, 6);
            fovLight.AddCommandBuffer(LightEvent.AfterShadowMap, light1Cmd);

            Vector3 eye2 = fovLightObj2.transform.position;
            light2Cmd.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.CompareDepths);
            light2Cmd.SetGlobalTexture("_FoVNativeShadowCube", BuiltinRenderTextureType.CurrentActive);
            light2Cmd.SetGlobalVector("_FoVNativeSourcePosRange", new Vector4(eye2.x, eye2.y, eye2.z, 35f));
            light2Cmd.SetGlobalVector("_FoVNativeSourceParams", new Vector4(0.15f, 40f, 2.5f, 0.65f));
            light2Cmd.SetGlobalVector("_FoVNativeSourceLivePos", new Vector4(eye2.x, eye2.y, eye2.z, 1f));
            light2Cmd.Blit(Texture2D.whiteTexture, maskRt, mat, 6);
            fovLight2.AddCommandBuffer(LightEvent.AfterShadowMap, light2Cmd);

            int tempColor = Shader.PropertyToID("_NativeTestTempColor");
            RenderTextureFormat tempFmt = cam.allowHDR ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.ARGB32;
            compositeCmd.GetTemporaryRT(tempColor, nw, nh, 0, FilterMode.Bilinear, tempFmt);
            compositeCmd.Blit(BuiltinRenderTextureType.CameraTarget, tempColor);
            compositeCmd.Blit(tempColor, BuiltinRenderTextureType.CameraTarget, mat, 7);
            compositeCmd.ReleaseTemporaryRT(tempColor);
            cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, compositeCmd);

            mat.SetMatrix("_FoVInvProj", cam.projectionMatrix.inverse);
            mat.SetMatrix("_FoVCamToWorld", cam.cameraToWorldMatrix);

            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            readTex.ReadPixels(new Rect(0, 0, nw, nh), 0, 0, false);
            Color32[] p1 = readTex.GetPixels32();

            // Sample an open pixel on the left (world x=-3, z=10) and a blocked pixel behind the wall (world x=3, z=10).
            Vector3 screenOpen = cam.WorldToScreenPoint(new Vector3(-3f, 0f, 10f));
            Vector3 screenBlocked = cam.WorldToScreenPoint(new Vector3(3f, 0f, 10f));
            Color32 openC = p1[(int)screenOpen.y * nw + (int)screenOpen.x];
            Color32 blockedC = p1[(int)screenBlocked.y * nw + (int)screenBlocked.x];
            if (openC.r < 180 || blockedC.r > openC.r / 3)
                throw new InvalidOperationException($"Native shadow check failed: open={openC.r}, blocked={blockedC.r}");

            // Enable second native source behind the wall -> blocked pixel must now become lit via BlendOp Max!
            fovLight2.enabled = true;
            cam.Render();
            readTex.ReadPixels(new Rect(0, 0, nw, nh), 0, 0, false);
            Color32[] p2 = readTex.GetPixels32();
            Color32 revealedC = p2[(int)screenBlocked.y * nw + (int)screenBlocked.x];
            RenderTexture.active = prev;
            if (revealedC.r < openC.r - 5)
                throw new InvalidOperationException($"Native multi-source union failed: open={openC.r}, revealed={revealedC.r}");

            // Verify Pass 10 direct multiply matches Pass 7 when Desaturation == 0.
            mat.SetVector("_FoVShadowStyle", new Vector4(0.90f, 0.0f, 0.20f, 0f));
            fovLight2.enabled = false;
            cam.Render();
            RenderTexture.active = rt;
            readTex.ReadPixels(new Rect(0, 0, nw, nh), 0, 0, false);
            Color32[] pass7Ref = readTex.GetPixels32();

            compositeCmd.Clear();
            compositeCmd.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, mat, 10);
            cam.Render();
            readTex.ReadPixels(new Rect(0, 0, nw, nh), 0, 0, false);
            Color32[] pass10Mul = readTex.GetPixels32();
            RenderTexture.active = prev;

            int nativeMulDiff = 0;
            int maxDiffIdx = 0;
            int diffCount = 0;
            for (int i = 0; i < pass7Ref.Length; i++)
            {
                int dr = Math.Abs(pass7Ref[i].r - pass10Mul[i].r);
                int dg = Math.Abs(pass7Ref[i].g - pass10Mul[i].g);
                int db = Math.Abs(pass7Ref[i].b - pass10Mul[i].b);
                int d = Math.Max(dr, Math.Max(dg, db));
                if (d > 2) diffCount++;
                if (d > nativeMulDiff)
                {
                    nativeMulDiff = d;
                    maxDiffIdx = i;
                }
            }
            if (nativeMulDiff > 2)
            {
                int mx = maxDiffIdx % nw, my = maxDiffIdx / nw;
                Color32 a = pass7Ref[maxDiffIdx], b = pass10Mul[maxDiffIdx];
                Color32 aFlip = pass7Ref[(nh - 1 - my) * nw + mx];
                Color32 bFlip = pass10Mul[(nh - 1 - my) * nw + mx];
                throw new InvalidOperationException(
                    $"Native Pass 10 differed from Pass 7 by {nativeMulDiff}/255 ({diffCount} px) at ({mx},{my}): " +
                    $"p7=({a.r},{a.g},{a.b}) p10=({b.r},{b.g},{b.b}) | flipped ({mx},{nh-1-my}): p7=({aFlip.r},{aFlip.g},{aFlip.b}) p10=({bFlip.r},{bFlip.g},{bFlip.b})");
            }

            Debug.Log($"PCSS Native LightEvent.AfterShadowMap GPU check passed: open={openC.r}, shadowed={blockedC.r}, 2-source union={revealedC.r}, Pass10 maxDiff={nativeMulDiff}/255.");
        }
        finally
        {
            cam.RemoveCommandBuffer(CameraEvent.BeforeLighting, beforeLightingCmd);
            cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, compositeCmd);
            fovLight.RemoveCommandBuffer(LightEvent.AfterShadowMap, light1Cmd);
            fovLight2.RemoveCommandBuffer(LightEvent.AfterShadowMap, light2Cmd);
            beforeLightingCmd.Dispose();
            light1Cmd.Dispose();
            light2Cmd.Dispose();
            compositeCmd.Dispose();
            Object.DestroyImmediate(camObj);
            Object.DestroyImmediate(floorObj);
            Object.DestroyImmediate(wallObj);
            Object.DestroyImmediate(ambientLightObj);
            Object.DestroyImmediate(fovLightObj);
            Object.DestroyImmediate(fovLightObj2);
            Object.DestroyImmediate(mat);
            Object.DestroyImmediate(readTex);
            Object.DestroyImmediate(sync1x1);
            maskRt.Release();
            Object.DestroyImmediate(maskRt);
            rt.Release();
            Object.DestroyImmediate(rt);
        }
    }

    private static void CheckPass8AndSeamAndDistantBlockerAndCubeArrayCmd(Shader shader)
    {
        // 1. Verify C5 (fragLowCube preserves a 1-texel thin foreground pillar at t=22 tiles in outer 4x4 ring at 1024)
        //    AND GPU5 (CommandBuffer direct-to-CubeArray rendering for Pass 9 & Pass 5 on D3D11).
        const int fineRes = 1024, lowRes = 256, coarseRes = 64;
        var mat = new Material(shader);
        var fineCube = new Cubemap(fineRes, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        var lowArrayDesc = new RenderTextureDescriptor(lowRes, lowRes, RenderTextureFormat.RFloat, 0)
        {
            dimension = TextureDimension.CubeArray,
            volumeDepth = 12,
            msaaSamples = 1,
            sRGB = false,
            useMipMap = false,
            autoGenerateMips = false
        };
        var lowArray = new RenderTexture(lowArrayDesc) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        lowArray.Create();
        var coarseArrayDesc = new RenderTextureDescriptor(coarseRes, coarseRes, RenderTextureFormat.ARGBHalf, 0)
        {
            dimension = TextureDimension.CubeArray,
            volumeDepth = 12,
            msaaSamples = 1,
            sRGB = false,
            useMipMap = false,
            autoGenerateMips = false
        };
        var coarseArray = new RenderTexture(coarseArrayDesc) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        coarseArray.Create();
        var quad = new Mesh
        {
            vertices = new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) },
            uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) },
            triangles = new[] { 0, 1, 2, 0, 2, 3 }
        };
        var auxCmd = new CommandBuffer { name = "VerifyCubeArrayDirect" };
        var rt = new RenderTexture(512, 256, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var readTex = new Texture2D(512, 256, TextureFormat.RGBA32, false, true);
        var readLow = new Texture2D(lowRes, lowRes, TextureFormat.RFloat, false, true);
        var lowFace2d = new RenderTexture(lowRes, lowRes, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear);
        lowFace2d.Create();
        var camObj = new GameObject("SeamPass8Cam");
        var cam = camObj.AddComponent<Camera>();
        var floorObj = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var cmd = new CommandBuffer();
        try
        {
            // Fill fineCube: +Z has sky (10801) except a single outer-ring fine texel at (512, 512) -> lowCell (128,128)
            // outer ring (0,0) with distant thin pillar depth t=22 (d^2 = 484) AND a floor + wall straddling the +Z/+X seam.
            var clear = new Color[fineRes * fineRes];
            for (int i = 0; i < clear.Length; i++) clear[i].r = 10801f;
            for (int f = 0; f < 6; f++) fineCube.SetPixels(clear, (CubemapFace)f, 0);

            var posZ = (Color[])clear.Clone();
            var posX = (Color[])clear.Clone();
            // Thin distant pillar at outer corner (512, 512) of 4x4 block [512..515, 512..515] (lowCell 128,128).
            posZ[512 * fineRes + 512].r = 484f;
            // Finding 1.1: partial-sky + 25-tile wall (625) in center 2x2 [481..482, 513..514] + 12-tile pillar (144) in outer ring (480, 512) -> lowCell (120, 128).
            posZ[513 * fineRes + 481].r = 625f;
            posZ[514 * fineRes + 481].r = 625f;
            posZ[512 * fineRes + 480].r = 144f;
            // Wall right across the +Z / +X seam at distance 6 tiles on bottom half of +Z right edge & +X left edge.
            for (int y = fineRes / 2; y < fineRes; y++)
            {
                for (int x = fineRes - 40; x < fineRes; x++)
                    posZ[y * fineRes + x].r = 36f;
                for (int x = 0; x < 40; x++)
                    posX[y * fineRes + x].r = 36f;
            }
            fineCube.SetPixels(posZ, CubemapFace.PositiveZ, 0);
            fineCube.SetPixels(posX, CubemapFace.PositiveX, 0);
            fineCube.Apply(false);

            // Render Pass 9 & Pass 5 directly into slot 1 (slices 6..11) of CubeArray via CommandBuffer!
            mat.SetTexture("_FoVScratchCube", fineCube);
            mat.SetFloat("_FoVCubeSize", fineRes);
            mat.SetFloat("_FoVLowSize", lowRes);
            mat.SetFloat("_FoVCoarseSize", coarseRes);
            var ortho = Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f);
            auxCmd.SetViewProjectionMatrices(Matrix4x4.identity, ortho);
            for (int face = 0; face < 6; face++)
            {
                var block = new MaterialPropertyBlock();
                Vector3 fn = FaceNormals[face];
                block.SetVector("_FoVCoarseFaceNormal", new Vector4(fn.x, fn.y, fn.z, 10800.5f));
                block.SetVector("_FoVCoarseFaceU", FaceUs[face]);
                block.SetVector("_FoVCoarseFaceV", FaceVs[face]);
                auxCmd.SetRenderTarget(lowArray, 0, CubemapFace.Unknown, 6 + face);
                auxCmd.DrawMesh(quad, Matrix4x4.identity, mat, 0, 9, block);
                auxCmd.SetRenderTarget(coarseArray, 0, CubemapFace.Unknown, 6 + face);
                auxCmd.DrawMesh(quad, Matrix4x4.identity, mat, 0, 5, block);
            }
            Graphics.ExecuteCommandBuffer(auxCmd);

            // Read back slice 6+4 (slot 1, +Z) of lowArray and confirm thin distant pillar (484) survived fragLowCube!
            Graphics.CopyTexture(lowArray, 6 + 4, 0, lowFace2d, 0, 0);
            var prev = RenderTexture.active;
            RenderTexture.active = lowFace2d;
            readLow.ReadPixels(new Rect(0, 0, lowRes, lowRes), 0, 0, false);
            RenderTexture.active = prev;
            float pillarSample = readLow.GetPixel(128, 128).r;
            if (pillarSample > 550f || pillarSample < 400f)
                throw new InvalidOperationException($"C5/GPU5 failed: expected distant thin pillar (~484) in lowArray slot 1 +Z (128,128), got {pillarSample}");
            float partialSkyPillar = readLow.GetPixel(120, 128).r;
            if (partialSkyPillar > 200f || partialSkyPillar < 100f)
                throw new InvalidOperationException($"Finding 1.1 failed: expected foreground pillar (~144) in partial-sky+wall block (120,128), got {partialSkyPillar}");

            // 2. Verify C1 (Pass 8 direct multiply with _FoVFrameSize matches Pass 0 pixel-for-pixel)
            //    AND GPU3 (coarse early-outs across +Z/+X seam match unaccelerated PCSS).
            floorObj.layer = 30;
            floorObj.transform.SetPositionAndRotation(new Vector3(12f, -0.5f, 12f), Quaternion.Euler(14f, -35f, 0f));
            floorObj.transform.localScale = new Vector3(26f, 1f, 26f);

            cam.enabled = false;
            cam.renderingPath = RenderingPath.Forward;
            cam.depthTextureMode = DepthTextureMode.Depth;
            cam.targetTexture = rt;
            cam.cullingMask = 1 << 30;
            cam.fieldOfView = 45f;
            cam.transform.SetPositionAndRotation(new Vector3(12f, 12f, 12f), Quaternion.Euler(82f, 45f, 0f));

            mat.EnableKeyword("FOV_PCSS");
            mat.DisableKeyword("FOV_SINGLE_CUBE");
            mat.SetInt("_FoVSourceCount", 1);
            var fineArrayDesc = new RenderTextureDescriptor(fineRes, fineRes, RenderTextureFormat.RFloat, 0)
            {
                dimension = TextureDimension.CubeArray,
                volumeDepth = 12,
                msaaSamples = 1,
                sRGB = false,
                useMipMap = false,
                autoGenerateMips = false
            };
            var fineArray = new RenderTexture(fineArrayDesc) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            fineArray.Create();
            try
            {
                for (int face = 0; face < 6; face++)
                    Graphics.CopyTexture(fineCube, face, 0, fineArray, 6 + face, 0);

                mat.SetTexture("_FoVCubeArray", fineArray);
                mat.SetTexture("_FoVLowCubeArray", lowArray);
                mat.SetTexture("_FoVCoarseCubeArray", coarseArray);
                mat.SetFloat("_FoVCubeSize", fineRes);
                mat.SetFloat("_FoVLowSize", lowRes);
                mat.SetFloat("_FoVPcssSourceRadius", 0.50f);
                mat.SetFloat("_FoVDepthBias", 0.02f);
                mat.SetFloat("_FoVSlopeBias", 0.015f);
                mat.SetFloat("_FoVEnabledWeight", 1f);
                mat.SetVector("_FoVShadowStyle", new Vector4(0.85f, 0.0f, 0.20f, 0f));
                mat.SetVector("_FoVFrameSize", new Vector4(512, 256, 1f / 512f, 1f / 256f));
                mat.SetVectorArray("_FoVSourcePosRange", new[] { new Vector4(0f, 1.35f, 0f, 60f) });
                mat.SetVectorArray("_FoVSourceParams", new[] { new Vector4(1f, 2.5f, 0.65f, 1f) }); // slot 1!
                mat.SetVectorArray("_FoVSourceLivePos", new[] { new Vector4(0f, 1.35f, 0f, 1f) });
                mat.SetMatrix("_FoVInvProj", cam.projectionMatrix.inverse);
                mat.SetMatrix("_FoVCamToWorld", cam.cameraToWorldMatrix);
                mat.SetMatrix("_FoVViewProj", cam.projectionMatrix * cam.worldToCameraMatrix);

                int tempColor = Shader.PropertyToID("_SeamTempColor");
                cmd.GetTemporaryRT(tempColor, 512, 256, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32);
                cmd.Blit(BuiltinRenderTextureType.CameraTarget, tempColor);
                cmd.Blit(tempColor, BuiltinRenderTextureType.CameraTarget, mat, 0);
                cmd.ReleaseTemporaryRT(tempColor);
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);

                mat.SetFloat("_FoVCoarseSize", 0f);
                cam.Render();
                RenderTexture.active = rt;
                readTex.ReadPixels(new Rect(0, 0, 512, 256), 0, 0, false);
                Color32[] seamRef = readTex.GetPixels32();

                mat.SetFloat("_FoVCoarseSize", coarseRes);
                cam.Render();
                readTex.ReadPixels(new Rect(0, 0, 512, 256), 0, 0, false);
                Color32[] seamCoarse = readTex.GetPixels32();

                // Now render the exact same scene via Pass 8 Direct Multiply (whiteTexture _MainTex = 4x4!).
                cmd.Clear();
                cmd.Blit(Texture2D.whiteTexture, BuiltinRenderTextureType.CameraTarget, mat, 8);
                cam.Render();
                readTex.ReadPixels(new Rect(0, 0, 512, 256), 0, 0, false);
                Color32[] pass8Pixels = readTex.GetPixels32();
                RenderTexture.active = prev;

                int seamDiff = 0, pass8Diff = 0;
                for (int i = 0; i < seamRef.Length; i++)
                {
                    seamDiff = Math.Max(seamDiff, Math.Abs(seamRef[i].r - seamCoarse[i].r));
                    seamDiff = Math.Max(seamDiff, Math.Abs(seamRef[i].g - seamCoarse[i].g));
                    seamDiff = Math.Max(seamDiff, Math.Abs(seamRef[i].b - seamCoarse[i].b));
                    pass8Diff = Math.Max(pass8Diff, Math.Abs(seamCoarse[i].r - pass8Pixels[i].r));
                    pass8Diff = Math.Max(pass8Diff, Math.Abs(seamCoarse[i].g - pass8Pixels[i].g));
                    pass8Diff = Math.Max(pass8Diff, Math.Abs(seamCoarse[i].b - pass8Pixels[i].b));
                }
                if (seamDiff > 1)
                    throw new InvalidOperationException($"GPU3 seam coarse check differed from reference by {seamDiff}/255");
                if (pass8Diff > 2)
                    throw new InvalidOperationException($"C1 Pass 8 direct multiply differed from Pass 0 by {pass8Diff}/255");

                Debug.Log($"PCSS C1/C5/GPU3/GPU5 checks passed: distantPillar={pillarSample:F1}, seamMaxDiff={seamDiff}/255, Pass8MaxDiff={pass8Diff}/255.");
            }
            finally
            {
                fineArray.Release();
                Object.DestroyImmediate(fineArray);
            }
        }
        finally
        {
            cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, cmd);
            cmd.Dispose();
            auxCmd.Dispose();
            Object.DestroyImmediate(quad);
            Object.DestroyImmediate(camObj);
            Object.DestroyImmediate(floorObj);
            Object.DestroyImmediate(mat);
            Object.DestroyImmediate(fineCube);
            lowArray.Release();
            Object.DestroyImmediate(lowArray);
            coarseArray.Release();
            Object.DestroyImmediate(coarseArray);
            lowFace2d.Release();
            Object.DestroyImmediate(lowFace2d);
            Object.DestroyImmediate(readLow);
            Object.DestroyImmediate(readTex);
            rt.Release();
            Object.DestroyImmediate(rt);
        }
    }
}
