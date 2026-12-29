using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// Fixes Super Battle Golf's three built-in <see cref="ScreenSpacePlanarReflections"/> bugs (1-frame
    /// <c>_SsprIndex</c> slice-swapping lag, stale slice indices when the camera dips below an elevated pond, and
    /// cross-hole <c>ActivePlanes</c> leaks) whenever LightGreen is enabled, and provides opt-in true mirrored
    /// planar reflections (<c>[8. Quality] WaterReflectionQuality</c>).
    ///
    /// <para>When planar reflections are active (never in VR), the top 1–2 visible water elevation groups render
    /// through a lightweight mirrored reflection camera onto SBG's built-in clean <c>Secondary Camera Renderer</c>
    /// (index 1, zero fullscreen features; <c>CameraType.Game</c> so URP 17 honours
    /// <see cref="UniversalAdditionalCameraData"/> and clears Renderer 1's pass queue, falling back to
    /// <c>CameraType.Reflection</c> on Renderer 0 if index 1 is absent) during
    /// <c>CameraModuleController.OnPostLateBUpdate</c> (outside SRP), into dedicated intermediate 2D render targets.
    /// A main-camera pass at <c>RenderPassEvent.BeforeRenderingTransparents</c> (after SSPR compute, before
    /// <c>Water 2.0</c>) copies those targets into top slices (<c>31</c>, <c>30</c>) of <c>_SSPRTexResult</c> with
    /// guaranteed <c>alpha = 1</c> using <c>Universal Render Pipeline/Unlit</c> (zero custom shaders). Overflow pools
    /// seamlessly fall back to fixed SSPR slices <c>0..ssprCount-1</c> when SBG's in-game SSR is enabled.</para>
    /// </summary>
    internal sealed class PlanarReflections : IFeature, IMapAware
    {
        private const int MaxPlanarSlots = 2;
        private const int UiLayer = 5;
        private const string UnlitShaderName = "Universal Render Pipeline/Unlit";

        private static readonly int SsprIndexId = Shader.PropertyToID("_SsprIndex");
        private static readonly int SsprPlanesId = Shader.PropertyToID("_SSPR_PLANES");
        private static readonly int SsprCamToWorldId = Shader.PropertyToID("_SSPR_I_V");
        private static readonly int SsprInvProjId = Shader.PropertyToID("_SSPR_I_P");
        private static readonly int SsprTexResultId = Shader.PropertyToID("_SSPRTexResult");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        private static readonly GlobalKeyword FogLinearKeyword = GlobalKeyword.Create("FOG_LINEAR");
        private static readonly GlobalKeyword FogExpKeyword = GlobalKeyword.Create("FOG_EXP");
        private static readonly GlobalKeyword FogExp2Keyword = GlobalKeyword.Create("FOG_EXP2");

        private static readonly ProfilingSampler InvertOnSampler = new ProfilingSampler("LightGreen Planar Invert Culling On");
        private static readonly ProfilingSampler InvertOffSampler = new ProfilingSampler("LightGreen Planar Invert Culling Off");
        private static readonly ProfilingSampler CopyPassSampler = new ProfilingSampler("LightGreen Planar Reflection Copy");
        private static readonly Matrix4x4 UnitOrtho = Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 1f);

        private static readonly int FrameStep = WorkTiming.Step("Water reflections");

        // Cached Harmony field refs into SBG's internal/private SSPR members (lazy-initialized so a future
        // game update never throws TypeInitializationException).
        private static AccessTools.FieldRef<ScreenSpacePlanarReflections, List<SsprPlane>> _refActivePlanes;
        private static AccessTools.FieldRef<ScreenSpacePlanarReflections, Camera> _refSsprCamera;
        private static AccessTools.FieldRef<ScreenSpacePlanarReflections, RenderTexture> _refResultRt;
        private static AccessTools.FieldRef<ScreenSpacePlanarReflections, float[]> _refPlaneHeights;
        private static AccessTools.FieldRef<ScreenSpacePlanarReflections, Vector3Int> _refDispatchCount;
        private static AccessTools.FieldRef<SsprPlaneObject, SsprPlane> _refObjPlane;
        private static AccessTools.FieldRef<SsprPlaneObject, Renderer> _refObjRenderer;
        private static bool _accessorsReady;
        private static bool _accessorsBroken;

        private static PlanarReflections _activeInstance;
        private static bool _cameraHooked;
        private static bool _ssprHooked;
        private static bool _graphicsSettingsBroken;

        private sealed class TrackedPlane
        {
            internal SsprPlaneObject Owner;
            internal Renderer Renderer;
            internal SsprPlane Plane;
            internal bool UsedMpb;
            internal bool HadPriorMpb;
            internal int LastWrittenSlice = int.MinValue;
        }

        private readonly MaterialTuner _materials;
        private readonly List<TrackedPlane> _tracked = new List<TrackedPlane>();
        private readonly HashSet<int> _trackedOwnerIds = new HashSet<int>();
        private readonly HashSet<SsprPlane> _livePlanes = new HashSet<SsprPlane>();
        private readonly List<PlaneCandidate> _candidates = new List<PlaneCandidate>();
        private readonly List<PlanarSlot> _planarSlots = new List<PlanarSlot>(MaxPlanarSlots);
        private readonly List<float> _ssprHeights = new List<float>(PlanarReflectionMath.TotalSlices);
        private readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();
        private int[] _planeSlices = new int[32];
        private readonly Plane[] _frustumPlanes = new Plane[6];

        // Per-pass water self-occlusion suppression scratch (zero per-frame allocs).
        private readonly HashSet<int> _suppressedIds = new HashSet<int>();
        private readonly List<Renderer> _suppressedRenderers = new List<Renderer>();
        private readonly List<bool> _suppressedPrevState = new List<bool>();

        // Owned GPU / Unity resources.
        private GameObject _reflCameraGo;
        private Camera _reflCamera;
        private UniversalAdditionalCameraData _reflUrpData;
        private readonly RenderTexture[] _planarRts = new RenderTexture[MaxPlanarSlots];
        private readonly RenderTexture[] _activeSlotRts = new RenderTexture[MaxPlanarSlots];
        private readonly int[] _activeSliceIndices = new int[MaxPlanarSlots];
        private int _activePlanarCount;
        private readonly Material[] _copyMats = new Material[MaxPlanarSlots];
        private Mesh _quadMesh;
        private bool _loggedMissingUnlit;
        private bool _loggedNoSecondaryRenderer;

        // Render passes.
        private InvertCullingPass _invertOnPass;
        private InvertCullingPass _invertOffPass;
        private PlanarCopyPass _copyPass;
        private bool _pipelineHooked;

        // Runtime state & vanilla restoration bookkeeping.
        private bool _activeThisFrame;
        private bool _planarActiveThisFrame;
        private bool _seededThisHole;
        private int _renderedFrame = -1;
        private bool _renderingPlanar;
        private Camera _lastMainCam;
        private RenderTexture _lastResultRt;
        private bool _capturedStock;
        private int _stockDownscale = 4;
        private bool _stockEnabled;
        private bool _overrodeDownscale;
        private RenderTexture _ownedRt;
        private WaterReflectionQuality? _loggedQuality;

        /// <summary>
        /// True when planar mirror reflections are actively running with valid GPU/camera resources (used by
        /// <see cref="MaterialTuner"/> so <c>_ReflectionFade</c> is lifted only when planar reflections actually work).
        /// </summary>
        internal bool IsPlanarActive => _activeThisFrame && _planarActiveThisFrame;

        /// <summary>
        /// Non-oblique projection matrix for the currently executing planar reflection camera, used by
        /// <see cref="SkylineSystem"/> so oblique far-plane tilting never clips the far-radius 2D sky dome.
        /// </summary>
        internal static Matrix4x4 NonObliqueProjection { get; private set; } = Matrix4x4.identity;

        internal PlanarReflections(MaterialTuner materials) => _materials = materials;

        public string Name => "Water reflections";

        /// <summary>True when <paramref name="camera"/> is LightGreen's mirrored planar reflection camera.</summary>
        internal static bool IsReflectionCamera(Camera camera)
        {
            PlanarReflections inst = _activeInstance;
            return camera != null && inst != null && inst._renderingPlanar && ReferenceEquals(camera, inst._reflCamera);
        }

        /// <summary>
        /// Returns the <see cref="ScriptableRenderer"/> that URP 17 will actually execute and clear for
        /// <paramref name="camera"/>, matching <c>UniversalRenderPipeline.GetRenderer</c> so passes are never
        /// enqueued onto an unexecuted renderer's <c>m_ActiveRenderPassQueue</c>.
        /// </summary>
        internal static ScriptableRenderer ResolveActiveRenderer(Camera camera)
        {
            if (camera == null) return null;
            if (PlanarReflectionMath.UsesAdditionalCameraDataRenderer(camera.cameraType))
            {
                UniversalAdditionalCameraData data = camera.GetUniversalAdditionalCameraData();
                if (data != null && data.scriptableRenderer != null) return data.scriptableRenderer;
            }
            return UniversalRenderPipeline.asset?.scriptableRenderer;
        }

        // ---- Harmony patches ----------------------------------------------------------------------

        internal static void ApplyPatches(Harmony harmony, ManualLogSource log)
        {
            bool startOk = new PatchModule(typeof(SsprPlaneStartPatch), "Hook: Water plane registration").TryApply(harmony, log);
            bool updateOk = new PatchModule(typeof(SsprPlaneUpdatePatch), "Hook: Water plane index sync").TryApply(harmony, log);
            bool beginOk = new PatchModule(typeof(SsprBeginCameraPatch), "Hook: Water SSPR camera pass").TryApply(harmony, log);
            _ssprHooked = startOk && updateOk && beginOk;
            _cameraHooked = new PatchModule(typeof(CameraPostPatch), "Hook: Water reflection camera sync").TryApply(harmony, log);
        }

        internal static void ResetStatics()
        {
            _activeInstance = null;
            _cameraHooked = false;
            _ssprHooked = false;
            _graphicsSettingsBroken = false;
            _accessorsReady = false;
            _accessorsBroken = false;
            _refActivePlanes = null;
            _refSsprCamera = null;
            _refResultRt = null;
            _refPlaneHeights = null;
            _refDispatchCount = null;
            _refObjPlane = null;
            _refObjRenderer = null;
            NonObliqueProjection = Matrix4x4.identity;
        }

        [HarmonyPatch(typeof(SsprPlaneObject), "Start")]
        internal static class SsprPlaneStartPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Water plane registration hook");

            private static void Postfix(SsprPlaneObject __instance)
            {
                if (Guard.Broken || __instance == null) return;
                try
                {
                    _activeInstance?.RegisterPlaneObject(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(SsprPlaneObject), "Update")]
        internal static class SsprPlaneUpdatePatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Water plane index sync hook");

            private static bool Prefix()
            {
                if (Guard.Broken) return true;
                try
                {
                    PlanarReflections inst = _activeInstance;
                    if (inst == null || !inst._activeThisFrame || _accessorsBroken) return true;
                    return false;
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                    return true;
                }
            }
        }

        [HarmonyPatch(typeof(ScreenSpacePlanarReflections), "OnBeginCameraRendering")]
        internal static class SsprBeginCameraPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Water SSPR camera pass hook");

            private static bool Prefix(ScreenSpacePlanarReflections __instance, Camera cam)
            {
                if (Guard.Broken) return true;
                try
                {
                    PlanarReflections inst = _activeInstance;
                    if (inst == null || !inst._activeThisFrame || _accessorsBroken || !EnsureAccessors()) return true;
                    Camera ssprCam = _refSsprCamera(__instance);
                    if (cam != ssprCam) return true;
                    return inst._renderedFrame != Time.frameCount;
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                    return true;
                }
            }
        }

        [HarmonyPatch(typeof(CameraModuleController), nameof(CameraModuleController.OnPostLateBUpdate))]
        internal static class CameraPostPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Water reflection camera sync hook");

            private static void Postfix()
            {
                if (Guard.Broken) return;
                try
                {
                    PlanarReflections inst = _activeInstance;
                    if (inst == null || !inst._activeThisFrame) return;
                    inst.RenderAfterCamera();
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        private static bool EnsureAccessors()
        {
            if (_accessorsReady) return true;
            if (_accessorsBroken) return false;
            try
            {
                _refActivePlanes = AccessTools.FieldRefAccess<ScreenSpacePlanarReflections, List<SsprPlane>>("ActivePlanes");
                _refSsprCamera = AccessTools.FieldRefAccess<ScreenSpacePlanarReflections, Camera>("camera");
                _refResultRt = AccessTools.FieldRefAccess<ScreenSpacePlanarReflections, RenderTexture>("resultRenderTexture");
                _refPlaneHeights = AccessTools.FieldRefAccess<ScreenSpacePlanarReflections, float[]>("planeHeights");
                _refDispatchCount = AccessTools.FieldRefAccess<ScreenSpacePlanarReflections, Vector3Int>("dispatchCount");
                _refObjPlane = AccessTools.FieldRefAccess<SsprPlaneObject, SsprPlane>("plane");
                _refObjRenderer = AccessTools.FieldRefAccess<SsprPlaneObject, Renderer>("planeRenderer");
                _accessorsReady = true;
                return true;
            }
            catch (Exception e)
            {
                _accessorsBroken = true;
                CoreLog.FailedOnce("water:sspr-accessors", "Couldn't bind ScreenSpacePlanarReflections fields; water reflections keep vanilla behaviour", e);
                return false;
            }
        }

        // ---- Feature lifecycle --------------------------------------------------------------------

        public void OnBiomeChanged()
        {
            _seededThisHole = false;
            PruneDeadPlanes(GetSsprInstance());
        }

        public void OnHoleChanged()
        {
            _seededThisHole = false;
            PruneDeadPlanes(GetSsprInstance());
        }

        /// <summary>
        /// The game re-applied its graphics settings: <see cref="ScreenSpacePlanarReflections"/> just updated its own
        /// <c>enabled</c> and <c>downscale</c>, so clear our captured stock snapshot so the new user preference is
        /// captured cleanly on the next frame.
        /// </summary>
        internal void OnGraphicsSettingsApplied()
        {
            ScreenSpacePlanarReflections sspr = GetSsprInstance();
            bool ssprExists = sspr != null && EnsureAccessors();
            bool ssprEnabled = ssprExists && sspr.enabled;
            bool sameRef = ssprExists && _ownedRt != null && ReferenceEquals(_refResultRt(sspr), _ownedRt);

            if (!PlanarReflectionMath.ShouldRetainOwnedResultRt(ssprExists, ssprEnabled, sameRef))
            {
                // If in-game SSR just turned On and kept the same RT, vanilla now owns it; otherwise release any detached RT.
                if (_ownedRt != null && !(ssprExists && ssprEnabled && sameRef))
                {
                    _ownedRt.Release();
                    Object.Destroy(_ownedRt);
                }
                _ownedRt = null;
            }
            if (PlanarReflectionMath.ShouldClearDownscaleOverride(ssprExists, ssprEnabled))
                _overrodeDownscale = false;
            _capturedStock = false;
        }

        public void Apply()
        {
            if (!GameEvents.InHole || !_ssprHooked || _accessorsBroken ||
                SsprPlaneUpdatePatch.Guard.Broken || SsprBeginCameraPatch.Guard.Broken)
            {
                Restore();
                return;
            }

            if (!EnsureAccessors())
            {
                Restore();
                return;
            }

            _activeInstance = this;
            _activeThisFrame = true;
            HookPipeline(true);

            // Normal path runs in CameraPostPatch right after CameraModuleController moves the camera (0-frame lag).
            // Fall back to running here (still outside SRP) if the camera post-update hook failed.
            if (!_cameraHooked || CameraPostPatch.Guard.Broken)
                RenderAfterCamera();
        }

        // ---- Per-frame SSPR coordination & planar rendering (outside SRP) -------------------------

        private void RenderAfterCamera()
        {
            if (_renderedFrame == Time.frameCount) return;
            ScreenSpacePlanarReflections sspr = GetSsprInstance();
            if (sspr == null || !EnsureAccessors()) return;

            Camera mainCam = _refSsprCamera(sspr);
            if (mainCam == null) return;

            long t = WorkTiming.Now;
            _renderedFrame = Time.frameCount;
            _lastMainCam = mainCam;
            _activePlanarCount = 0;
            _lastResultRt = null;

            if (!_seededThisHole)
            {
                SeedExistingPlanes();
                _seededThisHole = true;
            }

            PruneDeadPlanes(sspr);

            WaterReflectionQuality requestedQuality = Settings.WaterReflectionQuality.Value;
            PlanarQualitySpec spec = PlanarReflectionMath.ResolveQuality(
                (int)requestedQuality, Vr.IsRunning, Screen.width, Screen.height, SystemInfo.maxTextureSize);
            WaterReflectionQuality effectiveQuality = spec.Enabled ? requestedQuality : WaterReflectionQuality.Off;
            if (effectiveQuality != _loggedQuality)
            {
                _loggedQuality = effectiveQuality;
                if (spec.Enabled)
                    Plugin.Log.LogInfo($"Water reflections: planar {effectiveQuality} ({spec.Width}x{spec.Height}, up to {spec.MaxPlanarGroups} plane{(spec.MaxPlanarGroups == 1 ? "" : "s")}{(spec.RenderShadows ? ", shadows" : "")}).");
                else
                    Plugin.Log.LogInfo(Vr.IsRunning && requestedQuality != WaterReflectionQuality.Off
                        ? "Water reflections: fixed SSPR only (planar reflections off in VR)."
                        : "Water reflections: fixed SSPR only.");
            }

            bool allowSsprOverflow = IsVanillaSsrEnabled(sspr);
            CaptureStockSspr(sspr);

            // Manage resultRenderTexture and downscale according to active mode.
            RenderTexture resultRt = ManageResultRenderTexture(sspr, spec, allowSsprOverflow);
            _lastResultRt = resultRt;

            if (!spec.Enabled) ReleasePlanarRts();

            // Build candidate descriptors from tracked live planes.
            int count = _tracked.Count;
            if (_planeSlices.Length < count) _planeSlices = new int[Mathf.Max(count, 32)];
            _candidates.Clear();

            GeometryUtility.CalculateFrustumPlanes(mainCam, _frustumPlanes);
            Vector3 camPos = mainCam.transform.position;
            for (int i = 0; i < count; i++)
            {
                TrackedPlane entry = _tracked[i];
                bool visible = entry.Owner.isActiveAndEnabled && entry.Renderer.enabled &&
                               GeometryUtility.TestPlanesAABB(_frustumPlanes, entry.Plane.bounds);
                Bounds b = entry.Plane.bounds;
                _candidates.Add(new PlaneCandidate(entry.Plane.height, b.center, b.size, visible));
            }

            int effectiveMaxPlanar = spec.Enabled && resultRt != null ? spec.MaxPlanarGroups : 0;
            bool effectiveSspr = allowSsprOverflow && resultRt != null;

            PlanarReflectionMath.GroupAndAssignSlices(
                _candidates,
                camPos,
                effectiveMaxPlanar,
                effectiveSspr,
                PlanarReflectionMath.TotalSlices,
                PlanarReflectionMath.DefaultElevationTolerance,
                _planarSlots,
                _ssprHeights,
                _planeSlices,
                out int ssprCount);

            // Write _SsprIndex immediately via MaterialPropertyBlock (fixes Bug #1 & #2 without cloning materials).
            float[] heights = _refPlaneHeights(sspr);
            for (int i = 0; i < count; i++)
            {
                TrackedPlane entry = _tracked[i];
                int slice = _planeSlices[i];
                entry.Plane.index = slice;
                WritePlaneSlice(entry, slice);
            }

            // Write each overflow SSPR slice's representative cluster height (largest-area plane in that cluster).
            if (heights != null)
            {
                int copyCount = Math.Min(_ssprHeights.Count, Math.Min(ssprCount, heights.Length));
                for (int i = 0; i < copyCount; i++)
                    heights[i] = _ssprHeights[i];
            }

            // Render 0..2 mirrored planar passes outside SRP into _planarRts[0..1].
            bool planarReady = effectiveMaxPlanar > 0 && EnsurePlanarCamera(spec) && EnsureCopyResources();
            _planarActiveThisFrame = planarReady;
            if (planarReady && _planarSlots.Count > 0)
            {
                EnsurePlanarRts(spec.Width, spec.Height);
                RenderPlanarSlots(mainCam, camPos, spec, heights);
            }

            // Push SSPR globals and dispatch count (z = 0 skips SSPR compute when planar slots cover all visible planes).
            if (resultRt != null)
            {
                _refDispatchCount(sspr) = new Vector3Int((resultRt.width + 7) / 8, (resultRt.height + 7) / 8, ssprCount);
                Shader.SetGlobalTexture(SsprTexResultId, resultRt);
            }
            else
            {
                _refDispatchCount(sspr) = Vector3Int.zero;
            }

            if (heights != null) Shader.SetGlobalFloatArray(SsprPlanesId, heights);
            Shader.SetGlobalMatrix(SsprCamToWorldId, mainCam.cameraToWorldMatrix);
            Shader.SetGlobalMatrix(SsprInvProjId, mainCam.projectionMatrix.inverse);

            WorkTiming.Lap(FrameStep, t);
        }

        private void WritePlaneSlice(TrackedPlane entry, int slice)
        {
            if (entry.LastWrittenSlice == slice && entry.UsedMpb) return;
            Renderer r = entry.Renderer;
            if (r == null) return;
            if (!entry.UsedMpb)
            {
                entry.HadPriorMpb = r.HasPropertyBlock();
                entry.UsedMpb = true;
            }
            r.GetPropertyBlock(_mpb);
            _mpb.SetInt(SsprIndexId, slice);
            r.SetPropertyBlock(_mpb);
            entry.LastWrittenSlice = slice;
        }

        private void CaptureStockSspr(ScreenSpacePlanarReflections sspr)
        {
            if (_capturedStock) return;
            _stockDownscale = sspr.downscale;
            _stockEnabled = sspr.enabled;
            _capturedStock = true;
        }

        private RenderTexture ManageResultRenderTexture(
            ScreenSpacePlanarReflections sspr, PlanarQualitySpec spec, bool allowSsprOverflow)
        {
            RenderTexture current = _refResultRt(sspr);
            if (!spec.Enabled)
            {
                if (_overrodeDownscale)
                {
                    sspr.downscale = _stockDownscale;
                    _overrodeDownscale = false;
                }
                if (_ownedRt != null)
                {
                    ReleaseOwnedResultRt(sspr);
                    return null;
                }
                return allowSsprOverflow ? current : null;
            }

            // Planar mode is active: keep resultRenderTexture sized to spec.Width x spec.Height.
            if (sspr.enabled && sspr.downscale != spec.Downscale)
            {
                sspr.downscale = spec.Downscale;
                _overrodeDownscale = true;
            }

            if (current == null || !current.IsCreated() || current.width != spec.Width || current.height != spec.Height)
            {
                if (current != null)
                {
                    if (ReferenceEquals(current, _ownedRt)) _ownedRt = null;
                    current.Release();
                    Object.Destroy(current);
                }
                current = new RenderTexture(spec.Width, spec.Height, 0, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Default)
                {
                    name = "Screenspace planar reflections",
                    autoGenerateMips = false,
                    useMipMap = false,
                    enableRandomWrite = true,
                    dimension = TextureDimension.Tex2DArray,
                    volumeDepth = PlanarReflectionMath.TotalSlices,
                    antiAliasing = 1,
                };
                current.Create();
                _refResultRt(sspr) = current;
                Shader.SetGlobalTexture(SsprTexResultId, current);
                _ownedRt = !_stockEnabled ? current : null;
            }

            return current;
        }

        private void ReleaseOwnedResultRt(ScreenSpacePlanarReflections sspr)
        {
            RenderTexture owned = _ownedRt;
            _ownedRt = null;
            if (owned == null) return;
            if (sspr != null && EnsureAccessors() && ReferenceEquals(_refResultRt(sspr), owned))
            {
                _refResultRt(sspr) = null;
                Shader.SetGlobalTexture(SsprTexResultId, null);
            }
            owned.Release();
            Object.Destroy(owned);
        }

        // ---- Mirrored reflection camera rendering -------------------------------------------------

        private bool EnsurePlanarCamera(PlanarQualitySpec spec)
        {
            if (_reflCamera == null)
            {
                _reflCameraGo = new GameObject("LightGreen Planar Reflection Camera")
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                Object.DontDestroyOnLoad(_reflCameraGo);
                try
                {
                    // TerrainGrassRenderer.RenderGrass skips any camera tagged "No Grass" natively.
                    _reflCameraGo.tag = "No Grass";
                }
                catch
                {
                    // Tag absent in a future game version — continue without crashing.
                }
                _reflCamera = _reflCameraGo.AddComponent<Camera>();
                _reflCamera.enabled = false;
                _reflCamera.allowHDR = true;
                _reflCamera.allowMSAA = false;
                _reflUrpData = _reflCamera.GetUniversalAdditionalCameraData();
                _reflUrpData.renderType = CameraRenderType.Base;
                _reflUrpData.allowXRRendering = false;
                _reflUrpData.renderPostProcessing = false;
                _reflUrpData.requiresDepthOption = CameraOverrideOption.Off;
                _reflUrpData.requiresColorOption = CameraOverrideOption.Off;
                _reflUrpData.stopNaN = false;
                _reflUrpData.dithering = false;
                _reflUrpData.antialiasing = AntialiasingMode.None;
            }

            // Use SBG's built-in clean Secondary Camera Renderer (index 1, zero fullscreen features) when available.
            // URP 17 only reads UniversalAdditionalCameraData for Game/VR cameras; without CameraType.Game, URP falls
            // back to Renderer 0 while leaving any passes enqueued on Renderer 1 un-cleared.
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            bool hasSecondary = asset != null && asset.rendererDataList != null &&
                                asset.rendererDataList.Length > 1 && asset.rendererDataList[1] != null;
            _reflCamera.cameraType = PlanarReflectionMath.ResolveReflectionCameraType(hasSecondary);
            if (hasSecondary)
            {
                _reflUrpData.SetRenderer(1);
            }
            else if (!_loggedNoSecondaryRenderer)
            {
                _loggedNoSecondaryRenderer = true;
                Plugin.Log?.LogWarning("Water reflections: URP asset has no Secondary Camera Renderer at index 1; using default renderer.");
            }

            _reflUrpData.renderShadows = spec.RenderShadows;
            return true;
        }

        private void EnsurePlanarRts(int width, int height)
        {
            int needed = Mathf.Min(_planarSlots.Count, MaxPlanarSlots);
            for (int i = 0; i < needed; i++)
            {
                RenderTexture rt = _planarRts[i];
                if (rt != null && rt.IsCreated() && rt.width == width && rt.height == height) continue;
                if (rt != null)
                {
                    rt.Release();
                    Object.Destroy(rt);
                }
                rt = new RenderTexture(width, height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Default)
                {
                    name = $"LightGreen Planar Reflection {i}",
                    autoGenerateMips = false,
                    useMipMap = false,
                    antiAliasing = 1,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
                rt.Create();
                _planarRts[i] = rt;
            }
        }

        private void RenderPlanarSlots(Camera mainCam, Vector3 camPos, PlanarQualitySpec spec, float[] heights)
        {
            int slotCount = Mathf.Min(_planarSlots.Count, MaxPlanarSlots);
            if (slotCount <= 0) return;

            SuppressWaterRenderers();
            try
            {
                _reflCamera.fieldOfView = mainCam.fieldOfView;
                _reflCamera.nearClipPlane = mainCam.nearClipPlane;
                _reflCamera.farClipPlane = mainCam.farClipPlane;
                _reflCamera.aspect = mainCam.aspect;
                _reflCamera.clearFlags = mainCam.clearFlags;
                _reflCamera.backgroundColor = mainCam.backgroundColor;
                _reflCamera.cullingMask = mainCam.cullingMask & ~(1 << UiLayer);
                _reflCamera.useOcclusionCulling = false;
                if (_reflUrpData != null)
                {
                    // Evaluate volumes (such as EnvironmentFogOverride) at the real above-water camera position
                    // rather than the mirrored underwater position.
                    _reflUrpData.volumeTrigger = mainCam.transform;
                    UniversalAdditionalCameraData mainUrpData = mainCam.GetUniversalAdditionalCameraData();
                    if (mainUrpData != null) _reflUrpData.volumeLayerMask = mainUrpData.volumeLayerMask;
                }

                Matrix4x4 mainView = mainCam.worldToCameraMatrix;
                Matrix4x4 baseProj = mainCam.projectionMatrix;
                Quaternion reflRot = PlanarReflectionMath.TryGetMirroredAxes(
                        mainCam.transform.forward, mainCam.transform.up, out Vector3 reflFwd, out Vector3 reflUp)
                    ? Quaternion.LookRotation(reflFwd, reflUp)
                    : mainCam.transform.rotation;

                int rendered = 0;
                for (int i = 0; i < slotCount; i++)
                {
                    RenderTexture rt = _planarRts[i];
                    if (rt == null || !rt.IsCreated()) continue;

                    PlanarSlot slot = _planarSlots[i];
                    Matrix4x4 reflView = mainView * PlanarReflectionMath.BuildHorizontalReflectionMatrix(slot.Height);
                    _reflCamera.transform.SetPositionAndRotation(
                        PlanarReflectionMath.MirrorPosition(camPos, slot.Height), reflRot);
                    _reflCamera.worldToCameraMatrix = reflView;
                    _reflCamera.projectionMatrix = baseProj;
                    NonObliqueProjection = baseProj;

                    bool obliqueCalc = PlanarReflectionMath.TryCalculateObliqueClipPlane(
                        reflView, slot.Height, camPos.y, PlanarReflectionMath.DefaultClipOffset, out Vector4 clipPlane);
                    Matrix4x4 oblique = default;
                    bool obliqueFinite = false;
                    bool obliqueCullable = false;
                    if (obliqueCalc)
                    {
                        oblique = _reflCamera.CalculateObliqueMatrix(clipPlane);
                        obliqueFinite = IsFiniteMatrix(oblique);
                        if (obliqueFinite)
                        {
                            _reflCamera.projectionMatrix = oblique;
                            obliqueCullable = _reflCamera.TryGetCullingParameters(stereoAware: false, out _);
                            if (!obliqueCullable) _reflCamera.projectionMatrix = baseProj;
                        }
                    }

                    bool baseCullable = obliqueCullable || _reflCamera.TryGetCullingParameters(stereoAware: false, out _);
                    PlanarProjectionAction action = PlanarReflectionMath.ResolvePlanarProjectionAction(
                        obliqueCalc, obliqueFinite, obliqueCullable, baseCullable);
                    if (action == PlanarProjectionAction.SkipRender) continue;
                    _reflCamera.projectionMatrix = action == PlanarProjectionAction.UseOblique ? oblique : baseProj;

                    _reflCamera.targetTexture = rt;
                    _renderingPlanar = true;
                    try
                    {
                        _reflCamera.Render();
                    }
                    finally
                    {
                        _renderingPlanar = false;
                        _reflCamera.targetTexture = null;
                        GL.invertCulling = false;
                    }

                    _activeSlotRts[rendered] = rt;
                    _activeSliceIndices[rendered] = slot.SliceIndex;
                    if (heights != null && slot.SliceIndex >= 0 && slot.SliceIndex < heights.Length)
                        heights[slot.SliceIndex] = slot.Height;
                    rendered++;
                }

                _activePlanarCount = rendered;
            }
            finally
            {
                RestoreWaterRenderers();
                NonObliqueProjection = Matrix4x4.identity;
            }
        }

        private void SuppressWaterRenderers()
        {
            _suppressedIds.Clear();
            _suppressedRenderers.Clear();
            _suppressedPrevState.Clear();

            for (int i = 0; i < _tracked.Count; i++)
                SuppressOne(_tracked[i].Renderer);

            IReadOnlyList<Renderer> waterRenderers = _materials?.WaterRenderers;
            if (waterRenderers != null)
            {
                for (int i = 0; i < waterRenderers.Count; i++)
                    SuppressOne(waterRenderers[i]);
            }
        }

        private void SuppressOne(Renderer r)
        {
            if (r == null || !_suppressedIds.Add(r.GetInstanceID())) return;
            _suppressedRenderers.Add(r);
            _suppressedPrevState.Add(r.forceRenderingOff);
            r.forceRenderingOff = true;
        }

        private void RestoreWaterRenderers()
        {
            for (int i = 0; i < _suppressedRenderers.Count; i++)
            {
                Renderer r = _suppressedRenderers[i];
                if (r != null) r.forceRenderingOff = _suppressedPrevState[i];
            }
            _suppressedIds.Clear();
            _suppressedRenderers.Clear();
            _suppressedPrevState.Clear();
        }

        private static bool IsFiniteMatrix(Matrix4x4 m)
        {
            for (int i = 0; i < 16; i++)
            {
                if (float.IsNaN(m[i]) || float.IsInfinity(m[i])) return false;
            }
            return true;
        }

        // ---- Plane tracking & pruning -------------------------------------------------------------

        private void SeedExistingPlanes()
        {
            SsprPlaneObject[] found = Object.FindObjectsByType<SsprPlaneObject>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < found.Length; i++)
                RegisterPlaneObject(found[i]);
        }

        private void RegisterPlaneObject(SsprPlaneObject obj)
        {
            if (obj == null || !EnsureAccessors()) return;
            int id = obj.GetInstanceID();
            if (!_trackedOwnerIds.Add(id)) return;

            SsprPlane plane = _refObjPlane(obj);
            Renderer renderer = _refObjRenderer(obj);
            if (plane == null || renderer == null)
            {
                _trackedOwnerIds.Remove(id);
                return;
            }

            _tracked.Add(new TrackedPlane
            {
                Owner = obj,
                Renderer = renderer,
                Plane = plane,
            });
        }

        private void PruneDeadPlanes(ScreenSpacePlanarReflections sspr)
        {
            _livePlanes.Clear();
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                TrackedPlane entry = _tracked[i];
                if (entry.Owner == null || entry.Renderer == null || entry.Plane == null)
                {
                    if (!ReferenceEquals(entry.Owner, null)) _trackedOwnerIds.Remove(entry.Owner.GetInstanceID());
                    _tracked.RemoveAt(i);
                }
                else
                {
                    _livePlanes.Add(entry.Plane);
                }
            }

            if (sspr == null || !EnsureAccessors()) return;
            List<SsprPlane> activePlanes = _refActivePlanes(sspr);
            if (activePlanes == null) return;

            // SsprPlaneObject.Start() is the only AddPlane caller in SBG, so once seeded on a hole,
            // any entry in ActivePlanes absent from _livePlanes is a leaked plane from an unloaded hole.
            if (_seededThisHole)
            {
                for (int i = activePlanes.Count - 1; i >= 0; i--)
                {
                    SsprPlane p = activePlanes[i];
                    if (p == null || !_livePlanes.Contains(p))
                        activePlanes.RemoveAt(i);
                }
            }
        }

        // ---- Render pipeline hooks & passes -------------------------------------------------------

        private void HookPipeline(bool on)
        {
            if (on == _pipelineHooked) return;
            _pipelineHooked = on;
            if (on)
            {
                // BeforeRenderingPrePasses (150) stays strictly after shadow passes (50..100) while covering
                // DepthOnly/DepthNormals prepasses and depth priming in addition to opaques/skybox/transparents.
                if (_invertOnPass == null) _invertOnPass = new InvertCullingPass(RenderPassEvent.BeforeRenderingPrePasses, true, InvertOnSampler);
                if (_invertOffPass == null) _invertOffPass = new InvertCullingPass(RenderPassEvent.AfterRenderingTransparents, false, InvertOffSampler);
                if (_copyPass == null) _copyPass = new PlanarCopyPass(this);
                RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
                RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
            }
            else
            {
                RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
                RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
            }
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (!_activeThisFrame || cam == null) return;

            if (_renderingPlanar && ReferenceEquals(cam, _reflCamera))
            {
                ScriptableRenderer renderer = ResolveActiveRenderer(cam);
                if (renderer != null)
                {
                    renderer.EnqueuePass(_invertOnPass);
                    renderer.EnqueuePass(_invertOffPass);
                }
                return;
            }

            if (_activePlanarCount > 0 && _renderedFrame == Time.frameCount && ReferenceEquals(cam, _lastMainCam))
            {
                ResolveActiveRenderer(cam)?.EnqueuePass(_copyPass);
            }
        }

        private void OnEndCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (ReferenceEquals(cam, _reflCamera))
                GL.invertCulling = false;
        }

        private bool EnsureCopyResources()
        {
            if (_quadMesh != null && _copyMats[0] != null) return true;

            Shader unlit = Shader.Find(UnlitShaderName);
            if (unlit == null)
            {
                if (!_loggedMissingUnlit)
                {
                    _loggedMissingUnlit = true;
                    Plugin.Log?.LogWarning($"Water reflections couldn't find shader \"{UnlitShaderName}\"; falling back to fixed SSPR.");
                }
                return false;
            }

            if (_quadMesh == null)
            {
                _quadMesh = new Mesh { name = "LightGreen Planar Copy Quad", hideFlags = HideFlags.HideAndDontSave };
                _quadMesh.vertices = new[]
                {
                    new Vector3(0f, 0f, 0f),
                    new Vector3(1f, 0f, 0f),
                    new Vector3(1f, 1f, 0f),
                    new Vector3(0f, 1f, 0f),
                };
                _quadMesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f),
                };
                _quadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
                _quadMesh.UploadMeshData(markNoLongerReadable: true);
            }

            for (int i = 0; i < MaxPlanarSlots; i++)
            {
                if (_copyMats[i] != null) continue;
                var mat = new Material(unlit)
                {
                    name = $"LightGreen Planar Copy {i}",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.SetFloat("_AlphaClip", 0f);
                mat.SetFloat("_Cull", (float)CullMode.Off);
                mat.SetFloat("_ZWrite", 0f);
                // RGB copied verbatim from _planarRts[slot]; alpha preserved at 1.0 from ClearRenderTarget.
                mat.SetFloat("_SrcBlend", (float)BlendMode.One);
                mat.SetFloat("_DstBlend", (float)BlendMode.Zero);
                mat.SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
                mat.SetFloat("_DstBlendAlpha", (float)BlendMode.One);
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.SetColor(BaseColorId, Color.white);
                mat.SetShaderPassEnabled("DepthOnly", false);
                mat.SetShaderPassEnabled("DepthNormals", false);
                mat.SetShaderPassEnabled("DepthNormalsOnly", false);
                mat.SetShaderPassEnabled("ShadowCaster", false);
                _copyMats[i] = mat;
            }
            return true;
        }

        // ---- Helpers ------------------------------------------------------------------------------

        private static ScreenSpacePlanarReflections GetSsprInstance() =>
            SingletonBehaviour<ScreenSpacePlanarReflections>.HasInstance
                ? SingletonBehaviour<ScreenSpacePlanarReflections>.Instance
                : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ReadGameSsrEnabled() =>
            GameSettings.IsInitialized &&
            GameSettings.All != null &&
            GameSettings.All.Graphics != null &&
            GameSettings.All.Graphics.ScreenSpaceReflectionsQuality != GameSettings.GraphicsSettings.Quality.Off;

        private static bool IsVanillaSsrEnabled(ScreenSpacePlanarReflections sspr)
        {
            if (_graphicsSettingsBroken) return sspr.enabled;
            try
            {
                return ReadGameSsrEnabled();
            }
            catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
            {
                _graphicsSettingsBroken = true;
                CoreLog.FailedOnce("water:ssr-setting", "Couldn't read GameSettings ScreenSpaceReflectionsQuality; using SSPR component state", e);
                return sspr.enabled;
            }
            catch
            {
                return sspr.enabled;
            }
        }

        private void ReleasePlanarRts()
        {
            for (int i = 0; i < MaxPlanarSlots; i++)
            {
                _activeSlotRts[i] = null;
                if (_planarRts[i] == null) continue;
                _planarRts[i].Release();
                Object.Destroy(_planarRts[i]);
                _planarRts[i] = null;
            }
        }

        // ---- Restore & Destroy --------------------------------------------------------------------

        public void Restore()
        {
            bool wasActive = _activeThisFrame;
            _activeThisFrame = false;
            _planarActiveThisFrame = false;
            _activePlanarCount = 0;
            _renderingPlanar = false;
            _renderedFrame = -1;
            _lastMainCam = null;
            _lastResultRt = null;
            if (_reflUrpData != null) _reflUrpData.volumeTrigger = null;
            _seededThisHole = false;
            NonObliqueProjection = Matrix4x4.identity;
            HookPipeline(false);

            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;

            ScreenSpacePlanarReflections sspr = GetSsprInstance();
            bool ssprDisabled = sspr == null || !sspr.enabled;
            if (sspr != null && EnsureAccessors())
            {
                if (_overrodeDownscale)
                {
                    sspr.downscale = _stockDownscale;
                    _overrodeDownscale = false;
                }
                if (_ownedRt != null)
                {
                    ReleaseOwnedResultRt(sspr);
                }
            }
            else if (_ownedRt != null)
            {
                ReleaseOwnedResultRt(null);
            }

            if (wasActive || _tracked.Count > 0)
            {
                // Clear our MaterialPropertyBlock so vanilla SsprPlaneObject.Update() regains full control
                // of _SsprIndex, and clear stale 31/30 indices when vanilla SSPR is disabled.
                for (int i = 0; i < _tracked.Count; i++)
                {
                    TrackedPlane entry = _tracked[i];
                    if (ssprDisabled && entry.Plane != null)
                        entry.Plane.index = -1;
                    if (entry.UsedMpb && entry.Renderer != null)
                    {
                        if (!entry.HadPriorMpb)
                        {
                            entry.Renderer.SetPropertyBlock(null);
                        }
                        else
                        {
                            entry.Renderer.GetPropertyBlock(_mpb);
                            _mpb.SetInt(SsprIndexId, -1);
                            entry.Renderer.SetPropertyBlock(_mpb);
                        }
                    }
                    entry.UsedMpb = false;
                    entry.LastWrittenSlice = int.MinValue;
                }
            }

            // Release pooled planar RTs when off a hole, mod disabled, or planar reflections turned Off;
            // keep them pooled across mid-hole F8 toggles for zero-hitch A/B comparison.
            if (!GameEvents.InHole || !Settings.Enabled.Value || Settings.WaterReflectionQuality.Value == WaterReflectionQuality.Off || Vr.IsRunning)
            {
                ReleasePlanarRts();
                if (!GameEvents.InHole)
                {
                    _tracked.Clear();
                    _trackedOwnerIds.Clear();
                    _livePlanes.Clear();
                    _capturedStock = false;
                }
            }
        }

        internal void Destroy()
        {
            Restore();
            ReleasePlanarRts();
            _tracked.Clear();
            _trackedOwnerIds.Clear();
            _livePlanes.Clear();
            _candidates.Clear();
            _planarSlots.Clear();
            _capturedStock = false;
            _seededThisHole = false;

            if (_reflCameraGo != null)
            {
                Object.Destroy(_reflCameraGo);
                _reflCameraGo = null;
                _reflCamera = null;
                _reflUrpData = null;
            }

            for (int i = 0; i < MaxPlanarSlots; i++)
            {
                if (_copyMats[i] != null)
                {
                    Object.Destroy(_copyMats[i]);
                    _copyMats[i] = null;
                }
            }

            if (_quadMesh != null)
            {
                Object.Destroy(_quadMesh);
                _quadMesh = null;
            }

            _invertOnPass = null;
            _invertOffPass = null;
            _copyPass = null;
        }

        // ---- URP 17 RenderGraph passes ------------------------------------------------------------

        private sealed class InvertPassData
        {
            internal bool Invert;
        }

        /// <summary>
        /// Toggles backface culling inversion inside the mirrored reflection camera's opaque/transparent range
        /// (<c>BeforeRenderingOpaques</c> → <c>AfterRenderingTransparents</c>) so <c>High</c> shadow caster passes
        /// (<c>BeforeRenderingShadows</c>) retain normal triangle winding.
        /// </summary>
        private sealed class InvertCullingPass : ScriptableRenderPass
        {
            private readonly bool _invert;
            private readonly ProfilingSampler _sampler;

            internal InvertCullingPass(RenderPassEvent evt, bool invert, ProfilingSampler sampler)
            {
                renderPassEvent = evt;
                _invert = invert;
                _sampler = sampler;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass<InvertPassData>(
                           _sampler.name, out InvertPassData data, _sampler))
                {
                    data.Invert = _invert;
                    builder.AllowGlobalStateModification(true);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((InvertPassData d, UnsafeGraphContext ctx) =>
                    {
                        CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd).SetInvertCulling(d.Invert);
                    });
                }
            }
        }

        private sealed class CopyPassData
        {
            internal RenderTexture ResultRt;
            internal int Count;
            internal RenderTexture Rt0;
            internal RenderTexture Rt1;
            internal int Slice0;
            internal int Slice1;
            internal Material Mat0;
            internal Material Mat1;
            internal Mesh Quad;
            internal Matrix4x4 RestoreView;
            internal Matrix4x4 RestoreProj;
        }

        /// <summary>
        /// Copies rendered 2D planar reflections into top slices (<c>31</c>, <c>30</c>) of <c>_SSPRTexResult</c> at
        /// <c>RenderPassEvent.BeforeRenderingTransparents</c> (after SSPR compute, before <c>Water 2.0</c>),
        /// clearing each destination slice to <c>(0, 0, 0, 1)</c> and blending RGB over <c>alpha = 1</c> so sky and
        /// world pixels always pass <c>Water 2.0</c>'s alpha mask with zero custom shaders.
        /// </summary>
        private sealed class PlanarCopyPass : ScriptableRenderPass
        {
            private static readonly PatchGuard Guard = new PatchGuard("Water planar reflection copy pass");
            private readonly PlanarReflections _owner;

            internal PlanarCopyPass(PlanarReflections owner)
            {
                _owner = owner;
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (Guard.Broken || _owner._activePlanarCount <= 0) return;
                RenderTexture resultRt = _owner._lastResultRt;
                if (resultRt == null || !resultRt.IsCreated() || _owner._quadMesh == null) return;

                try
                {
                    UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                    if (!ReferenceEquals(cameraData.camera, _owner._lastMainCam)) return;

                    using (IUnsafeRenderGraphBuilder builder = renderGraph.AddUnsafePass<CopyPassData>(
                               CopyPassSampler.name, out CopyPassData data, CopyPassSampler))
                    {
                        data.ResultRt = resultRt;
                        data.Count = _owner._activePlanarCount;
                        data.Rt0 = _owner._activeSlotRts[0];
                        data.Rt1 = _owner._activeSlotRts[1];
                        data.Slice0 = _owner._activeSliceIndices[0];
                        data.Slice1 = _owner._activeSliceIndices[1];
                        data.Mat0 = _owner._copyMats[0];
                        data.Mat1 = _owner._copyMats[1];
                        data.Quad = _owner._quadMesh;
                        data.RestoreView = cameraData.GetViewMatrix();
                        data.RestoreProj = cameraData.GetProjectionMatrix();

                        builder.AllowGlobalStateModification(true);
                        builder.AllowPassCulling(false);
                        builder.SetRenderFunc((CopyPassData d, UnsafeGraphContext ctx) =>
                        {
                            CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                            bool fogOn = RenderSettings.fog;
                            FogMode mode = RenderSettings.fogMode;
                            bool disableLinear = fogOn && mode == FogMode.Linear;
                            bool disableExp = fogOn && mode == FogMode.Exponential;
                            bool disableExp2 = fogOn && mode == FogMode.ExponentialSquared;
                            if (disableLinear) cmd.SetKeyword(FogLinearKeyword, false);
                            else if (disableExp) cmd.SetKeyword(FogExpKeyword, false);
                            else if (disableExp2) cmd.SetKeyword(FogExp2Keyword, false);

                            try
                            {
                                Rect viewport = new Rect(0f, 0f, d.ResultRt.width, d.ResultRt.height);

                                if (d.Count >= 1 && d.Rt0 != null && d.Mat0 != null)
                                    CopyOneSlice(cmd, d.ResultRt, viewport, d.Slice0, d.Rt0, d.Mat0, d.Quad);
                                if (d.Count >= 2 && d.Rt1 != null && d.Mat1 != null)
                                    CopyOneSlice(cmd, d.ResultRt, viewport, d.Slice1, d.Rt1, d.Mat1, d.Quad);
                            }
                            finally
                            {
                                cmd.SetViewProjectionMatrices(d.RestoreView, d.RestoreProj);
                                if (disableLinear) cmd.SetKeyword(FogLinearKeyword, true);
                                else if (disableExp) cmd.SetKeyword(FogExpKeyword, true);
                                else if (disableExp2) cmd.SetKeyword(FogExp2Keyword, true);
                            }
                        });
                    }
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }

            private static void CopyOneSlice(
                CommandBuffer cmd, RenderTexture resultRt, Rect viewport, int slice,
                RenderTexture srcRt, Material mat, Mesh quad)
            {
                if (slice < 0 || slice >= resultRt.volumeDepth) return;
                mat.SetTexture(BaseMapId, srcRt);
                cmd.SetRenderTarget(resultRt, 0, CubemapFace.Unknown, slice);
                cmd.SetViewport(viewport);
                cmd.SetViewProjectionMatrices(Matrix4x4.identity, UnitOrtho);
                cmd.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, 1f));
                cmd.DrawMesh(quad, Matrix4x4.identity, mat, 0, 0);
            }
        }
    }
}
