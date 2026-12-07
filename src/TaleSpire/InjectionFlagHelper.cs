using System;
using BepInEx;
using BepInEx.Logging;
using TMPro;
using TSDynamicFoV.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TSDynamicFoV.TaleSpire
{
    /// <summary>
    /// Built-in standalone replacement for SetInjectionFlagPlugin:
    /// marks AppStateManager.UsingCodeInjection = true and displays the mod entry on the Login screen.
    /// </summary>
    public static class InjectionFlagHelper
    {
        private const string LoginSceneName = "Login";
        private const string CopyrightTextObjectName = "Copyright Text";

        private static ManualLogSource _logger;
        private static string _modName;
        private static string _modVersion;
        private static TMP_Text _loginText;
        private static bool _addedHeader;

        public static bool IsInitialized { get; private set; }

        public static void Initialize(BaseUnityPlugin plugin, ManualLogSource logger)
        {
            if (IsInitialized)
                return;

            _logger = logger;
            IsInitialized = true;

            try
            {
                AppStateManager.UsingCodeInjection = true;
                _logger?.LogInfo("Set AppStateManager.UsingCodeInjection = true.");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Failed to set AppStateManager.UsingCodeInjection: {ex.Message}");
            }

            BepInPlugin metadata = plugin?.Info?.Metadata;
            _modName = !string.IsNullOrWhiteSpace(metadata?.Name)
                ? metadata.Name.Trim()
                : Plugin.PluginName;
            _modVersion = metadata?.Version != null
                ? metadata.Version.ToString()
                : Plugin.PluginVersion;

            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;

            try
            {
                Scene activeScene = SceneManager.GetActiveScene();
                if (string.Equals(activeScene.name, LoginSceneName, StringComparison.Ordinal))
                    TryApplyLoginBadge(activeScene);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Failed to inspect active scene for login badge: {ex.Message}");
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (string.Equals(scene.name, LoginSceneName, StringComparison.Ordinal))
                TryApplyLoginBadge(scene);
        }

        private static void OnSceneUnloaded(Scene scene)
        {
            if (string.Equals(scene.name, LoginSceneName, StringComparison.Ordinal))
            {
                _loginText = null;
                _addedHeader = false;
            }
        }

        private static void TryApplyLoginBadge(Scene scene)
        {
            try
            {
                TMP_Text[] texts = UnityEngine.Object.FindObjectsOfType<TMP_Text>(true);
                if (texts == null)
                    return;

                TMP_Text target = null;
                for (int i = 0; i < texts.Length; i++)
                {
                    TMP_Text candidate = texts[i];
                    if (candidate != null &&
                        candidate.gameObject.scene == scene &&
                        string.Equals(candidate.name, CopyrightTextObjectName, StringComparison.Ordinal))
                    {
                        target = candidate;
                        break;
                    }
                }

                if (target == null)
                    return;

                if (_loginText != target)
                {
                    _loginText = target;
                    _addedHeader = false;
                }

                string updated = LoginModListFormatter.AppendModEntry(
                    target.text,
                    _modName,
                    _modVersion,
                    out bool addedHeader,
                    out bool modified);

                if (modified)
                {
                    target.text = updated;
                    if (addedHeader)
                        _addedHeader = true;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Failed to apply login screen mod badge: {ex.Message}");
            }
        }

        public static void Shutdown()
        {
            if (!IsInitialized)
                return;

            try
            {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Failed to unsubscribe scene hooks during InjectionFlagHelper shutdown: {ex.Message}");
            }

            try
            {
                if (_loginText != null)
                {
                    string cleaned = LoginModListFormatter.RemoveModEntry(
                        _loginText.text,
                        _modName,
                        _modVersion,
                        _addedHeader);

                    if (!string.Equals(_loginText.text, cleaned, StringComparison.Ordinal))
                        _loginText.text = cleaned;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning($"Failed to remove login screen mod badge: {ex.Message}");
            }

            _loginText = null;
            _addedHeader = false;
            _modName = null;
            _modVersion = null;
            _logger = null;
            IsInitialized = false;
        }
    }
}
