using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// Customizes the white airborne golf ball trail (<see cref="ProjectileTrail"/> / <c>Basic Trail Taper</c>):
    /// exact user-configured sRGB color (<see cref="Settings.BallTrailColorEnabled"/>, <see cref="Settings.BallTrailColor"/>,
    /// <see cref="Settings.BallTrailOwnOnly"/>, <see cref="Settings.BallTrailOverrideTeam"/>) and independent duration
    /// across all golf balls (<see cref="Settings.BallTrailSeconds"/>, <c>0..15 s</c>, <c>0.75 s</c> vanilla, <c>0 s</c> hidden).
    ///
    /// <para>Writes directly to each deduplicated <see cref="ParticleSystem"/>'s <c>main.startColor</c>,
    /// <c>main.startLifetime</c>, <c>main.maxParticles</c>, and <c>emission.enabled</c>, leaving <c>ColorModule</c>'s
    /// alpha fade, ground <see cref="PuttingTrail"/>s, non-ball projectiles, and the shared <c>basic_trail.mat</c>
    /// untouched.</para>
    /// </summary>
    internal sealed class BallTrailColor : IFeature, IMapAware
    {
        public string Name => "Ball trail color & duration";

        private const int MaxTracked = 128;

        private static readonly AccessTools.FieldRef<ProjectileTrail, TrailVfx> ProjTrailVfxRef =
            TryBind<ProjectileTrail, TrailVfx>("trail");
        private static readonly AccessTools.FieldRef<ProjectileTrail, Hittable> ProjHittableRef =
            TryBind<ProjectileTrail, Hittable>("owningHittable");
        private static readonly AccessTools.FieldRef<TrailVfx, ParticleSystem[]> VfxRibbonPsRef =
            TryBind<TrailVfx, ParticleSystem[]>("ribbonParticles");
        private static readonly AccessTools.FieldRef<TrailVfx, ParticleSystem[]> VfxParticlesRef =
            TryBind<TrailVfx, ParticleSystem[]>("particles");

        private static readonly bool RefsReady =
            ProjTrailVfxRef != null && ProjHittableRef != null &&
            VfxRibbonPsRef != null && VfxParticlesRef != null;

        private static AccessTools.FieldRef<TType, TField> TryBind<TType, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<TType, TField>(name); }
            catch (Exception) { return null; }
        }

        private struct PsState
        {
            internal ParticleSystem System;
            internal ParticleSystem.MinMaxGradient StockStartColor;
            internal ParticleSystem.MinMaxCurve StockStartLifetime;
            internal int StockMaxParticles;
            internal bool StockEmissionEnabled;
        }

        private sealed class TrackState
        {
            internal ProjectileTrail Projectile;
            internal int ProjectileId;
            internal int HandlerId;
            internal PsState[] Systems;
            internal bool OverriddenColor;
            internal Color AppliedColor;
            internal bool ColorDirty;
            internal bool OverriddenDuration;
            internal bool DurationHidden;
            internal float AppliedSeconds;
        }

        private static BallTrailColor _instance;
        private static bool _hooked;
        private static bool _teamHooked;

        private readonly List<TrackState> _tracked = new List<TrackState>();
        private readonly Dictionary<int, TrackState> _byProjectileId = new Dictionary<int, TrackState>();
        private readonly Dictionary<int, TrackState> _byHandlerId = new Dictionary<int, TrackState>();
        private readonly HashSet<int> _dedupIds = new HashSet<int>();
        private readonly List<PsState> _captureScratch = new List<PsState>(4);
        private ParticleSystem.Particle[] _particleScratch = new ParticleSystem.Particle[256];

        private bool _seeded;
        private float _nextFallbackScan;
        private bool _isApplied;
        private bool _colorEnabled;
        private Color _targetColor = BallTrailColorMath.DefaultColor;
        private bool _durationActive;
        private float _targetSeconds = BallTrailColorMath.VanillaSeconds;

        internal BallTrailColor() => _instance = this;

        internal static void ApplyPatches(Harmony harmony, ManualLogSource log)
        {
            bool init = new PatchModule(typeof(InitPatch), "Hook: Ball trail init").TryApply(harmony, log);
            bool ret = new PatchModule(typeof(ReturnPatch), "Hook: Ball trail return").TryApply(harmony, log);
            _teamHooked = new PatchModule(typeof(TeamPatch), "Hook: Ball trail team color").TryApply(harmony, log);
            _hooked = init && ret;
        }

        internal static void ResetStatics()
        {
            _instance = null;
            _hooked = false;
            _teamHooked = false;
        }

        [HarmonyPatch(typeof(ProjectileTrail), nameof(ProjectileTrail.Initialize))]
        internal static class InitPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Ball trail init hook");

            private static void Postfix(ProjectileTrail __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    _instance?.OnTrailInitialized(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(ProjectileTrail), nameof(ProjectileTrail.ReturnToPool))]
        internal static class ReturnPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Ball trail return hook");

            private static void Prefix(ProjectileTrail __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    _instance?.Untrack(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        [HarmonyPatch(typeof(TeamColorVfxHandler), nameof(TeamColorVfxHandler.SetTeam))]
        internal static class TeamPatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Ball trail team color hook");

            private static void Prefix(TeamColorVfxHandler __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    _instance?.OnTeamColorUpdating(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }

            private static void Postfix(TeamColorVfxHandler __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    _instance?.OnTeamColorUpdated(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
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
            if (!RefsReady)
            {
                CoreLog.FailedOnce("balltrailcolor:refs", "BallTrailColor couldn't bind ProjectileTrail/TrailVfx fields", null);
                Restore();
                return;
            }

            _isApplied = true;
            _colorEnabled = Settings.BallTrailColorEnabled.Value;
            _targetColor = BallTrailColorMath.SanitizeColor(Settings.BallTrailColor.Value);
            _targetSeconds = BallTrailColorMath.SanitizeSeconds(Settings.BallTrailSeconds.Value);
            _durationActive = !BallTrailColorMath.IsVanillaDuration(_targetSeconds);
            if (!_colorEnabled && !_durationActive)
            {
                RestoreOverridesOnly();
                return;
            }

            bool teamHookLive = _teamHooked && !TeamPatch.Guard.Broken;
            bool hookLive = _hooked && !InitPatch.Guard.Broken && !ReturnPatch.Guard.Broken && teamHookLive;
            if (!hookLive)
            {
                if (Time.unscaledTime >= _nextFallbackScan)
                {
                    _nextFallbackScan = Time.unscaledTime + 1f;
                    SeedExistingTrails();
                }
            }
            else if (!_seeded)
            {
                _seeded = true;
                SeedExistingTrails();
            }

            bool ownOnly = Settings.BallTrailOwnOnly.Value;
            bool overrideTeam = Settings.BallTrailOverrideTeam.Value;

            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                TrackState state = _tracked[i];
                if (state.Projectile == null)
                {
                    RemoveAt(i);
                    continue;
                }

                Hittable owner = ProjHittableRef(state.Projectile);
                if (owner == null || owner.AsEntity == null || !owner.AsEntity.IsGolfBall)
                {
                    RestoreTrail(state);
                    RemoveAt(i);
                    continue;
                }

                SyncColor(state, owner.AsEntity.AsGolfBall, ownOnly, overrideTeam);
                SyncDuration(state);
            }
        }

        public void Restore()
        {
            _isApplied = false;
            RestoreOverridesOnly();
        }

        public void OnBiomeChanged() => PruneDead();

        public void OnHoleChanged() => PruneDead();

        internal void Destroy()
        {
            _isApplied = false;
            for (int i = _tracked.Count - 1; i >= 0; i--)
                RestoreTrail(_tracked[i]);
            _tracked.Clear();
            _byProjectileId.Clear();
            _byHandlerId.Clear();
            _seeded = false;
            _colorEnabled = false;
            _durationActive = false;
            _targetSeconds = BallTrailColorMath.VanillaSeconds;
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        // ---- Event Handlers -------------------------------------------------------------------------

        private void OnTrailInitialized(ProjectileTrail proj)
        {
            if (proj == null || !RefsReady) return;
            Hittable owner = ProjHittableRef(proj);
            if (owner == null || owner.AsEntity == null || !owner.AsEntity.IsGolfBall)
            {
                Untrack(proj);
                return;
            }
            if (!BallTrailColorMath.ShouldTrackAtInit(_teamHooked && !TeamPatch.Guard.Broken))
                return;

            TrackState state = Track(proj);
            if (state != null && _isApplied && (_colorEnabled || _durationActive) && GameEvents.InHole)
            {
                if (_colorEnabled)
                {
                    SyncColor(state, owner.AsEntity.AsGolfBall,
                        Settings.BallTrailOwnOnly.Value, Settings.BallTrailOverrideTeam.Value);
                }
                if (_durationActive)
                {
                    SyncDuration(state);
                }
            }
        }

        private void OnTeamColorUpdating(TeamColorVfxHandler handler)
        {
            if (handler == null || !RefsReady) return;
            if (!_byHandlerId.TryGetValue(handler.GetInstanceID(), out TrackState state)) return;
            if (!state.OverriddenColor || state.Projectile == null) return;

            // Restore stock startColor right before SBG's SetTeam runs so any early return or unadjusted ParticleSystem
            // keeps its true stock color instead of baking LightGreen's tint into StockStartColor on Postfix.
            for (int i = 0; i < state.Systems.Length; i++)
            {
                ParticleSystem ps = state.Systems[i].System;
                if (ps == null) continue;
                ParticleSystem.MainModule main = ps.main;
                main.startColor = ParticleValues.Copy(state.Systems[i].StockStartColor);
            }
        }

        private void OnTeamColorUpdated(TeamColorVfxHandler handler)
        {
            if (handler == null || !RefsReady) return;
            if (!_byHandlerId.TryGetValue(handler.GetInstanceID(), out TrackState state)) return;
            if (state.Projectile == null)
            {
                Untrack(state.ProjectileId);
                return;
            }

            bool wasOverridden = state.OverriddenColor;
            for (int i = 0; i < state.Systems.Length; i++)
            {
                ParticleSystem ps = state.Systems[i].System;
                if (ps != null)
                    state.Systems[i].StockStartColor = ParticleValues.Copy(ps.main.startColor);
            }
            state.OverriddenColor = false;
            state.ColorDirty = true;

            if (_isApplied && _colorEnabled && GameEvents.InHole)
            {
                Hittable owner = ProjHittableRef(state.Projectile);
                if (owner != null && owner.AsEntity != null && owner.AsEntity.IsGolfBall)
                {
                    SyncColor(state, owner.AsEntity.AsGolfBall,
                        Settings.BallTrailOwnOnly.Value, Settings.BallTrailOverrideTeam.Value);
                }
            }

            if (BallTrailColorMath.ShouldRetintLiveParticlesToStock(wasOverridden, state.OverriddenColor))
            {
                for (int i = 0; i < state.Systems.Length; i++)
                {
                    ParticleSystem ps = state.Systems[i].System;
                    if (ps != null)
                        TintLiveParticles(ps, RepresentativeColor(state.Systems[i].StockStartColor));
                }
            }
        }

        // ---- Tracking & Application -----------------------------------------------------------------

        private void SeedExistingTrails()
        {
            ProjectileTrail[] all = Object.FindObjectsByType<ProjectileTrail>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < all.Length; i++)
            {
                ProjectileTrail p = all[i];
                if (p == null || _byProjectileId.ContainsKey(p.GetInstanceID())) continue;
                Hittable owner = ProjHittableRef(p);
                if (owner != null && owner.AsEntity != null && owner.AsEntity.IsGolfBall)
                    Track(p);
            }
        }

        private TrackState Track(ProjectileTrail proj)
        {
            int projId = proj.GetInstanceID();
            if (_byProjectileId.ContainsKey(projId))
                Untrack(projId);

            if (_tracked.Count >= MaxTracked) PruneDead();
            if (_tracked.Count >= MaxTracked)
            {
                CoreLog.FailedOnce("balltrailcolor:cap", $"BallTrailColor hit its {MaxTracked}-trail tracking limit; extra trails keep vanilla colour", null);
                return null;
            }

            TrailVfx vfx = ProjTrailVfxRef(proj);
            if (vfx == null) return null;

            PsState[] systems = CaptureSystems(vfx);
            if (systems.Length == 0) return null;

            proj.TryGetComponent(out TeamColorVfxHandler handler);
            int handlerId = handler != null ? handler.GetInstanceID() : 0;

            var state = new TrackState
            {
                Projectile = proj,
                ProjectileId = projId,
                HandlerId = handlerId,
                Systems = systems,
                OverriddenColor = false,
                ColorDirty = true,
                OverriddenDuration = false,
                DurationHidden = false,
                AppliedSeconds = BallTrailColorMath.VanillaSeconds,
            };

            _tracked.Add(state);
            _byProjectileId[projId] = state;
            if (handlerId != 0) _byHandlerId[handlerId] = state;
            return state;
        }

        private PsState[] CaptureSystems(TrailVfx vfx)
        {
            _dedupIds.Clear();
            _captureScratch.Clear();
            AddUniqueSystems(VfxRibbonPsRef(vfx));
            AddUniqueSystems(VfxParticlesRef(vfx));
            return _captureScratch.Count == 0 ? Array.Empty<PsState>() : _captureScratch.ToArray();
        }

        private void AddUniqueSystems(ParticleSystem[] arr)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                ParticleSystem ps = arr[i];
                if (ps == null) continue;
                if (!_dedupIds.Add(ps.GetInstanceID())) continue;
                ParticleSystem.MainModule main = ps.main;
                ParticleSystem.EmissionModule emission = ps.emission;
                _captureScratch.Add(new PsState
                {
                    System = ps,
                    StockStartColor = ParticleValues.Copy(main.startColor),
                    StockStartLifetime = ParticleValues.Copy(main.startLifetime),
                    StockMaxParticles = main.maxParticles,
                    StockEmissionEnabled = emission.enabled,
                });
            }
        }

        private void Untrack(ProjectileTrail proj)
        {
            if (proj == null) return;
            Untrack(proj.GetInstanceID());
        }

        private void Untrack(int projId)
        {
            if (!_byProjectileId.TryGetValue(projId, out TrackState state)) return;
            RestoreTrail(state);
            int idx = _tracked.IndexOf(state);
            if (idx >= 0) RemoveAt(idx);
            else
            {
                _byProjectileId.Remove(projId);
                if (state.HandlerId != 0) _byHandlerId.Remove(state.HandlerId);
            }
        }

        private void RemoveAt(int index)
        {
            TrackState state = _tracked[index];
            _tracked.RemoveAt(index);
            _byProjectileId.Remove(state.ProjectileId);
            if (state.HandlerId != 0 &&
                _byHandlerId.TryGetValue(state.HandlerId, out TrackState mapped) &&
                ReferenceEquals(mapped, state))
            {
                _byHandlerId.Remove(state.HandlerId);
            }
        }

        private void PruneDead()
        {
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                if (_tracked[i].Projectile == null) RemoveAt(i);
            }
        }

        private void SyncColor(TrackState state, GolfBall ball, bool ownOnly, bool overrideTeam)
        {
            if (ball == null) return;
            bool isLocal = ball.Owner != null && ball.Owner.isLocalPlayer;
            bool hasTeam = ball.GetEffectiveTeam() != Team.None;
            bool want = BallTrailColorMath.ShouldOverride(_colorEnabled, ownOnly, isLocal, overrideTeam, hasTeam);

            if (want)
            {
                if (state.OverriddenColor && !state.ColorDirty && BallTrailColorMath.SameColor(state.AppliedColor, _targetColor))
                    return;

                ApplyColor(state, _targetColor);
                state.OverriddenColor = true;
                state.AppliedColor = _targetColor;
                state.ColorDirty = false;
            }
            else if (state.OverriddenColor)
            {
                RestoreColor(state);
            }
            else
            {
                state.ColorDirty = false;
            }
        }

        private void SyncDuration(TrackState state)
        {
            if (!_durationActive)
            {
                if (state.OverriddenDuration) RestoreDuration(state);
                return;
            }

            if (BallTrailColorMath.IsHiddenDuration(_targetSeconds))
            {
                if (state.OverriddenDuration && state.DurationHidden) return;
                for (int i = 0; i < state.Systems.Length; i++)
                {
                    ParticleSystem ps = state.Systems[i].System;
                    if (ps == null) continue;
                    ParticleSystem.EmissionModule emission = ps.emission;
                    emission.enabled = false;
                    ps.Clear(false);
                }
                state.OverriddenDuration = true;
                state.DurationHidden = true;
                state.AppliedSeconds = 0f;
                return;
            }

            if (state.OverriddenDuration && !state.DurationHidden && BallTrailColorMath.SameSeconds(state.AppliedSeconds, _targetSeconds))
                return;

            bool wasHidden = state.DurationHidden;
            var curve = new ParticleSystem.MinMaxCurve(_targetSeconds);
            for (int i = 0; i < state.Systems.Length; i++)
            {
                PsState psState = state.Systems[i];
                ParticleSystem ps = psState.System;
                if (ps == null) continue;
                ParticleSystem.MainModule main = ps.main;
                int targetMax = BallTrailColorMath.TargetMaxParticles(psState.StockMaxParticles, _targetSeconds);
                if (targetMax > main.maxParticles) main.maxParticles = targetMax;
                main.startLifetime = curve;
                RestoreEmission(ps, psState.StockEmissionEnabled, wasHidden);
                if (!wasHidden) RescaleLiveParticles(ps, _targetSeconds);
                if (targetMax < main.maxParticles) main.maxParticles = Mathf.Max(targetMax, ps.particleCount);
            }
            state.OverriddenDuration = true;
            state.DurationHidden = false;
            state.AppliedSeconds = _targetSeconds;
        }

        private void ApplyColor(TrackState state, Color color)
        {
            var gradient = new ParticleSystem.MinMaxGradient(color);
            Color32 color32 = color;
            for (int i = 0; i < state.Systems.Length; i++)
            {
                ParticleSystem ps = state.Systems[i].System;
                if (ps == null) continue;
                ParticleSystem.MainModule main = ps.main;
                main.startColor = gradient;
                TintLiveParticles(ps, color32);
            }
        }

        private void RestoreOverridesOnly()
        {
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                TrackState state = _tracked[i];
                if (state.Projectile == null)
                {
                    RemoveAt(i);
                    continue;
                }
                if (state.OverriddenColor || state.OverriddenDuration) RestoreTrail(state);
            }
        }

        private void RestoreTrail(TrackState state)
        {
            RestoreColor(state);
            RestoreDuration(state);
        }

        private void RestoreColor(TrackState state)
        {
            if (!state.OverriddenColor)
            {
                state.ColorDirty = false;
                return;
            }
            for (int i = 0; i < state.Systems.Length; i++)
            {
                ParticleSystem ps = state.Systems[i].System;
                if (ps == null) continue;
                ParticleSystem.MainModule main = ps.main;
                main.startColor = ParticleValues.Copy(state.Systems[i].StockStartColor);
                TintLiveParticles(ps, RepresentativeColor(state.Systems[i].StockStartColor));
            }
            state.OverriddenColor = false;
            state.ColorDirty = false;
        }

        private void RestoreDuration(TrackState state)
        {
            if (!state.OverriddenDuration) return;
            bool wasHidden = state.DurationHidden;
            for (int i = 0; i < state.Systems.Length; i++)
            {
                PsState psState = state.Systems[i];
                ParticleSystem ps = psState.System;
                if (ps == null) continue;
                ParticleSystem.MainModule main = ps.main;
                main.startLifetime = ParticleValues.Copy(psState.StockStartLifetime);
                RestoreEmission(ps, psState.StockEmissionEnabled, wasHidden);
                if (!wasHidden)
                {
                    float stockLife = psState.StockStartLifetime.constantMax > 1e-4f
                        ? psState.StockStartLifetime.constantMax
                        : BallTrailColorMath.VanillaSeconds;
                    RescaleLiveParticles(ps, stockLife);
                }
                main.maxParticles = psState.StockMaxParticles;
            }
            state.OverriddenDuration = false;
            state.DurationHidden = false;
            state.AppliedSeconds = BallTrailColorMath.VanillaSeconds;
        }

        private static void RestoreEmission(ParticleSystem ps, bool stockEnabled, bool wasHidden)
        {
            if (BallTrailColorMath.ShouldResetEmitterOnUnhide(wasHidden, ps.isPlaying))
            {
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                ParticleSystem.EmissionModule em = ps.emission;
                em.enabled = stockEnabled;
                ps.Play(false);
            }
            else
            {
                ParticleSystem.EmissionModule em = ps.emission;
                em.enabled = stockEnabled;
            }
        }

        private void TintLiveParticles(ParticleSystem ps, Color32 color)
        {
            int live = ps.particleCount;
            if (live <= 0) return;
            if (_particleScratch.Length < live)
                _particleScratch = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(live)];
            int count = ps.GetParticles(_particleScratch, live);
            if (count <= 0) return;
            for (int i = 0; i < count; i++)
                _particleScratch[i].startColor = color;
            ps.SetParticles(_particleScratch, count);
        }

        private void RescaleLiveParticles(ParticleSystem ps, float newStartLifetime)
        {
            int live = ps.particleCount;
            if (live <= 0) return;
            if (_particleScratch.Length < live)
                _particleScratch = new ParticleSystem.Particle[Mathf.NextPowerOfTwo(live)];
            int count = ps.GetParticles(_particleScratch, live);
            if (count <= 0) return;
            for (int i = 0; i < count; i++)
            {
                float prevStart = _particleScratch[i].startLifetime;
                _particleScratch[i].remainingLifetime = BallTrailColorMath.RescaleRemainingLife(
                    _particleScratch[i].remainingLifetime, prevStart, newStartLifetime);
                _particleScratch[i].startLifetime = newStartLifetime;
            }
            ps.SetParticles(_particleScratch, count);
        }

        private static Color32 RepresentativeColor(ParticleSystem.MinMaxGradient g)
        {
            switch (g.mode)
            {
                case ParticleSystemGradientMode.Gradient:
                case ParticleSystemGradientMode.RandomColor:
                case ParticleSystemGradientMode.TwoGradients:
                    return g.gradientMax != null ? (Color32)g.gradientMax.Evaluate(0f) : (Color32)Color.white;
                case ParticleSystemGradientMode.TwoColors:
                default:
                    return g.colorMax;
            }
        }
    }
}
