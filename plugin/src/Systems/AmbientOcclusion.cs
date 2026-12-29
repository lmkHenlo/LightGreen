using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HTraceAO.Rendering.Shared.Data.Profile;
using HTraceAO.Rendering.Shared.Data.Public;
using HTraceAO.Rendering.Shared.Globals;
using HTraceAO.Rendering.URP.Infrastructure;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;
using AOMode = HTraceAO.Rendering.Shared.Globals.AmbientOcclusionMode;
using AOInjection = HTraceAO.Rendering.Shared.Globals.URPInjectionPoint;
using AOResolution = HTraceAO.Rendering.Shared.Globals.GTAOResolutionMode;
using AODenoising = HTraceAO.Rendering.Shared.Globals.GTAODenoisingMode;
using AOTracing = HTraceAO.Rendering.Shared.Globals.GTAOTracingMode;
using AODebugGTAO = HTraceAO.Rendering.Shared.Globals.DebugModeGTAO;
using AODebugSSAO = HTraceAO.Rendering.Shared.Globals.DebugModeSSAO;
using AOSpatialFilter = HTraceAO.Rendering.Shared.Globals.SpatialFilterType;

namespace LightGreen.Systems
{
    /// <summary>
    /// Ambient occlusion on every course. The game's renderer already has HTrace AO, driven by volumes, but only
    /// the Snow courses turn it on (screen-space AO, faint). This adds a global volume that turns it on everywhere
    /// as GTAO (horizon-based, at the resolution Quality.AmbientOcclusionQuality picks, denoised over time), laid
    /// over the image after opaque objects are drawn by HTrace's own composition. Off in VR.
    ///
    /// After opaque objects, HTrace rebuilds normals from the depth URP already has, so there is no second draw of
    /// the scene (drawing it before opaque objects made HTrace ask for a depth-and-normals prepass, the whole scene
    /// drawn twice). The price is that it darkens lit and shaded sides alike, so the intensity is kept low.
    ///
    /// HTrace still turns URP's screen-space occlusion keyword on and leaves its AO texture bound after compositing,
    /// so the next frame's Lit and terrain materials would read last frame's AO and darken twice. Before each camera
    /// renders, that texture is set back to white while this is on.
    ///
    /// HTrace works the occlusion out from a depth drawn without the
    /// grass blades (<see cref="GrassFreeDepth"/>), so open grass doesn't speckle.
    /// </summary>
    internal sealed class AmbientOcclusion : IFeature
    {
        /// <summary>Above LightGreen's other volumes and the courses' own (1,000), below underwater (9,000).</summary>
        private const float Priority = 2002f;

        /// <summary>HTrace AO's intensity at strength 1 (its own default is 2; the Snow courses use 0.275 screen-space AO).</summary>
        private const float TunedIntensity = 0.5f;

        /// <summary>How far, in metres, a surface looks for what occludes it.</summary>
        private const float Radius = 1f;

        private static readonly int OcclusionTextureId = Shader.PropertyToID("_ScreenSpaceOcclusionTexture");
        private static readonly ProfilingSampler MotionBindSampler = new ProfilingSampler("LightGreen HTrace Motion Bind");
        private static bool _suppressSso;
        private static bool _skipObjectMotion;

        private readonly GrassToggle _grass;
        private GameObject _root;
        private UnityEngine.Rendering.Volume _volume;
        private VolumeProfile _profile;
        private HTraceAOVolume _ao;
        private bool _hooked;
        private AOQuality? _loggedQuality;
        private bool _aoConfigured;
        private float _appliedIntensity = -1f;
        private AOQuality _appliedQuality;

        internal AmbientOcclusion(GrassToggle grass) => _grass = grass;

        public string Name => "Ambient occlusion";

        public void Apply()
        {
            BiomePreset biome = PresetStore.ForBiome(GameEvents.CurrentBiome);
            float s = Settings.AmbientOcclusion.Value * Mathf.Max(0f, biome.ambientOcclusion);
            if (!GameEvents.InHole || s <= 0f || Vr.IsRunning)
            {
                Restore();
                return;
            }

            EnsureVolume();
            AOQuality quality = Settings.AmbientOcclusionQuality.Value;
            float intensity = Mathf.Clamp(TunedIntensity * s, 0f, 4f);
            if (!_aoConfigured)
            {
                _aoConfigured = true;
                _ao.Enable.Override(true);
                _ao.InjectionPoint.Override(AOInjection.AfterOpaque);
                _ao.DirectLightingOcclusion.Override(0f);
                // Explicitly override shared AO fields that vanilla course volumes (priority 1000) override so they don't bleed through.
                _ao.Fadeout.Override(100f);
                ApplyQuality(quality);
                _appliedQuality = quality;
                _ao.Intensity.Override(intensity);
                _appliedIntensity = intensity;
            }
            else
            {
                if (quality != _appliedQuality)
                {
                    ApplyQuality(quality);
                    _appliedQuality = quality;
                }
                if (!Mathf.Approximately(intensity, _appliedIntensity))
                {
                    _ao.Intensity.Override(intensity);
                    _appliedIntensity = intensity;
                }
            }
            _suppressSso = true;
            _skipObjectMotion = !GpuPolicy.UseSsaoForQuality((int)quality);
            if (!_volume.enabled) _volume.enabled = true;
            if (quality != _loggedQuality)
            {
                // Once, and when the quality changes; not on every ToggleKey press.
                _loggedQuality = quality;
                Plugin.Log.LogInfo($"Ambient occlusion: on, {_loggedQuality} quality.");
            }

            Hook(true);
            // When grass blades are hidden (either by Shading.Grass = false or the game's Grass Quality = Off),
            // URP's own camera depth already has no grass, so skip the extra depth pass.
            bool grassHidden = (_grass != null && _grass.Hidden) || VanillaGrassOff();
            GrassFreeDepth.ForOcclusion(!grassHidden);
            if (grassHidden) GrassFreeDepth.ReleaseDepths();
        }

