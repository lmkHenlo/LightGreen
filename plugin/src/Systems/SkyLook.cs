using System;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace LightGreen.Systems
{
    /// <summary>
    /// The sky and the ambient (fill) light for <see cref="EnvironmentController"/>: the sky material recoloured for the
    /// time of day and the weather, and the hole's own ambient shifted by how much the sky's brightness changed. Both
    /// are captured with the scene and put back exactly on <see cref="Restore"/>.
    /// </summary>
    internal sealed class SkyLook
    {
        /// <summary>Under a full overcast, how far the sky's colours go to grey.</summary>
        private const float OvercastSkyGrey = 0.7f;

        /// <summary>Under a full snow sky: its bright, pale blue colours (top, horizon, the glow round the sun), and how far
        /// the sky goes to them.</summary>
        private static readonly Color SnowSkyTop = new Color(0.62f, 0.76f, 0.97f);
        private static readonly Color SnowSkyHorizon = new Color(0.9f, 0.95f, 1f);
        private static readonly Color SnowSkyGlow = new Color(0.95f, 0.97f, 1f);
        private const float SnowSkyBlend = 0.9f;

        /// <summary>Under full cartoon-rain mist: the sky's misty blues and how far it goes to them.</summary>
        private static readonly Color MistSkyTop = new Color(0.55f, 0.72f, 0.86f);
        private static readonly Color MistSkyHorizon = new Color(0.7f, 0.82f, 0.9f);
        private static readonly Color MistSkyGlow = new Color(0.85f, 0.92f, 0.95f);
        private const float MistSkyBlend = 0.6f;

        /// <summary>
        /// The daytime sun as the game's own day skies ("Unlit_Skybox", "Unlit_Skybox Lava 1", etc.) draw it: used when
        /// LightGreen puts a daytime time of day on a hole whose stock skybox is a night sky (City Night, Snow Night,
        /// Lava Night, Lava Halloween), so the daytime sun doesn't inherit the stock moon's disc size, phase or scatter.
        /// </summary>
        private const float GameSunSize = 0.033f;
        private const float GameSunMoonCycle = 0f;
        private const float GameSunScatter = 0.2f;

        /// <summary>
        /// The moon as the game's own night sky ("Unlit_Skybox City Night") draws it, with its sun disc: the disc's size,
        /// its phase, the near-black glow round it and the light scatter. The time of day's own glow colour (bright, made
        /// for a sun below the horizon) round the moon, and its moon phase of 0.5, gave a large pale patch with a flat,
        /// dark ring in it.
        /// </summary>
        private const float MoonSize = 0.092f;
        private const float GameMoonCycle = 0.381f;
        private static readonly Color GameMoonGlow = new Color(0.028f, 0.046f, 0.052f, 1f);
        private const float GameMoonScatter = 0.329f;
        /// <summary>Degrees below the horizon over which the moon's disc grows in as the sun sets.</summary>
        private const float MoonRise = 6f;
        /// <summary>Degrees above the horizon over which the sun's disc grows in after rising (kept below Sunset's 2.5°).</summary>
        private const float SunRise = 1.5f;
        /// <summary>The sky's cloud cutoff under a full overcast (the game's skies use 0.81: less cloud). See the test notes.</summary>
        private const float OvercastCloudCutoff = 0.45f;
        /// <summary>City nights: the horizon's warm glow from the streets, and how far the horizon goes to it.</summary>
        private static readonly Color CityGlow = new Color(0.45f, 0.26f, 0.13f);
        private const float CityGlowBlend = 0.25f;

        private static readonly int SkyColorId = MaterialEdits.RegisterProperty("_SkyColor");
        private static readonly int HorizonColorId = MaterialEdits.RegisterProperty("_HorizonColor");
        private static readonly int SunGradientColorId = MaterialEdits.RegisterProperty("_SunGradientColor");
        private static readonly int CutoffId = MaterialEdits.RegisterProperty("_Cutoff");
        private static readonly int StarsExposureId = MaterialEdits.RegisterProperty("_StarsExposure");
        private static readonly int SunSizeId = MaterialEdits.RegisterProperty("_SunSize");
        private static readonly int MoonCycleId = MaterialEdits.RegisterProperty("_MoonCycle");
        private static readonly int LightFuzzinessId = MaterialEdits.RegisterProperty("_LightFuzziness");
        private static readonly int SunScatterIntensityId = MaterialEdits.RegisterProperty("_SunScatterIntensity");
        private static readonly int SunDirectionId = MaterialEdits.RegisterProperty("_SunDirection");

        private readonly LightGreen.Core.MaterialEdits _sky = new LightGreen.Core.MaterialEdits();
        private Material _material;
        private bool _hasSkyColor, _hasHorizonColor, _hasSunGlowColor, _hasCutoff, _hasStarsExposure;
        private bool _hasSunSize, _hasMoonCycle, _hasLightFuzziness, _hasSunScatter, _hasSunDirection;
        private Color _fogColor = Color.grey;
        private SphericalHarmonicsL2 _stockProbe;
        private bool _ambientChanged;
        private Vector4 _lastSkyKey;
        private bool _hasAmbientKey;
        private float _nextAmbientRefresh;
        private float _nextProbeCapture;
        private SkyState _lastSkyState;
        private bool _hasSkyState;
        private float _nextSkyRefresh;
        private float _skyBrightnessDelta, _horizonBrightnessDelta;
        private bool _moonUp;   // this frame, the sky's disc is the moon

        /// <summary>Every input to <see cref="ApplySky"/>, so steady frames skip rewriting the sky material.</summary>
        private struct SkyState : IEquatable<SkyState>
        {
            internal float SkyBlend;
            internal Color SkyColor;
            internal Color HorizonColor;
            internal Color SunGlowColor;
            internal float Night;
            internal float SunWeight;
            internal float Overcast;
            internal float Snowy;
            internal float Misty;
            internal float Darkness;
            internal float LightScale;
            internal Biome Biome;
            internal float CityNight;
            internal float Stars;
            internal bool SunMoved;
            internal bool HasSun;
            internal float SunElevation;
            internal Vector3 SunDirection;
            internal Vector3 PresetSunDirection;
            internal Vector3 MoonDirection;

            public bool Equals(SkyState o) =>
                SkyBlend == o.SkyBlend && SkyColor == o.SkyColor && HorizonColor == o.HorizonColor &&
                SunGlowColor == o.SunGlowColor && Night == o.Night && SunWeight == o.SunWeight &&
                Overcast == o.Overcast && Snowy == o.Snowy && Misty == o.Misty &&
                Darkness == o.Darkness && LightScale == o.LightScale && Biome == o.Biome &&
                CityNight == o.CityNight && Stars == o.Stars && SunMoved == o.SunMoved &&
                HasSun == o.HasSun && SunElevation == o.SunElevation &&
                SunDirection == o.SunDirection && PresetSunDirection == o.PresetSunDirection && MoonDirection == o.MoonDirection;
        }

        /// <summary>The sky's horizon colour as shown this frame (the hole's fog colour when there's no sky).</summary>
        internal Color HorizonColor { get; private set; } = Color.grey;

        /// <summary>A new scene: its sky material (or none), and its fog colour and ambient light as the game set them.</summary>
        internal void Capture(Material sky, Color fogColor)
        {
            _material = sky;
            _fogColor = fogColor;
            _stockProbe = RenderSettings.ambientProbe;
            _nextProbeCapture = Time.unscaledTime + 2f;
            _hasSkyState = false;
            _hasAmbientKey = false;
            if (sky != null)
            {
                _hasSkyColor = sky.HasProperty(SkyColorId);
                _hasHorizonColor = sky.HasProperty(HorizonColorId);
                _hasSunGlowColor = sky.HasProperty(SunGradientColorId);
                _hasCutoff = sky.HasProperty(CutoffId);
                _hasStarsExposure = sky.HasProperty(StarsExposureId);
                _hasSunSize = sky.HasProperty(SunSizeId);
                _hasMoonCycle = sky.HasProperty(MoonCycleId);
                _hasLightFuzziness = sky.HasProperty(LightFuzzinessId);
                _hasSunScatter = sky.HasProperty(SunScatterIntensityId);
                _hasSunDirection = sky.HasProperty(SunDirectionId);
                HorizonColor = _hasHorizonColor ? sky.GetColor(HorizonColorId) : fogColor;
            }
            else
            {
                _hasSkyColor = _hasHorizonColor = _hasSunGlowColor = _hasCutoff = _hasStarsExposure = false;
                _hasSunSize = _hasMoonCycle = _hasLightFuzziness = _hasSunScatter = _hasSunDirection = false;
                HorizonColor = fogColor;
            }
        }

        /// <summary>This frame's sky and ambient light, from the time of day, the weather and the brightness.</summary>
        internal void Apply(EnvironmentController env)
        {
            ApplySky(env);
            ApplyAmbient(env);
        }

        private void ApplySky(EnvironmentController env)
        {
            Material sky = _material;
            if (sky == null)
            {
                _skyBrightnessDelta = _horizonBrightnessDelta = 0f;
                HorizonColor = new Color(_fogColor.r * env.LightScale, _fogColor.g * env.LightScale, _fogColor.b * env.LightScale, _fogColor.a);
                return;
            }

            float darkness = Mathf.Clamp01(env.Darkness);
            var state = new SkyState
            {
                SkyBlend = env.Current.skyBlend,
                SkyColor = env.Current.skyColor,
                HorizonColor = env.Current.horizonColor,
                SunGlowColor = env.Current.sunGlowColor,
                Night = env.Current.night,
                SunWeight = env.Current.sunWeight,
                Overcast = env.Overcast,
                Snowy = env.Snowy,
                Misty = env.Misty,
                Darkness = darkness,
                LightScale = env.LightScale,
                Biome = GameEvents.CurrentBiome,
                CityNight = Settings.CityNight.Value,
                Stars = Settings.Stars.Value,
                SunMoved = env.SunMoved,
                HasSun = env.Sun != null,
                SunElevation = env.SunElevation,
                SunDirection = env.SunDirection,
                PresetSunDirection = env.PresetSunDirection,
                MoonDirection = env.MoonDirection,
            };
            if (_hasSkyState && state.Equals(_lastSkyState) && Time.unscaledTime < _nextSkyRefresh) return;
            _lastSkyState = state;
            _hasSkyState = true;
            _nextSkyRefresh = Time.unscaledTime + 2f;

            float blend = Mathf.Clamp01(state.SkyBlend);
            float overcast = Mathf.Clamp01(state.Overcast);
            float snowy = Mathf.Clamp01(state.Snowy);
            float misty = Mathf.Clamp01(state.Misty);
            float grey = overcast > 0f ? OvercastSkyGrey * overcast * (1f - Mathf.Clamp01(snowy + misty)) : 0f;
            float snow = overcast > 0f ? SnowSkyBlend * overcast * snowy : 0f;
            float mist = overcast > 0f ? MistSkyBlend * overcast * misty : 0f;
            float weatherDim = Mathf.Lerp(1f, 0.25f, darkness);
            float cityGlow = state.Biome == Biome.City ? CityGlowBlend * darkness * Mathf.Clamp01(state.CityNight) : 0f;
            if (cityGlow <= 0.001f) cityGlow = 0f;

            float night = Mathf.Clamp01(state.Night);
            float sunWeight = Mathf.Clamp01(state.SunWeight);
            _moonUp = state.SunMoved && state.HasSun && sunWeight > 0f && state.SunElevation < 0f;
            float moon = _moonUp ? Mathf.SmoothStep(0f, 1f, -state.SunElevation / MoonRise) * sunWeight : 0f;
            float daySun = !_moonUp && state.SunMoved && state.HasSun ? sunWeight : 0f;

            bool unscaled = EnvironmentController.Unscaled(state.LightScale);

            // Compute sky, horizon, and sun-glow colors locally (0 intermediate native writes/readbacks, 0 Origins churn).
            if (_hasSkyColor)
            {
                Color stockSky = _sky.StockColor(sky, SkyColorId);
                Color preScale = TextureArt.ApplySkyColorModifiers(
                    stockSky, state.SkyColor, blend, grey,
                    SnowSkyTop * weatherDim, snow,
                    MistSkyTop * weatherDim, mist,
                    default, 0f);
                _skyBrightnessDelta = Luminance(preScale) - Luminance(stockSky);
                _sky.SetColor(sky, SkyColorId, unscaled ? preScale : TextureArt.ScaleRgb(preScale, state.LightScale), trackOrigin: false);
            }
            else
            {
                _skyBrightnessDelta = 0f;
            }

            if (_hasHorizonColor)
            {
                Color stockHorizon = _sky.StockColor(sky, HorizonColorId);
                Color preScale = TextureArt.ApplySkyColorModifiers(
                    stockHorizon, state.HorizonColor, blend, grey,
                    SnowSkyHorizon * weatherDim, snow,
                    MistSkyHorizon * weatherDim, mist,
                    CityGlow, cityGlow);
                _horizonBrightnessDelta = Luminance(preScale) - Luminance(stockHorizon);
                Color finalHorizon = unscaled ? preScale : TextureArt.ScaleRgb(preScale, state.LightScale);
                _sky.SetColor(sky, HorizonColorId, finalHorizon, trackOrigin: false);
                HorizonColor = finalHorizon;
            }
            else
            {
                _horizonBrightnessDelta = 0f;
                HorizonColor = _fogColor;
            }

            if (_hasSunGlowColor)
            {
                Color stockGlow = _sky.StockColor(sky, SunGradientColorId);
                Color preScale = TextureArt.ApplySkyColorModifiers(
                    stockGlow, state.SunGlowColor, blend, grey,
                    SnowSkyGlow * weatherDim, snow,
                    MistSkyGlow * weatherDim, mist,
                    GameMoonGlow, moon);
                // Preserve exact Color.Lerp alpha behavior for GameMoonGlow when moon > 0 (GameMoonGlow.a == 1f).
                if (moon > 0f) preScale.a = Mathf.Lerp(stockGlow.a, GameMoonGlow.a, moon);
                _sky.SetColor(sky, SunGradientColorId, unscaled ? preScale : TextureArt.ScaleRgb(preScale, state.LightScale), trackOrigin: false);
            }

            // Weather: thicker cloud in the sky's own clouds; rain and snow most, cartoon rain's mist half as much.
            float cover = overcast * (1f - 0.5f * misty);
            if (_hasCutoff)
            {
                float stockCutoff = _sky.StockFloat(sky, CutoffId);
                _sky.SetFloat(sky, CutoffId, Mathf.Lerp(stockCutoff, Mathf.Min(stockCutoff, OvercastCloudCutoff), cover), trackOrigin: false);
            }

            float starsOut = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.4f, 1f, night));
            float clear = 1f - 0.9f * overcast;
            if (_hasStarsExposure)
            {
                float stock = _sky.StockFloat(sky, StarsExposureId);
                float starBase = Mathf.Lerp(stock, starsOut, sunWeight);
                float stars = starBase * Mathf.Max(0f, state.Stars) * clear;
                _sky.SetFloat(sky, StarsExposureId, stock > 0f || starsOut > 0f ? stars : stock, trackOrigin: false);
            }

            if (_hasSunSize)
            {
                float stockSize = _sky.StockFloat(sky, SunSizeId);
                float size;
                if (_moonUp)
                {
                    size = MoonSize * moon;
                }
                else
                {
                    float sunDisc = Mathf.Lerp(stockSize, GameSunSize, daySun);
                    size = state.SunMoved && sunWeight > 0f && state.SunElevation < SunRise
                        ? sunDisc * Mathf.SmoothStep(0f, 1f, Mathf.Max(0f, state.SunElevation) / SunRise)
                        : sunDisc;
                }
                _sky.SetFloat(sky, SunSizeId, size, trackOrigin: false);
            }
            if (_moonUp)
            {
                if (_hasMoonCycle) _sky.SetFloat(sky, MoonCycleId, Mathf.Lerp(_sky.StockFloat(sky, MoonCycleId), GameMoonCycle, moon), trackOrigin: false);
                if (_hasLightFuzziness) _sky.SetFloat(sky, LightFuzzinessId, Mathf.Lerp(_sky.StockFloat(sky, LightFuzzinessId), GameMoonScatter, moon), trackOrigin: false);
            }
            else
            {
                if (_hasMoonCycle) _sky.SetFloat(sky, MoonCycleId, Mathf.Lerp(_sky.StockFloat(sky, MoonCycleId), GameSunMoonCycle, daySun), trackOrigin: false);
                if (_hasLightFuzziness) _sky.SetFloat(sky, LightFuzzinessId, Mathf.Lerp(_sky.StockFloat(sky, LightFuzzinessId), GameSunScatter, daySun), trackOrigin: false);
            }

            if (_hasSunScatter)
                _sky.SetFloat(sky, SunScatterIntensityId,
                    _sky.StockFloat(sky, SunScatterIntensityId) * Mathf.Lerp(Mathf.Lerp(1f, 0.2f, night), 1f, moon) * clear, trackOrigin: false);

            if (_hasSunDirection && state.HasSun)
            {
                Vector4 stock = _sky.StockVector(sky, SunDirectionId);
                if (sunWeight > 0f && state.SunMoved)
                {
                    Vector3 target = _moonUp ? state.MoonDirection : state.PresetSunDirection;
                    Vector3 toSun;
                    if (!_moonUp && sunWeight < 1f)
                    {
                        Vector3 stockDir = new Vector3(stock.x, stock.y, stock.z);
                        toSun = stockDir.sqrMagnitude > 1e-6f
                            ? Vector3.Slerp(stockDir.normalized, target, sunWeight)
                            : target;
                    }
                    else
                    {
                        toSun = target;
                    }
                    _sky.SetVector(sky, SunDirectionId, new Vector4(toSun.x, toSun.y, toSun.z, stock.w));
                }
                else
                {
                    _sky.SetVector(sky, SunDirectionId, stock);
                }
            }
        }

        /// <summary>How much of a sky colour change reaches the ambient (fill) light.</summary>
        private const float AmbientFromSky = 0.5f;

        /// <summary>
        /// Shifts the hole's own ambient light by the change in the sky's brightness, instead of recomputing it
        /// from the sky: the game's ambient isn't what Unity would compute from its sky (recomputing it washed
        /// every toon surface pale), so with the sky at stock the ambient stays exactly stock.
        /// <para>Only the brightness moves, as grey: the fill light keeps the hole's own hue, and the preset's
        /// ambient tint colours it. Shifting by the colour change made snow under a warm horizon turn
        /// yellow-green wherever it faced sideways or down (warm horizon minus the hole's blue one = less blue).</para>
        /// </summary>
        private void ApplyAmbient(EnvironmentController env)
        {
            // Until LightGreen changes it, periodically refresh the engine's own probe (it can finish updating after load).
            if (!_ambientChanged && Time.unscaledTime >= _nextProbeCapture)
            {
                _stockProbe = RenderSettings.ambientProbe;
                _nextProbeCapture = Time.unscaledTime + 2f;
            }

            // A darker sky lowers the fill light only a little; the preset's intensity and tint do the rest.
            float skyDelta = Mathf.Max(_skyBrightnessDelta, -0.2f);
            float horizonDelta = Mathf.Max(_horizonBrightnessDelta, -0.2f);
            // The preset's intensity, and Brightness.Day and Night.
            float scale = Mathf.Max(0f, env.Current.ambientIntensity) * env.LightScale;
            Color tint = env.Current.ambientTint;

            var key = new Vector4(skyDelta, horizonDelta, scale, tint.r + tint.g * 3.1f + tint.b * 7.3f);
            bool unchanged = _hasAmbientKey && (key - _lastSkyKey).sqrMagnitude < 1e-8f;
            if (unchanged && (!_ambientChanged || Time.unscaledTime < _nextAmbientRefresh)) return;
            _lastSkyKey = key;
            _hasAmbientKey = true;
            _nextAmbientRefresh = Time.unscaledTime + 2f; // re-assert now and then in case the engine resets it

            bool stock = Mathf.Abs(skyDelta) < 1e-4f && Mathf.Abs(horizonDelta) < 1e-4f &&
                         Mathf.Approximately(scale, 1f) && tint.r > 0.999f && tint.g > 0.999f && tint.b > 0.999f;
            if (stock)
            {
                if (_ambientChanged) RenderSettings.ambientProbe = _stockProbe;
                _ambientChanged = false;
                return;
            }
            if (!_ambientChanged) _stockProbe = RenderSettings.ambientProbe;

            var shift = new SphericalHarmonicsL2();
            shift.Clear();
            shift.AddAmbientLight(Grey(horizonDelta * AmbientFromSky));
            shift.AddDirectionalLight(Vector3.up, Grey((skyDelta - horizonDelta) * AmbientFromSky), 1f);
            // Per colour channel, so a tint (blue at night) colours the fill light.
            SphericalHarmonicsL2 probe = _stockProbe + shift;
            float r = scale * Mathf.Max(0f, tint.r);
            float g = scale * Mathf.Max(0f, tint.g);
            float b = scale * Mathf.Max(0f, tint.b);
            for (int c = 0; c < 9; c++)
            {
                probe[0, c] *= r;
                probe[1, c] *= g;
                probe[2, c] *= b;
            }
            RenderSettings.ambientProbe = probe;
            _ambientChanged = true;
        }

        /// <summary>Perceived brightness (Rec. 709 weights).</summary>
        private static float Luminance(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        private static Color Grey(float v) => new Color(v, v, v, 0f);

        /// <summary>The sky material and (when <paramref name="sameScene"/>) the ambient light back as the game had them.</summary>
        internal void Restore(bool sameScene)
        {
            _sky.Restore();
            if (sameScene && _ambientChanged) RenderSettings.ambientProbe = _stockProbe;
            _ambientChanged = false;
            _lastSkyKey = Vector4.zero;
            _hasAmbientKey = false;
            _hasSkyState = false;
            _material = null;
        }
    }
}
