using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace TSDynamicFoV.TaleSpire
{
    /// <summary>
    /// Suppresses TaleSpire's board Escape menu on frames where TSDynamicFoV consumes Escape
    /// to cancel hotkey rebinding, cancel preset renaming, or close the settings window.
    /// </summary>
    internal sealed class MenuEscapeGuard : IDisposable
    {
        private static Func<bool> _suppressEscape;
        private readonly Func<bool> _localSuppressEscape;
        private readonly Harmony _harmony = new Harmony(Plugin.PluginGuid + ".escape");
        private MethodInfo _escapeHandler;

        public MenuEscapeGuard(Func<bool> suppressEscape, ManualLogSource log)
        {
            _localSuppressEscape = suppressEscape;
            _suppressEscape = suppressEscape;
            try
            {
                var escapeHandler = AccessTools.Method(typeof(BoardToolManager), "ControllerManager_OnEscapePress");
                if (escapeHandler != null)
                {
                    _harmony.Patch(escapeHandler, prefix: new HarmonyMethod(typeof(MenuEscapeGuard), nameof(AllowEscapeMenu)));
                    _escapeHandler = escapeHandler;
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning($"FoV Escape suppression hook unavailable: {ex.Message}");
            }
        }

        private static bool AllowEscapeMenu() => _suppressEscape?.Invoke() != true;

        public void Dispose()
        {
            if (ReferenceEquals(_suppressEscape, _localSuppressEscape))
                _suppressEscape = null;
            if (_escapeHandler != null)
            {
                try
                {
                    _harmony.Unpatch(_escapeHandler, HarmonyPatchType.Prefix, _harmony.Id);
                }
                catch
                {
                    // Ignore teardown unpatch errors
                }
                _escapeHandler = null;
            }
        }
    }
}