        /// <summary>
        /// Resolution, slices and steps. The main pass costs about pixels x slices x steps; HTrace's own default is
        /// full resolution, 2 x 16. Half computes every other column, Quarter every other column and row, and the
        /// spatial and temporal denoiser fills in.
        /// </summary>
        private void ApplyQuality(AOQuality quality)
        {
            int tier = (int)quality;
            if (GpuPolicy.UseSsaoForQuality(tier))
            {
                // Low tier uses lightweight HTrace SSAO (zero motion-vector passes, zero GTAO temporal RTs).
                _ao.AmbientOcclusionMode.Override(AOMode.SSAO);
                _ao.ReconstructNormals.Override(false);
                _ao.DebugModeSSAO.Override(AODebugSSAO.None);
                _ao.Radius.Override(2);
                _ao.Thickness.Override(0.35f);
                _ao.SSAOExcludeCasting.Override(default);
                _ao.SSAOExcludeReceiving.Override(default);
                return;
            }

            _ao.AmbientOcclusionMode.Override(AOMode.GTAO);
            _ao.ReconstructNormals.Override(true);
            _ao.GTAOWorldSpaceRadius.Override(Radius);
            _ao.GTAODenoising.Override(AODenoising.SpatioTemporal);
            _ao.DebugModeGTAO.Override(AODebugGTAO.None);
            _ao.GTAOTracingMode.Override(AOTracing.HorizonSearch);
            _ao.GTAOThickness.Override(0.2f);
            _ao.GTAOScreenSpaceRadius.Override(25);
            _ao.GTAOSampleCountTemporal.Override(8);
            _ao.GTAOUseSimpleRejection.Override(true);
            _ao.GTAOSpatialFilterType.Override(AOSpatialFilter.Box);
            _ao.GTAOBoxPassCount.Override(GpuPolicy.GtaoBoxPassCount(tier));
            _ao.GTAOExcludeCasting.Override(default);
            _ao.GTAOExcludeReceiving.Override(default);
            _ao.GTAOResolution.Override(quality == AOQuality.High ? AOResolution.Full : AOResolution.Half);
            _ao.GTAOSliceCount.Override(2);
            _ao.GTAOStepCount.Override(16);
        }

        /// <summary>Hands ambient occlusion back to the courses' own volumes.</summary>
        public void Restore()
        {
            _suppressSso = false;
            _skipObjectMotion = false;
            if (_volume != null && _volume.enabled) _volume.enabled = false;
            bool wasHooked = _hooked;
            Hook(false);
            if (wasHooked) Shader.SetGlobalTexture(OcclusionTextureId, Texture2D.whiteTexture);
            GrassFreeDepth.ForOcclusion(false);
            if (!GameEvents.InHole || Settings.AmbientOcclusion.Value <= 0f || Vr.IsRunning)
                GrassFreeDepth.ReleaseDepths();
        }

        private void Hook(bool on)
        {
            if (on == _hooked) return;
            if (on) RenderPipelineManager.beginCameraRendering += ClearOcclusionTexture;
            else RenderPipelineManager.beginCameraRendering -= ClearOcclusionTexture;
            _hooked = on;
        }

        /// <summary>No occlusion for materials that sample URP's AO texture while lighting (see the class summary).</summary>
        private static void ClearOcclusionTexture(ScriptableRenderContext context, Camera camera)
        {
            Shader.SetGlobalTexture(OcclusionTextureId, Texture2D.whiteTexture);
        }

        internal void Destroy()
        {
            Restore();
            GrassFreeDepth.Destroy();
            if (_root != null) Object.Destroy(_root);
            if (_profile != null)
            {
                foreach (VolumeComponent component in _profile.components)
                    if (component != null) Object.Destroy(component);
                Object.Destroy(_profile);
            }
            _root = null;
            _profile = null;
            _aoConfigured = false;
            _appliedIntensity = -1f;
            _grassQualityBroken = false;
        }

        private static bool _grassQualityBroken;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadVanillaGrassOff() =>
            GameSettings.IsInitialized && GameSettings.All?.Graphics?.GrassQuality == GameSettings.GraphicsSettings.Quality.Off;

