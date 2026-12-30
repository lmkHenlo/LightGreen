using UnityEngine;

namespace LightGreen.Core
{
    /// <summary>
    /// Pure color sanitization, duration/maxParticles/rescaling math, override eligibility, and hook/emitter safety
    /// helpers for LightGreen's airborne golf ball trail customization (<c>[4. Weather &amp; Trails]</c>
    /// <c>BallTrailColorEnabled</c>, <c>BallTrailColor</c>, <c>BallTrailOwnOnly</c>, <c>BallTrailOverrideTeam</c>,
    /// <c>BallTrailSeconds</c>). Tested offline without Unity runtime dependencies.
    /// </summary>
    internal static class BallTrailColorMath
    {
        /// <summary>Default trail color when enabled: LightGreen's signature mint (<c>#A8DCABFF</c>).</summary>
        internal static readonly Color DefaultColor = new Color(168f / 255f, 220f / 255f, 171f / 255f, 1f);

        /// <summary>Vanilla <c>Basic Trail Taper</c> particle lifetime in seconds.</summary>
        internal const float VanillaSeconds = 0.75f;
        internal const float MinSeconds = 0f;
        internal const float MaxSeconds = 15f;
        internal const float HiddenThreshold = 0.005f;
        internal const int MaxParticlesCap = 2048;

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

        internal static float SanitizeSeconds(float seconds) =>
            float.IsNaN(seconds) || float.IsInfinity(seconds) ? VanillaSeconds : Mathf.Clamp(seconds, MinSeconds, MaxSeconds);

        internal static bool IsVanillaDuration(float seconds) =>
            Mathf.Abs(SanitizeSeconds(seconds) - VanillaSeconds) < 1e-3f;

        internal static bool IsHiddenDuration(float seconds) =>
            SanitizeSeconds(seconds) <= HiddenThreshold;

        internal static bool SameSeconds(float a, float b) =>
            Mathf.Abs(a - b) < 1e-3f;

        /// <summary>
        /// Ensures long airborne trails have enough ribbon vertex headroom without exceeding <see cref="MaxParticlesCap"/>
        /// (or the prefab's own stock limit if larger).
        /// </summary>
        internal static int TargetMaxParticles(int stockMaxParticles, float seconds)
        {
            int floor = Mathf.Max(1, stockMaxParticles);
            int ceiling = Mathf.Max(floor, MaxParticlesCap);
            int desired = Mathf.CeilToInt(SanitizeSeconds(seconds) * 160f);
            return Mathf.Clamp(desired, floor, ceiling);
        }

        /// <summary>
        /// Proportionally rescales an alive particle's remaining lifetime when trail duration changes mid-flight,
        /// preserving its fade/taper fraction <c>remaining / previousStart</c>.
        /// </summary>
        internal static float RescaleRemainingLife(float remaining, float previousStart, float newStart)
        {
            if (float.IsNaN(newStart) || float.IsInfinity(newStart) || newStart <= 0f) return 0f;
            if (float.IsNaN(remaining) || float.IsInfinity(remaining) || remaining <= 0f) return 0f;
            if (float.IsNaN(previousStart) || float.IsInfinity(previousStart) || previousStart <= 1e-4f)
                return Mathf.Min(remaining, newStart);
            float fraction = Mathf.Clamp01(remaining / previousStart);
            return fraction * newStart;
        }

        /// <summary>
        /// True when transitioning a playing <c>rateOverDistance</c> particle system out of the hidden (<c>0 s</c>)
        /// state so the emitter's previous position is reset before re-enabling emission, preventing a cross-course
        /// catch-up streak across prior travel.
        /// </summary>
        internal static bool ShouldResetEmitterOnUnhide(bool wasHidden, bool isPlaying) =>
            wasHidden && isPlaying;
    }
}
