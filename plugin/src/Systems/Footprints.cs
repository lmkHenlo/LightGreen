using System;
using System.Collections.Generic;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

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
        private int _max = 300;
        private Color _snowColor = SnowShade;
        private Color _sandColor = SandShade;
        private Color _dirtColor = DirtShade;
        private Color _lavaColor = LavaShade;
        private Surface _step;       // inside ShowFootprint, the surface under a player you can see
        private static readonly Gradient HoldGradient = MakeHoldGradient();
        // The one Footprints (made by the plugin), for the patches and the game's effect callback, which are static.
        private static Footprints _instance;
        private static readonly Action<PoolableParticleSystem> Callback = effect => _instance?.Configure(effect);

        // Dual world-space batches (0 = unflipped scale.x >= 0, 1 = horizontally flipped scale.x < 0) collapsing
        // 300..2,000 pooled PoolableParticleSystem GameObjects into at most 2 draw calls.
        private bool _templateReady;
        private Material _templateMat;
        private Vector3 _templateSize = Vector3.one;
        private Vector3 _childLocalPos;
        private Quaternion _childLocalRot = Quaternion.identity;
        private float _templateMaxParticleSize = 3f;
        private Vector3 _templatePivot;
        private GameObject _batchRoot;
        private readonly ParticleSystem[] _batches = new ParticleSystem[2];
        private ParticleSystem.Particle[] _trimBuf0 = new ParticleSystem.Particle[64];
        private ParticleSystem.Particle[] _trimBuf1 = new ParticleSystem.Particle[64];
        private readonly List<BatchParticleRef> _trimOrder = new List<BatchParticleRef>(256);
        private float _lastBatchTrim = -10f;

        private struct BatchParticleRef
        {
            internal int Batch;
            internal int Index;
            internal float Remaining;
        }

        private static readonly Comparison<BatchParticleRef> ByRemainingAsc =
            (a, b) => a.Remaining.CompareTo(b.Remaining);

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

        /// <summary>
        /// Intercepts footprint VFX spawns: once the prefab template is captured, emits styled world-space steps
        /// directly into LightGreen's dual ParticleSystem batches (skipping pooled GameObject checkouts); passes
        /// through unstyled steps, non-world-space calls, and the initial template-capture step to vanilla.
        /// </summary>
        [HarmonyPatch(typeof(VfxManager), "PlayPooledVfxLocalOnlyInternal",
            new[] { typeof(VfxType), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(Transform), typeof(bool), typeof(float), typeof(Action<PoolableParticleSystem>) })]
        internal static class EffectPatch
        {
            private static bool Prefix(
                VfxType vfxType,
                Vector3 position,
                Quaternion rotation,
                Vector3 localScale,
                Transform parent,
                bool localSpace,
                float delay,
                ref Action<PoolableParticleSystem> additionalVfxCallback,
                ref PoolableParticleSystem __result)
            {
                Footprints prints = _instance;
                if (prints == null || !prints._hooked || vfxType != VfxType.CharacterFootprint) return true;
                if (prints._active && prints._step != Surface.None && prints._templateReady &&
                    parent == null && !localSpace && delay <= 0f && additionalVfxCallback == null &&
                    !EffectGuard.Broken)
                {
                    if (prints.TryEmitBatched(position, rotation, localScale, prints._step))
                    {
                        __result = null;
                        return false;
                    }
                }
                additionalVfxCallback = additionalVfxCallback == null ? Callback : additionalVfxCallback + Callback;
                return true;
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
                if (!_templateReady) CaptureTemplate(effect, prints);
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

        private void CaptureTemplate(PoolableParticleSystem effect, ParticleSystem[] prints)
        {
            if (effect == null || prints == null) return;
            Transform rootTr = effect.transform;
            for (int i = 0; i < prints.Length; i++)
            {
                ParticleSystem ps = prints[i];
                if (ps == null) continue;
                ParticleSystemRenderer r = ps.GetComponent<ParticleSystemRenderer>();
                if (r == null || r.sharedMaterial == null) continue;
                _templateMat = r.sharedMaterial;
                ParticleSystem.MainModule main = ps.main;
                if (main.startSize3D)
                    _templateSize = new Vector3(main.startSizeX.constant, main.startSizeY.constant, main.startSizeZ.constant);
                else
                    _templateSize = Vector3.one * main.startSize.constant;
                if (_templateSize.x <= 0f) _templateSize.x = 1f;
                if (_templateSize.y <= 0f) _templateSize.y = 1f;
                if (_templateSize.z <= 0f) _templateSize.z = 1f;
                Transform childTr = ps.transform;
                Vector3 localPos = childTr.localPosition;
                Quaternion localRot = childTr.localRotation;
                Transform parent = childTr.parent;
                while (parent != null && parent != rootTr)
                {
                    GpuPolicy.ComposeChildStep(localPos, localRot,
                        parent.localPosition, parent.localRotation, parent.localScale,
                        out localPos, out localRot);
                    parent = parent.parent;
                }
                _childLocalPos = localPos;
                _childLocalRot = localRot;
                _templateMaxParticleSize = r.maxParticleSize;
                _templatePivot = r.pivot;
                _templateReady = true;
                return;
            }
        }

        private bool EnsureBatches()
        {
            if (!_templateReady || _templateMat == null) return false;
            if (_batchRoot != null && _batches[0] != null && _batches[1] != null) return true;
            if (_batchRoot != null) { Object.Destroy(_batchRoot); _batchRoot = null; }
            _batches[0] = null;
            _batches[1] = null;

            _batchRoot = new GameObject("LightGreen footprints") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(_batchRoot);
            int maxParticles = Mathf.Max(256, _max + 128);
            for (int i = 0; i < 2; i++)
            {
                var go = new GameObject(i == 0 ? "FootprintsPos" : "FootprintsNeg") { hideFlags = HideFlags.HideAndDontSave };
                go.transform.SetParent(_batchRoot.transform, false);
                ParticleSystem ps = go.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ParticleSystem.MainModule main = ps.main;
                main.playOnAwake = false;
                main.loop = true;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.startSpeed = 0f;
                main.startRotation3D = true;
                main.startSize3D = true;
                main.maxParticles = maxParticles;
                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = false;
                ParticleSystem.ShapeModule shape = ps.shape;
                shape.enabled = false;
                ParticleSystem.ColorOverLifetimeModule fade = ps.colorOverLifetime;
                fade.enabled = true;
                fade.color = HoldGradient;

                ParticleSystemRenderer r = ps.GetComponent<ParticleSystemRenderer>();
                r.sharedMaterial = _templateMat;
                r.renderMode = ParticleSystemRenderMode.Billboard;
                r.alignment = ParticleSystemRenderSpace.Local;
                r.flip = i == 1 ? new Vector3(1f, 0f, 0f) : Vector3.zero;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.lightProbeUsage = LightProbeUsage.Off;
                r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                r.maxParticleSize = _templateMaxParticleSize;
                r.pivot = _templatePivot;
                ps.Play();
                _batches[i] = ps;
            }
            return true;
        }

        private bool TryEmitBatched(Vector3 position, Quaternion rotation, Vector3 localScale, Surface surface)
        {
            try
            {
                if (!EnsureBatches()) return false;
                Vector3 effectiveScale = localScale.x == 0f ? Vector3.one : localScale;
                int batchIdx = GpuPolicy.FootprintBatchIndex(effectiveScale.x);
                ParticleSystem batch = _batches[batchIdx];
                if (!batch.isPlaying) batch.Play();
                Vector3 worldPos = position + rotation * Vector3.Scale(_childLocalPos, effectiveScale);
                Vector3 euler = GpuPolicy.FootprintEmitRotation3D((rotation * _childLocalRot).eulerAngles);
                Vector3 emitSize = GpuPolicy.FootprintEmitSize(effectiveScale, _templateSize);
                var emit = new ParticleSystem.EmitParams
                {
                    position = worldPos,
                    velocity = Vector3.zero,
                    rotation3D = euler,
                    startSize3D = emitSize,
                    startColor = ColorFor(surface),
                    startLifetime = _seconds,
                    applyShapeToPosition = false,
                };
                batch.Emit(emit, 1);
                if (!_loggedFirst)
                {
                    _loggedFirst = true;
                    Plugin.LogChange("hole:footprints", $"Footprints: prints on this hole last {_seconds:0} s (up to {_max}, batched).");
                }
                return true;
            }
            catch (Exception e)
            {
                EffectGuard.Fail(e);
                return false;
            }
        }

        private void TrimBatchesIfNeeded(int cap, float unscaledNow)
        {
            ParticleSystem b0 = _batches[0];
            ParticleSystem b1 = _batches[1];
            if (b0 == null && b1 == null) return;
            int c0 = b0 != null ? b0.particleCount : 0;
            int c1 = b1 != null ? b1.particleCount : 0;
            int total = c0 + c1;
            if (!QueuePolicy.ShouldCompactAndTrim(total, cap, unscaledNow, _lastBatchTrim, minSlack: 16, cooldownSeconds: 0.25f))
                return;
            _lastBatchTrim = unscaledNow;

            if (c0 > _trimBuf0.Length) _trimBuf0 = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(c0)];
            if (c1 > _trimBuf1.Length) _trimBuf1 = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(c1)];
            int n0 = c0 > 0 ? b0.GetParticles(_trimBuf0, c0) : 0;
            int n1 = c1 > 0 ? b1.GetParticles(_trimBuf1, c1) : 0;

            _trimOrder.Clear();
            CollectFadable(_trimBuf0, n0, 0);
            CollectFadable(_trimBuf1, n1, 1);

            int excess = GpuPolicy.FootprintTrimCount(_trimOrder.Count, cap);
            if (excess <= 0) return;
            _trimOrder.Sort(ByRemainingAsc);

            float life = TrimFadeSeconds / (1f - Hold);
            bool dirty0 = false, dirty1 = false;
            for (int i = 0; i < excess; i++)
            {
                BatchParticleRef item = _trimOrder[i];
                ParticleSystem.Particle[] buf = item.Batch == 0 ? _trimBuf0 : _trimBuf1;
                ParticleSystem.Particle p = buf[item.Index];
                if (p.startLifetime <= 0f) continue;
                float visible = Mathf.Min(1f, p.remainingLifetime / p.startLifetime / (1f - Hold));
                if (p.remainingLifetime <= TrimFadeSeconds * visible) continue;
                p.startLifetime = life;
                p.remainingLifetime = TrimFadeSeconds * visible;
                buf[item.Index] = p;
                if (item.Batch == 0) dirty0 = true;
                else dirty1 = true;
            }
            if (dirty0 && b0 != null) b0.SetParticles(_trimBuf0, n0);
            if (dirty1 && b1 != null) b1.SetParticles(_trimBuf1, n1);
            if (!_loggedCap)
            {
                _loggedCap = true;
                Plugin.Log.LogInfo($"Footprints: {cap} prints reached; the oldest fade out.");
            }
        }

        private void CollectFadable(ParticleSystem.Particle[] buf, int count, int batchIdx)
        {
            for (int i = 0; i < count; i++)
            {
                ParticleSystem.Particle p = buf[i];
                if (p.startLifetime <= 0f) continue;
                float visible = Mathf.Min(1f, p.remainingLifetime / p.startLifetime / (1f - Hold));
                if (p.remainingLifetime <= TrimFadeSeconds * visible) continue;
                _trimOrder.Add(new BatchParticleRef { Batch = batchIdx, Index = i, Remaining = p.remainingLifetime });
            }
        }

        private void FadeBatch(ParticleSystem ps, float seconds)
        {
            if (ps == null) return;
            int pc = ps.particleCount;
            if (pc == 0) return;
            if (_buffer.Length < pc) _buffer = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(pc)];
            int n = ps.GetParticles(_buffer, pc);
            float life = seconds / (1f - Hold);
            bool dirty = false;
            for (int i = 0; i < n; i++)
            {
                ParticleSystem.Particle p = _buffer[i];
                if (p.startLifetime <= 0f) continue;
                float visible = Mathf.Min(1f, p.remainingLifetime / p.startLifetime / (1f - Hold));
                if (p.remainingLifetime <= seconds * visible) continue;
                p.startLifetime = life;
                p.remainingLifetime = seconds * visible;
                _buffer[i] = p;
                dirty = true;
            }
            if (dirty) ps.SetParticles(_buffer, n);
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
            int cap = Mathf.Max(1, max);
            _max = cap;
            int wantedMaxParticles = Mathf.Max(256, cap + 128);
            for (int i = 0; i < 2; i++)
            {
                if (_batches[i] != null && _batches[i].main.maxParticles < wantedMaxParticles)
                {
                    ParticleSystem.MainModule main = _batches[i].main;
                    main.maxParticles = wantedMaxParticles;
                }
            }
            float t = Mathf.Clamp01(contrast);
            float alpha = Mathf.Clamp(0.3f + 0.27f * contrast, 0f, 0.85f);
            _snowColor = MakeColor(SnowShade, t, alpha);
            _sandColor = MakeColor(SandShade, t, alpha);
            _dirtColor = MakeColor(DirtShade, t, alpha);
            _lavaColor = MakeColor(LavaShade, t, alpha);

            float now = Time.time;
            float unscaledNow = Time.unscaledTime;
            TrimBatchesIfNeeded(cap, unscaledNow);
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
            if (_batches[0] != null) _batches[0].Clear();
            if (_batches[1] != null) _batches[1].Clear();
            _lastBatchTrim = -10f;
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
            bool hasBatched = (_batches[0] != null && _batches[0].particleCount > 0) ||
                              (_batches[1] != null && _batches[1].particleCount > 0);
            if (!_active && !hasBatched && _live.Count == 0 && _printsByEffect.Count == 0) return;
            _active = false;
            FadeBatch(_batches[0], TrimFadeSeconds);
            FadeBatch(_batches[1], TrimFadeSeconds);
            _lastBatchTrim = -10f;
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
            if (_batchRoot != null)
            {
                Object.Destroy(_batchRoot);
                _batchRoot = null;
            }
            _batches[0] = null;
            _batches[1] = null;
            _templateReady = false;
            _templateMat = null;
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
