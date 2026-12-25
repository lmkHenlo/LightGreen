using System;
using System.Collections.Generic;
using HarmonyLib;
using LightGreen.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LightGreen.Systems
{
    /// <summary>
    /// Balls glow in the dark, so they stay easy to find at night: each ball in play glows evenly all over in its own
    /// colours, the player's own the brightest. No light is cast on the ground (a light at the ball made a bright pool
    /// on the grass round it). The glow follows how dark it is (the time of day's night setting, or a dim sun on a hole
    /// the game lights for night itself) and is off in daylight.
    ///
    /// <para>The even glow is the game's own toon shader emission: the ball's material gets the emissive keyword (only
    /// when the game's build has that variant and the material's own emission colour is black, so nothing else using
    /// it changes), and each ball's renderer gets its emission colour and texture (the ball's base colour and texture)
    /// through a property block of its own, so the own ball and others can glow differently. Balls drawn by another
    /// shader don't glow.</para>
    ///
    /// <para>The balls come from a list the game's own <c>GolfBall.Awake</c> adds to (<see cref="AwakePatch"/>), so a new
    /// ball glows from its first frame. Looking for them in the scene once a second instead measured 2.2-3.8 ms a time on
    /// City maps; that search is still the way if the hook doesn't fit the game.</para>
    /// </summary>
    internal sealed class BallGlow : IFeature, IMapAware
    {
        private readonly EnvironmentController _environment;

        internal BallGlow(EnvironmentController environment) => _environment = environment;

        public string Name => "Ball glow";

        /// <summary>Emission at strength 1, fully dark, times the ball's own colour: own ball and others.</summary>
        private const float OwnGlow = 0.75f, OtherGlow = 0.5f;

        private static readonly int EmissiveColorId = Shader.PropertyToID(ToonEmissive.ColorProperty);
        private static readonly int EmissiveTexId = Shader.PropertyToID(ToonEmissive.TextureProperty);
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BurningEnableId = Shader.PropertyToID("_BurningEnable");
        private static readonly int AlphaId = Shader.PropertyToID("_Alpha");

        private struct GlowState
        {
            internal bool HadBlock;
            internal Material Material;
            internal float Level;
        }

        private struct CachedBall
        {
            internal MeshRenderer[] Renderers;
            internal float RefreshAt;
        }

        private readonly MaterialEdits _edits = new MaterialEdits();
        private readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();
        /// <summary>Renderers given an emission, whether they had a property block before, and the last applied glow.</summary>
        private readonly Dictionary<Renderer, GlowState> _glowing = new Dictionary<Renderer, GlowState>();
        private readonly Dictionary<GolfBall, CachedBall> _ballCache = new Dictionary<GolfBall, CachedBall>();
        private readonly HashSet<Renderer> _thisFrame = new HashSet<Renderer>();
        private readonly List<Renderer> _done = new List<Renderer>();
        private readonly HashSet<Material> _cantGlow = new HashSet<Material>();
        private readonly List<MeshRenderer> _ballRenderers = new List<MeshRenderer>();
        private readonly List<GolfBall> _deadBalls = new List<GolfBall>();

        private GolfBall[] _balls = System.Array.Empty<GolfBall>();
        private float _nextScan;

        /// <summary>Set by the plugin when the GolfBall.Awake hook is in: balls are listed as the game makes them.</summary>
        internal static bool Hooked;

        /// <summary>Every ball the game has made since the hook went in (destroyed ones dropped once a second).</summary>
        private static readonly List<GolfBall> Made = new List<GolfBall>();
        private static readonly HashSet<GolfBall> MadeSet = new HashSet<GolfBall>();
        private static readonly Predicate<GolfBall> Destroyed = b => b == null;
        private static bool _seeded;

        private static bool Listing => Hooked && !AwakePatch.Guard.Broken;

        internal static void ResetStatics()
        {
            Made.Clear();
            MadeSet.Clear();
            _seeded = false;
            Hooked = false;
        }

        private static void Remember(GolfBall ball)
        {
            if (ball != null && MadeSet.Add(ball)) Made.Add(ball);
        }

        /// <summary>Lists each ball as the game makes it.</summary>
        [HarmonyPatch(typeof(GolfBall), "Awake")]
        internal static class AwakePatch
        {
            internal static readonly PatchGuard Guard = new PatchGuard("Ball list hook");

            private static void Postfix(GolfBall __instance)
            {
                if (Guard.Broken) return;
                try
                {
                    Remember(__instance);
                }
                catch (Exception e)
                {
                    Guard.Fail(e);
                }
            }
        }

        /// <summary>The balls to look at this frame: the hook's list, or (without it) a search once a second.</summary>
        private IReadOnlyList<GolfBall> Balls()
        {
            if (!Listing)
            {
                // Balls come and go with players; look for them about once a second.
                if (Time.unscaledTime >= _nextScan)
                {
                    _nextScan = Time.unscaledTime + 1f;
                    _balls = Object.FindObjectsByType<GolfBall>(FindObjectsSortMode.None);
                }
                return _balls;
            }
            if (!_seeded)
            {
                // Once: any ball made before the hook went in.
                _seeded = true;
                foreach (GolfBall ball in Object.FindObjectsByType<GolfBall>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    Remember(ball);
            }
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + 1f;
                if (Made.RemoveAll(Destroyed) > 0)
                {
                    MadeSet.RemoveWhere(Destroyed);
                    PruneBallCache();
                }
            }
            return Made;
        }

        public void Apply()
        {
            float strength = Settings.BallGlow.Value;
            float dark = _environment.Darkness;
            if (!GameEvents.InHole || strength <= 0f || dark <= 0.01f)
            {
                Restore();
                return;
            }

            IReadOnlyList<GolfBall> balls = Balls();
            bool ownOnly = Settings.BallGlowOwnOnly.Value;
            float now = Time.unscaledTime;
            _thisFrame.Clear();
            for (int i = 0; i < balls.Count; i++)
            {
                GolfBall ball = balls[i];
                if (ball == null || !ball.isActiveAndEnabled || ball.IsHidden) continue;
                bool own = ball.Owner != null && ball.Owner.isLocalPlayer;
                if (ownOnly && !own) continue;

                float glow = (own ? OwnGlow : OtherGlow) * strength * dark;
                MeshRenderer[] renderers = GetBallRenderers(ball, now);
                for (int j = 0; j < renderers.Length; j++)
                {
                    MeshRenderer r = renderers[j];
                    if (r != null && r.gameObject.activeInHierarchy && Glow(r, glow)) _thisFrame.Add(r);
                }
            }
            _ballRenderers.Clear();

            // Balls gone, hidden or no longer wanted: their renderers back as they were.
            _done.Clear();
            foreach (Renderer r in _glowing.Keys)
                if (!_thisFrame.Contains(r)) _done.Add(r);
            foreach (Renderer r in _done) Unglow(r);
        }

        /// <summary>Gives the renderer an even glow of its own colours. False if its material can't glow.</summary>
        private bool Glow(Renderer r, float level)
        {
            if (r == null || !(r is MeshRenderer)) return false;
            Material m = r.sharedMaterial;
            if (m == null) return false;

            bool known = _glowing.TryGetValue(r, out GlowState state);
            if (known && state.Material == m && m.IsKeywordEnabled(ToonEmissive.Keyword))
            {
                if (Mathf.Abs(state.Level - level) < 1e-3f) return true;
            }
            else
            {
                if (!ToonEmissive.IsToon(m) || _cantGlow.Contains(m)) return false;

                if (!m.IsKeywordEnabled(ToonEmissive.Keyword))
                {
                    Color stockEmission = m.HasProperty(EmissiveColorId) ? m.GetColor(EmissiveColorId) : Color.black;
                    if (!ToonEmissive.HasVariant(m) || stockEmission.maxColorComponent > 0.001f)
                    {
                        _cantGlow.Add(m);
                        Plugin.LogChange("hole:ballglow:" + m.name,
                            $"Ball glow: {m.name} doesn't glow (it can't be switched to glow without changing how it's drawn).");
                        return false;
                    }
                    _edits.SetKeyword(m, ToonEmissive.Keyword, true);
                    if (m.HasProperty(ToonEmissive.Toggle)) _edits.SetFloat(m, ToonEmissive.Toggle, 1f);
                }
                else if (!_edits.IsTracked(m))
                {
                    Color stockEmission = m.HasProperty(EmissiveColorId) ? m.GetColor(EmissiveColorId) : Color.black;
                    if (stockEmission.maxColorComponent > 0.001f)
                    {
                        _cantGlow.Add(m);
                        return false;
                    }
                }
            }

            Color baseColor = m.HasProperty(BaseColorId) ? m.GetColor(BaseColorId)
                : m.HasProperty(ColorId) ? m.GetColor(ColorId) : Color.white;
            Texture main = m.HasProperty(MainTexId) ? m.GetTexture(MainTexId) : null;

            bool hadBlock = known ? state.HadBlock : r.HasPropertyBlock();
            r.GetPropertyBlock(_block);
            _block.SetColor(EmissiveColorId, new Color(baseColor.r * level, baseColor.g * level, baseColor.b * level, 1f));
            _block.SetTexture(EmissiveTexId, main != null ? main : Texture2D.whiteTexture);
            r.SetPropertyBlock(_block);
            _glowing[r] = new GlowState { HadBlock = hadBlock, Material = m, Level = level };
            return true;
        }

        /// <summary>
        /// The renderer's emission back to its material's own. A renderer that had no property block before the
        /// glow gets none again, so it's drawn (and batched) as before, but only if the block is still the glow's
        /// own: one the game has put on it since (the glow's values gone from it) is left as the game set it.
        /// </summary>
        private void PruneBallCache()
        {
            if (_ballCache.Count == 0) return;
            _deadBalls.Clear();
            foreach (GolfBall b in _ballCache.Keys)
                if (b == null) _deadBalls.Add(b);
            for (int i = 0; i < _deadBalls.Count; i++) _ballCache.Remove(_deadBalls[i]);
            _deadBalls.Clear();
        }

        private MeshRenderer[] GetBallRenderers(GolfBall ball, float now)
        {
            bool hadCached = _ballCache.TryGetValue(ball, out CachedBall cached);
            if (hadCached && now < cached.RefreshAt)
            {
                bool allAlive = true;
                for (int i = 0; i < cached.Renderers.Length; i++)
                    if (cached.Renderers[i] == null) { allAlive = false; break; }
                if (allAlive) return cached.Renderers;
            }
            _ballRenderers.Clear();
            ball.GetComponentsInChildren(true, _ballRenderers);
            if (hadCached && cached.Renderers.Length == _ballRenderers.Count)
            {
                bool same = true;
                for (int i = 0; i < cached.Renderers.Length; i++)
                    if (cached.Renderers[i] != _ballRenderers[i]) { same = false; break; }
                if (same)
                {
                    cached.RefreshAt = now + 1f;
                    _ballCache[ball] = cached;
                    return cached.Renderers;
                }
            }
            MeshRenderer[] arr = _ballRenderers.ToArray();
            _ballCache[ball] = new CachedBall { Renderers = arr, RefreshAt = now + 1f };
            return arr;
        }

        private void Unglow(Renderer r)
        {
            if (!_glowing.TryGetValue(r, out GlowState state)) return;
            _glowing.Remove(r);
            if (r == null) return;
            r.GetPropertyBlock(_block);
            if (!state.HadBlock &&
                !_block.HasColor(BaseColorId) && !_block.HasColor(ColorId) &&
                !_block.HasFloat(BurningEnableId) && !_block.HasInt(BurningEnableId) && !_block.HasFloat(AlphaId))
            {
                if (_block.HasColor(EmissiveColorId) && _block.HasTexture(EmissiveTexId)) r.SetPropertyBlock(null);
                return;
            }
            Material m = r.sharedMaterial;
            _block.SetColor(EmissiveColorId, m != null && m.HasProperty(EmissiveColorId) ? m.GetColor(EmissiveColorId) : Color.black);
            Texture tex = m != null && m.HasProperty(EmissiveTexId) ? m.GetTexture(EmissiveTexId) : null;
            _block.SetTexture(EmissiveTexId, tex != null ? tex : Texture2D.whiteTexture);
            r.SetPropertyBlock(_block);
        }

        /// <summary>A new map: let go of every ball and material of the old one.</summary>
        public void OnBiomeChanged()
        {
            Restore();
            if (Made.RemoveAll(Destroyed) > 0) MadeSet.RemoveWhere(Destroyed);
        }

        public void OnHoleChanged()
        {
            _ballCache.Clear();
            if (Made.RemoveAll(Destroyed) > 0) MadeSet.RemoveWhere(Destroyed);
        }

        public void Restore()
        {
            if (_glowing.Count > 0)
            {
                _done.Clear();
                _done.AddRange(_glowing.Keys);
                foreach (Renderer r in _done) Unglow(r);
            }
            _edits.Restore();
            // Let go of every renderer and material, so nothing from a map that's gone stays referenced (the
            // renderer list kept the last frame's balls while the glow was off). Also called at each map change.
            _glowing.Clear();
            _ballCache.Clear();
            _thisFrame.Clear();
            _done.Clear();
            _cantGlow.Clear();
            _ballRenderers.Clear();
            _balls = System.Array.Empty<GolfBall>();
            _nextScan = 0f;
        }
    }
}
