using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace TSDynamicFoV.Rendering
{
    /// <summary>
    /// Loads the compiled ScreenSpaceFoV shader from the embedded AssetBundle.
    /// </summary>
    public sealed class FoVShaderLoader : IDisposable
    {
        public const string TargetShaderName = "Hidden/TSDynamicFoV/ScreenSpaceFoV";
        private const string BundleResourceSuffix = "tsdynamicfov_shaders.bundle";

        private AssetBundle _bundle;

        public Shader FoVShader { get; private set; }
        public bool BundleLoaded { get; private set; }
        public bool IsSupported { get; private set; }
        public string StatusMessage { get; private set; } = "Not initialized";

        public bool Load(ManualLogSource logger)
        {
            Dispose();

            try
            {
                Assembly asm = typeof(FoVShaderLoader).Assembly;
                string resourceName = FindBundleResourceName(asm);
                if (string.IsNullOrEmpty(resourceName))
                {
                    StatusMessage = $"Embedded resource '*{BundleResourceSuffix}' not found in DLL";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                byte[] bundleBytes;
                using (Stream stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        StatusMessage = $"Failed to open resource stream '{resourceName}'";
                        logger?.LogError(StatusMessage);
                        return false;
                    }

                    bundleBytes = new byte[checked((int)stream.Length)];
                    int offset = 0;
                    while (offset < bundleBytes.Length)
                    {
                        int read = stream.Read(bundleBytes, offset, bundleBytes.Length - offset);
                        if (read == 0) throw new EndOfStreamException("Incomplete FoV shader resource.");
                        offset += read;
                    }
                }

                _bundle = AssetBundle.LoadFromMemory(bundleBytes);
                if (_bundle == null)
                {
                    StatusMessage = "AssetBundle.LoadFromMemory returned null";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                BundleLoaded = true;

                Shader shader = _bundle.LoadAsset<Shader>(TargetShaderName);
                if (shader == null)
                    shader = _bundle.LoadAsset<Shader>("Assets/Shaders/TSDynamicFoV.shader");
                if (shader == null)
                {
                    Shader[] allShaders = _bundle.LoadAllAssets<Shader>();
                    if (allShaders != null)
                        shader = Array.Find(allShaders, s => s != null && s.name == TargetShaderName);
                }

                if (shader == null || shader.name != TargetShaderName)
                {
                    StatusMessage = $"Shader '{TargetShaderName}' not found inside AssetBundle";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                FoVShader = shader;
                IsSupported = shader.isSupported && shader.passCount >= 12;
                if (!IsSupported)
                {
                    StatusMessage = $"Shader '{shader.name}' is unsupported or lacks one of the 12 required passes";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                StatusMessage = $"OK ({shader.name})";
                logger?.LogInfo($"Loaded FoV shader '{shader.name}' from '{resourceName}' ({bundleBytes.Length} bytes).");
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Shader load error: {ex.Message}";
                logger?.LogError($"Failed to load FoV shader bundle: {ex}");
                return false;
            }
            finally
            {
                if (!IsSupported && _bundle != null)
                    Dispose();
            }
        }

        private static string FindBundleResourceName(Assembly asm)
        {
            string[] names = asm.GetManifestResourceNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(BundleResourceSuffix, StringComparison.OrdinalIgnoreCase))
                    return names[i];
            }

            return null;
        }

        public void Dispose()
        {
            FoVShader = null;
            BundleLoaded = false;
            IsSupported = false;

            if (_bundle != null)
            {
                try
                {
                    _bundle.Unload(true);
                }
                catch
                {
                    // Ignore unload errors during teardown
                }

                _bundle = null;
            }
        }
    }
}
