using System;
using UnityEngine;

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

        internal const float ShadowMinIntensity = 1.5f;
        internal const float ShadowMaxDistanceSq = 50f * 50f;
        internal const float ItemBoxDarkStart = 0.08f;
        internal const float ItemBoxDarkFull = 0.25f;
        internal const int VrSunShadowMaxResolution = 2048;
        internal const float VrSunShadowMaxDistance = 150f;
        internal const int VrLightPoolCap = 12;

        /// <summary>
        /// True when a light lies strictly behind the camera and its illumination radius does not reach the camera.
        /// </summary>
        internal static bool IsBehindCameraOutsideRange(Vector3 camForward, Vector3 toLight, float distSq, float range)
        {
            if (distSq <= range * range) return false;
            return Vector3.Dot(camForward, toLight) < 0f;
        }

        /// <summary>
        /// Gates URP additional-light shadow slots: disabled on <see cref="Biome.City"/> (where <c>Custom/ToonShader</c>
        /// has 0 compiled <c>_ADDITIONAL_LIGHT_SHADOWS</c> variants), disabled in VR, and restricted to bright nearby
        /// in-view lights so dim fading flashes or behind-camera lights never rasterize 6 cubemap faces.
        /// </summary>
        internal static bool AllowAdditionalLightShadow(
            Biome biome, bool vr, bool requested, float intensity, float distSq, bool behindOutsideRange)
        {
            if (!requested || vr || biome == Biome.City || behindOutsideRange) return false;
            return intensity >= ShadowMinIntensity && distSq <= ShadowMaxDistanceSq;
        }

        /// <summary>
        /// Smoothly fades item-box dynamic point lights off in bright daylight (where their subtle glow is invisible
        /// against sunlight, saving up to 24 daytime Forward+ lights) while keeping full brightness at twilight/night.
        /// </summary>
        internal static float ItemBoxDaylightScale(float darkness)
        {
            if (darkness <= ItemBoxDarkStart) return 0f;
            if (darkness >= ItemBoxDarkFull) return 1f;
            return (darkness - ItemBoxDarkStart) / (ItemBoxDarkFull - ItemBoxDarkStart);
        }

        /// <summary>
        /// Caps LightGreen's own sun shadow override in VR (<c>2048 px / 150 m</c>) while preserving <c>0</c>
        /// (game default) and any user values already below the cap.
        /// </summary>
        internal static void CapSunShadowOverride(
            int configuredRes, float configuredDist, bool vr, out int cappedRes, out float cappedDist)
        {
            if (!vr)
            {
                cappedRes = configuredRes;
                cappedDist = configuredDist;
                return;
            }
            cappedRes = configuredRes > 0 ? Math.Min(configuredRes, VrSunShadowMaxResolution) : 0;
            cappedDist = configuredDist > 0f ? Math.Min(configuredDist, VrSunShadowMaxDistance) : 0f;
        }

        /// <summary>Active pooled light count cap: 12 in VR, full desktop size otherwise.</summary>
        internal static int EffectiveLightPoolSize(int desktopSize, bool vr) =>
            vr ? Math.Min(desktopSize, VrLightPoolCap) : desktopSize;

        /// <summary>
        /// Splits mirrored (negative-X) footsteps into batch 1 (<c>renderer.flip.x = 1</c>) and unmirrored footsteps
        /// into batch 0 so all lingering footprints render in at most 2 draw calls without negative-scale culling bugs.
        /// </summary>
        internal static int FootprintBatchIndex(float scaleX) => scaleX < 0f ? 1 : 0;

        /// <summary>
        /// Computes strictly positive world-space particle size from <c>VfxManager</c>'s <paramref name="worldScale"/>
        /// (treating <c>x == 0</c> as <see cref="Vector3.one"/> to match <c>VfxManager.PlayPooledVfxLocalOnlyInternal</c>)
        /// multiplied by the footprint prefab's template size.
        /// </summary>
        internal static Vector3 FootprintEmitSize(Vector3 worldScale, Vector3 templateSize)
        {
            Vector3 s = worldScale.x == 0f ? Vector3.one : worldScale;
            return new Vector3(
                Mathf.Abs(s.x * templateSize.x),
                Mathf.Abs(s.y * templateSize.y),
                Mathf.Abs(s.z * templateSize.z));
        }

        /// <summary>Number of oldest batched footprints to fade when total live particles exceed <paramref name="cap"/>.</summary>
        internal static int FootprintTrimCount(int totalLive, int cap)
        {
            int safeCap = Math.Max(0, cap);
            return totalLive > safeCap ? totalLive - safeCap : 0;
        }

        /// <summary>
        /// Minimum distance between consecutive <c>AraTrail</c> vertices scaled gently with lingering duration
        /// (0.12 m floor, 0.16 m at default 20 s, 0.30 m ceiling at 120 s) to cut per-frame dynamic mesh uploads.
        /// </summary>
        internal static float TireMinVertexDistance(float seconds) =>
            Mathf.Clamp(seconds * 0.008f, 0.12f, 0.30f);

        /// <summary>
        /// True when a <c>TerrainExplosionDecal</c> has already completed its frame-1 height snap and static material
        /// binding and its fade timer has settled (<c>&lt;= 0</c>), allowing per-frame <c>Update</c> to skip completely.
        /// </summary>
        internal static bool ShouldSkipDecalUpdate(bool initialized, float timer) =>
            initialized && timer <= 0f;

        /// <summary>
        /// True when effective Bloom is active on the current hole, so enabling <c>ScreenSpaceLensFlare</c> will not
        /// force a wasted 16-blit 6-mip Bloom pyramid that <c>UberPost</c> subsequently multiplies by zero.
        /// </summary>
        internal static bool HasActiveBloomForFlare(float courseBloom, float nightBloom, float filterBloom) =>
            courseBloom > 0.001f || nightBloom > 0.01f || filterBloom > 0.001f;

        /// <summary>
        /// URP 17 additional-light shadow resolution tier index (<c>0</c> = Low for brief Point flashes, <c>1</c> =
        /// Medium for persistent Spot lights; always in <c>[0, 2]</c> and never <c>Custom (-1)</c> which requires
        /// Built-in RP's <c>Light.shadowResolution</c> enum setter).
        /// </summary>
        internal static int AdditionalLightShadowResolutionTier(bool isSpot) => isSpot ? 1 : 0;

        /// <summary>
        /// Unity's <c>ParticleSystem.EmitParams.rotation3D</c> applies negated Euler angles (<c>-euler</c>) in its
        /// orientation matrix; negating here preserves exact world heading and slope alignment.
        /// </summary>
        internal static Vector3 FootprintEmitRotation3D(Vector3 euler) =>
            new Vector3(-euler.x, -euler.y, -euler.z);

        /// <summary>
        /// Composes one local-transform step from a child toward an ancestor without reading runtime world transforms
        /// (immune to reflected negative-X root scale during right-foot template capture).
        /// </summary>
        internal static void ComposeChildStep(
            Vector3 curPos, Quaternion curRot,
            Vector3 parentLocalPos, Quaternion parentLocalRot, Vector3 parentLocalScale,
            out Vector3 nextPos, out Quaternion nextRot)
        {
            nextPos = parentLocalPos + parentLocalRot * Vector3.Scale(parentLocalScale, curPos);
            nextRot = parentLocalRot * curRot;
        }

        /// <summary>
        /// Mono <c>GeometryUtility.CalculateFrustumPlanes(cam)</c> is narrower than wide-FOV VR stereo eye frustums;
        /// run mono frustum culling on desktop only.
        /// </summary>
        internal static bool ShouldFrustumCullTrail(bool cameraStereoEnabled, bool vrRunning) =>
            !cameraStereoEnabled && !vrRunning;

        /// <summary>Runtime Harmony optimization patches stand down cleanly when <c>[1. General] Enabled = false</c>.</summary>
        internal static bool ShouldRunRuntimePatch(bool modEnabled) => modEnabled;
    }
}
