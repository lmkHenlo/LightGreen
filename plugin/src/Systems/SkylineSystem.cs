using System;
using System.Collections.Generic;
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

        private SkyEntry _backEntry;
        private SkyEntry _frontEntry;
        private float _fade = 1f;
        private bool _snapNext = true;
        private int _storeRevisionSeen = -1;
        private string _lastMissingName;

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
                Restore();
                return;
            }

            if (SkyStore.Revision != _storeRevisionSeen)
            {
                _storeRevisionSeen = SkyStore.Revision;
                _failedKeys.Clear();
                _lastMissingName = null;
            }

            SkyEntry target = SkyStore.Find(wantedSetting);
            if (target == null)
            {
                if (!string.Equals(_lastMissingName, wantedSetting, StringComparison.OrdinalIgnoreCase))
                {
                    _lastMissingName = wantedSetting;
                    Plugin.Log?.LogWarning($"Custom skyline \"{wantedSetting}\" wasn't found in LightGreen.skies; showing the hole's vanilla sky.");
                }
                Restore();
                return;
            }
            _lastMissingName = null;

            if (!EnsureResources()) return;

            Texture2D targetTex = GetOrLoadTexture(target);
            if (targetTex == null)
            {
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
                        Texture2D midTex = GetOrLoadTexture(_frontEntry);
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
                Plugin.LogChange("hole:skyline", $"Skyline: {target.Name}.");
            }
            _snapNext = false;

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (_frontEntry != null)
            {
                _fade = Mathf.Min(1f, _fade + dt / CrossfadeSeconds);
                if (_fade >= 1f)
                {
                    Texture2D frontTex = GetOrLoadTexture(_frontEntry);
                    if (frontTex != null) BindDome(_backFilter, _backMat, frontTex);
                    _backEntry = _frontEntry;
                    _frontEntry = null;
                    _frontGo.SetActive(false);
                }
            }

            // Compute harmonized tint and alpha blend.
            Color backTint = ComputeTint();
            backTint.a = 1f;
            SetColor(_backMat, backTint);

            if (_frontEntry != null)
            {
                float smooth = _fade * _fade * (3f - 2f * _fade);
                Color frontTint = backTint;
                frontTint.a = smooth;
                SetColor(_frontMat, frontTint);
            }

            if (!_root.activeSelf) _root.SetActive(true);
            _active = true;
            _environment.SetSkyOverride(active: true);
            SyncCamera();
        }

        /// <summary>
        /// Keeps the 2D sky dome locked to the active camera in <c>LateUpdate</c> (after follow/spectator/flyover camera
        /// movement), eliminating any 1-frame lag on instant camera cuts.
        /// </summary>
        internal void SyncCamera()
        {
            if (!_active || _root == null) return;
            Camera camera = GameManager.Camera ?? Camera.main;
            if (camera == null) return;

            Vector3 camPos = camera.transform.position;
            float fogStart = RenderSettings.fog ? RenderSettings.fogStartDistance : 250f;
            float r = SkyDomeMesh.SafeDomeRadius(fogStart, camera.nearClipPlane, Vr.IsRunning);

            _root.transform.position = camPos;
            _backTr.localRotation = Quaternion.identity;
            _backTr.localScale = new Vector3(r, r, r);

            if (_frontGo.activeSelf)
            {
                float rf = r * 0.99f;
                _frontTr.localRotation = Quaternion.identity;
                _frontTr.localScale = new Vector3(rf, rf, rf);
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

        private Texture2D GetOrLoadTexture(SkyEntry entry)
        {
            string key = entry.FilePath;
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

            if (_failedKeys.Contains(key)) return null;
            if (!SkyStore.TryReadBytes(entry, out byte[] bytes))
            {
                _failedKeys.Add(key);
                return null;
            }

            // mipChain: false prevents the 1-pixel vertical UV-wrap seam common on equirectangular panoramas.
            var tex = new Texture2D(2, 2, TextureFormat.RGB24, mipChain: false)
            {
                name = "LightGreen Skyline " + entry.Name,
                hideFlags = HideFlags.DontSave,
                wrapModeU = TextureWrapMode.Repeat,
                wrapModeV = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 1,
            };
            if (!_loggedTexLimit && SystemInfo.maxTextureSize > 0 && SystemInfo.maxTextureSize < 16384)
            {
                _loggedTexLimit = true;
                Plugin.Log?.LogWarning($"GPU max texture size is {SystemInfo.maxTextureSize} px; 16K skylines may be downscaled by the driver.");
            }
            if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: true))
            {
                Object.Destroy(tex);
                _failedKeys.Add(key);
                Plugin.Log?.LogWarning($"Couldn't decode custom skyline \"{entry.Name}\" (expected JPG or PNG).");
                return null;
            }

            _cache.Add(new CachedTexture { Key = key, Texture = tex });
            EvictCacheIfNeeded();
            return tex;
        }

        private void EvictCacheIfNeeded()
        {
            string backKey = _backEntry != null ? _backEntry.FilePath : null;
            string frontKey = _frontEntry != null ? _frontEntry.FilePath : null;

            for (int i = 0; i < _cache.Count && _cache.Count > MaxCachedTextures; )
            {
                string k = _cache[i].Key;
                if (string.Equals(k, backKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k, frontKey, StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }
                if (_cache[i].Texture != null) Object.Destroy(_cache[i].Texture);
                _cache.RemoveAt(i);
            }
        }

        private bool EnsureResources()
        {
            if (_root != null && _meshFull != null && _meshHemi != null && _backMat != null && _frontMat != null) return true;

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

        private static void SetColor(Material mat, Color color)
        {
            mat.SetColor(BaseColorId, color);
            mat.SetColor(ColorId, color);
        }

        public void Restore()
        {
            if (_active)
            {
                _active = false;
                _environment.SetSkyOverride(active: false);
            }
            if (_root != null && _root.activeSelf) _root.SetActive(false);
            if (_frontGo != null && _frontGo.activeSelf) _frontGo.SetActive(false);
            _backEntry = null;
            _frontEntry = null;
            _fade = 1f;
            _snapNext = true;
        }

        internal void Destroy()
        {
            Restore();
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
            for (int i = 0; i < _cache.Count; i++)
                if (_cache[i].Texture != null) Object.Destroy(_cache[i].Texture);
            _cache.Clear();
            _failedKeys.Clear();
            _storeRevisionSeen = -1;
            _lastMissingName = null;
        }
    }
}
