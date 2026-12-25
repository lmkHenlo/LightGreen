using System;

namespace LightGreen.Core
{
    /// <summary>
    /// Pure GPU policy and threshold rules kept free of scene/URP runtime state so every gate can be verified
    /// offline by <c>tests/Tests.cs</c>.
    /// </summary>
    internal static class GpuPolicy
    {
        /// <summary>
        /// Minimum render queue included in <c>GrassFreeDepth</c>'s opaque depth pass: excludes Background sky
        /// domes (1000..1001) while covering all opaque geometry (&gt;= 2000).
        /// </summary>
        internal const int GrassFreeDepthMinQueue = 1500;

        /// <summary>Routes <c>AOQuality.Low</c> (tier 0) to lightweight HTrace SSAO (zero motion-vector passes).</summary>
        internal static bool UseSsaoForQuality(int qualityTier) => qualityTier <= 0;

        /// <summary>Number of GTAO spatial box filter passes: 1 on Medium, 2 on High.</summary>
        internal static int GtaoBoxPassCount(int qualityTier) => qualityTier >= 2 ? 2 : 1;

        /// <summary>
        /// True when LightGreen's active GTAO (with SimpleRejection) drives a gameplay camera, allowing HTrace's
        /// redundant MSAA object motion-mask and motion-delta passes to be skipped while keeping URP's 1x motion vectors.
        /// </summary>
        internal static bool ShouldSkipHTraceObjectMotionPasses(bool aoActive, bool useSimpleRejection, bool isGameCamera) =>
            aoActive && useSimpleRejection && isGameCamera;

        /// <summary>
        /// True when LightGreen's AfterOpaque AO is active so global <c>_SCREEN_SPACE_OCCLUSION</c> can be suppressed
        /// during the opaque Forward+ pass (avoiding dummy white-texture fetches across all opaque fragments).
        /// </summary>
        internal static bool ShouldSuppressScreenSpaceOcclusion(bool aoActive, bool afterOpaque) =>
            aoActive && afterOpaque;

        /// <summary>
        /// Maximum 2D skyline textures kept in VRAM: 2 while a crossfade or async load is in flight, and 1 once
        /// settled so superseded 8K/16K panoramas are evicted immediately after crossfade completes.
        /// </summary>
        internal static int SkylineCacheLimit(bool crossfading, bool loadPending) =>
            (crossfading || loadPending) ? 2 : 1;

        /// <summary>
        /// True when <c>SkylineSystem.Restore()</c> should free cached skyline textures from VRAM (leaving a hole,
        /// disabling LightGreen in config, or setting Skyline to Off). Returns <c>false</c> during mid-hole <c>F8</c>
        /// view-mode cycling so toggling back is instantaneous without disk re-decoding.
        /// </summary>
        internal static bool ShouldReleaseSkylineCache(bool inHole, bool modEnabled, bool skylineOff) =>
            !inHole || !modEnabled || skylineOff;
    }
}
