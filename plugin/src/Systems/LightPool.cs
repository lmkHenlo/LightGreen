using System;
using System.Collections.Generic;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>One light someone wants this frame.</summary>
    internal struct LightRequest
    {
        internal Vector3 Position;
        internal Color Color;
        internal float Intensity;
        internal float Range;
        /// <summary>Asks for a shadow; only the most important few get one.</summary>
        internal bool Shadows;
        /// <summary>How much it matters, before distance: higher wins a light when there are too many.</summary>
        internal float Priority;
        /// <summary>0 for a point light; otherwise a spot light this wide (degrees), pointing straight down unless HasRotation is set.</summary>
        internal float SpotAngle;
        /// <summary>True when <see cref="Rotation"/> overrides the default straight-down spot orientation.</summary>
        internal bool HasRotation;
        /// <summary>World rotation for a directional spot light (used when <see cref="SpotAngle"/> &gt; 0 and <see cref="HasRotation"/> is true).</summary>
        internal Quaternion Rotation;
        /// <summary>Set by the pool before it sorts: how much this light wins (see LightPool.Score).</summary>
        internal float Rank;
    }

    /// <summary>
    /// A fixed set of URP lights (point, or spot pointing down or aimed by Rotation) that LightGreen hands out each
    /// frame: explosions, muzzle flashes, projectiles, beams, cart headlights, lightning and City lampposts ask for one
    /// during the frame, and this feature, run after all of them, gives the lights to the most important (by priority,
    /// then nearness to the camera and brightness). The few most important that ask for it cast shadows through URP's
    /// extra-light shadow atlas. Lights nobody asked for are switched off. The game's own lights are never touched.
    ///
    /// URP only draws these with the game's Dynamic Lighting setting on (its other pipeline assets have no extra
    /// lights); with it off they cost nothing and show nothing.
    /// </summary>
    internal sealed class LightPool : IFeature
    {
        /// <summary>Lights at most at once, and shadowed lights at most (each point-light shadow costs six atlas slices).</summary>
        private const int Size = 24;
        private const int MaxShadows = 2;
        private const float ShadowStrength = 0.85f;
        private static readonly Quaternion DownRotation = Quaternion.LookRotation(Vector3.down, Vector3.forward);

        private struct SlotState
        {
            internal bool Active;
            internal Vector3 Position;
            internal LightType Type;
            internal Quaternion Rotation;
            internal float SpotAngle;
            internal Color Color;
            internal float Intensity;
            internal float Range;
            internal LightShadows Shadows;
        }

        private readonly List<LightRequest> _requests = new List<LightRequest>(Size);
        private readonly Light[] _lights = new Light[Size];
        private readonly SlotState[] _slots = new SlotState[Size];
        private readonly int[] _assignment = new int[Size];
        private readonly bool[] _slotUsed = new bool[Size];
        private GameObject _root;
        private bool _anyOn;
        private bool _broken;
        private int _minRankIdx = -1;
        private float _minRank;
        private int _eyeFrame = -1;
        private Vector3 _eye;
        private UniversalRenderPipelineAsset _canRenderAsset;
        private bool _canRenderCached;
        private bool _canRenderValid;

        public string Name => "Light pool";

        internal void OnGraphicsSettingsApplied() => _canRenderValid = false;

        /// <summary>True when the pool is healthy and the active URP asset draws additional lights.</summary>
        internal bool CanRender
        {
            get
            {
                if (_broken) return false;
                try
                {
                    UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
                    if (_canRenderValid && ReferenceEquals(asset, _canRenderAsset)) return _canRenderCached;
                    _canRenderAsset = asset;
                    _canRenderCached = asset != null && asset.additionalLightsRenderingMode != LightRenderingMode.Disabled;
                    _canRenderValid = true;
                    return _canRenderCached;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private Vector3 FrameEye()
        {
            int frame = Time.frameCount;
            if (_eyeFrame != frame)
            {
                _eyeFrame = frame;
                Camera camera = GameManager.Camera;
                _eye = camera != null ? camera.transform.position : Vector3.zero;
            }
            return _eye;
        }

        /// <summary>
        /// Asks for a light this frame. Scored on entry and kept in a fixed top-24 set so high-priority lights
        /// (lightning, nearby lampposts) can never be starved by earlier lower-priority submissions.
        /// </summary>
        internal void Request(LightRequest request)
        {
            if (_broken || !GameEvents.InHole || !CanRender) return;
            if (request.Intensity <= 0.001f || request.Range <= 0.01f) return;

            request.Rank = Score(request, FrameEye());
            int count = _requests.Count;
            if (count < Size)
            {
                _requests.Add(request);
                if (count == 0 || request.Rank < _minRank)
                {
                    _minRank = request.Rank;
                    _minRankIdx = count;
                }
                return;
            }
            if (request.Rank <= _minRank) return;

            _requests[_minRankIdx] = request;
            float min = _requests[0].Rank;
            int minIdx = 0;
            for (int i = 1; i < Size; i++)
            {
                float r = _requests[i].Rank;
                if (r < min)
                {
                    min = r;
                    minIdx = i;
                }
            }
            _minRank = min;
            _minRankIdx = minIdx;
        }

        public void Apply()
        {
            if (!GameEvents.InHole || !CanRender)
            {
                Restore();
                return;
            }
            if (_requests.Count == 0 && !_anyOn) return;
            try
            {
                EnsureLights();
                int reqCount = _requests.Count;
                if (reqCount > 1) _requests.Sort(ByRank);

                // Match persistent requests to their existing slot first so brief priority-0 flashes don't thrash
                // all 24 Unity Light transforms/properties in a single frame.
                for (int i = 0; i < Size; i++)
                {
                    _assignment[i] = -1;
                    _slotUsed[i] = false;
                }
                for (int i = 0; i < reqCount; i++)
                {
                    LightRequest r = _requests[i];
                    LightType type = r.SpotAngle > 0f ? LightType.Spot : LightType.Point;
                    int bestSlot = -1;
                    float bestDistSq = 4f;
                    for (int s = 0; s < Size; s++)
                    {
                        if (_slotUsed[s] || !_slots[s].Active || _slots[s].Type != type) continue;
                        float dSq = (_slots[s].Position - r.Position).sqrMagnitude;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestSlot = s;
                        }
                    }
                    if (bestSlot >= 0)
                    {
                        _assignment[i] = bestSlot;
                        _slotUsed[bestSlot] = true;
                    }
                }
                int nextFree = 0;
                for (int i = 0; i < reqCount; i++)
                {
                    if (_assignment[i] >= 0) continue;
                    while (nextFree < Size && _slotUsed[nextFree]) nextFree++;
                    if (nextFree >= Size) break;
                    _assignment[i] = nextFree;
                    _slotUsed[nextFree] = true;
                }

                int shadows = 0;
                bool anyOn = false;
                for (int i = 0; i < reqCount; i++)
                {
                    int slotIdx = _assignment[i];
                    if (slotIdx < 0) continue;
                    Light light = _lights[slotIdx];
                    if (light == null) continue;
                    ref SlotState s = ref _slots[slotIdx];
                    LightRequest r = _requests[i];
                    LightType type = r.SpotAngle > 0f ? LightType.Spot : LightType.Point;
                    bool shadowed = r.Shadows && shadows < MaxShadows;
                    if (shadowed) shadows++;
                    LightShadows wanted = shadowed ? LightShadows.Soft : LightShadows.None;

                    if (!s.Active || s.Position != r.Position)
                    {
                        light.transform.position = r.Position;
                        s.Position = r.Position;
                    }
                    bool typeChanged = !s.Active || s.Type != type;
                    if (typeChanged)
                    {
                        light.type = type;
                        s.Type = type;
                    }
                    if (type == LightType.Spot)
                    {
                        Quaternion wantedRotation = r.HasRotation ? r.Rotation : DownRotation;
                        if (typeChanged || s.Rotation != wantedRotation)
                        {
                            light.transform.rotation = wantedRotation;
                            s.Rotation = wantedRotation;
                        }
                        if (typeChanged || !Mathf.Approximately(s.SpotAngle, r.SpotAngle))
                        {
                            light.spotAngle = r.SpotAngle;
                            light.innerSpotAngle = r.SpotAngle * 0.6f;
                            s.SpotAngle = r.SpotAngle;
                        }
                    }
                    if (!s.Active || s.Color != r.Color)
                    {
                        light.color = r.Color;
                        s.Color = r.Color;
                    }
                    if (!s.Active || !Mathf.Approximately(s.Intensity, r.Intensity))
                    {
                        light.intensity = r.Intensity;
                        s.Intensity = r.Intensity;
                    }
                    if (!s.Active || !Mathf.Approximately(s.Range, r.Range))
                    {
                        light.range = r.Range;
                        s.Range = r.Range;
                    }
                    if (!s.Active || s.Shadows != wanted)
                    {
                        light.shadows = wanted;
                        s.Shadows = wanted;
                    }
                    if (!s.Active || !light.enabled)
                    {
                        light.enabled = true;
                        s.Active = true;
                    }
                    anyOn = true;
                }
                for (int slotIdx = 0; slotIdx < Size; slotIdx++)
                {
                    if (_slotUsed[slotIdx]) continue;
                    Light light = _lights[slotIdx];
                    ref SlotState s = ref _slots[slotIdx];
                    if (s.Active || (light != null && light.enabled))
                    {
                        if (light != null) light.enabled = false;
                        s.Active = false;
                    }
                }
                _anyOn = anyOn;
                _requests.Clear();
                _minRankIdx = -1;
            }
            catch
            {
                _broken = true;
                _anyOn = true;   // force Restore() to sweep and disable every slot after a mid-loop failure
                throw;
            }
        }

        private static readonly System.Comparison<LightRequest> ByRank = (a, b) => b.Rank.CompareTo(a.Rank);

        private static float Score(LightRequest r, Vector3 eye) =>
            r.Priority * 1000f + Mathf.Log(1f + r.Intensity * r.Range) * 4f / (1f + Vector3.Distance(r.Position, eye) / 30f);

        private void EnsureLights()
        {
            if (_root != null) return;
            _root = new GameObject("LightGreen lights") { hideFlags = HideFlags.DontSave };
            Object.DontDestroyOnLoad(_root);
            for (int i = 0; i < Size; i++)
            {
                var go = new GameObject($"LightGreen light {i}") { hideFlags = HideFlags.DontSave };
                go.transform.SetParent(_root.transform, false);
                Light light = go.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.None;
                light.shadowStrength = ShadowStrength;
                light.renderMode = LightRenderMode.ForcePixel;
                light.enabled = false;
                _lights[i] = light;
            }
        }

        /// <summary>Every pooled light off.</summary>
        public void Restore()
        {
            _requests.Clear();
            _minRankIdx = -1;
            if (!_anyOn) return;
            _anyOn = false;
            for (int i = 0; i < Size; i++)
            {
                if (_lights[i] != null) _lights[i].enabled = false;
                _slots[i].Active = false;
            }
        }

        internal void Destroy()
        {
            if (_root != null) Object.Destroy(_root);
            _root = null;
        }
    }
}
