using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// Renders custom 2D equirectangular skylines dropped into <c>BepInEx/config/LightGreen.skies/</c> behind opaque
    /// world geometry via a URP <see cref="ScriptableRenderPass"/> at <see cref="RenderPassEvent.BeforeRenderingSkybox"/>
    /// with <c>ZTest LEqual</c> / <c>ZWrite Off</c> at far-plane radius, so hardware Early-Z/Hi-Z rejects occluded
    /// pixels while keeping zero fog washout, full stereo VR support, and smooth dual-dome crossfades.
    /// </summary>
    internal sealed class SkylineSystem : IFeature, IMapAware
    {
        private const string UnlitShaderName = "Universal Render Pipeline/Unlit";
        private const int MaxCachedTextures = 2;
        private const float CrossfadeSeconds = 0.75f;

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly GlobalKeyword FogLinearKeyword = GlobalKeyword.Create("FOG_LINEAR");
        private static readonly GlobalKeyword FogExpKeyword = GlobalKeyword.Create("FOG_EXP");
        private static readonly GlobalKeyword FogExp2Keyword = GlobalKeyword.Create("FOG_EXP2");
        private static readonly ProfilingSampler PassSampler = new ProfilingSampler("LightGreen 2D Skyline");
        private static readonly PatchGuard PassGuard = new PatchGuard("2D skyline render pass");

        private static readonly Color RainTint = new Color(0.74f, 0.78f, 0.84f, 1f);
        private static readonly Color SnowTint = new Color(0.84f, 0.92f, 1.04f, 1f);
        private static readonly Color MistTint = new Color(0.76f, 0.90f, 1.02f, 1f);
        private static readonly Color LavaTint = new Color(1.06f, 0.70f, 0.54f, 1f);

        private struct CachedTexture
        {
            internal string Key;
            internal Texture2D Texture;
        }

        private readonly EnvironmentController _environment;
        private readonly List<CachedTexture> _cache = new List<CachedTexture>(MaxCachedTextures + 1);
        private readonly HashSet<string> _failedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private Mesh _meshFull, _meshHemi;
        private Mesh _backMesh, _frontMesh;
        private Material _backMat, _frontMat;
        private SkylineRenderPass _renderPass;
        private bool _loggedMissingShader;
        private bool _loggedTexLimit;
        private bool _active;
        private bool _hookedCamera;
        private Color _lastBackTint;
        private bool _hasBackTint;
        private Color _lastFrontTint;
        private bool _hasFrontTint;

        private SkyEntry _backEntry;
        private SkyEntry _frontEntry;
        private float _fade = 1f;
        private bool _snapNext = true;
        private int _storeRevisionSeen = -1;
        private string _lastMissingName;
        private string _loadingKey;
        private string _loadingName;
        private int _loadingRevision;
        private Task<SkyStore.ReadResult> _loadTask;

        internal SkylineSystem(EnvironmentController environment) => _environment = environment;

        public string Name => "2D skylines";

        public void OnBiomeChanged() => _snapNext = true;

        public void OnHoleChanged() => _snapNext = true;

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }

            string wantedSetting = Settings.Skyline.Value;
            if (IsOffSetting(wantedSetting))
            {
                _lastMissingName = null;
                DrainCompletedLoad();
                Restore();
                return;
            }

            if (SkyStore.Revision != _storeRevisionSeen)
            {
                _storeRevisionSeen = SkyStore.Revision;
                _failedKeys.Clear();
                _lastMissingName = null;
                DrainCompletedLoad();
                ReleaseCache();
                _backEntry = null;
                _frontEntry = null;
                _backMesh = null;
                _frontMesh = null;
                _fade = 1f;
                _snapNext = true;
            }

            SkyEntry target = SkyStore.Find(wantedSetting);
            if (target == null)
            {
                if (!string.Equals(_lastMissingName, wantedSetting, StringComparison.OrdinalIgnoreCase))
                {
                    _lastMissingName = wantedSetting;
                    Plugin.Log?.LogWarning($"Custom skyline \"{wantedSetting}\" wasn't found in LightGreen.skies; showing the hole's vanilla sky.");
                }
                DrainCompletedLoad();
                Restore();
                return;
            }
            _lastMissingName = null;

            if (!EnsureResources()) return;

            Texture2D targetTex = TryGetOrStartLoad(target, out bool pendingLoad);
            if (targetTex == null)
            {
                if (pendingLoad && _active && _backEntry != null)
                {
                    // Keep the previously displayed skyline visible while the new file loads off the main thread.
                    Color keepTint = ComputeTint();
                    keepTint.a = 1f;
                    SetBackColor(keepTint);
                    return;
                }
                Restore();
                return;
            }

            // Detect sky change and start a smooth crossfade (or snap cleanly on first frame of a hole).
            if (_backEntry == null)
            {
                _backEntry = target;
                _frontEntry = null;
                _frontMesh = null;
                _frontMat.SetTexture(BaseMapId, null);
                _fade = 1f;
                BindBack(targetTex);
                _snapNext = false;
                Plugin.LogChange("hole:skyline", $"Skyline: {target.Name}.");
            }
            else if (!SameEntry(target, _frontEntry ?? _backEntry))
            {
                if (_snapNext)
                {
                    _backEntry = target;
                    _frontEntry = null;
                    _frontMesh = null;
                    _frontMat.SetTexture(BaseMapId, null);
                    _fade = 1f;
                    BindBack(targetTex);
                    _snapNext = false;
                }
                else
                {
                    // If a previous crossfade was mostly complete, promote it to back before starting the next fade.
                    if (_frontEntry != null && _fade >= 0.5f)
                    {
                        Texture2D midTex = FindCachedTexture(_frontEntry.FilePath);
                        if (midTex != null)
                        {
                            _backEntry = _frontEntry;
                            BindBack(midTex);
                        }
                    }
                    _frontEntry = target;
                    BindFront(targetTex);
                    _fade = 0f;
                }
                EvictCacheIfNeeded(null);
                Plugin.LogChange("hole:skyline", $"Skyline: {target.Name}.");
            }
            else if (_frontEntry != null && _frontMat.GetTexture(BaseMapId) == null)
            {
                BindFront(targetTex);
            }
            _snapNext = false;

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (_frontEntry != null)
            {
                _fade = Mathf.Min(1f, _fade + dt / CrossfadeSeconds);
                if (_fade >= 1f)
                {
                    Texture2D frontTex = FindCachedTexture(_frontEntry.FilePath) ?? targetTex;
                    if (frontTex != null) BindBack(frontTex);
                    _backEntry = _frontEntry;
                    _frontEntry = null;
                    _frontMesh = null;
                    _frontMat.SetTexture(BaseMapId, null);
                    EvictCacheIfNeeded(null);
                }
            }

            // Compute harmonized tint and alpha blend.
            Color backTint = ComputeTint();
            backTint.a = 1f;
            SetBackColor(backTint);

            if (_frontEntry != null)
            {
                float smooth = _fade * _fade * (3f - 2f * _fade);
                Color frontTint = backTint;
                frontTint.a = smooth;
                SetFrontColor(frontTint);
            }

            _active = true;
            HookCamera(true);
            _environment.SetSkyOverride(active: true);
        }

        private static bool IsOffSetting(string value) =>
            string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), SkyStore.OffMode, StringComparison.OrdinalIgnoreCase);

        private void HookCamera(bool on)
        {
            if (on == _hookedCamera) return;
            _hookedCamera = on;
            if (on) RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            else RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (PassGuard.Broken || !_active || _renderPass == null || camera == null)
                return;
            bool isRefl = PlanarReflections.IsReflectionCamera(camera);
            Camera main = GameManager.Camera;
            if (!PlanarReflectionMath.ShouldRecordSkylineForCamera(isRefl, camera.cameraType, main != null, ReferenceEquals(camera, main)))
                return;
            try
            {
                PlanarReflections.ResolveActiveRenderer(camera)?.EnqueuePass(_renderPass);
            }
            catch (Exception e)
            {
                PassGuard.Fail(e);
            }
        }

        private static bool SameEntry(SkyEntry a, SkyEntry b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase);
        }

        private Color ComputeTint()
        {
            float overcast = Mathf.Clamp01(_environment.Overcast);
            float snowy = Mathf.Clamp01(_environment.Snowy);
            float misty = Mathf.Clamp01(_environment.Misty);
            float rainy = Mathf.Clamp01(1f - Mathf.Clamp01(snowy + misty));
            float darkness = Mathf.Clamp01(_environment.Darkness);
            float lightScale = Mathf.Clamp(_environment.LightScale, 0.25f, 1.5f);
            float exposure = Mathf.Clamp(Settings.SkylineExposure.Value, 0.5f, 1.5f);

            Color tint = Color.white;
            if (overcast > 0.001f)
            {
                if (rainy > 0.001f) tint = Color.Lerp(tint, RainTint, 0.50f * overcast * rainy);
                if (snowy > 0.001f) tint = Color.Lerp(tint, SnowTint, 0.65f * overcast * snowy);
                if (misty > 0.001f) tint = Color.Lerp(tint, MistTint, 0.55f * overcast * misty);
            }

            if (GameEvents.CurrentBiome == Biome.Lava)
            {
                float dayOverride = _environment.SunMoved ? (1f - darkness) * Mathf.Clamp01(_environment.Current.sunWeight) : 0f;
                float lavaWeight = Mathf.Lerp(1f, 0.2f, dayOverride);
                tint = Color.Lerp(tint, LavaTint, 0.45f * lavaWeight);
            }

            float scale = lightScale * exposure;
            return new Color(tint.r * scale, tint.g * scale, tint.b * scale, 1f);
        }

        private Texture2D FindCachedTexture(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            for (int i = 0; i < _cache.Count; i++)
            {
                if (string.Equals(_cache[i].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    CachedTexture hit = _cache[i];
                    if (hit.Texture != null)
                    {
                        if (i != _cache.Count - 1)
                        {
                            _cache.RemoveAt(i);
                            _cache.Add(hit);
                        }
                        return hit.Texture;
                    }
                    _cache.RemoveAt(i);
                    break;
                }
            }
            return null;
        }

        private void DrainCompletedLoad()
        {
            if (_loadTask == null || !_loadTask.IsCompleted) return;
            Task<SkyStore.ReadResult> done = _loadTask;
            _loadTask = null;
            _loadingKey = null;
            _loadingName = null;
            if (done.IsFaulted) _ = done.Exception;
        }

        private Texture2D TryGetOrStartLoad(SkyEntry entry, out bool pending)
        {
            pending = false;
            string key = entry.FilePath;
            Texture2D cached = FindCachedTexture(key);
            if (cached != null)
            {
                DrainCompletedLoad();
                return cached;
            }
            if (_failedKeys.Contains(key))
            {
                DrainCompletedLoad();
                return null;
            }

            if (_loadTask != null)
            {
                if (!_loadTask.IsCompleted)
                {
                    pending = true;
                    return null;
                }
                Task<SkyStore.ReadResult> done = _loadTask;
                string doneKey = _loadingKey;
                string doneName = _loadingName;
                int doneRev = _loadingRevision;
                _loadTask = null;
                _loadingKey = null;
                _loadingName = null;

                bool matchesTarget = doneRev == SkyStore.Revision &&
                                     string.Equals(doneKey, key, StringComparison.OrdinalIgnoreCase);
                if (done.Status != TaskStatus.RanToCompletion)
                {
                    Exception ex = done.Exception?.GetBaseException();
                    SkyStore.LogBadFileOnce(doneKey, $"Couldn't read custom skyline \"{doneName}\": {ex?.Message ?? "task failed"}");
                    if (doneRev == SkyStore.Revision && doneKey != null) _failedKeys.Add(doneKey);
                    if (matchesTarget) return null;
                }
                else
                {
                    SkyStore.ReadResult res = done.Result;
                    bool hasRaw = res.RawRgb24 != null && res.RawRgb24.Length > 0;
                    bool hasEncoded = res.Bytes != null && res.Bytes.Length > 0;
                    if (!hasRaw && !hasEncoded)
                    {
                        SkyStore.LogBadFileOnce(doneKey, res.Error);
                        if (doneRev == SkyStore.Revision && doneKey != null) _failedKeys.Add(doneKey);
                        if (matchesTarget) return null;
                    }
                    else if (matchesTarget)
                    {
                        return UploadTexture(entry, res);
                    }
                }
            }

            if (!_loggedTexLimit && SystemInfo.maxTextureSize > 0 && SystemInfo.maxTextureSize < 16384)
            {
                _loggedTexLimit = true;
                Plugin.Log?.LogWarning($"GPU max texture size is {SystemInfo.maxTextureSize} px; skylines wider than that will be rejected.");
            }
            _loadingKey = key;
            _loadingName = entry.Name;
            _loadingRevision = SkyStore.Revision;
            _loadTask = SkyStore.StartRead(entry, SystemInfo.maxTextureSize, SystemInfo.systemMemorySize);
            pending = true;
            return null;
        }

        private Texture2D UploadTexture(SkyEntry entry, SkyStore.ReadResult res)
        {
            string key = entry.FilePath;
            Texture2D tex = null;
            try
            {
                // mipChain: false prevents the 1-pixel vertical UV-wrap seam common on equirectangular panoramas.
                if (res.RawRgb24 != null && res.RawRgb24.Length > 0 && res.Width > 0 && res.Height > 0)
                {
                    tex = new Texture2D(res.Width, res.Height, TextureFormat.RGB24, mipChain: false)
                    {
                        name = "LightGreen Skyline " + entry.Name,
                        hideFlags = HideFlags.DontSave,
                        wrapModeU = TextureWrapMode.Repeat,
                        wrapModeV = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear,
                        anisoLevel = 1,
                    };
                    tex.LoadRawTextureData(res.RawRgb24);
                    tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                }
                else
                {
                    if (!string.IsNullOrEmpty(res.FallbackReason))
                        Plugin.LogChange("skyline:fallback:" + entry.Name,
                            $"Skyline \"{entry.Name}\" fell back to Unity ImageConversion ({res.FallbackReason}).");
                    tex = new Texture2D(2, 2, TextureFormat.RGB24, mipChain: false)
                    {
                        name = "LightGreen Skyline " + entry.Name,
                        hideFlags = HideFlags.DontSave,
                        wrapModeU = TextureWrapMode.Repeat,
                        wrapModeV = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear,
                        anisoLevel = 1,
                    };
                    if (!ImageConversion.LoadImage(tex, res.Bytes, markNonReadable: true))
                    {
                        Object.Destroy(tex);
                        _failedKeys.Add(key);
                        SkyStore.LogBadFileOnce(key, $"Couldn't decode custom skyline \"{entry.Name}\" (expected JPG or PNG).");
                        return null;
                    }
                }
            }
            catch (Exception e)
            {
                if (tex != null) Object.Destroy(tex);
                _failedKeys.Add(key);
                SkyStore.LogBadFileOnce(key, $"Couldn't upload custom skyline \"{entry.Name}\": {e.Message}");
                return null;
            }

            _cache.Add(new CachedTexture { Key = key, Texture = tex });
            EvictCacheIfNeeded(key);
            return tex;
        }

        private void EvictCacheIfNeeded(string protectKey)
        {
            string backKey = _backEntry != null ? _backEntry.FilePath : null;
            string frontKey = _frontEntry != null ? _frontEntry.FilePath : null;
            int limit = GpuPolicy.SkylineCacheLimit(_frontEntry != null, _loadTask != null);

            for (int i = 0; i < _cache.Count && _cache.Count > limit; )
            {
                string k = _cache[i].Key;
                if (string.Equals(k, protectKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k, backKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k, frontKey, StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }
                if (_cache[i].Texture != null) Object.Destroy(_cache[i].Texture);
                _cache.RemoveAt(i);
            }
        }

        private void ReleaseCache()
        {
            if (_backMat != null) _backMat.SetTexture(BaseMapId, null);
            if (_frontMat != null) _frontMat.SetTexture(BaseMapId, null);
            for (int i = 0; i < _cache.Count; i++)
                if (_cache[i].Texture != null) Object.Destroy(_cache[i].Texture);
            _cache.Clear();
        }

        private bool EnsureResources()
        {
            if (_meshFull != null && _meshHemi != null && _backMat != null && _frontMat != null && _renderPass != null)
                return true;

            if (_backMat != null) { Object.Destroy(_backMat); _backMat = null; }
            if (_frontMat != null) { Object.Destroy(_frontMat); _frontMat = null; }
            if (_meshFull != null) { Object.Destroy(_meshFull); _meshFull = null; }
            if (_meshHemi != null) { Object.Destroy(_meshHemi); _meshHemi = null; }
            _backMesh = null;
            _frontMesh = null;
            _backEntry = null;
            _frontEntry = null;
            _fade = 1f;
            _snapNext = true;

            Shader shader = Shader.Find(UnlitShaderName);
            if (shader == null)
            {
                if (!_loggedMissingShader)
                {
                    _loggedMissingShader = true;
                    Plugin.Log?.LogWarning($"2D skylines couldn't find shader \"{UnlitShaderName}\".");
                }
                return false;
            }

            _meshFull = SkyDomeMesh.CreateUnityMesh(64, 32, hemisphere: false);
            _meshHemi = SkyDomeMesh.CreateUnityMesh(64, 32, hemisphere: true);
            _backMat = CreateDomeMaterial(shader, "LightGreen Skyline Back", transparent: false);
            _frontMat = CreateDomeMaterial(shader, "LightGreen Skyline Front", transparent: true);
            if (_renderPass == null) _renderPass = new SkylineRenderPass(this);
            return true;
        }

        private static Material CreateDomeMaterial(Shader shader, string name, bool transparent)
        {
            var mat = new Material(shader) { name = name, hideFlags = HideFlags.DontSave };
            mat.SetFloat("_Surface", transparent ? 1f : 0f);
            mat.SetFloat("_Blend", 0f);
            mat.SetFloat("_AlphaClip", 0f);
            mat.SetFloat("_Cull", (float)CullMode.Back);
            mat.SetFloat("_ZWrite", 0f);
            mat.SetFloat("_SrcBlend", transparent ? (float)BlendMode.SrcAlpha : (float)BlendMode.One);
            mat.SetFloat("_DstBlend", transparent ? (float)BlendMode.OneMinusSrcAlpha : (float)BlendMode.Zero);
            mat.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
            mat.SetFloat("_DstBlendAlpha", transparent ? (float)BlendMode.OneMinusSrcAlpha : (float)BlendMode.Zero);
            mat.SetOverrideTag("RenderType", transparent ? "Transparent" : "Opaque");
            if (transparent) mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            else mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");

            mat.SetShaderPassEnabled("DepthOnly", false);
            mat.SetShaderPassEnabled("DepthNormals", false);
            mat.SetShaderPassEnabled("DepthNormalsOnly", false);
            mat.SetShaderPassEnabled("ShadowCaster", false);

            mat.SetColor(BaseColorId, Color.white);
            return mat;
        }

        private void BindBack(Texture2D tex)
        {
            _backMesh = SkyDomeMesh.IsHemisphereTexture(tex.width, tex.height) ? _meshHemi : _meshFull;
            _backMat.SetTexture(BaseMapId, tex);
        }

        private void BindFront(Texture2D tex)
        {
            _frontMesh = SkyDomeMesh.IsHemisphereTexture(tex.width, tex.height) ? _meshHemi : _meshFull;
            _frontMat.SetTexture(BaseMapId, tex);
        }

        private void SetBackColor(Color color)
        {
            if (_hasBackTint && color == _lastBackTint) return;
            _lastBackTint = color;
            _hasBackTint = true;
            _backMat.SetColor(BaseColorId, color);
        }

        private void SetFrontColor(Color color)
        {
            if (_hasFrontTint && color == _lastFrontTint) return;
            _lastFrontTint = color;
            _hasFrontTint = true;
            _frontMat.SetColor(BaseColorId, color);
        }

        public void Restore()
        {
            HookCamera(false);
            if (_active)
            {
                _active = false;
                _environment.SetSkyOverride(active: false);
            }
            _backEntry = null;
            _frontEntry = null;
            _backMesh = null;
            _frontMesh = null;
            _hasBackTint = false;
            _hasFrontTint = false;
            _fade = 1f;
            _snapNext = true;

            if (GpuPolicy.ShouldReleaseSkylineCache(GameEvents.InHole, Settings.Enabled.Value, IsOffSetting(Settings.Skyline.Value)))
                ReleaseCache();
        }

        internal void Destroy()
        {
            Restore();
            DrainCompletedLoad();
            _loadTask = null;
            _loadingKey = null;
            _loadingName = null;
            ReleaseCache();
            _renderPass = null;
            if (_backMat != null) { Object.Destroy(_backMat); _backMat = null; }
            if (_frontMat != null) { Object.Destroy(_frontMat); _frontMat = null; }
            if (_meshFull != null) { Object.Destroy(_meshFull); _meshFull = null; }
            if (_meshHemi != null) { Object.Destroy(_meshHemi); _meshHemi = null; }
            _failedKeys.Clear();
            _storeRevisionSeen = -1;
            _lastMissingName = null;
        }

        private sealed class SkylinePassData
        {
            internal Mesh BackMesh;
            internal Material BackMat;
            internal Matrix4x4 BackMatrix;
            internal bool DrawFront;
            internal Mesh FrontMesh;
            internal Material FrontMat;
            internal Matrix4x4 FrontMatrix;
            internal bool UseCustomProjection;
            internal Matrix4x4 ViewMatrix;
            internal Matrix4x4 SkyProjection;
            internal Matrix4x4 OriginalProjection;
        }

        /// <summary>
        /// Draws the far-radius 2D sky dome(s) after opaque geometry populates depth (<c>BeforeRenderingSkybox</c>)
        /// with <c>ZTest LEqual</c> / <c>ZWrite Off</c>, temporarily suppressing fog keywords so distant horizons
        /// never wash out while hardware Early-Z/Hi-Z skips all occluded world pixels.
        /// </summary>
        private sealed class SkylineRenderPass : ScriptableRenderPass
        {
            private readonly SkylineSystem _owner;

            internal SkylineRenderPass(SkylineSystem owner)
            {
                _owner = owner;
                renderPassEvent = RenderPassEvent.BeforeRenderingSkybox;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (PassGuard.Broken || !_owner._active || _owner._backMesh == null || _owner._backMat == null)
                    return;
                try
                {
                    UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                    if (cameraData.camera == null) return;
                    bool isRefl = PlanarReflections.IsReflectionCamera(cameraData.camera);
                    Camera main = GameManager.Camera;
                    if (!PlanarReflectionMath.ShouldRecordSkylineForCamera(
                            isRefl, cameraData.cameraType, main != null, ReferenceEquals(cameraData.camera, main)))
                        return;
                    UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                    if (!resourceData.activeColorTexture.IsValid() || !resourceData.activeDepthTexture.IsValid())
                        return;

                    Vector3 camPos = cameraData.worldSpaceCameraPos;
                    float r = SkyDomeMesh.FarDomeRadius(cameraData.camera.farClipPlane, cameraData.camera.nearClipPlane);
                    bool drawFront = _owner._frontEntry != null && _owner._frontMesh != null && _owner._frontMat != null;

                    using (IRasterRenderGraphBuilder builder = renderGraph.AddRasterRenderPass<SkylinePassData>(
                               "LightGreen 2D Skyline", out SkylinePassData data, PassSampler))
                    {
                        data.BackMesh = _owner._backMesh;
                        data.BackMat = _owner._backMat;
                        data.BackMatrix = Matrix4x4.TRS(camPos, Quaternion.identity, new Vector3(r, r, r));
                        data.DrawFront = drawFront;
                        data.UseCustomProjection = isRefl;
                        if (isRefl)
                        {
                            data.ViewMatrix = cameraData.GetViewMatrix();
                            data.SkyProjection = PlanarReflections.NonObliqueProjection;
                            data.OriginalProjection = cameraData.GetProjectionMatrix();
                        }
                        if (drawFront)
                        {
                            float rf = r * 0.999f;
                            data.FrontMesh = _owner._frontMesh;
                            data.FrontMat = _owner._frontMat;
                            data.FrontMatrix = Matrix4x4.TRS(camPos, Quaternion.identity, new Vector3(rf, rf, rf));
                        }
                        builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.Write);
                        builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.Read);
                        builder.AllowGlobalStateModification(true);
                        builder.AllowPassCulling(false);
                        builder.SetRenderFunc((SkylinePassData d, RasterGraphContext context) =>
                        {
                            bool fogOn = RenderSettings.fog;
                            FogMode mode = RenderSettings.fogMode;
                            bool disableLinear = fogOn && mode == FogMode.Linear;
                            bool disableExp = fogOn && mode == FogMode.Exponential;
                            bool disableExp2 = fogOn && mode == FogMode.ExponentialSquared;
                            if (disableLinear) context.cmd.SetKeyword(FogLinearKeyword, false);
                            else if (disableExp) context.cmd.SetKeyword(FogExpKeyword, false);
                            else if (disableExp2) context.cmd.SetKeyword(FogExp2Keyword, false);
                            if (d.UseCustomProjection) context.cmd.SetViewProjectionMatrices(d.ViewMatrix, d.SkyProjection);
                            try
                            {
                                context.cmd.DrawMesh(d.BackMesh, d.BackMatrix, d.BackMat, 0, 0);
                                if (d.DrawFront) context.cmd.DrawMesh(d.FrontMesh, d.FrontMatrix, d.FrontMat, 0, 0);
                            }
                            finally
                            {
                                if (d.UseCustomProjection) context.cmd.SetViewProjectionMatrices(d.ViewMatrix, d.OriginalProjection);
                                if (disableLinear) context.cmd.SetKeyword(FogLinearKeyword, true);
                                else if (disableExp) context.cmd.SetKeyword(FogExpKeyword, true);
                                else if (disableExp2) context.cmd.SetKeyword(FogExp2Keyword, true);
                            }
                        });
                    }
                }
                catch (Exception e)
                {
                    PassGuard.Fail(e);
                }
            }
        }
    }
}
