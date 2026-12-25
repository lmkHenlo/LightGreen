using System;
using System.Collections.Generic;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Longer-lasting, surface-matched footprints on every ground type that takes them. The game already leaves a
    /// footprint (VfxType.CharacterFootprint) on snow, sand, dirt paths and volcanic ash/roads; it fades after about
    /// two seconds and uses one faint brown tone everywhere. This keeps each print for Effects.FootprintSeconds in a
    /// shadow dent colour matched to its surface (blue-grey in snow, warm shaded ochre in sand, deep umber on dirt
    /// paths, dark charcoal in volcanic ash/lava roads), and fades it out over the last fifth of its life.
    /// <para>
    /// Trails pile up with many players (large lobbies), so there is a cap (Effects.FootprintMax): past it the
    /// oldest prints fade out over a second. Prints are cleared when the hole changes. A player hidden by
    /// a smoke bomb from you keeps the game's short prints, so a longer trail never gives them away.
    /// </para>
    /// <para>
    /// How: a prefix on PlayerMovementVfx.ShowFootprint notes which ground the step is on; a prefix on the
    /// game's effect-playing method adds a callback for footprint effects that sets the print's lifetime,
    /// colour and fade before it plays. Prints on unstyled surfaces (or with the effect off) get the game's
    /// own values back, since the effects are pooled and reused. On in VR.
    /// </para>
    /// <para>
    /// The game's values are kept as copies LightGreen owns (<see cref="ParticleValues"/>), and are only put back on a
    /// print LightGreen changed. Unity's getters for a module's curves and gradients hand out wrappers around that
    /// particle system's own native data; 0.1.0 to 0.3.0 kept the first print's, and once that print was destroyed every
    /// sand print copied a freed gradient back into the game's prints. A gradient with garbage key counts overran
    /// the stack in Unity's particle render job and crashed the game (a memory dump, 2026-11-21: Job.Worker,
    /// "Footprint Particle", 3 of 12 prints with corrupt gradients).
    /// </para>
    /// </summary>
    internal sealed class Footprints : IFeature, IMapAware
    {
        public string Name => "Footprints";

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            Update(Settings.Footprints.Value, Settings.FootprintSeconds.Value, Settings.FootprintMax.Value);
        }

        /// <summary>Fraction of a print's life it stays fully visible; it fades over the rest.</summary>
        private const float Hold = 0.8f;
        /// <summary>How long a print trimmed by the cap, or by turning the effect off, takes to fade.</summary>
        private const float TrimFadeSeconds = 1f;
        /// <summary>The game's base dark brown print tone, blended from as contrast rises from 0 to 1.</summary>
        private static readonly Color BaseShade = new Color(0.15f, 0.07f, 0.03f);
        /// <summary>Per-surface shadow dent tones: cool blue-grey in snow, warm ochre in sand, umber in dirt, charcoal in ash.</summary>
        private static readonly Color SnowShade = new Color(0.36f, 0.43f, 0.56f);
        private static readonly Color SandShade = new Color(0.38f, 0.27f, 0.14f);
        private static readonly Color DirtShade = new Color(0.20f, 0.14f, 0.09f);
        private static readonly Color LavaShade = new Color(0.10f, 0.09f, 0.11f);

        private enum Surface { None, Snow, Sand, Dirt, Lava }

        private struct Original
        {
            internal ParticleSystem.MinMaxCurve Lifetime;
            internal ParticleSystem.MinMaxGradient StartColor;
            internal bool FadeEnabled;
            internal ParticleSystem.MinMaxGradient Fade;
        }

        private struct Entry
        {
            internal PoolableParticleSystem Effect;
            internal int Id;
            internal int Generation;
            internal float ExpiresAt;
        }

        // Read by the patches; set each frame by Update.
        private bool _hooked;        // the callback is added once the effect has run at all
        private bool _active;
        private float _seconds = 45f;
        private Color _snowColor = SnowShade;
        private Color _sandColor = SandShade;
        private Color _dirtColor = DirtShade;
        private Color _lavaColor = LavaShade;
        private Surface _step;       // inside ShowFootprint, the surface under a player you can see
        private static readonly Gradient HoldGradient = MakeHoldGradient();
        // The one Footprints (made by the plugin), for the patches and the game's effect callback, which are static.
        private static Footprints _instance;
        private static readonly Action<PoolableParticleSystem> Callback = effect => _instance?.Configure(effect);

        internal Footprints() => _instance = this;

        private struct ChangedPrint
        {
            internal ParticleSystem System;
            internal int OriginalIndex;
        }

        private List<Original> _originals;
        /// <summary>Print particle systems given LightGreen's look, by instance id, to put back as the game had them.</summary>
        private readonly Dictionary<int, ChangedPrint> _changed = new Dictionary<int, ChangedPrint>();
        private readonly List<int> _gone = new List<int>();
        /// <summary>Size of <see cref="_changed"/> at which the ids of destroyed prints are dropped.</summary>
        private int _pruneAt = PruneFloor;
        private const int PruneFloor = 1024;
        private readonly List<ParticleSystem> _children = new List<ParticleSystem>();
        private readonly Dictionary<int, ParticleSystem[]> _printsByEffect = new Dictionary<int, ParticleSystem[]>();
        private readonly Queue<Entry> _live = new Queue<Entry>();
        private readonly Dictionary<int, int> _generations = new Dictionary<int, int>();
        // The particles of one print system while its fade is shortened; grows to the most a print has had, so every one
        // of them is faded, whatever the game's prints hold.
        private ParticleSystem.Particle[] _buffer = new ParticleSystem.Particle[8];
        private bool _loggedFirst;
        private bool _loggedCap;

        /// <summary>Notes which footprint surface this step is on, for a player the local player can see.</summary>
        [HarmonyPatch(typeof(PlayerMovementVfx), "ShowFootprint")]
        internal static class StepPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Footsteps hook");

            private static void Prefix(PlayerVfx ___playerVfx)
            {
                Footprints prints = _instance;
                if (prints == null) return;
                prints._step = Surface.None;
                if (!prints._active || Guard.Broken) return;
                try
                {
                    PlayerInfo player = ___playerVfx != null ? ___playerVfx.PlayerInfo : null;
                    if (player == null || player.Movement == null) return;
                    PlayerInfo local = GameManager.LocalPlayerInfo;
                    if (local == null) return;
                    if (local != player && !local.CanDetectSmokeBombInvisiblePlayer(player)) return;
                    prints._step = SurfaceFor(player.Movement.GroundTerrainDominantGlobalLayer);
                }
                catch (Exception e)
                {
                    prints._step = Surface.None;
                    Guard.Fail(e);
                }
            }

            private static Exception Finalizer(Exception __exception)
            {
                if (_instance != null) _instance._step = Surface.None;
                return __exception;
            }
        }

        /// <summary>Adds the footprint callback to the game's one effect-playing method.</summary>
        [HarmonyPatch(typeof(VfxManager), "PlayPooledVfxLocalOnlyInternal",
            new[] { typeof(VfxType), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(Transform), typeof(bool), typeof(float), typeof(Action<PoolableParticleSystem>) })]
        internal static class EffectPatch
        {
            private static void Prefix(VfxType vfxType, ref Action<PoolableParticleSystem> additionalVfxCallback)
            {
                if (_instance == null || !_instance._hooked || vfxType != VfxType.CharacterFootprint) return;
                additionalVfxCallback = additionalVfxCallback == null ? Callback : additionalVfxCallback + Callback;
            }
        }

        private static Surface SurfaceFor(global::TerrainLayer layer)
        {
            switch (layer)
            {
                case global::TerrainLayer.SnowFairway:
                case global::TerrainLayer.SnowGreen:
                case global::TerrainLayer.SnowRough:
                case global::TerrainLayer.SnowOutOfBounds:
                    return Surface.Snow;
                case global::TerrainLayer.Sand:
                case global::TerrainLayer.DesertSand:
                case global::TerrainLayer.SandRough:
                case global::TerrainLayer.SandOutOfBounds:
                    return Surface.Sand;
                case global::TerrainLayer.DirtPath:
                    return Surface.Dirt;
                case global::TerrainLayer.LavaAsh:
                case global::TerrainLayer.LavaRoad:
                    return Surface.Lava;
                default:
                    return Surface.None;
            }
        }

        private Color ColorFor(Surface surface)
        {
            switch (surface)
            {
                case Surface.Snow: return _snowColor;
                case Surface.Sand: return _sandColor;
                case Surface.Dirt: return _dirtColor;
                case Surface.Lava: return _lavaColor;
                default: return _snowColor;
            }
        }

        private static Color MakeColor(Color shade, float t, float alpha)
        {
            Color c = Color.Lerp(BaseShade, shade, t);
            c.a = alpha;
            return c;
        }

        private static Gradient MakeHoldGradient()
        {
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, Hold), new GradientAlphaKey(0f, 1f) });
            return g;
        }

        /// <summary>Runs just before a footprint effect plays: surface-matched look on supported steps, the game's otherwise.</summary>
        private static readonly PatchGuard EffectGuard = new PatchGuard("Footprint effects hook");

        private void Configure(PoolableParticleSystem effect)
        {
            if (EffectGuard.Broken) return;
            try
            {
                if (effect == null) return;
                Surface surface = _active ? _step : Surface.None;
                bool styled = surface != Surface.None;
                // Every play counts as a new use, so a tracked print reused as a vanilla print is let go.
                int id = effect.GetInstanceID();
                _generations.TryGetValue(id, out int generation);
                _generations[id] = ++generation;
                ParticleSystem[] prints = GetPrints(effect);
                if (_originals == null) Capture(prints);
                Color tint = styled ? ColorFor(surface) : default;
                for (int i = 0; i < prints.Length && i < _originals.Count; i++)
                {
                    ParticleSystem ps = prints[i];
                    int psId = ps.GetInstanceID();
                    // A print LightGreen never changed keeps the game's values as they are: nothing to put back.
                    if (!styled && !_changed.Remove(psId)) continue;
                    Original o = _originals[i];
                    ParticleSystem.MainModule main = ps.main;
                    ParticleSystem.ColorOverLifetimeModule fade = ps.colorOverLifetime;
                    if (styled)
                    {
                        main.startLifetime = _seconds;
                        main.startColor = tint;
                        fade.enabled = true;
                        fade.color = HoldGradient;
                        _changed[psId] = new ChangedPrint { System = ps, OriginalIndex = i };
                    }
                    else
                    {
                        main.startLifetime = o.Lifetime;
                        main.startColor = o.StartColor;
                        fade.enabled = o.FadeEnabled;
                        fade.color = o.Fade;
                    }
                }
                // Prints the game destroyed leave their ids behind: drop those, and only those, so every print still
                // in the pool with LightGreen's look is put back when it's used unstyled.
                if (_changed.Count > _pruneAt) PruneChanged();
                if (styled) Track(effect, id, generation);
            }
            catch (Exception e)
            {
                EffectGuard.Fail(e);   // never let a footprint break the game's effect
            }
        }

        /// <summary>The effect's print particle systems (its children; the root one draws nothing), cached per pooled instance.</summary>
        private ParticleSystem[] GetPrints(PoolableParticleSystem effect)
        {
            int id = effect.GetInstanceID();
            if (_printsByEffect.TryGetValue(id, out ParticleSystem[] cached) && IsCacheValid(cached))
                return cached;
            _children.Clear();
            effect.GetComponentsInChildren(true, _children);
            ParticleSystem root = effect.Particles;
            for (int i = _children.Count - 1; i >= 0; i--)
                if (_children[i] == root) _children.RemoveAt(i);
            cached = _children.ToArray();
            if (_printsByEffect.Count > 2048) _printsByEffect.Clear();
            _printsByEffect[id] = cached;
            return cached;
        }

        private static bool IsCacheValid(ParticleSystem[] prints)
        {
            for (int i = 0; i < prints.Length; i++)
                if (prints[i] == null) return false;
            return true;
        }

        /// <summary>
        /// The game's own values, from the first print seen (every print comes from one prefab), copied: the getters'
        /// curves and gradients belong to that print and go when it's destroyed.
        /// </summary>
        private void Capture(ParticleSystem[] prints)
        {
            _originals = new List<Original>();
            foreach (ParticleSystem ps in prints)
            {
                ParticleSystem.MainModule main = ps.main;
                ParticleSystem.ColorOverLifetimeModule fade = ps.colorOverLifetime;
                _originals.Add(new Original
                {
                    Lifetime = ParticleValues.Copy(main.startLifetime),
                    StartColor = ParticleValues.Copy(main.startColor),
                    FadeEnabled = fade.enabled,
                    Fade = ParticleValues.Copy(fade.color),
                });
            }
        }

        private float _lastCompact = -10f;

        private void Track(PoolableParticleSystem effect, int id, int generation)
        {
            _live.Enqueue(new Entry { Effect = effect, Id = id, Generation = generation, ExpiresAt = Time.time + _seconds });
            if (!_loggedFirst)
            {
                _loggedFirst = true;
                Plugin.LogChange("hole:footprints", $"Footprints: prints on this hole last {_seconds:0} s (up to {Settings.FootprintMax.Value}).");
            }
        }

        /// <param name="contrast">How dark the prints are; 0 = the game's prints.</param>
        /// <param name="seconds">How long a print lasts.</param>
        /// <param name="max">How many prints there can be at once.</param>
        private void Update(float contrast, float seconds, int max)
        {
            if (contrast <= 0f)
            {
                Restore();
                return;
            }
            _hooked = true;
            _active = true;
            _seconds = Mathf.Max(1f, seconds);
            float t = Mathf.Clamp01(contrast);
            float alpha = Mathf.Clamp(0.3f + 0.27f * contrast, 0f, 0.85f);
            _snowColor = MakeColor(SnowShade, t, alpha);
            _sandColor = MakeColor(SandShade, t, alpha);
            _dirtColor = MakeColor(DirtShade, t, alpha);
            _lavaColor = MakeColor(LavaShade, t, alpha);

            float now = Time.time;
            float unscaledNow = Time.unscaledTime;
            int cap = Mathf.Max(1, max);
            while (_live.Count > 0 && Finished(_live.Peek(), now, forceNativeCheck: false)) _live.Dequeue();
            if (QueuePolicy.ShouldCompactAndTrim(_live.Count, cap, unscaledNow, _lastCompact, minSlack: 16, cooldownSeconds: 0.25f))
            {
                _lastCompact = unscaledNow;
                // Compact expired or early-returned prints (using live native checks) before trimming, so dead
                // entries in the middle of the queue never cause genuinely live prints at the head to fade out early.
                int count = _live.Count;
                for (int i = 0; i < count; i++)
                {
                    Entry e = _live.Dequeue();
                    if (!Finished(e, now, forceNativeCheck: true)) _live.Enqueue(e);
                }
                while (_live.Count > cap)
                {
                    Entry e = _live.Dequeue();
                    FadeOut(e.Effect, TrimFadeSeconds);
                    if (!_loggedCap)
                    {
                        _loggedCap = true;
                        Plugin.Log.LogInfo($"Footprints: {max} prints reached; the oldest fade out.");
                    }
                }
            }

            // Pooled effects the game destroys leave their ids behind; bound _generations even under continuous activity.
            if (_generations.Count > _genPruneAt) PruneGenerations();
        }

        private int _genPruneAt = 2048;
        private readonly Dictionary<int, int> _liveGens = new Dictionary<int, int>();

        private void PruneGenerations()
        {
            if (_live.Count == 0)
            {
                _generations.Clear();
                _genPruneAt = 2048;
                return;
            }
            _liveGens.Clear();
            foreach (Entry e in _live)
                if (_generations.TryGetValue(e.Id, out int g)) _liveGens[e.Id] = g;
            _generations.Clear();
            foreach (KeyValuePair<int, int> pair in _liveGens) _generations[pair.Key] = pair.Value;
            _liveGens.Clear();
            _genPruneAt = Mathf.Max(2048, _generations.Count * 2);
        }

        private void PruneChanged()
        {
            _gone.Clear();
            foreach (KeyValuePair<int, ChangedPrint> pair in _changed)
                if (pair.Value.System == null) _gone.Add(pair.Key);
            foreach (int id in _gone) _changed.Remove(id);
            _gone.Clear();
            // Next time at twice what's left, so a pool that really is this big isn't gone through on every step.
            _pruneAt = Mathf.Max(PruneFloor, _changed.Count * 2);
        }

        private bool Finished(Entry e, float now, bool forceNativeCheck)
        {
            if (e.Effect == null) return true;
            if (!_generations.TryGetValue(e.Id, out int generation) || generation != e.Generation) return true;   // reused
            if (!forceNativeCheck && now < e.ExpiresAt) return false;
            return !e.Effect.gameObject.activeInHierarchy || !e.Effect.Particles.IsAlive(true);
        }

        /// <summary>Fades a print out over <paramref name="seconds"/>, from wherever it is in its own fade.</summary>
        private void FadeOut(PoolableParticleSystem effect, float seconds)
        {
            ParticleSystem[] prints = GetPrints(effect);
            float life = seconds / (1f - Hold);
            foreach (ParticleSystem ps in prints)
            {
                int pc = ps.particleCount;
                if (_buffer.Length < pc) _buffer = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(pc)];
                ParticleSystem.Particle[] buffer = _buffer;
                int n = ps.GetParticles(buffer);
                if (n == 0)
                {
                    var main = ps.main;
                    if (main.startLifetime.constantMax > life)
                        main.startLifetime = new ParticleSystem.MinMaxCurve(life);
                    continue;
                }
                for (int i = 0; i < n; i++)
                {
                    ParticleSystem.Particle p = buffer[i];
                    if (p.startLifetime <= 0f) continue;
                    float visible = Mathf.Min(1f, p.remainingLifetime / p.startLifetime / (1f - Hold));
                    if (p.remainingLifetime <= seconds * visible) continue;   // already going sooner
                    p.startLifetime = life;
                    p.remainingLifetime = seconds * visible;
                    buffer[i] = p;
                }
                ps.SetParticles(buffer, n);
            }
        }

        public void OnBiomeChanged() => Clear();

        public void OnHoleChanged() => Clear();

        /// <summary>Hole changed: the previous hole's prints go at once.</summary>
        internal void Clear()
        {
            float now = Time.time;
            foreach (Entry e in _live)
                if (!Finished(e, now, forceNativeCheck: true)) e.Effect.Stop(ParticleSystemStopBehavior.StopEmittingAndClear);
            _live.Clear();
            _generations.Clear();
            _genPruneAt = 2048;
            _printsByEffect.Clear();
            _lastCompact = -10f;
            _loggedFirst = false;
            _loggedCap = false;
        }

        /// <summary>Off: styled prints fade out over a second, and new prints are the game's.</summary>
        public void Restore()
        {
            if (!_active && _live.Count == 0 && _printsByEffect.Count == 0) return;
            _active = false;
            float now = Time.time;
            foreach (Entry e in _live)
                if (!Finished(e, now, forceNativeCheck: true)) FadeOut(e.Effect, TrimFadeSeconds);
            _live.Clear();
            _generations.Clear();
            _genPruneAt = 2048;
            _printsByEffect.Clear();
            _lastCompact = -10f;
        }

        /// <summary>Plugin unloading: puts every still-pooled footprint system back before Harmony unpatches.</summary>
        internal void Destroy()
        {
            Restore();
            if (_originals != null)
            {
                foreach (ChangedPrint entry in _changed.Values)
                {
                    ParticleSystem ps = entry.System;
                    if (ps == null || entry.OriginalIndex < 0 || entry.OriginalIndex >= _originals.Count) continue;
                    Original o = _originals[entry.OriginalIndex];
                    ParticleSystem.MainModule main = ps.main;
                    ParticleSystem.ColorOverLifetimeModule fade = ps.colorOverLifetime;
                    main.startLifetime = o.Lifetime;
                    main.startColor = o.StartColor;
                    fade.enabled = o.FadeEnabled;
                    fade.color = o.Fade;
                }
            }
            _changed.Clear();
            _generations.Clear();
            _hooked = false;
            _instance = null;
        }
    }
}
