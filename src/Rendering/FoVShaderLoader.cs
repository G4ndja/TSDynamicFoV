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
        public string StatusMessage { get; private set; } = "Не инициализирован";

        public bool Load(ManualLogSource logger)
        {
            Dispose();

            try
            {
                Assembly asm = typeof(FoVShaderLoader).Assembly;
                string resourceName = FindBundleResourceName(asm);
                if (string.IsNullOrEmpty(resourceName))
                {
                    StatusMessage = $"Встроенный ресурс '*{BundleResourceSuffix}' не найден в DLL";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                byte[] bundleBytes;
                using (Stream stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        StatusMessage = $"Не удалось открыть поток ресурса '{resourceName}'";
                        logger?.LogError(StatusMessage);
                        return false;
                    }

                    using (var ms = new MemoryStream())
                    {
                        stream.CopyTo(ms);
                        bundleBytes = ms.ToArray();
                    }
                }

                _bundle = AssetBundle.LoadFromMemory(bundleBytes);
                if (_bundle == null)
                {
                    StatusMessage = "AssetBundle.LoadFromMemory вернул null";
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
                    if (allShaders != null && allShaders.Length > 0)
                        shader = allShaders[0];
                }

                if (shader == null)
                {
                    StatusMessage = $"Шейдер '{TargetShaderName}' не найден внутри AssetBundle";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                FoVShader = shader;
                IsSupported = shader.isSupported;
                if (!IsSupported)
                {
                    StatusMessage = $"Шейдер '{shader.name}' не поддерживается данным GPU/API";
                    logger?.LogError(StatusMessage);
                    return false;
                }

                StatusMessage = $"OK ({shader.name})";
                logger?.LogInfo($"Loaded FoV shader '{shader.name}' from '{resourceName}' ({bundleBytes.Length} bytes).");
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Ошибка загрузки шейдера: {ex.Message}";
                logger?.LogError($"Failed to load FoV shader bundle: {ex}");
                return false;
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
