using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// Renders custom 2D equirectangular skylines dropped into <c>BepInEx/config/LightGreen.skies/</c> behind the
    /// world using SBG's compiled <c>Universal Render Pipeline/Unlit</c> shader — supporting both 2:1 full-sphere and
    /// 4:1 upper-hemisphere panoramas with zero custom shader bundles, zero fog washout, zero depth writes, and smooth
    /// dual-dome crossfades.
    /// </summary>
    internal sealed class SkylineSystem : IFeature, IMapAware
    {
        private const string UnlitShaderName = "Universal Render Pipeline/Unlit";
        private const int IgnoreRaycastLayer = 2;
        private const int MaxCachedTextures = 2;
        private const float CrossfadeSeconds = 0.75f;

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");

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

        private GameObject _root;
        private Mesh _meshFull, _meshHemi;
        private GameObject _backGo, _frontGo;
        private Transform _backTr, _frontTr;
        private MeshFilter _backFilter, _frontFilter;
        private Material _backMat, _frontMat;
        private bool _loggedMissingShader;
        private bool _loggedTexLimit;
        private bool _active;
        private bool _hookedCamera;
        private float _lastRadius = -1f;
        private float _lastFrontRadius = -1f;
        private Vector3 _lastCamPos;
        private bool _hasCamPos;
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
            if (string.IsNullOrWhiteSpace(wantedSetting) ||
                string.Equals(wantedSetting.Trim(), SkyStore.OffMode, StringComparison.OrdinalIgnoreCase))
            {
                _lastMissingName = null;
                DrainCompletedLoad();
                Restore();
                ReleaseCache();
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
                _fade = 1f;
                BindDome(_backFilter, _backMat, targetTex);
                _frontGo.SetActive(false);
                _snapNext = false;
                Plugin.LogChange("hole:skyline", $"Skyline: {target.Name}.");
            }
            else if (!SameEntry(target, _frontEntry ?? _backEntry))
            {
                if (_snapNext)
                {
                    _backEntry = target;
                    _frontEntry = null;
                    _fade = 1f;
                    BindDome(_backFilter, _backMat, targetTex);
                    _frontGo.SetActive(false);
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
                            BindDome(_backFilter, _backMat, midTex);
                        }
                    }
                    _frontEntry = target;
                    BindDome(_frontFilter, _frontMat, targetTex);
                    _fade = 0f;
                    _frontGo.SetActive(true);
                }
                EvictCacheIfNeeded(null);
                Plugin.LogChange("hole:skyline", $"Skyline: {target.Name}.");
            }
            else if (_frontEntry != null && _frontMat.GetTexture(BaseMapId) == null)
            {
                BindDome(_frontFilter, _frontMat, targetTex);
            }
            _snapNext = false;

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (_frontEntry != null)
            {
                _fade = Mathf.Min(1f, _fade + dt / CrossfadeSeconds);
                if (_fade >= 1f)
                {
                    Texture2D frontTex = FindCachedTexture(_frontEntry.FilePath) ?? targetTex;
                    if (frontTex != null) BindDome(_backFilter, _backMat, frontTex);
                    _backEntry = _frontEntry;
                    _frontEntry = null;
                    _frontGo.SetActive(false);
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

            if (!_root.activeSelf) _root.SetActive(true);
            bool newlyActive = !_active;
            _active = true;
            HookCamera(true);
            _environment.SetSkyOverride(active: true);
            if (newlyActive) SyncCamera(GameManager.Camera ?? Camera.main);
        }

        private void HookCamera(bool on)
        {
            if (on == _hookedCamera) return;
            _hookedCamera = on;
            if (on) RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            else RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (!_active || camera == null || camera.cameraType != CameraType.Game) return;
            Camera main = GameManager.Camera;
            if (main != null && camera != main) return;
            SyncCamera(camera);
        }

        /// <summary>
        /// Keeps the 2D sky dome locked to the camera right before rendering (after CameraModuleController, XR pose
        /// updates, and EnvironmentFogRendererFeature's fog override), preventing 1-frame lag and fog washout.
        /// </summary>
        private void SyncCamera(Camera camera)
        {
            if (!_active || _root == null || camera == null) return;

            Vector3 camPos = camera.transform.position;
            float fogStart = RenderSettings.fog ? RenderSettings.fogStartDistance : 250f;
            float r = SkyDomeMesh.SafeDomeRadius(fogStart, camera.nearClipPlane, Vr.IsRunning);

            if (!_hasCamPos || camPos != _lastCamPos)
            {
                _lastCamPos = camPos;
                _hasCamPos = true;
                _root.transform.position = camPos;
            }
            if (!Mathf.Approximately(r, _lastRadius))
            {
                _lastRadius = r;
                _backTr.localScale = new Vector3(r, r, r);
            }

            if (_frontEntry != null)
            {
                float rf = r * 0.99f;
                if (!Mathf.Approximately(rf, _lastFrontRadius))
                {
                    _lastFrontRadius = rf;
                    _frontTr.localScale = new Vector3(rf, rf, rf);
                }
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

            for (int i = 0; i < _cache.Count && _cache.Count > MaxCachedTextures; )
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
            if (_backMat != null)
            {
                _backMat.SetTexture(BaseMapId, null);
                _backMat.SetTexture(MainTexId, null);
            }
            if (_frontMat != null)
            {
                _frontMat.SetTexture(BaseMapId, null);
                _frontMat.SetTexture(MainTexId, null);
            }
            for (int i = 0; i < _cache.Count; i++)
                if (_cache[i].Texture != null) Object.Destroy(_cache[i].Texture);
            _cache.Clear();
        }

        private bool EnsureResources()
        {
            if (_root != null && _meshFull != null && _meshHemi != null && _backMat != null && _frontMat != null &&
                _backGo != null && _frontGo != null && _backFilter != null && _frontFilter != null &&
                _backTr != null && _frontTr != null)
                return true;

            // Partial external destruction: clean up any surviving objects before recreating cleanly.
            if (_root != null) { Object.Destroy(_root); _root = null; }
            _backGo = _frontGo = null;
            _backTr = _frontTr = null;
            _backFilter = _frontFilter = null;
            if (_backMat != null) { Object.Destroy(_backMat); _backMat = null; }
            if (_frontMat != null) { Object.Destroy(_frontMat); _frontMat = null; }
            if (_meshFull != null) { Object.Destroy(_meshFull); _meshFull = null; }
            if (_meshHemi != null) { Object.Destroy(_meshHemi); _meshHemi = null; }
            _backEntry = null;
            _frontEntry = null;
            _lastRadius = -1f;
            _lastFrontRadius = -1f;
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
            _backMat = CreateDomeMaterial(shader, "LightGreen Skyline Back", transparent: false, queue: 1000);
            _frontMat = CreateDomeMaterial(shader, "LightGreen Skyline Front", transparent: true, queue: 1001);

            _root = new GameObject("LightGreen 2D skyline") { hideFlags = HideFlags.DontSave };
            Object.DontDestroyOnLoad(_root);

            _backGo = CreateDomeObject("BackDome", _backMat, out _backFilter);
            _frontGo = CreateDomeObject("FrontDome", _frontMat, out _frontFilter);
            _backTr = _backGo.transform;
            _frontTr = _frontGo.transform;
            _frontGo.SetActive(false);
            _root.SetActive(false);
            return true;
        }

        private static Material CreateDomeMaterial(Shader shader, string name, bool transparent, int queue)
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

            // Never write to the depth, depth-normals, or shadow maps (keeps HTrace AO, fog, and shadows unaffected).
            mat.SetShaderPassEnabled("DepthOnly", false);
            mat.SetShaderPassEnabled("DepthNormals", false);
            mat.SetShaderPassEnabled("DepthNormalsOnly", false);
            mat.SetShaderPassEnabled("ShadowCaster", false);

            mat.renderQueue = queue;
            mat.SetColor(BaseColorId, Color.white);
            mat.SetColor(ColorId, Color.white);
            return mat;
        }

        private GameObject CreateDomeObject(string name, Material mat, out MeshFilter mf)
        {
            var go = new GameObject(name) { hideFlags = HideFlags.DontSave, layer = IgnoreRaycastLayer };
            go.transform.SetParent(_root.transform, false);
            mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = _meshFull;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            return go;
        }

        private void BindDome(MeshFilter filter, Material mat, Texture2D tex)
        {
            if (filter != null)
                filter.sharedMesh = SkyDomeMesh.IsHemisphereTexture(tex.width, tex.height) ? _meshHemi : _meshFull;
            mat.SetTexture(BaseMapId, tex);
            mat.SetTexture(MainTexId, tex);
        }

        private void SetBackColor(Color color)
        {
            if (_hasBackTint && color == _lastBackTint) return;
            _lastBackTint = color;
            _hasBackTint = true;
            SetColor(_backMat, color);
        }

        private void SetFrontColor(Color color)
        {
            if (_hasFrontTint && color == _lastFrontTint) return;
            _lastFrontTint = color;
            _hasFrontTint = true;
            SetColor(_frontMat, color);
        }

        private static void SetColor(Material mat, Color color)
        {
            mat.SetColor(BaseColorId, color);
            mat.SetColor(ColorId, color);
        }

        public void Restore()
        {
            HookCamera(false);
            if (_active)
            {
                _active = false;
                _environment.SetSkyOverride(active: false);
            }
            if (_root != null && _root.activeSelf) _root.SetActive(false);
            if (_frontGo != null && _frontGo.activeSelf) _frontGo.SetActive(false);
            _backEntry = null;
            _frontEntry = null;
            _lastRadius = -1f;
            _lastFrontRadius = -1f;
            _hasCamPos = false;
            _hasBackTint = false;
            _hasFrontTint = false;
            _fade = 1f;
            _snapNext = true;
        }

        internal void Destroy()
        {
            Restore();
            DrainCompletedLoad();
            _loadTask = null;
            _loadingKey = null;
            _loadingName = null;
            ReleaseCache();
            if (_root != null)
            {
                Object.Destroy(_root);
                _root = null;
            }
            _backGo = _frontGo = null;
            _backTr = _frontTr = null;
            _backFilter = _frontFilter = null;
            if (_backMat != null)
            {
                Object.Destroy(_backMat);
                _backMat = null;
            }
            if (_frontMat != null)
            {
                Object.Destroy(_frontMat);
                _frontMat = null;
            }
            if (_meshFull != null)
            {
                Object.Destroy(_meshFull);
                _meshFull = null;
            }
            if (_meshHemi != null)
            {
                Object.Destroy(_meshHemi);
                _meshHemi = null;
            }
            _failedKeys.Clear();
            _storeRevisionSeen = -1;
            _lastMissingName = null;
        }
    }
}
