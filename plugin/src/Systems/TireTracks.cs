using System;
using System.Collections.Generic;
using Ara;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Longer-lasting golf cart tire tracks. Each cart wheel carries a <see cref="GolfCartTireTrailVfx"/> driving an
    /// <see cref="AraTrail"/> ribbon whose stock lifetime is ~2 seconds. This extends <see cref="AraTrail.time"/> to
    /// <see cref="Settings.TireTrackSeconds"/> while active and restores each trail's stock lifetime on <see cref="Restore"/>.
    /// </summary>
    internal sealed class TireTracks : IFeature, IMapAware
    {
        public string Name => "Tire tracks";

        private const int MaxTracked = 128;
        private const int MaxPointsPerTrail = 600;

        private static readonly AccessTools.FieldRef<GolfCartTireTrailVfx, AraTrail> TrailField = TryBindTrail();

        private static AccessTools.FieldRef<GolfCartTireTrailVfx, AraTrail> TryBindTrail()
        {
            try { return AccessTools.FieldRefAccess<GolfCartTireTrailVfx, AraTrail>("trail"); }
            catch (Exception) { return null; }
        }

        private struct TrackState
        {
            internal GolfCartTireTrailVfx Vfx;
            internal AraTrail Trail;
            internal float StockTime;
            internal float StockMinDistance;
            internal float StockTimeInterval;
            internal bool Applied;
        }

        private readonly List<TrackState> _tracks = new List<TrackState>();
        private bool _anyApplied;
        private static TireTracks _instance;

        internal TireTracks() => _instance = this;

        internal static void ResetStatics()
        {
            TireTracks inst = _instance;
            _instance = null;
            inst?.Destroy();
        }

        /// <summary>Tracks every golf cart wheel trail as it starts (including during scene load before BiomeChanged).</summary>
        [HarmonyPatch(typeof(GolfCartTireTrailVfx), "Start")]
        internal static class TrackPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Golf cart tire track hook");

            private static void Postfix(GolfCartTireTrailVfx __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    TireTracks tracks = _instance;
                    if (tracks == null || __instance == null) return;
                    tracks.Track(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        private void Track(GolfCartTireTrailVfx vfx)
        {
            if (TrailField == null) return;
            for (int i = _tracks.Count - 1; i >= 0; i--)
            {
                if (_tracks[i].Vfx == vfx) return;
                if (_tracks[i].Vfx == null || _tracks[i].Trail == null) _tracks.RemoveAt(i);
            }
            if (_tracks.Count >= MaxTracked) return;
            AraTrail trail = TrailField(vfx);
            if (trail == null) return;
            _tracks.Add(new TrackState
            {
                Vfx = vfx,
                Trail = trail,
                StockTime = trail.time,
                StockMinDistance = trail.minDistance,
                StockTimeInterval = trail.timeInterval,
            });
        }

        public void Apply()
        {
            float seconds = Settings.TireTrackSeconds.Value;
            if (!GameEvents.InHole || seconds <= 0f || TrailField == null)
            {
                Restore();
                return;
            }
            for (int i = _tracks.Count - 1; i >= 0; i--)
            {
                TrackState state = _tracks[i];
                if (state.Vfx == null || state.Trail == null)
                {
                    _tracks.RemoveAt(i);
                    continue;
                }
                // Scale point spacing gently with extended lifetimes so CPU mesh rebuilds stay bounded and never
                // approach AraTrail's 16-bit Mesh vertex ceiling (65,535 vertices).
                float wantedMinDist = Mathf.Max(state.StockMinDistance, Mathf.Min(0.35f, seconds * 0.004f));
                float wantedInterval = Mathf.Max(state.StockTimeInterval, Mathf.Min(0.2f, seconds / (MaxPointsPerTrail * 0.85f)));
                if (!state.Applied || !Mathf.Approximately(state.Trail.time, seconds) ||
                    !Mathf.Approximately(state.Trail.minDistance, wantedMinDist) ||
                    !Mathf.Approximately(state.Trail.timeInterval, wantedInterval))
                {
                    state.Trail.time = seconds;
                    state.Trail.minDistance = wantedMinDist;
                    state.Trail.timeInterval = wantedInterval;
                    state.Applied = true;
                    _anyApplied = true;
                    _tracks[i] = state;
                }
                var pts = state.Trail.points;
                if (pts != null && pts.Count > MaxPointsPerTrail)
                {
                    // Single O(N) block shift instead of expiring front points to life = 0f (which caused AraTrail
                    // to execute O(N) ElasticArray.RemoveAt(0) manual shifts per expired point).
                    int excess = pts.Count - MaxPointsPerTrail;
                    int remaining = pts.Count - excess;
                    Array.Copy(pts.Data, excess, pts.Data, 0, remaining);
                    pts.SetCount(remaining);
                }
            }
        }

        private void Prune()
        {
            for (int i = _tracks.Count - 1; i >= 0; i--)
                if (_tracks[i].Vfx == null || _tracks[i].Trail == null) _tracks.RemoveAt(i);
        }

        public void OnBiomeChanged() => Prune();

        public void OnHoleChanged() => Prune();

        public void Restore()
        {
            if (!_anyApplied) return;
            _anyApplied = false;
            for (int i = _tracks.Count - 1; i >= 0; i--)
            {
                TrackState state = _tracks[i];
                if (state.Vfx == null || state.Trail == null)
                {
                    _tracks.RemoveAt(i);
                    continue;
                }
                if (state.Applied)
                {
                    state.Trail.time = state.StockTime;
                    state.Trail.minDistance = state.StockMinDistance;
                    state.Trail.timeInterval = state.StockTimeInterval;
                    // Clamp remaining point lifetimes down to StockTime so existing tracks fade out immediately on
                    // vanilla timing rather than staying frozen at 100% opacity for up to TireTrackSeconds.
                    var pts = state.Trail.points;
                    if (pts != null)
                    {
                        AraTrail.Point[] data = pts.Data;
                        int n = pts.Count;
                        for (int p = 0; p < n; p++)
                            if (data[p].life > state.StockTime) data[p].life = state.StockTime;
                    }
                    state.Applied = false;
                    _tracks[i] = state;
                }
            }
        }

        internal void Destroy()
        {
            Restore();
            _tracks.Clear();
            _instance = null;
        }
    }
}
