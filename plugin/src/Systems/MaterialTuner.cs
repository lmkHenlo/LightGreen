using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Reversible changes to the game's own materials, with the game's own shaders: shadow tint on toon materials
    /// (Effects.ShadowTint), sun highlights and time-of-day colour on water (Effects.WaterTuning), and glints on
    /// snow terrain (Effects.IceGlints). Every value is computed from the material's stock value, so applying again
    /// never compounds, and Restore puts every material back as the game had it.
    ///
    /// Only materials on renderers in the world are tuned, and all of them are let go at every map change
    /// (<see cref="Forget"/>). The game makes a copy of a player's materials on each hole and never destroys it;
    /// LightGreen used to look through every material in memory and keep each one it found, so over a long session
    /// it held tens of thousands, which also kept Unity from freeing them. Its look every 20 s then hitched (50-80 ms
    /// after two hours), and while the weather or the time of day changed, re-tuning them all took ~30 ms a frame.
    /// </summary>
    internal sealed class MaterialTuner : IFeature, IMapAware
    {
        private const string ToonShader = "Custom/ToonShader";
        private const string WaterShader = "Water 2.0";

        private static readonly int Shade1Id = MaterialEdits.RegisterProperty("_1st_ShadeColor");
        private static readonly int Shade2Id = MaterialEdits.RegisterProperty("_2nd_ShadeColor");
        private static readonly int SpecularId = MaterialEdits.RegisterProperty("_SpecularColor");
        private static readonly int ColorId = MaterialEdits.RegisterProperty("_Color");
        private static readonly int FresnelId = MaterialEdits.RegisterProperty("_FresnelColor");
        private static readonly int ReflectionFadeId = MaterialEdits.RegisterProperty("_ReflectionFade");
        private static readonly int GlitterId = MaterialEdits.RegisterProperty("_GlitterStrength");
        private static readonly int ScreenColorAId = MaterialEdits.RegisterProperty("_Color_A");
        private static readonly int ScreenColorBId = MaterialEdits.RegisterProperty("_Color_B");
        private static readonly int ScreenEnergyId = MaterialEdits.RegisterProperty("_Energy");
        private static readonly int ScreenPixelizationId = MaterialEdits.RegisterProperty("_Pixelization_Factor");
        private static readonly int LavaBubbleId = Shader.PropertyToID("_LavaBubbleEnabled");
        private static readonly int SceneLightInfluenceId = Shader.PropertyToID("_SceneLightInfluence");

        private readonly EnvironmentController _env;
        private readonly MaterialEdits _edits = new MaterialEdits();
        private readonly List<Material> _toon = new List<Material>();
        private readonly List<Material> _water = new List<Material>();
        private readonly List<Material> _terrain = new List<Material>();
        private readonly HashSet<int> _knownIds = new HashSet<int>();
        private readonly HashSet<int> _waterMatIds = new HashSet<int>();
        private readonly List<Renderer> _waterRenderers = new List<Renderer>();
        private readonly HashSet<int> _waterRendererIds = new HashSet<int>();
        private readonly List<Material> _shared = new List<Material>();
        private readonly List<Terrain> _terrains = new List<Terrain>();
        private readonly ObjectSweep<Renderer> _sweep = new ObjectSweep<Renderer>();
        private int _sweepToon, _sweepWater;
        private float _nextScan;
        private float _nextApply;
        private bool _slowScanLogged;
        private int _scansSinceRescan;
        private bool _announce;
        private bool _forceToon = true;
        private bool _forceWater = true;
        private bool _forceTerrain = true;
        private bool _forceCheckpointScreens = true;
        private ToonValues _appliedToon;
        private WaterValues _appliedWater;
        private float _appliedGlints = -1f;
        private float _appliedCheckpointDarkness = -1f;
        private float _lastSweepEnd = -100f;
        private bool _checkpointSettingsBroken;
        private Func<bool> _isPlanarActive;

        /// <summary>True while a renderer sweep is actively running across frames.</summary>
        internal bool Sweeping => _sweep.Running;
        /// <summary>True while a renderer sweep is in progress or one completed recently for the current map.</summary>
        internal bool HasSharedSweep => _sweep.Running || (_lastSweepEnd >= 0f && Time.unscaledTime - _lastSweepEnd < MaterialEdits.MaxScanDelay + 6f);
        /// <summary>Non-player toon materials discovered by the current map's sweeps (no strong refs to leaked player copies).</summary>
        internal IReadOnlyList<Material> DiscoveredWorldMaterials => _toon;
        /// <summary>Non-lava Water 2.0 renderers discovered by the current map's sweeps, for planar reflection self-occlusion suppression.</summary>
        internal IReadOnlyList<Renderer> WaterRenderers => _waterRenderers;
        /// <summary>Raised for each new material seen during a sweep so CityNight can reuse this sweep without a second one.</summary>
        internal Action<Material> OnMaterialSeen;

        internal MaterialTuner(EnvironmentController env) => _env = env;

        /// <summary>Supplies a runtime probe so <c>_ReflectionFade</c> lifts only when planar reflections are actually active.</summary>
        internal void SetPlanarActiveCheck(Func<bool> check) => _isPlanarActive = check;

        public string Name => "Materials";

        private struct ToonValues
        {
            internal Color ShadeTint;
            internal float ShadeStrength;

            internal bool Same(ToonValues o) =>
                Close(ShadeTint, o.ShadeTint) && Mathf.Abs(ShadeStrength - o.ShadeStrength) < 1e-3f;
        }

        private struct WaterValues
        {
            internal Color Specular;
            internal Color WaterTint;
            internal Color WaterFresnel;
            internal float WaterBlend;
            internal float ReflectionStrength;
            internal bool PlanarActive;

            internal bool Same(WaterValues o) =>
                Close(Specular, o.Specular) && Close(WaterTint, o.WaterTint) && Close(WaterFresnel, o.WaterFresnel) &&
                Mathf.Abs(WaterBlend - o.WaterBlend) < 1e-3f &&
                Mathf.Abs(ReflectionStrength - o.ReflectionStrength) < 1e-3f &&
                PlanarActive == o.PlanarActive;
        }

        private static bool Close(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b) + Mathf.Abs(a.a - b.a) < 2e-3f;

        /// <summary>
        /// At a map change: every material back as the game had it, and all of them let go, so the ones the old
        /// map's objects used can be freed. The new map's are found again by the scans that follow.
        /// </summary>
        internal void Forget()
        {
            Restore();
            _slowScanLogged = false;
        }

        /// <summary>A new map: let go of the old map's materials, then find the new ones (and log their counts once).</summary>
        public void OnBiomeChanged()
        {
            Forget();
            Rescan(announce: true);
        }

        /// <summary>A new hole: its objects and players' cosmetics load; look for their materials soon.</summary>
        public void OnHoleChanged() => Rescan();

        /// <summary>
        /// Looks for new materials soon (a hole or cosmetics loaded). With announce, the next scan that finds
        /// materials logs the counts (once per biome change, not on hole changes or the ToggleKey).
        /// </summary>
        internal void Rescan(bool announce = false)
        {
            _lastSweepEnd = -100f;
            _nextScan = 0f;
            _scansSinceRescan = 0;
            _announce |= announce;
        }

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            long t = WorkTiming.Now;
            if (_sweep.Running || Time.unscaledTime >= _nextScan) Scan();
            WorkTiming.Lap(FindStep, t);

            BiomePreset biome = PresetStore.ForBiome(GameEvents.CurrentBiome);
            TimePreset time = _env.Current;
            float tint = Settings.ShadowTint.Value;
            float water = Settings.WaterTuning.Value;
            float glints = Settings.IceGlints.Value * biome.glints * (Vr.IsRunning ? 0.5f : 1f);

            Color sun = _env.SunColor;
            float sunMax = Mathf.Max(0.001f, Mathf.Max(sun.r, Mathf.Max(sun.g, sun.b)));
            Color sunHue = new Color(sun.r / sunMax, sun.g / sunMax, sun.b / sunMax, 1f);

            var toonV = new ToonValues
            {
                ShadeTint = biome.shadeTint,
                ShadeStrength = Mathf.Clamp01(biome.shadeTintStrength * tint),
            };
            var waterV = new WaterValues
            {
                Specular = sunHue * (biome.waterSpecular * water),
                WaterTint = sunHue,
                WaterFresnel = _env.HorizonColor,
                WaterBlend = Mathf.Clamp01(time.waterTint * water),
                ReflectionStrength = Settings.WaterReflectionStrength.Value,
                PlanarActive = _isPlanarActive != null && _isPlanarActive(),
            };
            float darkness = Mathf.Clamp01(_env.SceneDarkness);
            bool toonDirty = _forceToon || !toonV.Same(_appliedToon);
            bool waterDirty = _forceWater || !waterV.Same(_appliedWater);
            bool terrainDirty = _forceTerrain || Mathf.Abs(glints - _appliedGlints) >= 1e-3f;
            bool checkpointDirty = !_checkpointSettingsBroken &&
                (_forceCheckpointScreens || Mathf.Abs(darkness - _appliedCheckpointDarkness) >= 0.02f);
            if (!toonDirty && !waterDirty && !terrainDirty && !checkpointDirty) return;

            bool anyForced = _forceToon || _forceWater || _forceTerrain;
            // While the weather or the time of day blends, the values change every frame; ten times a second is
            // smooth enough for water/shade colours and saves re-setting every material each frame.
            if (!anyForced && Time.unscaledTime < _nextApply) return;
            _nextApply = Time.unscaledTime + 0.1f;

            t = WorkTiming.Now;
            if (toonDirty)
            {
                _forceToon = false;
                _appliedToon = toonV;
                for (int i = 0; i < _toon.Count; i++)
                {
                    Material m = _toon[i];
                    if (m != null) ApplyToon(m, toonV);
                }
            }
            if (waterDirty)
            {
                _forceWater = false;
                _appliedWater = waterV;
                for (int i = 0; i < _water.Count; i++)
                {
                    Material m = _water[i];
                    if (m != null) ApplyWater(m, waterV);
                }
            }
            if (terrainDirty)
            {
                _forceTerrain = false;
                _appliedGlints = glints;
                for (int i = 0; i < _terrain.Count; i++)
                {
                    Material m = _terrain[i];
                    if (m != null) ApplyTerrain(m, glints);
                }
            }
            if (checkpointDirty)
            {
                CheckpointSettings cp = TryGetCheckpointSettings();
                if (cp != null)
                {
                    _forceCheckpointScreens = false;
                    _appliedCheckpointDarkness = darkness;
                    ApplyCheckpointScreen(cp.ScreenActiveMaterial, active: true, darkness);
                    ApplyCheckpointScreen(cp.ScreenInactiveMaterial, active: false, darkness);
                }
            }
            WorkTiming.Lap(TuneStep, t);
        }

        // Steps of the Materials part in the timing log: looking for materials, and setting them.
        private static readonly int FindStep = WorkTiming.Step("Materials: find");
        private static readonly int TuneStep = WorkTiming.Step("Materials: tune");

        // ---- Finding materials --------------------------------------------------------------------

        /// <summary>
        /// Looks for new materials on the renderers in the world (inactive ones too, so pooled objects are ready
        /// when shown), not every material in memory: copies the game left behind with destroyed objects aren't
        /// drawn. The renderers are gone through a few frames at a time (<see cref="ObjectSweep{T}"/>), so no
        /// frame carries the whole 3-5 ms; what's found is tuned when the sweep ends.
        /// </summary>
        private void Scan()
        {
            if (!_sweep.Running)
            {
                // Eager while a hole loads in (3 s x 3 for players/cosmetics), then backs off (6 s -> 15 s -> 45 s).
                _nextScan = Time.unscaledTime + MaterialEdits.NextScanDelay(_scansSinceRescan++);
                _edits.ForgetDestroyed();
                _toon.RemoveAll(m => m == null);
                _water.RemoveAll(m => m == null);
                _terrain.RemoveAll(m => m == null);
                _waterRenderers.RemoveAll(r => r == null);
                _sweepToon = 0;
                _sweepWater = 0;
                _sweep.Start(FindObjectsInactive.Include);
            }

            _sweep.BeginFrame();
            while (_sweep.Next(out Renderer r))
            {
                r.GetSharedMaterials(_shared);
                bool hasWater = false;
                for (int i = 0; i < _shared.Count; i++)
                {
                    Material m = _shared[i];
                    if (m == null || (m.hideFlags & HideFlags.DontSave) != 0) continue;
                    int matId = m.GetInstanceID();
                    if (!_knownIds.Add(matId))
                    {
                        if (_waterMatIds.Contains(matId)) hasWater = true;
                        continue;
                    }
                    OnMaterialSeen?.Invoke(m);
                    Shader s = m.shader;
                    if (s == null) continue;
                    string shader = s.name;
                    if (shader == ToonShader)
                    {
                        if (!IsPlayerMaterial(m))
                        {
                            AdoptToon(m);
                            _toon.Add(m);
                            _sweepToon++;
                        }
                    }
                    else if (shader == WaterShader && !IsSelfLitFluid(m))
                    {
                        AdoptWater(m);
                        _water.Add(m);
                        _waterMatIds.Add(matId);
                        _sweepWater++;
                        hasWater = true;
                    }
                }
                if (hasWater && _waterRendererIds.Add(r.GetInstanceID()))
                    _waterRenderers.Add(r);
            }
            _shared.Clear();
            if (!_sweep.EndFrame()) return;
            _lastSweepEnd = Time.unscaledTime;

            bool foundTerrain = false;
            _terrains.Clear();
            Terrain.GetActiveTerrains(_terrains);
            for (int i = 0; i < _terrains.Count; i++)
            {
                Terrain tr = _terrains[i];
                Material m = tr != null ? tr.materialTemplate : null;
                if (m == null || _terrain.Contains(m) || !m.HasProperty(GlitterId)) continue;
                if (!_edits.IsTracked(m)) _edits.AdoptFloat(m, GlitterId);
                _terrain.Add(m);
                foundTerrain = true;
            }
            _terrains.Clear();

            if (_sweepToon > 0) _forceToon = true;
            if (_sweepWater > 0) _forceWater = true;
            if (foundTerrain) _forceTerrain = true;

            if (_sweepToon + _sweepWater > 0 && _announce)
            {
                _announce = false;
                Plugin.Log.LogInfo($"Materials tuned: {_toon.Count} toon, {_water.Count} water, {_terrain.Count} terrain " +
                                   $"(looked through {_sweep.Count} renderers in {_sweep.TotalMs:0.0} ms over {_sweep.Frames} frames).");
            }
            // Each frame's share is capped; a sweep that took this long in all means the finding call itself
            // is slow (it can't be split).
            if (!_slowScanLogged && _sweep.TotalMs > 8.0)
            {
                _slowScanLogged = true;
                Plugin.Log.LogWarning($"Materials: looking for new materials took {_sweep.TotalMs:0.0} ms over {_sweep.Frames} frames " +
                                      $"({_sweep.Count} renderers, {_knownIds.Count} materials). Logged once per map.");
            }
        }

        /// <summary>
        /// A toon material copied from one LightGreen already edited (cosmetics are instanced at runtime) starts
        /// with LightGreen's values; record the values they replaced as its stock.
        /// </summary>
        private void AdoptToon(Material m)
        {
            if (_edits.IsTracked(m)) return;
            _edits.AdoptColor(m, Shade1Id);
            _edits.AdoptColor(m, Shade2Id);
        }

        private void AdoptWater(Material m)
        {
            if (_edits.IsTracked(m)) return;
            _edits.AdoptColor(m, SpecularId);
            _edits.AdoptColor(m, ColorId);
            _edits.AdoptColor(m, FresnelId);
            _edits.AdoptFloat(m, ReflectionFadeId);
        }

        // ---- Toon: shadow tint --------------------------------------------------------------------

        private void ApplyToon(Material m, ToonValues v)
        {
            TintShade(m, Shade1Id, v);
            TintShade(m, Shade2Id, v);
        }

        /// <summary>
        /// Players, their cosmetics and held items fade out near the camera (_CAMERAFADE_ON) and aren't cut-out
        /// foliage. Checked once at Scan time so player materials are skipped from tuning altogether.
        /// </summary>
        private static bool IsPlayerMaterial(Material m)
        {
            if (!m.IsKeywordEnabled("_CAMERAFADE_ON")) return false;
            if (!m.IsKeywordEnabled("_ALPHACUTOFFENABLE_ON")) return true;
            // Cut-out with camera fade is mostly foliage, except the face parts.
            string name = m.name;
            return name.StartsWith("Eyes", StringComparison.Ordinal) || name.StartsWith("Eyebrows", StringComparison.Ordinal) ||
                   name.StartsWith("Mouth", StringComparison.Ordinal) || name.StartsWith("Cheeks", StringComparison.Ordinal);
        }

        /// <summary>Moves a shade colour's hue toward the tint while keeping the material's own brightness.</summary>
        private void TintShade(Material m, int propertyId, ToonValues v)
        {
            if (!m.HasProperty(propertyId)) return;
            Color stock = _edits.StockColor(m, propertyId);
            if (v.ShadeStrength <= 0f)
            {
                _edits.SetColor(m, propertyId, stock);
                return;
            }
            float stockLum = Luminance(stock);
            float tintLum = Mathf.Max(0.001f, Luminance(v.ShadeTint));
            Color target = v.ShadeTint * (stockLum / tintLum);
            Color result = Color.Lerp(stock, target, v.ShadeStrength);
            result.a = stock.a;
            _edits.SetColor(m, propertyId, result);
        }

        // ---- Water ---------------------------------------------------------------------------------

        /// <summary>
        /// Lava ("Lava.mat") and self-lit cave ponds ("Lava Pond_Cave.mat") share the "Water 2.0" shader with HDR
        /// emissive colours and _SceneLightInfluence = 0; skip them so water tuning doesn't crush molten lava glow.
        /// </summary>
        private static bool IsSelfLitFluid(Material m) =>
            (m.HasProperty(LavaBubbleId) && m.GetFloat(LavaBubbleId) > 0.5f) ||
            (m.HasProperty(SceneLightInfluenceId) && m.GetFloat(SceneLightInfluenceId) <= 0.001f);

        private void ApplyWater(Material m, WaterValues v)
        {
            if (m.HasProperty(SpecularId))
            {
                Color stock = _edits.StockColor(m, SpecularId);
                Color spec = stock + v.Specular;
                spec.a = stock.a;
                _edits.SetColor(m, SpecularId, spec);
            }
            if (m.HasProperty(ColorId))
            {
                Color stock = _edits.StockColor(m, ColorId);
                Color tinted = Color.Lerp(stock, stock * v.WaterTint, v.WaterBlend);
                tinted.a = stock.a;
                _edits.SetColor(m, ColorId, tinted);
            }
            if (m.HasProperty(FresnelId))
            {
                Color stock = _edits.StockColor(m, FresnelId);
                Color fresnel = Color.Lerp(stock, v.WaterFresnel, v.WaterBlend * 0.5f);
                fresnel.a = stock.a;
                _edits.SetColor(m, FresnelId, fresnel);
            }
            if (m.HasProperty(ReflectionFadeId))
            {
                float stock = _edits.StockFloat(m, ReflectionFadeId);
                float fade = PlanarReflectionMath.ComputeReflectionFade(stock, v.ReflectionStrength, v.PlanarActive);
                _edits.SetFloat(m, ReflectionFadeId, fade);
            }
        }

        // ---- Terrain glints ------------------------------------------------------------------------

        private void ApplyTerrain(Material m, float glints)
        {
            float stock = _edits.StockFloat(m, GlitterId);
            _edits.SetFloat(m, GlitterId, glints > 0f ? Mathf.Max(stock, stock * (1f + glints)) : stock);
        }

        // ---- Checkpoint CRT screens ---------------------------------------------------------------

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static CheckpointSettings ReadCheckpointSettings() =>
            GameManager.HasInstance ? GameManager.CheckpointSettings : null;

        private CheckpointSettings TryGetCheckpointSettings()
        {
            if (_checkpointSettingsBroken) return null;
            try
            {
                return ReadCheckpointSettings();
            }
            catch (Exception e) when (e is MissingMemberException || e is TypeLoadException)
            {
                _checkpointSettingsBroken = true;
                CoreLog.FailedOnce("materials:checkpoint", "Couldn't read GameManager.CheckpointSettings; checkpoint screens keep stock look", e);
                return null;
            }
            catch
            {
                return null;
            }
        }

        private void ApplyCheckpointScreen(Material m, bool active, float darkness)
        {
            if (m == null) return;
            TextureArt.CheckpointScreenLook(active, darkness, out Color bg, out Color icon, out float energy, out float pixelization);
            if (m.HasProperty(ScreenColorAId)) _edits.SetColor(m, ScreenColorAId, bg);
            if (m.HasProperty(ScreenColorBId)) _edits.SetColor(m, ScreenColorBId, icon);
            if (m.HasProperty(ScreenEnergyId)) _edits.SetFloat(m, ScreenEnergyId, energy);
            if (m.HasProperty(ScreenPixelizationId)) _edits.SetFloat(m, ScreenPixelizationId, pixelization);
        }

        private static float Luminance(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Puts every material back as the game had it.</summary>
        public void Restore()
        {
            bool sweeping = _sweep.Running;
            _sweep.Stop();
            // Nothing changed and nothing held: the quick way out (this runs every frame off a hole). A sweep cut
            // short still starts again soon rather than at the next timed scan.
            if (_edits.Count == 0 && _toon.Count == 0 && _water.Count == 0 && _terrain.Count == 0 &&
                _knownIds.Count == 0 && _waterRenderers.Count == 0)
            {
                if (sweeping) Rescan();
                return;
            }
            _edits.Restore();
            _toon.Clear();
            _water.Clear();
            _terrain.Clear();
            _knownIds.Clear();
            _waterMatIds.Clear();
            _waterRenderers.Clear();
            _waterRendererIds.Clear();
            _appliedToon = default;
            _appliedWater = default;
            _appliedGlints = -1f;
            _appliedCheckpointDarkness = -1f;
            _forceToon = true;
            _forceWater = true;
            _forceTerrain = true;
            _forceCheckpointScreens = true;
            Rescan();
        }
    }
}
