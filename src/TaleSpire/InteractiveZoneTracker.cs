using System;
using System.Collections.Generic;
using BepInEx.Logging;
using DataModel;
using HarmonyLib;
using UnityEngine;

namespace TSDynamicFoV.TaleSpire
{
    /// <summary>
    /// Tracks zones running interactive Spaghet animations (doors, gates, chests, levers)
    /// from both local clicks and remote network state messages so stationary FoV sources
    /// refresh smoothly while the obstacle animates and once more when it settles.
    /// </summary>
    internal static class InteractiveZoneTracker
    {
        private const double AnimationWindowSeconds = 1.75;
        private const int MaxTrackedZones = 32;

        private struct ActiveZone
        {
            public ulong Code;
            public Bounds Bounds;
            public int TriggerId;
            public double ActiveUntil;
        }

        private static readonly List<ActiveZone> ActiveZones = new List<ActiveZone>(8);
        private static readonly List<Bounds> RecentlySettledBounds = new List<Bounds>(8);
        private static Harmony _harmony;
        private static int _nextTriggerId;

        public static int SettleRevision { get; private set; }

        public static void Initialize(ManualLogSource log)
        {
            if (_harmony != null)
                return;

            try
            {
                _harmony = new Harmony(Plugin.PluginGuid + ".interactives");
                var sendMethod = AccessTools.Method(typeof(Zone), nameof(Zone.SendScriptMessage));
                var receiveMethod = AccessTools.Method(typeof(Zone), nameof(Zone.ReceiveMessage));
                var postfix = new HarmonyMethod(typeof(InteractiveZoneTracker), nameof(OnZoneScriptActivity));

                if (sendMethod != null)
                    _harmony.Patch(sendMethod, postfix: postfix);
                if (receiveMethod != null)
                    _harmony.Patch(receiveMethod, postfix: postfix);
            }
            catch (Exception ex)
            {
                log?.LogWarning($"FoV interactive zone tracking unavailable: {ex.Message}");
            }
        }

        private static void OnZoneScriptActivity(Zone __instance)
        {
            if (__instance == null)
                return;

            double until = Time.unscaledTimeAsDouble + AnimationWindowSeconds;
            Vector3 origin = __instance.Origin;
            var bounds = new Bounds(origin + new Vector3(8f, 8f, 8f), new Vector3(32f, 32f, 32f));
            ulong code = __instance.Code;
            int triggerId = ++_nextTriggerId;

            for (int i = 0; i < ActiveZones.Count; i++)
            {
                if (ActiveZones[i].Code == code)
                {
                    ActiveZones[i] = new ActiveZone
                    {
                        Code = code,
                        Bounds = bounds,
                        TriggerId = triggerId,
                        ActiveUntil = until
                    };
                    return;
                }
            }

            if (ActiveZones.Count >= MaxTrackedZones)
                ActiveZones.RemoveAt(0);

            ActiveZones.Add(new ActiveZone
            {
                Code = code,
                Bounds = bounds,
                TriggerId = triggerId,
                ActiveUntil = until
            });
        }

        public static void Update(double now, out bool settledAny)
        {
            settledAny = false;
            RecentlySettledBounds.Clear();
            for (int i = ActiveZones.Count - 1; i >= 0; i--)
            {
                if (now >= ActiveZones[i].ActiveUntil)
                {
                    RecentlySettledBounds.Add(ActiveZones[i].Bounds);
                    ActiveZones.RemoveAt(i);
                    settledAny = true;
                }
            }

            if (settledAny)
                SettleRevision++;
        }

        public static bool IntersectsSettledZone(in Bounds captureBounds)
        {
            for (int i = 0; i < RecentlySettledBounds.Count; i++)
            {
                if (RecentlySettledBounds[i].Intersects(captureBounds))
                    return true;
            }
            return false;
        }

        public static bool IntersectsActiveZone(in Bounds captureBounds, out int maxTriggerId)
        {
            maxTriggerId = 0;
            bool hit = false;
            for (int i = 0; i < ActiveZones.Count; i++)
            {
                if (ActiveZones[i].Bounds.Intersects(captureBounds))
                {
                    hit = true;
                    if (ActiveZones[i].TriggerId > maxTriggerId)
                        maxTriggerId = ActiveZones[i].TriggerId;
                }
            }
            return hit;
        }

        public static void Clear()
        {
            ActiveZones.Clear();
            RecentlySettledBounds.Clear();
        }

        public static void Shutdown()
        {
            Clear();
            _harmony?.UnpatchSelf();
            _harmony = null;
        }
    }
}