        private static bool VanillaGrassOff()
        {
            if (_grassQualityBroken) return false;
            try
            {
                return ReadVanillaGrassOff();
            }
            catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
            {
                _grassQualityBroken = true;
                CoreLog.FailedOnce("ao:grassquality", "Couldn't read the game's Grass quality setting", e);
                return false;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureVolume()
        {
            if (_root != null) return;
            _root = new GameObject("LightGreen ambient occlusion") { hideFlags = HideFlags.DontSave };
            Object.DontDestroyOnLoad(_root);

            _profile = ScriptableObject.CreateInstance<VolumeProfile>();
            _profile.hideFlags = HideFlags.DontSave;
            _ao = _profile.Add<HTraceAOVolume>();

            _volume = _root.AddComponent<UnityEngine.Rendering.Volume>();
            _volume.isGlobal = true;
            _volume.priority = Priority;
            _volume.weight = 1f;
            _volume.sharedProfile = _profile;
            _volume.enabled = false;
        }

        /// <summary>
        /// Suppresses HTrace's global <c>_SCREEN_SPACE_OCCLUSION</c> keyword during the opaque Forward+ pass when
        /// LightGreen's AfterOpaque AO is active (HTrace's AfterOpaque composition pass does not read that keyword).
        /// </summary>
        [HarmonyPatch(typeof(HTraceAORendererFeature), "AddRenderPasses")]
        internal static class RendererFeaturePatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Ambient occlusion keyword hook");

            private static void Postfix()
            {
                if (Guard.Broken || !_suppressSso) return;
                try
                {
                    HTraceAOProfile profile = HTraceAOSettings.ActiveProfile;
                    bool afterOpaque = profile != null && profile.GeneralSettings.InjectionPoint == AOInjection.AfterOpaque;
                    if (!GpuPolicy.ShouldSuppressScreenSpaceOcclusion(_suppressSso, afterOpaque)) return;
                    Shader.DisableKeyword(HShaderParams._SCREEN_SPACE_OCCLUSION);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        private sealed class MotionBindData
        {
            internal TextureHandle MotionVectorsTexture;
        }

        /// <summary>
        /// Under SimpleRejection GTAO, binds URP's 1x camera/object motion vector texture and black mask/delta
        /// fallbacks without running HTrace's two MSAA-multiplied object motion raster passes.
        /// </summary>
        [HarmonyPatch]
        internal static class MotionVectorsPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Ambient occlusion motion vectors hook");

            private static MethodBase TargetMethod()
            {
                Type pass = AccessTools.TypeByName("HTraceAO.Rendering.URP.Passes.MotionVectorsPassURP");
                return pass == null ? null : AccessTools.Method(pass, "RecordRenderGraph");
            }

            private static bool Prefix(ScriptableRenderPass __instance, RenderGraph renderGraph, ContextContainer frameData)
            {
                if (Guard.Broken || !_skipObjectMotion) return true;
                try
                {
                    UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                    HTraceAOProfile profile = HTraceAOSettings.ActiveProfile;
                    bool useSimpleRejection = profile != null &&
                                              profile.GeneralSettings.AmbientOcclusionMode == AOMode.GTAO &&
                                              profile.GTAOSettings.UseSimpleRejection;
                    if (!GpuPolicy.ShouldSkipHTraceObjectMotionPasses(_skipObjectMotion, useSimpleRejection,
                            isGameCamera: cameraData.cameraType == CameraType.Game && !PlanarReflections.IsReflectionCamera(cameraData.camera)))
                        return true;
                    UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                    __instance.ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion);
                    TextureHandle motionVectorColor = resourceData.motionVectorColor;
                    using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass<MotionBindData>(
                               "LightGreen HTrace Motion Bind", out MotionBindData data, MotionBindSampler))
                    {
                        builder.AllowGlobalStateModification(true);
                        builder.AllowPassCulling(false);
                        if (motionVectorColor.IsValid()) builder.UseTexture(in motionVectorColor, AccessFlags.Read);
                        data.MotionVectorsTexture = motionVectorColor;
                        builder.SetRenderFunc((MotionBindData d, UnsafeGraphContext context) =>
                        {
                            CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                            if (d.MotionVectorsTexture.IsValid())
                            {
                                try { cmd.SetGlobalTexture(HShaderParams.g_HTraceMotionVectors, d.MotionVectorsTexture); }
                                catch (InvalidOperationException) { cmd.SetGlobalTexture(HShaderParams.g_HTraceMotionVectors, Texture2D.blackTexture); }
                            }
                            else
                            {
                                cmd.SetGlobalTexture(HShaderParams.g_HTraceMotionVectors, Texture2D.blackTexture);
                            }
                            cmd.SetGlobalTexture(HShaderParams.g_HTraceMotionMask, Texture2D.blackTexture);
                            cmd.SetGlobalTexture(HShaderParams.g_HTraceMotionDelta, Texture2D.blackTexture);
                        });
                    }
                    return false;
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                    return true;
                }
            }
        }
    }
}
