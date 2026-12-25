using System;
using System.Collections.Generic;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Longer-lasting explosion scorch and ice blast decals on the terrain. Each explosion decal prefab
    /// (<see cref="VfxType.ExplosionDecal"/> and <see cref="VfxType.IceExplosionDecal"/>) has two synchronized timers:
    /// the root <see cref="PoolableParticleSystem"/>'s particle lifetime (which decides when the pooled object returns
    /// to the pool) and its child <see cref="TerrainExplosionDecal"/>'s erosion <c>duration</c>/<c>timer</c> (which
    /// fades the URP decal projector out). Extending both together keeps blast scars visible for
    /// <see cref="Settings.ScorchSeconds"/>, capped at <see cref="Settings.ScorchMax"/> so crowded holes stay clean.
    /// </summary>
    internal sealed class ScorchMarks : IFeature, IMapAware
    {
        public string Name => "Scorch marks";

        private const float TrimFadeSeconds = 1.5f;
        private const int PruneFloor = 256;

        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, float> DecalDuration = TryBind<float>("duration");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, float> DecalTimer = TryBind<float>("timer");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, Material> DecalMaterial = TryBind<Material>("instanceMaterial");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, Texture2D> DecalTexture = TryBind<Texture2D>("texture");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, Color> DecalStartColor = TryBind<Color>("startColor");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, Color> DecalEndColor = TryBind<Color>("endColor");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, Vector2> DecalErosionRange = TryBind<Vector2>("erosionRange");
        private static readonly AccessTools.FieldRef<TerrainExplosionDecal, float> DecalErosionOffset = TryBind<float>("erosionOffset");

        private static readonly int BaseMapId = Shader.PropertyToID("Base_Map");
        private static readonly int TintId = Shader.PropertyToID("_Tint");
        private static readonly int ErosionXId = Shader.PropertyToID("_Erosion_XFactor");
        private static readonly int ErosionYId = Shader.PropertyToID("_Erosion_YFactor");
        private static readonly bool DecalRefsReady =
            DecalDuration != null && DecalTimer != null && DecalMaterial != null && DecalTexture != null &&
            DecalStartColor != null && DecalEndColor != null && DecalErosionRange != null && DecalErosionOffset != null;

        private static readonly HashSet<int> DecalInitialized = new HashSet<int>();

        private static AccessTools.FieldRef<TerrainExplosionDecal, T> TryBind<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<TerrainExplosionDecal, T>(name); }
            catch (Exception) { return null; }
        }

        private struct Stock
        {
            internal ParticleSystem Root;
            internal ParticleSystem.MinMaxCurve RootLifetime;
            internal TerrainExplosionDecal Decal;
            internal float DecalDuration;
            internal bool HasDecal;
        }

        private struct Entry
        {
            internal PoolableParticleSystem Effect;
            internal TerrainExplosionDecal Decal;
            internal int Id;
            internal int Generation;
            internal float ExpiresAt;
        }

        private bool _hooked;
        private bool _active;
        private float _seconds = 5f;
        private readonly Dictionary<int, Stock> _changed = new Dictionary<int, Stock>();
        private readonly List<int> _gone = new List<int>();
        private int _pruneAt = PruneFloor;
        private readonly Queue<Entry> _live = new Queue<Entry>();
        private readonly Dictionary<int, int> _generations = new Dictionary<int, int>();
        private ParticleSystem.Particle[] _buffer = new ParticleSystem.Particle[8];
        private bool _loggedFirst;
        private bool _loggedCap;

        private static ScorchMarks _instance;
        private static readonly Action<PoolableParticleSystem> Callback = effect => _instance?.Configure(effect);
        private static readonly PatchGuard EffectGuard = new PatchGuard("Scorch marks hook");

        internal ScorchMarks() => _instance = this;

        /// <summary>Adds our callback before pooled explosion/ice decals begin playing.</summary>
        [HarmonyPatch(typeof(VfxManager), "PlayPooledVfxLocalOnlyInternal",
            new[] { typeof(VfxType), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(Transform), typeof(bool), typeof(float), typeof(Action<PoolableParticleSystem>) })]
        internal static class EffectPatch
        {
            private static void Prefix(VfxType vfxType, ref Action<PoolableParticleSystem> additionalVfxCallback)
            {
                if (_instance == null || !_instance._hooked) return;
                if (vfxType != VfxType.ExplosionDecal && vfxType != VfxType.IceExplosionDecal) return;
                additionalVfxCallback = additionalVfxCallback == null ? Callback : additionalVfxCallback + Callback;
            }
        }

        /// <summary>Marks recycled explosion decals uninitialized so frame 1 snaps height and binds Base_Map once.</summary>
        [HarmonyPatch(typeof(TerrainExplosionDecal), "OnEnable")]
        internal static class DecalEnablePatch
        {
            private static void Postfix(TerrainExplosionDecal __instance)
            {
                if (__instance != null) DecalInitialized.Remove(__instance.GetInstanceID());
            }
        }

        /// <summary>
        /// Replaces vanilla <see cref="TerrainExplosionDecal.Update"/>'s per-frame terrain height sampling, transform
        /// dirtying, and unhashed string material uploads with a one-time spawn snap + cached property ID updates,
        /// skipping Update entirely once the decal's fade timer settles.
        /// </summary>
        [HarmonyPatch(typeof(TerrainExplosionDecal), "Update")]
        internal static class DecalUpdatePatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Scorch decal update hook");

            private static bool Prefix(TerrainExplosionDecal __instance)
            {
                if (Guard.Broken || !DecalRefsReady || !Application.isPlaying || __instance == null ||
                    !GpuPolicy.ShouldRunRuntimePatch(Settings.Enabled.Value)) return true;
                try
                {
                    Terrain activeTerrain = Terrain.activeTerrain;
                    if (activeTerrain == null) return false;
                    int id = __instance.GetInstanceID();
                    bool init = DecalInitialized.Contains(id);
                    float t = DecalTimer(__instance);
                    if (GpuPolicy.ShouldSkipDecalUpdate(init, t)) return false;

                    Material mat = DecalMaterial(__instance);
                    if (mat == null) return false;

                    if (!init)
                    {
                        Transform tr = __instance.transform;
                        Vector3 pos = tr.position;
                        float h = activeTerrain.SampleHeight(pos);
                        tr.position = new Vector3(pos.x, h + 10f, pos.z);
                        Texture2D tex = DecalTexture(__instance);
                        mat.SetTexture(BaseMapId, tex != null ? tex : Texture2D.whiteTexture);
                        mat.SetFloat(ErosionYId, DecalErosionOffset(__instance));
                        if (DecalInitialized.Count > 2048) DecalInitialized.Clear();
                        DecalInitialized.Add(id);
                    }

                    float dur = DecalDuration(__instance);
                    t = Mathf.Clamp(t - Time.deltaTime, 0f, dur);
                    DecalTimer(__instance) = t;
                    float frac = dur > 0f ? 1f - t / dur : 1f;
                    mat.SetColor(TintId, Color.Lerp(DecalStartColor(__instance), DecalEndColor(__instance), frac));
                    Vector2 er = DecalErosionRange(__instance);
                    mat.SetFloat(ErosionXId, Mathf.Lerp(er.x, er.y, frac));
                    return false;
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                    return true;
                }
            }
        }

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            Update(Settings.ScorchSeconds.Value, Settings.ScorchMax.Value);
        }

        private void Configure(PoolableParticleSystem effect)
        {
            if (EffectGuard.Broken) return;
            try
            {
                if (effect == null) return;
                int id = effect.GetInstanceID();
                _generations.TryGetValue(id, out int generation);
                _generations[id] = ++generation;

                ParticleSystem root = effect.Particles;
                if (root == null) return;

                if (_active)
                {
                    if (!_changed.TryGetValue(id, out Stock stock) || stock.Root == null)
                    {
                        TerrainExplosionDecal found = effect.GetComponentInChildren<TerrainExplosionDecal>(true);
                        stock = new Stock
                        {
                            Root = root,
                            RootLifetime = ParticleValues.Copy(root.main.startLifetime),
                            Decal = found,
                            DecalDuration = found != null && DecalDuration != null ? DecalDuration(found) : 5f,
                            HasDecal = found != null,
                        };
                        _changed[id] = stock;
                    }

                    ParticleSystem.MainModule main = root.main;
                    main.startLifetime = _seconds;
                    if (stock.HasDecal && stock.Decal != null && DecalDuration != null && DecalTimer != null)
                    {
                        DecalDuration(stock.Decal) = _seconds;
                        DecalTimer(stock.Decal) = _seconds;
                    }
                    if (_changed.Count > _pruneAt) PruneChanged();
                    Track(effect, stock.Decal, id, generation);
                }
                else if (_changed.TryGetValue(id, out Stock stock))
                {
                    _changed.Remove(id);
                    RestoreStock(stock);
                }
            }
            catch (Exception e)
            {
                EffectGuard.Fail(e);
            }
        }

        private static void RestoreStock(Stock stock)
        {
            if (stock.Root != null)
            {
                ParticleSystem.MainModule main = stock.Root.main;
                main.startLifetime = stock.RootLifetime;
            }
            if (stock.HasDecal && stock.Decal != null && DecalDuration != null && DecalTimer != null)
            {
                DecalDuration(stock.Decal) = stock.DecalDuration;
                DecalTimer(stock.Decal) = stock.DecalDuration;
            }
        }

        private float _lastCompact = -10f;

        private void Track(PoolableParticleSystem effect, TerrainExplosionDecal decal, int id, int generation)
        {
            _live.Enqueue(new Entry { Effect = effect, Decal = decal, Id = id, Generation = generation, ExpiresAt = Time.time + _seconds });
            if (!_loggedFirst)
            {
                _loggedFirst = true;
                Plugin.LogChange("hole:scorch", $"Scorch marks: explosion decals on this hole last {_seconds:0} s (up to {Settings.ScorchMax.Value}).");
            }
        }

        private void Update(float seconds, int max)
        {
            if (seconds <= 0f)
            {
                Restore();
                return;
            }
            _hooked = true;
            _active = true;
            _seconds = Mathf.Max(1f, seconds);

            float now = Time.time;
            float unscaledNow = Time.unscaledTime;
            int cap = Mathf.Max(1, max);
            while (_live.Count > 0 && Finished(_live.Peek(), now, forceNativeCheck: false)) _live.Dequeue();
            if (QueuePolicy.ShouldCompactAndTrim(_live.Count, cap, unscaledNow, _lastCompact, minSlack: 8, cooldownSeconds: 0.25f))
            {
                _lastCompact = unscaledNow;
                int count = _live.Count;
                for (int i = 0; i < count; i++)
                {
                    Entry e = _live.Dequeue();
                    if (!Finished(e, now, forceNativeCheck: true)) _live.Enqueue(e);
                }
                while (_live.Count > cap)
                {
                    Entry e = _live.Dequeue();
                    FadeOut(e, TrimFadeSeconds);
                    if (!_loggedCap)
                    {
                        _loggedCap = true;
                        Plugin.Log.LogInfo($"Scorch marks: {max} decals reached; the oldest fade out.");
                    }
                }
            }

            if (_generations.Count > _genPruneAt) PruneGenerations();
        }

        private int _genPruneAt = 1024;
        private readonly Dictionary<int, int> _liveGens = new Dictionary<int, int>();

        private void PruneGenerations()
        {
            if (_live.Count == 0)
            {
                _generations.Clear();
                _genPruneAt = 1024;
                return;
            }
            _liveGens.Clear();
            foreach (Entry e in _live)
                if (_generations.TryGetValue(e.Id, out int g)) _liveGens[e.Id] = g;
            _generations.Clear();
            foreach (KeyValuePair<int, int> pair in _liveGens) _generations[pair.Key] = pair.Value;
            _liveGens.Clear();
            _genPruneAt = Mathf.Max(1024, _generations.Count * 2);
        }

        private void PruneChanged()
        {
            _gone.Clear();
            foreach (KeyValuePair<int, Stock> pair in _changed)
                if (pair.Value.Root == null) _gone.Add(pair.Key);
            for (int i = 0; i < _gone.Count; i++) _changed.Remove(_gone[i]);
            _gone.Clear();
            _pruneAt = Mathf.Max(PruneFloor, _changed.Count * 2);
        }

        private bool Finished(Entry e, float now, bool forceNativeCheck)
        {
            if (e.Effect == null) return true;
            if (!_generations.TryGetValue(e.Id, out int generation) || generation != e.Generation) return true;
            if (!forceNativeCheck && now < e.ExpiresAt) return false;
            return !e.Effect.gameObject.activeInHierarchy || !e.Effect.Particles.IsAlive(true);
        }

        private void FadeOut(Entry e, float seconds)
        {
            if (e.Effect == null) return;
            ParticleSystem root = e.Effect.Particles;
            if (root != null)
            {
                int pc = root.particleCount;
                if (_buffer.Length < pc)
                    _buffer = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(pc)];
                int n = root.GetParticles(_buffer);
                if (n == 0)
                {
                    // Explosion spawned this frame before PreLateUpdate emitted its burst: clamp startLifetime so
                    // it doesn't stay checked out of the VFX pool for up to 180 s after the decal fades.
                    var main = root.main;
                    if (main.startLifetime.constantMax > seconds)
                        main.startLifetime = new ParticleSystem.MinMaxCurve(seconds);
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        ParticleSystem.Particle p = _buffer[i];
                        if (p.remainingLifetime > seconds)
                        {
                            p.remainingLifetime = seconds;
                            _buffer[i] = p;
                        }
                    }
                    root.SetParticles(_buffer, n);
                }
            }
            if (e.Decal != null && DecalDuration != null && DecalTimer != null)
            {
                float curDur = Mathf.Max(0.01f, DecalDuration(e.Decal));
                float curTimer = DecalTimer(e.Decal);
                if (curTimer > seconds)
                {
                    float progress = Mathf.Clamp01(1f - curTimer / curDur);
                    // Rescale duration so erosion continues smoothly from its current progress to 100% over `seconds`.
                    float newDur = seconds / Mathf.Max(0.05f, 1f - progress);
                    DecalDuration(e.Decal) = newDur;
                    DecalTimer(e.Decal) = seconds;
                }
            }
        }

        public void OnBiomeChanged() => Clear();

        public void OnHoleChanged() => Clear();

        internal void Clear()
        {
            float now = Time.time;
            foreach (Entry e in _live)
                if (!Finished(e, now, forceNativeCheck: true)) e.Effect.Stop(ParticleSystemStopBehavior.StopEmittingAndClear);
            _live.Clear();
            _generations.Clear();
            DecalInitialized.Clear();
            _genPruneAt = 1024;
            _lastCompact = -10f;
            _loggedFirst = false;
            _loggedCap = false;
        }

        public void Restore()
        {
            if (!_active && _live.Count == 0) return;
            _active = false;
            float now = Time.time;
            foreach (Entry e in _live)
                if (!Finished(e, now, forceNativeCheck: true)) FadeOut(e, TrimFadeSeconds);
            _live.Clear();
            _lastCompact = -10f;
        }

        internal void Destroy()
        {
            Restore();
            foreach (Stock stock in _changed.Values)
                RestoreStock(stock);
            _changed.Clear();
            _generations.Clear();
            DecalInitialized.Clear();
            _hooked = false;
            _instance = null;
        }
    }
}
