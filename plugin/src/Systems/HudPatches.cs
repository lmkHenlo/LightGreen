using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// The HUD pieces the game sizes every frame from their distance to the camera, scaled right after it does:
    /// the markers over the hole, balls, teammates and objectives, the name tags, and the pop-up words. Each patch
    /// only multiplies what the game has just set (or sets the marker's scale the game keeps at 1), so with the
    /// [HUD] sizes off they change nothing.
    /// </summary>
    internal static class HudPatches
    {
        /// <summary>Which [HUD] group a marker belongs to, from the game's settings for its kind; null for others.</summary>
        private static HudPart? MarkerPart(WorldspaceIconUi icon)
        {
            if (!WorldspaceIconManager.HasInstance || IconSettings == null) return null;
            WorldspaceIconUiSettings settings = IconSettings(icon);
            if (ReferenceEquals(settings, null)) return null;
            if (ReferenceEquals(settings, WorldspaceIconManager.HoleIconSettings)) return HudPart.HoleMarker;
            if (ReferenceEquals(settings, WorldspaceIconManager.BallIconSettings)) return HudPart.BallMarker;
            if (ReferenceEquals(settings, WorldspaceIconManager.TeammateIconSettings)) return HudPart.TeammateMarkers;
            if (ReferenceEquals(settings, WorldspaceIconManager.ObjectiveIconSettings) ||
                ReferenceEquals(settings, WorldspaceIconManager.BallDispenserIconSettings) ||
                ReferenceEquals(settings, WorldspaceIconManager.HomingWarningIconSettings) ||
                ReferenceEquals(settings, WorldspaceIconManager.BallDeflectionIconSettings) ||
                ReferenceEquals(settings, WorldspaceIconManager.CustomizationMenuIconSettings)) return HudPart.OtherMarkers;
            return null;
        }

        // Looked up without throwing: a game update that renames the field leaves the markers at the game's size
        // (and says so once), rather than failing this class's static setup and every marker with it.
        private static readonly AccessTools.FieldRef<WorldspaceIconUi, WorldspaceIconUiSettings> IconSettings = FindIconSettings();

        private static AccessTools.FieldRef<WorldspaceIconUi, WorldspaceIconUiSettings> FindIconSettings()
        {
            FieldInfo field = AccessTools.Field(typeof(WorldspaceIconUi), "settings");
            if (field != null && typeof(WorldspaceIconUiSettings).IsAssignableFrom(field.FieldType))
                return AccessTools.FieldRefAccess<WorldspaceIconUi, WorldspaceIconUiSettings>(field);
            CoreLog.Source?.LogWarning("HUD: WorldspaceIconUi.settings isn't in this game version; markers keep the game's size.");
            return null;
        }

        private static readonly PatchGuard MarkerGuard = new PatchGuard("HUD markers");
        private static readonly PatchGuard NameTagGuard = new PatchGuard("HUD name tags");
        private static readonly PatchGuard PopupGuard = new PatchGuard("HUD pop-up words");
        private static readonly MethodInfo SetLocalScale = AccessTools.PropertySetter(typeof(Transform), nameof(Transform.localScale));
        private static readonly MethodInfo ApplyNameTagScaleMethod = AccessTools.Method(typeof(HudPatches), nameof(ApplyNameTagScale));
        private static readonly MethodInfo ApplyPopupScaleMethod = AccessTools.Method(typeof(HudPatches), nameof(ApplyPopupScale));
        private static bool _nameTagTranspiled;
        private static bool _popupTranspiled;
        private static readonly HashSet<Transform> ScaledMarkers = new HashSet<Transform>();
        private static int _markerPruneAt = 256;

        internal static bool HasScaledMarkers => ScaledMarkers.Count > 0;

        /// <summary>Puts every scaled worldspace marker back to the game's scale and drops its reference.</summary>
        internal static void RestoreMarkers()
        {
            foreach (Transform transform in ScaledMarkers)
                if (transform != null) transform.localScale = Vector3.one;
            ScaledMarkers.Clear();
            _markerPruneAt = 256;
        }

        /// <summary>Drops destroyed or pooled-inactive markers on hole/biome changes, restoring scale first.</summary>
        internal static void PruneMarkers()
        {
            ScaledMarkers.RemoveWhere(t =>
            {
                if (t == null) return true;
                if (!t.gameObject.activeInHierarchy)
                {
                    t.localScale = Vector3.one;
                    return true;
                }
                return false;
            });
            _markerPruneAt = Math.Max(256, ScaledMarkers.Count * 2);
        }

        /// <summary>The markers: the game sizes them by their rectangle and keeps their scale at 1; this sets the scale.</summary>
        [HarmonyPatch(typeof(WorldspaceIconUi), nameof(WorldspaceIconUi.OnPostPostLateBUpdate))]
        internal static class MarkerPatch
        {
            private static void Postfix(WorldspaceIconUi __instance)
            {
                if (MarkerGuard.Broken) return;
                if (!HudScaler.HasAnyOverrideCached && ScaledMarkers.Count == 0) return;
                try
                {
                    Transform transform = __instance.transform;
                    if (!HudScaler.Active)
                    {
                        if (ScaledMarkers.Count > 0 && ScaledMarkers.Remove(transform)) transform.localScale = Vector3.one;
                        return;
                    }
                    HudPart? part = MarkerPart(__instance);
                    if (part == null) return;
                    float k = HudScaler.Scale(part.Value);
                    if (k == 1f)
                    {
                        if (ScaledMarkers.Count > 0 && ScaledMarkers.Remove(transform)) transform.localScale = Vector3.one;
                        return;
                    }
                    ScaledMarkers.Add(transform);
                    Vector3 cur = transform.localScale;
                    if (cur.x != k || cur.y != k) transform.localScale = new Vector3(k, k, k);
                    if (ScaledMarkers.Count > _markerPruneAt)
                    {
                        ScaledMarkers.RemoveWhere(t => t == null);
                        _markerPruneAt = Math.Max(256, ScaledMarkers.Count * 2);
                    }
                }
                catch (Exception e)
                {
                    MarkerGuard.Fail(e);
                    try { RestoreMarkers(); } catch { /* best-effort restore after patch failure */ }
                }
            }
        }

        public static Vector3 ApplyNameTagScale(Vector3 vanillaScale)
        {
            if (NameTagGuard.Broken || !HudScaler.HasAnyOverrideCached) return vanillaScale;
            try
            {
                float k = HudScaler.Scale(HudPart.NameTags);
                return k == 1f ? vanillaScale : vanillaScale * k;
            }
            catch (Exception e)
            {
                NameTagGuard.Fail(e);
                return vanillaScale;
            }
        }

        public static Vector3 ApplyPopupScale(Vector3 vanillaScale)
        {
            if (PopupGuard.Broken || !HudScaler.HasAnyOverrideCached) return vanillaScale;
            try
            {
                float k = HudScaler.Scale(HudPart.PopupText);
                return k == 1f ? vanillaScale : vanillaScale * k;
            }
            catch (Exception e)
            {
                PopupGuard.Fail(e);
                return vanillaScale;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileScaleAssignment(
            IEnumerable<CodeInstruction> instructions, MethodInfo applyMethod, out bool patched)
        {
            patched = false;
            var list = new List<CodeInstruction>(instructions);
            if (SetLocalScale == null || applyMethod == null) return list;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction code = list[i];
                if ((code.opcode == OpCodes.Callvirt || code.opcode == OpCodes.Call) &&
                    ReferenceEquals(code.operand, SetLocalScale))
                {
                    var call = new CodeInstruction(OpCodes.Call, applyMethod);
                    if (code.labels.Count > 0)
                    {
                        call.labels.AddRange(code.labels);
                        code.labels.Clear();
                    }
                    list.Insert(i, call);
                    i++;
                    patched = true;
                }
            }
            return list;
        }

        /// <summary>
        /// The name tags: the game sets their scale from their distance, in a local function of
        /// OnPostPostLateBUpdate; this multiplies the computed scale before <c>Transform.localScale</c> is written
        /// so stationary/culled tags never double-write <c>localScale</c> and force every-frame <c>Canvas.BuildBatch</c>
        /// rebuilds. Falls back automatically to the Postfix if a future game update changes the IL.
        /// </summary>
        [HarmonyPatch]
        internal static class NameTagPatch
        {
            private const string LocalFunction = "<" + nameof(NameTagUi.OnPostPostLateBUpdate) + ">g__UpdateSize|";

            internal static MethodBase Target()
            {
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(NameTagUi)))
                    if (!method.IsStatic && method.Name.StartsWith(LocalFunction, StringComparison.Ordinal)) return method;
                return null;
            }

            // No such function in this game version: Harmony then patches nothing, and the hook is logged as failed.
            private static bool Prepare() => Target() != null;

            private static MethodBase TargetMethod() => Target();

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                TranspileScaleAssignment(instructions, ApplyNameTagScaleMethod, out _nameTagTranspiled);

            private static void Postfix(NameTagUi __instance)
            {
                if (_nameTagTranspiled || NameTagGuard.Broken) return;
                try
                {
                    float k = HudScaler.Scale(HudPart.NameTags);
                    if (k != 1f) __instance.transform.localScale *= k;
                }
                catch (Exception e)
                {
                    NameTagGuard.Fail(e);
                }
            }
        }

        /// <summary>The pop-up words: scales the computed vector before <c>Transform.localScale</c> assignment.</summary>
        [HarmonyPatch(typeof(TextPopupUi), "UpdateSize")]
        internal static class PopupPatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
                TranspileScaleAssignment(instructions, ApplyPopupScaleMethod, out _popupTranspiled);

            private static void Postfix(TextPopupUi __instance)
            {
                if (_popupTranspiled || PopupGuard.Broken) return;
                try
                {
                    float k = HudScaler.Scale(HudPart.PopupText);
                    if (k != 1f) __instance.transform.localScale *= k;
                }
                catch (Exception e)
                {
                    PopupGuard.Fail(e);
                }
            }
        }
    }
}
