using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>
    /// Pure color sanitization, override eligibility, and exact comparison helpers for LightGreen's airborne golf ball
    /// trail color override (<c>[4. Weather &amp; Trails]</c> <c>BallTrailColorEnabled</c>, <c>BallTrailColor</c>,
    /// <c>BallTrailOwnOnly</c>, <c>BallTrailOverrideTeam</c>). Tested offline without Unity runtime dependencies.
    /// </summary>
    internal static class BallTrailColorMath
    {
        /// <summary>Default trail color when enabled: LightGreen's signature mint (<c>#A8DCABFF</c>).</summary>
        internal static readonly Color DefaultColor = new Color(168f / 255f, 220f / 255f, 171f / 255f, 1f);

        /// <summary>Clamps each sRGB channel to <c>[0, 1]</c>, replacing NaN/Infinity with safe defaults.</summary>
        internal static Color SanitizeColor(Color c) => new Color(
            SanitizeChannel(c.r, 1f),
            SanitizeChannel(c.g, 1f),
            SanitizeChannel(c.b, 1f),
            SanitizeChannel(c.a, 1f));

        private static float SanitizeChannel(float v, float fallback) =>
            float.IsNaN(v) || float.IsInfinity(v) ? fallback : Mathf.Clamp01(v);

        /// <summary>
        /// Determines whether a ball's airborne trail should be overridden based on toggle state,
        /// own-ball-only filtering, and team-color preservation.
        /// </summary>
        internal static bool ShouldOverride(
            bool enabled, bool ownOnly, bool isLocalBall, bool overrideTeam, bool hasTeamColor)
        {
            if (!enabled) return false;
            if (ownOnly && !isLocalBall) return false;
            if (hasTeamColor && !overrideTeam) return false;
            return true;
        }

        /// <summary>True when two sRGB colors match to 8-bit channel precision.</summary>
        internal static bool SameColor(Color a, Color b)
        {
            Color32 ca = a;
            Color32 cb = b;
            return ca.r == cb.r && ca.g == cb.g && ca.b == cb.b && ca.a == cb.a;
        }

        /// <summary>
        /// True when a team color update transitioned an overridden trail back to vanilla/team colors, so alive
        /// particles must be retinted to the updated stock color immediately.
        /// </summary>
        internal static bool ShouldRetintLiveParticlesToStock(bool wasOverridden, bool nowOverridden) =>
            wasOverridden && !nowOverridden;

        /// <summary>
        /// True when <c>ProjectileTrail.Initialize</c> (called during <c>Hittable.Awake</c>, before <c>Start</c>'s
        /// <c>SetTeam</c>) may track and snapshot a ball trail immediately. When <c>TeamPatch</c> is unavailable,
        /// tracking is deferred to post-<c>Start</c> <c>Apply</c> so temporary Awake white never overwrites team color.
        /// </summary>
        internal static bool ShouldTrackAtInit(bool teamHookLive) => teamHookLive;
    }
}
