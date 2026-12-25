using System;
using System.Collections.Generic;
using Ara;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering;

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
            internal int TrailId;
            internal float StockTime;
            internal float StockMinDistance;
            internal float StockTimeInterval;
            internal ShadowCastingMode StockCastShadows;
            internal bool Applied;
        }

        private readonly List<TrackState> _tracks = new List<TrackState>();
        private readonly HashSet<int> _trackedIds = new HashSet<int>();
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private int _frustumFrame = -1;
        private int _frustumCamId;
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

        /// <summary>
        /// Frustum-culls tracked golf cart <see cref="AraTrail"/> mesh rebuilds, skips non-gameplay cameras, and
        /// avoids redundant per-frame <c>mesh.Clear()</c> calls when a stationary wheel has &lt;= 1 trail point.
        /// </summary>
        [HarmonyPatch(typeof(AraTrail), "UpdateTrailMesh", new[] { typeof(Camera) })]
        internal static class UpdateMeshPatch
        {
            private static readonly PatchGuard Guard = new PatchGuard("Golf cart tire track culling hook");

            private static bool Prefix(AraTrail __instance, Camera cam)
            {
                if (Guard.Broken || !GpuPolicy.ShouldRunRuntimePatch(Settings.Enabled.Value)) return true;
                TireTracks tracks = _instance;
                if (tracks == null || __instance == null) return true;
                if (!tracks._trackedIds.Contains(__instance.GetInstanceID())) return true;
                try
                {
                    return tracks.ShouldUpdateTrailMesh(__instance, cam);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                    return true;
                }
            }
        }

        private bool ShouldUpdateTrailMesh(AraTrail trail, Camera cam)
        {
            if (cam == null || cam.cameraType != CameraType.Game) return false;
            Camera main = GameManager.Camera;
            if (main != null && cam != main) return false;

            var pts = trail.points;
            int count = pts != null ? pts.Count : 0;
            if (count <= 1)
            {
                Mesh mesh = trail.mesh;
                if (mesh != null && mesh.vertexCount > 0) mesh.Clear();
                return false;
            }
            if (!GpuPolicy.ShouldFrustumCullTrail(cam.stereoEnabled, Vr.IsRunning)) return true;

            int frame = Time.frameCount;
            int camId = cam.GetInstanceID();
            if (_frustumFrame != frame || _frustumCamId != camId)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
                _frustumFrame = frame;
                _frustumCamId = camId;
            }

            AraTrail.Point[] data = pts.Data;
            Matrix4x4 toWorld = Matrix4x4.identity;
            bool transformPoints = false;
            if (trail.space == AraTrail.TrailSpace.Self)
            {
                toWorld = trail.transform.localToWorldMatrix;
                transformPoints = true;
            }
            else if (trail.space == AraTrail.TrailSpace.Custom && trail.customSpace != null)
            {
                toWorld = trail.customSpace.localToWorldMatrix;
                transformPoints = true;
            }

            Vector3 p0 = transformPoints ? toWorld.MultiplyPoint3x4(data[0].position) : data[0].position;
            Vector3 min = p0;
            Vector3 max = p0;
            for (int i = 1; i < count; i++)
            {
                Vector3 p = transformPoints ? toWorld.MultiplyPoint3x4(data[i].position) : data[i].position;
                if (p.x < min.x) min.x = p.x; else if (p.x > max.x) max.x = p.x;
                if (p.y < min.y) min.y = p.y; else if (p.y > max.y) max.y = p.y;
                if (p.z < min.z) min.z = p.z; else if (p.z > max.z) max.z = p.z;
            }
            float pad = Mathf.Max(0.5f, trail.thickness * trail.initialThickness * 2f);
            Vector3 center = (min + max) * 0.5f;
            Vector3 size = (max - min) + new Vector3(pad * 2f, pad * 2f, pad * 2f);
            return GeometryUtility.TestPlanesAABB(_frustumPlanes, new Bounds(center, size));
        }

        private void Track(GolfCartTireTrailVfx vfx)
        {
            if (TrailField == null) return;
            for (int i = _tracks.Count - 1; i >= 0; i--)
            {
                if (_tracks[i].Vfx == vfx) return;
                if (_tracks[i].Vfx == null || _tracks[i].Trail == null)
                {
                    _trackedIds.Remove(_tracks[i].TrailId);
                    _tracks.RemoveAt(i);
                }
            }
            if (_tracks.Count >= MaxTracked) return;
            AraTrail trail = TrailField(vfx);
            if (trail == null) return;
            int trailId = trail.GetInstanceID();
            _trackedIds.Add(trailId);
            _tracks.Add(new TrackState
            {
                Vfx = vfx,
                Trail = trail,
                TrailId = trailId,
                StockTime = trail.time,
                StockMinDistance = trail.minDistance,
                StockTimeInterval = trail.timeInterval,
                StockCastShadows = trail.castShadows,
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
                    _trackedIds.Remove(state.TrailId);
                    _tracks.RemoveAt(i);
                    continue;
                }
                // Scale point spacing gently with extended lifetimes so CPU mesh rebuilds and GPU uploads stay bounded.
                float wantedMinDist = Mathf.Max(state.StockMinDistance, GpuPolicy.TireMinVertexDistance(seconds));
                float wantedInterval = Mathf.Max(state.StockTimeInterval, Mathf.Min(0.2f, seconds / (MaxPointsPerTrail * 0.85f)));
                if (!state.Applied || !Mathf.Approximately(state.Trail.time, seconds) ||
                    !Mathf.Approximately(state.Trail.minDistance, wantedMinDist) ||
                    !Mathf.Approximately(state.Trail.timeInterval, wantedInterval) ||
                    state.Trail.castShadows != ShadowCastingMode.Off)
                {
                    state.Trail.time = seconds;
                    state.Trail.minDistance = wantedMinDist;
                    state.Trail.timeInterval = wantedInterval;
                    state.Trail.castShadows = ShadowCastingMode.Off;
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
            {
                if (_tracks[i].Vfx == null || _tracks[i].Trail == null)
                {
                    _trackedIds.Remove(_tracks[i].TrailId);
                    _tracks.RemoveAt(i);
                }
            }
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
                    _trackedIds.Remove(state.TrailId);
                    _tracks.RemoveAt(i);
                    continue;
                }
                if (state.Applied)
                {
                    state.Trail.time = state.StockTime;
                    state.Trail.minDistance = state.StockMinDistance;
                    state.Trail.timeInterval = state.StockTimeInterval;
                    state.Trail.castShadows = state.StockCastShadows;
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
            _trackedIds.Clear();
            _instance = null;
        }
    }
}
