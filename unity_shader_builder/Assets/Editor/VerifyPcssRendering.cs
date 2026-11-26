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
                CheckMotionAndPenumbra(halfResolution);
                CheckTemporal(camera, effect, pixels, receiver, command, halfResolution);
                CheckGrazingRoof(camera, effect, pixels, receiver, command, roofCube, halfResolution);
                CheckFloorRelief(camera, effect, pixels, receiver, command, roofCube, halfResolution);
                effect.SetTexture("_FoVCubeArray", cube);
                effect.SetFloat("_FoVCubeSize", Size);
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
                effect.SetTexture("_FoVCubeArray", roofCube);
                effect.SetFloat("_FoVCubeSize", RoofSize);
                int distant1024 = EdgeWidth(30f);
                effect.SetTexture("_FoVCubeArray", cube);
                effect.SetFloat("_FoVCubeSize", Size);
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
        CommandBuffer command, CubemapArray cube, bool halfResolution)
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
        effect.SetFloat("_FoVCubeSize", RoofSize);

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
        CommandBuffer command, CubemapArray cube, bool halfResolution)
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
        effect.SetFloat("_FoVCubeSize", RoofSize);
        ConfigureCommand(command, effect, halfResolution);
        try
        {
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
}
