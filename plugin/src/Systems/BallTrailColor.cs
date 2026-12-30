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
    /// Overrides the white airborne golf ball trail (<see cref="ProjectileTrail"/> / <c>Basic Trail Taper</c>) with an
    /// exact user-configured sRGB color (<see cref="Settings.BallTrailColor"/>), with toggles for own-ball-only
    /// (<see cref="Settings.BallTrailOwnOnly"/>) and team-mode override (<see cref="Settings.BallTrailOverrideTeam"/>).
    ///
    /// <para>Writes directly to each deduplicated <see cref="ParticleSystem.MainModule.startColor"/> (the same property
    /// Super Battle Golf's own <c>Ball Basic Trail Team Colors</c> uses), leaving <c>ColorModule</c>'s alpha fade,
    /// ground <see cref="PuttingTrail"/>s, non-ball projectiles, and the shared <c>basic_trail.mat</c> untouched.</para>
    /// </summary>
    internal sealed class BallTrailColor : IFeature, IMapAware
    {
        public string Name => "Ball trail color";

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
        }

        private sealed class TrackState
        {
            internal ProjectileTrail Projectile;
            internal int ProjectileId;
            internal TeamColorVfxHandler Handler;
            internal int HandlerId;
            internal PsState[] Systems;
            internal bool Overridden;
            internal Color AppliedColor;
            internal bool Dirty;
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
        private string _lastRawColor;
        private bool _hasCustomColor;
        private Color _parsedColor = Color.white;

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
            RefreshParsedColor();
            if (!_hasCustomColor)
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

                SyncOne(state, owner.AsEntity.AsGolfBall, ownOnly, overrideTeam);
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
            _lastRawColor = null;
            _hasCustomColor = false;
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
            if (state != null && _isApplied && _hasCustomColor && GameEvents.InHole)
            {
                SyncOne(state, owner.AsEntity.AsGolfBall,
                    Settings.BallTrailOwnOnly.Value, Settings.BallTrailOverrideTeam.Value);
            }
        }

        private void OnTeamColorUpdating(TeamColorVfxHandler handler)
        {
            if (handler == null || !RefsReady) return;
            if (!_byHandlerId.TryGetValue(handler.GetInstanceID(), out TrackState state)) return;
            if (!state.Overridden || state.Projectile == null) return;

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

            bool wasOverridden = state.Overridden;
            for (int i = 0; i < state.Systems.Length; i++)
            {
                ParticleSystem ps = state.Systems[i].System;
                if (ps != null)
                    state.Systems[i].StockStartColor = ParticleValues.Copy(ps.main.startColor);
            }
            state.Overridden = false;
            state.Dirty = true;

            if (_isApplied && _hasCustomColor && GameEvents.InHole)
            {
                Hittable owner = ProjHittableRef(state.Projectile);
                if (owner != null && owner.AsEntity != null && owner.AsEntity.IsGolfBall)
                {
                    SyncOne(state, owner.AsEntity.AsGolfBall,
                        Settings.BallTrailOwnOnly.Value, Settings.BallTrailOverrideTeam.Value);
                }
            }

            if (BallTrailColorMath.ShouldRetintLiveParticlesToStock(wasOverridden, state.Overridden))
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
            if (_byProjectileId.TryGetValue(projId, out TrackState existing))
            {
                RestoreTrail(existing);
                Untrack(projId);
            }

            if (_tracked.Count >= MaxTracked) PruneDead();
            if (_tracked.Count >= MaxTracked) return null;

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
                Handler = handler,
                HandlerId = handlerId,
                Systems = systems,
                Overridden = false,
                Dirty = true,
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
                _captureScratch.Add(new PsState
                {
                    System = ps,
                    StockStartColor = ParticleValues.Copy(ps.main.startColor),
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

        private void RefreshParsedColor()
        {
            string raw = Settings.BallTrailColor.Value ?? BallTrailColorMath.DefaultValue;
            if (string.Equals(raw, _lastRawColor, StringComparison.Ordinal)) return;
            _lastRawColor = raw;
            if (BallTrailColorMath.TryParseColor(raw, out Color parsed, out bool isDef, out string err))
            {
                _hasCustomColor = !isDef;
                _parsedColor = parsed;
            }
            else
            {
                _hasCustomColor = false;
                _parsedColor = Color.white;
                Plugin.Log?.LogWarning(err);
            }
        }

        private void SyncOne(TrackState state, GolfBall ball, bool ownOnly, bool overrideTeam)
        {
            if (ball == null) return;
            bool isLocal = ball.Owner != null && ball.Owner.isLocalPlayer;
            bool hasTeam = ball.GetEffectiveTeam() != Team.None;
            bool want = BallTrailColorMath.ShouldOverride(_hasCustomColor, ownOnly, isLocal, overrideTeam, hasTeam);

            if (want)
            {
                if (state.Overridden && !state.Dirty && BallTrailColorMath.SameColor(state.AppliedColor, _parsedColor))
                    return;

                ApplyColor(state, _parsedColor);
                state.Overridden = true;
                state.AppliedColor = _parsedColor;
                state.Dirty = false;
            }
            else if (state.Overridden)
            {
                RestoreTrail(state);
            }
            else
            {
                state.Dirty = false;
            }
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
                if (state.Overridden) RestoreTrail(state);
            }
        }

        private void RestoreTrail(TrackState state)
        {
            if (!state.Overridden)
            {
                state.Dirty = false;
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
            state.Overridden = false;
            state.Dirty = false;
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

        private static Color32 RepresentativeColor(ParticleSystem.MinMaxGradient g)
        {
            switch (g.mode)
            {
                case ParticleSystemGradientMode.Gradient:
                case ParticleSystemGradientMode.RandomColor:
                    return g.gradientMax != null ? (Color32)g.gradientMax.Evaluate(0f) : (Color32)Color.white;
                case ParticleSystemGradientMode.TwoGradients:
                    return g.gradientMax != null ? (Color32)g.gradientMax.Evaluate(0f) : (Color32)Color.white;
                case ParticleSystemGradientMode.TwoColors:
                    return g.colorMax;
                default:
                    return g.colorMax;
            }
        }
    }
}
