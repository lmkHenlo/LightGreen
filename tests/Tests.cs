using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;

namespace LightGreen.Tests
{
    /// <summary>
    /// Offline checks for the parts of LightGreen that run without the game: the .cube reader, the filter maths, the
    /// presets and filters files and the 48 built-in filters, the preset and biome lookup, custom skyline mesh/fog/image
    /// header validation and off-thread decode checks, planar water reflection maths and slice partitioning, airborne
    /// ball trail colour/duration/maxParticles/rescaling and eligibility rules, GPU and queue policy rules, rain splash
    /// batching, checkpoint screen readability, hidden-metadata filtering and folder guides, LightGreen's file handling
    /// (size limits, bounded streams, writes that replace a file whole), the HUD maths, the weather art and pixels,
    /// LightGreen's random numbers, fault isolation, and the material copy lookup. Compiled with those source files and
    /// run by <c>build.ps1 -Test</c>; what needs the game (rendering, the HUD, lights) is checked by hand (with phases
    /// 1–3 through 0.4.0 archived in docs/testing.md).
    /// </summary>
    public static class Tests
    {
        private static int _passed, _failed;

        /// <returns>The number of failed checks.</returns>
        public static int Run()
        {
            _passed = _failed = 0;
            CubeFiles();
            Clamping();
            Curves();
            FilterMaths();
            JsonFiles();
            BuiltInFilters();
            Hud();
            WeatherArt();
            RandomNumbers();
            MaterialOrigins();
            CubeLines();
            JsonLimits();
            Files();
            Pixels();
            PresetIndex();
            Skylines();
            FaultIsolation();
            CartLensPatch();
            SkyRowFlip();
            RainSplashBatch();
            ScanBackoffAndHudFastPath();
            ReviewFixHardening();
            CartLensDirtySkip();
            LiveQueuePolicy();
            HudApplyFastPath();
            EmissiveAndBoundedOrigins();
            SkyColorModifierParity();
            IoAndChoicesCaching();
            CpuSweepReviewFixes();
            GpuAoAndDepthPolicy();
            SkylineEarlyZAndCachePolicy();
            LightingShadowAndVrPolicy();
            FootprintBatchPolicy();
            TireAndDecalGpuPolicy();
            WeatherHudAndFlareGpuPolicy();
            GpuSweepReviewFixes();
            CheckpointScreenReadability();
            HiddenMetadataFileFilter();
            FolderGuideFiles();
            PlanarWaterReflectionMath();
            BallTrailColorLogic();
            Console.WriteLine($"Tests: {_passed} passed, {_failed} failed.");
            return _failed;
        }

        private static void Check(bool ok, string what)
        {
            if (ok) _passed++;
            else
            {
                _failed++;
                Console.WriteLine("FAILED: " + what);
            }
        }

        private static void Refused(string what, string text, params string[] messageHas)
        {
            try
            {
                CubeLut.Parse(text);
                Check(false, what + ": accepted");
            }
            catch (InvalidDataException e)
            {
                Check(messageHas.All(e.Message.Contains), $"{what}: message \"{e.Message}\"");
            }
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-5f;

        private static void CubeFiles()
        {
            CubeLut identity = CubeLut.Parse("LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n");
            Rgb c = identity.Sample(new Rgb(0.25f, 0.5f, 0.75f));
            Check(Near(c.R, 0.25f) && Near(c.G, 0.5f) && Near(c.B, 0.75f), "3D identity cube samples through " + c);

            CubeLut oneD = CubeLut.Parse("TITLE \"x\"\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
            Check(Near(oneD.Sample(new Rgb(0.3f, 0.3f, 0.3f)).R, 0.3f) && oneD.Title == "x", "1D cube and its title");

            CubeLut vendor = CubeLut.Parse("LUT_IN_VIDEO_RANGE\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
            Check(vendor.Size == 2, "a keyword LightGreen doesn't know is skipped");

            CubeLut outside = CubeLut.Parse("LUT_1D_SIZE 2\n-0.5 0 0\n1.5 1 1\n");
            Check(Near(outside.Sample(new Rgb(0f, 0f, 0f)).R, -0.5f), "values outside 0-1 load (the filter clamps them)");

            Refused("too few entries", "LUT_3D_SIZE 2\n0 0 0\n", "1 entries", "needs 8");
            Refused("no size line", "TITLE \"x\"\n", "no LUT_3D_SIZE");
            Refused("NaN entry", "LUT_1D_SIZE 2\nNaN 0 0\n1 1 1\n", "line 2", "usable number");
            Refused("lower-case nan entry", "LUT_1D_SIZE 2\n0 0 0\nnan 1 1\n", "line 3");
            Refused("Infinity entry", "LUT_1D_SIZE 2\nInfinity 0 0\n1 1 1\n", "line 2");
            Refused("number too big for a float", "LUT_1D_SIZE 2\n1e999 0 0\n1 1 1\n", "line 2");
            Refused("NaN in DOMAIN_MAX", "DOMAIN_MAX NaN 1 1\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n", "line 1");
            Refused("DOMAIN_MAX <= DOMAIN_MIN", "DOMAIN_MIN 0.5 0 0\nDOMAIN_MAX 0.5 1 1\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n", "DOMAIN");
            Refused("size too small", "LUT_1D_SIZE 1\n0 0 0\n", "line 1");
            Refused("3D size too big", "LUT_3D_SIZE 200\n0 0 0\n", "line 1");
            Refused("duplicate size line", "LUT_1D_SIZE 2\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n", "line 2");

            CubeLut domain = CubeLut.Parse("DOMAIN_MIN 0.25 0 0\nDOMAIN_MAX 0.75 1 1\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
            Check(Near(domain.Sample(new Rgb(0.25f, 0f, 0f)).R, 0f) &&
                  Near(domain.Sample(new Rgb(0.5f, 0.5f, 0.5f)).R, 0.5f) &&
                  Near(domain.Sample(new Rgb(0.75f, 1f, 1f)).R, 1f), "custom DOMAIN_MIN/DOMAIN_MAX remaps input range");

            CubeLut range = CubeLut.Parse("LUT_1D_INPUT_RANGE 0.2 0.8\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
            Check(Near(range.Sample(new Rgb(0.5f, 0.5f, 0.5f)).G, 0.5f), "LUT_1D_INPUT_RANGE remaps input range");
        }

        private static void Clamping()
        {
            Check(Rgb.Clamp01(float.NaN) == 0f, "Clamp01(NaN) is 0");
            Check(Rgb.Clamp01(float.PositiveInfinity) == 1f && Rgb.Clamp01(float.NegativeInfinity) == 0f, "Clamp01 of infinities");
            Check(Rgb.Clamp01(0.5f) == 0.5f && Rgb.Clamp01(-0.1f) == 0f && Rgb.Clamp01(1.1f) == 1f, "Clamp01 of ordinary values");
            Rgb clamped = new Rgb(float.NaN, 2f, -1f).Clamped;
            Check(clamped.R == 0f && clamped.G == 1f && clamped.B == 0f, "Rgb.Clamped with a NaN channel");
        }

        private static void Curves()
        {
            Curve curve = Curve.FromPairs(new[] { 0f, 0f, 0.5f, 0.6f, 1f, 1f });
            Check(Near(curve.Evaluate(0.5f), 0.6f), "curve goes through its points");
            float previous = -1f;
            bool rising = true;
            for (int i = 0; i <= 100; i++)
            {
                float v = curve.Evaluate(i / 100f);
                if (v < previous - 1e-6f) rising = false;
                previous = v;
            }
            Check(rising, "curve through rising points never falls");
            Check(Curve.FromPairs(new[] { 0.5f, 0.5f, 0.5f, 0.7f }) == null, "points at the same x give no curve");
            Check(Curve.FromPairs(new[] { 0f, float.NaN, 1f, 1f }) == null, "curve with NaN y gives no curve");
            Check(Curve.FromPairs(new[] { 0f, 0f, 1f, float.PositiveInfinity }) == null, "curve with Infinity y gives no curve");
        }

        private static void FilterMaths()
        {
            const int n = 32;
            var strip = new Rgb[n * n * n];
            LutBuilder.Fill(new FilterSpec(), n, strip);
            float worst = 0f;
            for (int b = 0; b < n; b++)
                for (int g = 0; g < n; g++)
                    for (int r = 0; r < n; r++)
                    {
                        Rgb p = strip[g * n * n + b * n + r];
                        worst = Math.Max(worst, Math.Abs(p.R - r / (n - 1f)) + Math.Abs(p.G - g / (n - 1f)) + Math.Abs(p.B - b / (n - 1f)));
                    }
            Check(worst < 1e-5f, "a neutral filter gives the identity table (worst error " + worst + ")");

            // Behavioral probes: verify each major filter stage actually transforms colours rather than returning identity/black.
            Rgb neg = LutBuilder.Apply(FilterStore.ToSpec(DefaultFilters.Create().filters.First(f => f.name == "Negative"), null), new Rgb(0.2f, 0.7f, 1f));
            Check(Near(neg.R, 0.8f) && Near(neg.G, 0.3f) && Near(neg.B, 0f), "Negative filter inverts channels");

            Rgb mono = LutBuilder.Apply(FilterStore.ToSpec(DefaultFilters.Create().filters.First(f => f.name == "Mono"), null), new Rgb(0.9f, 0.2f, 0.1f));
            Check(Near(mono.R, mono.G) && Near(mono.G, mono.B) && mono.R > 0.2f && mono.R < 0.7f, "Mono filter equalizes RGB channels");

            Rgb post = LutBuilder.Apply(new FilterSpec { Posterize = 4 }, new Rgb(0.37f, 0.62f, 0.88f));
            Check(Near(post.R, 1f / 3f) && Near(post.G, 2f / 3f) && Near(post.B, 1f), "Posterize quantizes into discrete steps");

            Rgb warm = LutBuilder.Apply(new FilterSpec { Warmth = 0.5f }, new Rgb(0.5f, 0.5f, 0.5f));
            Check(warm.R > warm.B + 0.05f, "Warmth boosts red over blue");

            Rgb grad = LutBuilder.Apply(new FilterSpec { Gradient = new[] { new Rgb(0f, 0f, 1f), new Rgb(1f, 0f, 0f) }, GradientStrength = 1f }, new Rgb(0.5f, 0.5f, 0.5f));
            Check(Near(grad.R, 0.5f) && Near(grad.G, 0f) && Near(grad.B, 0.5f), "Gradient map interpolates across luminance");

            CubeLut swapRB = CubeLut.Parse("LUT_3D_SIZE 2\n0 0 0\n0 0 1\n0 1 0\n0 1 1\n1 0 0\n1 0 1\n1 1 0\n1 1 1\n");
            Rgb swapped = LutBuilder.Apply(new FilterSpec { Cube = swapRB }, new Rgb(0.8f, 0.3f, 0.1f));
            Check(Near(swapped.R, 0.1f) && Near(swapped.G, 0.3f) && Near(swapped.B, 0.8f), "3D cube stage swaps red and blue");
        }

        private static void JsonFiles()
        {
            string presets = Json.Serialize(DefaultPresets.Create());
            PresetFile p = Json.Deserialize<PresetFile>(presets);
            Check(p.version == DefaultPresets.Version && p.biomes.Length == 8 && p.times.Length == 8, "default presets read back");
            Check(Json.Serialize(p) == presets, "default presets write out the same");

            string filters = Json.Serialize(DefaultFilters.Create());
            FilterFile f = Json.Deserialize<FilterFile>(filters);
            Check(f.filters.Length == DefaultFilters.Create().filters.Length && Json.Serialize(f) == filters, "default filters round trip");

            PresetFile lenient = Json.Deserialize<PresetFile>("// a comment\n{ \"Version\": 3, \"biomes\": [ {\"biome\":\"Coast\", \"unknown\": 1,}, ], }");
            Check(lenient.version == 3 && lenient.biomes[0].biome == "Coast", "comments, trailing commas, unknown keys and any key case");
            try
            {
                Json.Deserialize<PresetFile>("{\"version\": 1,5}");
                Check(false, "a comma decimal is refused");
            }
            catch (InvalidDataException e)
            {
                Check(e.Message.Contains("line 1, column 15"), "a comma decimal is refused with its place: " + e.Message);
            }

            FilterFile nullArray = Json.Deserialize<FilterFile>("{\"version\": 1, \"filters\": null}");
            Check(nullArray.version == 1 && nullArray.filters == null, "explicit null array field reads as null");

            try
            {
                Json.Deserialize<PresetFile>("{\"version\": 1, \"biomes\": [{\"biome\": \"Coast\", \"fogStart\": 1e40}]}");
                Check(false, "a float overflow in JSON is refused");
            }
            catch (InvalidDataException e)
            {
                Check(e.Message.Contains("out of range"), "a float overflow in JSON is refused: " + e.Message);
            }

            try
            {
                Json.Deserialize<PresetFile>("{\"version\": 1, \"biomes\": [{\"biome\": \"Coast\", \"shadeTint\": [1e40, 0, 0]}]}");
                Check(false, "a colour channel overflow in JSON is refused");
            }
            catch (InvalidDataException e)
            {
                Check(e.Message.Contains("out of range"), "a colour channel overflow in JSON is refused: " + e.Message);
            }

            try
            {
                Json.Parse("[1e309]");
                Check(false, "a double overflow in JSON is refused");
            }
            catch (InvalidDataException e)
            {
                Check(e.Message.Contains("usable number"), "a double overflow in JSON is refused: " + e.Message);
            }

            // Block comments, escapes, legacy color object, 4-channel alpha color, null reference elements, and enum bounds.
            object blockTree = Json.Parse("/* header */ { \"text\": \"a\\nb\\\"c\\\\d\\u0041\", \"present\": true }");
            Check(Json.HasKey(blockTree, "text") && !Json.HasKey(blockTree, "missing"), "Json.HasKey matches keys and rejects absent ones");
            var escaped = (List<KeyValuePair<string, object>>)blockTree;
            Check((string)escaped[0].Value == "a\nb\"c\\dA", "JSON string escapes and \\uXXXX decode properly");

            PresetFile legacyColor = Json.Deserialize<PresetFile>("{\"version\": 1, \"biomes\": [{\"biome\": \"Coast\", \"shadeTint\": {\"r\": 0.25, \"g\": 0.5, \"b\": 0.75, \"a\": 0.4}}]}");
            Color sc = legacyColor.biomes[0].shadeTint;
            Check(Near(sc.r, 0.25f) && Near(sc.g, 0.5f) && Near(sc.b, 0.75f) && Near(sc.a, 0.4f), "legacy {r,g,b,a} colour object reads back");

            PresetFile rgbaColor = Json.Deserialize<PresetFile>("{\"version\": 1, \"biomes\": [{\"biome\": \"Coast\", \"shadeTint\": [0.1, 0.2, 0.3, 0.4]}]}");
            Check(Near(rgbaColor.biomes[0].shadeTint.a, 0.4f), "4-channel [r,g,b,a] colour preserves alpha");

            FilterFile nullElement = Json.Deserialize<FilterFile>("{\"version\": 4, \"filters\": [null]}");
            Check(nullElement.filters != null && nullElement.filters.Length == 1 && nullElement.filters[0] == null, "null object inside class array reads as null");
            Check(Json.Deserialize<PresetFile>("null") == null, "top-level null class JSON deserializes to null");

            Check((TimeOfDay)Json.Deserialize<TimeOfDay>("\"Night\"") == TimeOfDay.Night &&
                  (TimeOfDay)Json.Deserialize<TimeOfDay>("7") == TimeOfDay.Night, "enum parses by name and valid integer");
            try
            {
                Json.Deserialize<TimeOfDay>("999");
                Check(false, "undefined numeric enum value is refused");
            }
            catch (InvalidDataException)
            {
                Check(true, "undefined numeric enum value is refused");
            }
            try
            {
                Json.Deserialize<TimeOfDay>("1e30");
                Check(false, "overflowing numeric enum value is refused");
            }
            catch (InvalidDataException)
            {
                Check(true, "overflowing numeric enum value is refused");
            }
            try
            {
                Json.Parse("/* unclosed comment");
                Check(false, "unclosed block comment is refused");
            }
            catch (InvalidDataException)
            {
                Check(true, "unclosed block comment is refused");
            }
            // AUD-31: duplicate object keys use last-key-wins, \u rejects whitespace, tiny floats don't zero out.
            var dupPreset = Json.Deserialize<PhotoFilterPreset>("{\"name\":\"First\",\"name\":\"Second\",\"contrast\":0.2,\"contrast\":0.7}");
            Check(dupPreset.name == "Second" && Near(dupPreset.contrast, 0.7f), "Json duplicate keys use last-key-wins");
            try
            {
                Json.Parse("{\"name\":\"\\u 041\"}");
                Check(false, "Json rejects whitespace inside \\uXXXX escape");
            }
            catch (InvalidDataException)
            {
                Check(true, "Json rejects whitespace inside \\uXXXX escape");
            }
            var tiny = new PhotoFilterPreset { name = "Tiny", contrast = 1e-7f };
            var tinyBack = Json.Deserialize<PhotoFilterPreset>(Json.Serialize(tiny));
            Check(tinyBack.contrast > 0f && Math.Abs(tinyBack.contrast - 1e-7f) < 1e-9f, "Json preserves tiny non-zero floats");
        }

        private static void BuiltInFilters()
        {
            FilterFile file = DefaultFilters.Create();
            PhotoFilterPreset[] filters = file.filters;
            Check(file.version == 5, "DefaultFilters.Version bumped to 5 for automatic LightGreen.filters.json upgrade");
            Check(filters.Length == 48, "48 built-in filters (27 legacy + 21 new)");
            Check(filters.Select(f => f.name.ToLowerInvariant()).Distinct().Count() == filters.Length,
                "built-in filter names are all different");

            // Review Focus #2: every pre-existing v4 filter name remains present verbatim.
            string[] legacyNames =
            {
                "Mono", "Mono Red", "Noir", "Sepia", "Cyanotype",
                "Faded Film", "Instant Film", "Bleach Bypass", "Two-Strip",
                "Vivid", "Warm", "Cool", "Teal & Orange", "Cross Process", "Day for Night",
                "Duotone", "Poster", "GameBoy", "Solarize", "Negative", "Thermal", "Night Vision",
                "Toy Camera", "Dreamy",
                "Protanopia", "Deuteranopia", "Tritanopia",
            };
            var nameSet = new HashSet<string>(filters.Select(f => f.name), StringComparer.Ordinal);
            Check(legacyNames.All(n => nameSet.Contains(n)), "all 27 legacy built-in filter names preserved verbatim");

            // Review Focus #3: config-editor dropdown safety (sanitized, comma-free, never None, no external .cube).
            Check(filters.All(f =>
                !string.IsNullOrWhiteSpace(f.name) &&
                FilterStore.SanitizeName(f.name) == f.name &&
                !f.name.Contains(",") &&
                !string.Equals(f.name, FilterStore.NoFilter, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(f.lut)),
                "built-in filter names are sanitized, comma-free, non-None, and carry no external .cube references");

            // Review Focus #4: valid [0,1] finite pixels, material color transform, and pairwise distinctness.
            const int n = 16;
            const int probeN = 6;
            var probeStrips = new List<Rgb[]>(filters.Length);
            var identityStrip = new Rgb[probeN * probeN * probeN];
            LutBuilder.Fill(new FilterSpec(), probeN, identityStrip);
            foreach (PhotoFilterPreset preset in filters)
            {
                var strip = new Rgb[n * n * n];
                FilterSpec spec = FilterStore.ToSpec(preset, null);
                LutBuilder.Fill(spec, n, strip);
                Check(strip.All(x => x.R >= 0f && x.R <= 1f && x.G >= 0f && x.G <= 1f && x.B >= 0f && x.B <= 1f),
                    $"filter {preset.name} stays within 0-1");

                var probe = new Rgb[probeN * probeN * probeN];
                LutBuilder.Fill(spec, probeN, probe);
                float delta = MeanRgbDelta(probe, identityStrip);
                Check(delta > 0.02f, $"filter {preset.name} materially transforms sRGB (delta={delta:0.###})");
                probeStrips.Add(probe);
            }

            float minPairDiff = float.MaxValue;
            for (int i = 0; i < probeStrips.Count; i++)
            for (int j = i + 1; j < probeStrips.Count; j++)
            {
                float d = MeanRgbDelta(probeStrips[i], probeStrips[j]);
                if (d < minPairDiff) minPairDiff = d;
            }
            Check(minPairDiff > 0.01f, $"all 48 built-in filters are distinct (minPairDiff={minPairDiff:0.###})");

            // Review Focus #5: signature behavioral probes for new looks.
            Rgb EvalFilter(string filterName, Rgb input) =>
                LutBuilder.Apply(FilterStore.ToSpec(filters.First(f => f.name == filterName), null), input);

            Rgb sm = EvalFilter("Silver Matte", new Rgb(0.8f, 0.3f, 0.2f));
            Check(Near(sm.R, sm.G) && Near(sm.G, sm.B) && sm.R > 0.35f,
                "Silver Matte produces neutral monochrome with lifted midtones");

            Rgb sel = EvalFilter("Selenium", Rgb.Grey(0.5f));
            Check(sel.B > sel.R + 0.03f && Math.Abs(sel.R - sel.G) < 0.02f,
                "Selenium produces cool blue-silver monochrome midtones");

            Rgb ghSoft = EvalFilter("Golden Hour Soft", Rgb.Grey(0.5f));
            Rgb ghDeep = EvalFilter("Golden Hour Deep", Rgb.Grey(0.5f));
            Check(ghSoft.R > ghSoft.B + 0.1f && ghDeep.R > ghDeep.B + 0.1f && ghDeep.Luminance < ghSoft.Luminance,
                "Golden Hour Soft/Deep warm midtones with Deep richer/darker than Soft");

            Rgb aqua = EvalFilter("Cross Aqua", Rgb.Grey(0.5f));
            Check(aqua.B > aqua.R + 0.2f && aqua.G > aqua.R + 0.15f,
                "Cross Aqua shifts mid-gray strongly toward cyan-blue");

            Rgb pastelBlk = EvalFilter("Soft Pastel", Rgb.Grey(0f));
            Check(pastelBlk.Luminance > 0.05f, "Soft Pastel lifts black floor for airy pastel shadows");

            // Review fix (Important #1): channelMixer row sums must stay <= 1.05 so bright snow/sand/sky
            // highlights don't hard-clip flat before per-channel curves execute.
            foreach (PhotoFilterPreset preset in filters)
            {
                if (preset.channelMixer == null || preset.channelMixer.Length != 9) continue;
                float rSum = preset.channelMixer[0] + preset.channelMixer[1] + preset.channelMixer[2];
                float gSum = preset.channelMixer[3] + preset.channelMixer[4] + preset.channelMixer[5];
                float bSum = preset.channelMixer[6] + preset.channelMixer[7] + preset.channelMixer[8];
                Check(rSum <= 1.055f && gSum <= 1.055f && bSum <= 1.055f,
                    $"filter {preset.name} channelMixer row sums avoid pre-curve highlight clipping ({rSum:0.##}, {gSum:0.##}, {bSum:0.##})");
            }
            foreach (string name in new[] { "Peel Instant", "Vintage 90s", "Silver Cinema", "Moody Print", "Warm Portrait", "Emerald Shade" })
            {
                Rgb hi75 = EvalFilter(name, Rgb.Grey(0.75f));
                Rgb hi90 = EvalFilter(name, Rgb.Grey(0.90f));
                Rgb hi100 = EvalFilter(name, Rgb.Grey(1.00f));
                Check(hi100.R > hi75.R + 0.02f && hi100.G > hi75.G + 0.02f && hi100.B > hi75.B + 0.02f &&
                      hi100.Luminance > hi90.Luminance && hi90.Luminance > hi75.Luminance,
                    $"filter {name} preserves tonal gradation across bright neutral highlights (0.75 -> 0.90 -> 1.00)");
            }
        }

        private static float MeanRgbDelta(Rgb[] a, Rgb[] b)
        {
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += Math.Abs(a[i].R - b[i].R) + Math.Abs(a[i].G - b[i].G) + Math.Abs(a[i].B - b[i].B);
            return (float)(sum / (a.Length * 3.0));
        }

        private static void Hud()
        {
            Check(HudMath.Scale(0) == HudMath.Hidden && HudMath.Scale(100) == 1f && HudMath.Scale(50) == 0.5f, "HUD sizes from percent");
            Check(HudMath.Scale(-25) == HudMath.Hidden && HudMath.Scale(150) == 1f, "HUD scale clamps below 0 and above 100");
            Check(HudMath.Edge(0f, 0f) == 0f && HudMath.Edge(1f, 1f) == 1f && HudMath.Edge(0.5f, 0.5f) == 0.5f, "HUD edges a piece shrinks toward");
            Check(HudMath.Edge(0f, 0.3f) == 0f && HudMath.Edge(0.7f, 1f) == 1f && HudMath.Edge(0.2f, 0.8f) == 0.5f, "HUD asymmetric anchors pick edge or centre");
            Check(!HudMath.Stretched(0.5f, 0.5f) && HudMath.Stretched(0f, 1f) && !HudMath.Stretched(0.2f, 0.8f), "HUD stretched-anchor detection");
            Check(Near(HudMath.Toward(100f, 200f, 0.5f), 150f) && Near(HudMath.Toward(50f, 100f, 0f), 100f), "HudMath.Toward shifts coordinate toward still point");
            Check(HudMath.Same(1000f, 1000.05f) && !HudMath.Same(1000f, 1001f) && HudMath.Same(0f, 5e-5f), "HudMath.Same compares with relative tolerance");
            Check(!HudMath.SameScale(0f, HudMath.Hidden) && HudMath.SameScale(1f, 1f + 5e-7f) && !HudMath.SameScale(0f, 1e-5f),
                "HudMath.SameScale distinguishes zero scale from HudMath.Hidden (AUD-13)");
        }

        private static void WeatherArt()
        {
            float[] a = FlakeArt.Atlas(64, 2, 0.03f, 17), b = FlakeArt.Atlas(64, 2, 0.03f, 17);
            Check(a.SequenceEqual(b) && a.All(v => v >= 0f && v <= 1f), "flake art is the same each time and within 0-1");
            float[] disc = RainArt.Disc(32);
            Check(disc.Length == 32 * 32 * 4 && disc.All(v => v >= 0f && v <= 1f), "rain disc within 0-1");
        }

        private static void RandomNumbers()
        {
            bool values = true, ranges = true, circle = true;
            float least = 1f, most = 0f;
            for (int i = 0; i < 20000; i++)
            {
                float v = LocalRandom.Value;
                values &= v >= 0f && v < 1f;
                least = Math.Min(least, v);
                most = Math.Max(most, v);
                float r = LocalRandom.Range(0.07f, 0.14f);
                ranges &= r >= 0.07f && r <= 0.14f;
                circle &= LocalRandom.InsideUnitCircle.sqrMagnitude <= 1f + 1e-5f;
            }
            Check(values && least < 0.01f && most > 0.99f, "LocalRandom.Value covers 0 to 1");
            Check(ranges, "LocalRandom.Range stays in its range");
            Check(circle, "LocalRandom.InsideUnitCircle stays inside the circle");
        }

        private static void MaterialOrigins()
        {
            var origins = new MaterialEdits.Origins<float>();
            origins.Remember(0.8f, 0.5f);
            origins.Remember(0.8f, 0.5f);
            Check(origins.TryGet(0.8f, out float stock) && stock == 0.5f, "a value written over one stock value leads back to it");

            origins.Remember(0.9f, 0.4f);
            origins.Remember(0.9f, 0.6f);
            Check(!origins.TryGet(0.9f, out _), "a value written over two stock values leads to neither");
            origins.Remember(0.9f, 0.4f);
            Check(!origins.TryGet(0.9f, out _), "and stays that way");

            var colors = new MaterialEdits.Origins<Color>();
            colors.Remember(Color.red, Color.white);
            Check(colors.TryGet(Color.red, out Color c) && c == Color.white, "colours too");

            // Regression check: _ambiguous growth must also obey the 4096 cap (not only _stock.Count).
            var cap = new MaterialEdits.Origins<int>();
            for (int i = 0; i < 4200; i++)
            {
                cap.Remember(i, 1);
                cap.Remember(i, 2);   // marks i ambiguous and removes it from _stock
            }
            cap.Remember(99999, 42);
            Check(cap.TryGet(99999, out int s) && s == 42 && !cap.TryGet(0, out _), "Origins caps combined _stock and _ambiguous entries");
            cap.Remember(0, 7);
            Check(cap.TryGet(0, out int afterReset) && afterReset == 7, "Origins cleared old ambiguous entries once cap was hit");
        }

        private static void CubeLines()
        {
            CubeLut spaced = CubeLut.Parse("LUT_1D_SIZE 2\n\t0  0\t0 # first\n+1 1.0 .5e1 extra\n");
            Rgb top = spaced.Sample(new Rgb(1f, 1f, 1f));
            Check(Near(top.R, 1f) && Near(top.B, 5f), "colour lines with tabs, extra spaces, a sign, an exponent and extra words");
            Refused("a colour line with two numbers", "LUT_1D_SIZE 2\n0 0\n1 1 1\n", "line 2", "missing or unreadable");
            Refused("a colour line with a word", "LUT_1D_SIZE 2\n0 x 0\n1 1 1\n", "line 2", "missing or unreadable");
            Refused("colour before the size", "0 0 0\nLUT_1D_SIZE 2\n", "line 1", "before LUT_3D_SIZE");
            Refused("too many entries", "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n1 1 1\n", "line 4", "more than the 2");
            using (var reader = new StringReader("LUT_1D_SIZE 2\n0 0 0\n1 1 1\n"))
                Check(CubeLut.Parse(reader).Size == 2, "a .cube read from a reader, as from a file");

            // The reader's own line splitting: every line ending, across the read buffer's edges, and a last line
            // with no ending.
            var body = new System.Text.StringBuilder("TITLE \"big\"\nLUT_3D_SIZE 33\n");
            for (int b = 0; b < 33; b++)
            for (int g = 0; g < 33; g++)
            for (int r = 0; r < 33; r++)
                body.Append($"{r / 32f + 0.001f:0.000000} {g / 32f:0.000000} {b / 32f:0.000000}\n");
            string unix = body.ToString().TrimEnd('\n');
            var probe = new Rgb(0.3f, 0.6f, 0.9f);
            Rgb expected = CubeLut.Parse(unix).Sample(probe);
            Check(Near(expected.R, 0.301f) && Near(expected.G, 0.6f), "a 33-point cube (more than one read buffer) samples through " + expected);
            foreach (string ending in new[] { "\r\n", "\r" })
            {
                string text = unix.Replace("\n", ending) + ending;
                Rgb got = CubeLut.Parse(text).Sample(probe);
                Check(Near(got.R, expected.R) && Near(got.G, expected.G) && Near(got.B, expected.B),
                      $"the same cube with {(ending == "\r" ? "\\r" : "\\r\\n")} line endings");
                using (var chunks = new ChunkReader(text, 7))
                {
                    Rgb small = CubeLut.Parse(chunks).Sample(probe);
                    Check(Near(small.R, expected.R) && Near(small.B, expected.B),
                          $"read 7 characters at a time, {(ending == "\r" ? "\\r" : "\\r\\n")} endings split across reads");
                }
            }
            Refused("line numbers with \\r\\n endings", "LUT_1D_SIZE 2\r\n0 0 0\r\nNaN 1 1\r\n", "line 3");
            Refused("line numbers with blank \\r\\n lines", "LUT_1D_SIZE 2\r\n\r\n0 0 0\r\n\r\nNaN 1 1", "line 5");
            string longTitle = new string('t', 200000);
            Check(CubeLut.Parse("TITLE \"" + longTitle + "\"\nLUT_1D_SIZE 2\n0 0 0\n1 1 1").Title.Length == longTitle.Length,
                  "a line longer than the read buffer");
            int exactTitleChars = 1024 * 1024 - 8;   // "TITLE \"" + exactTitleChars + "\"" == 1,048,576 chars
            string exactTitle = new string('e', exactTitleChars);
            Check(CubeLut.Parse("TITLE \"" + exactTitle + "\"\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n").Title.Length == exactTitleChars,
                  "a line of exact MaxLineChars length is accepted");
            Refused("a line over the character limit",
                    "TITLE \"" + new string('a', 1024 * 1024 - 7) + "\"\nLUT_1D_SIZE 2\n0 0 0\n1 1 1\n",
                    "longer than");
        }

        /// <summary>Hands out a text a few characters per read, as a slow stream might.</summary>
        private sealed class ChunkReader : TextReader
        {
            private readonly string _text;
            private readonly int _chunk;
            private int _at;

            internal ChunkReader(string text, int chunk)
            {
                _text = text;
                _chunk = chunk;
            }

            public override int Read(char[] buffer, int index, int count)
            {
                int n = Math.Min(Math.Min(count, _chunk), _text.Length - _at);
                _text.CopyTo(_at, buffer, index, n);
                _at += n;
                return n;
            }
        }

        private static void JsonLimits()
        {
            string deep = new string('[', Json.MaxDepth) + new string(']', Json.MaxDepth);
            Check(Json.Parse(deep) is List<object>, $"{Json.MaxDepth} levels of nesting read");
            try
            {
                Json.Parse(new string('[', 100000) + new string(']', 100000));
                Check(false, "deep nesting refused");
            }
            catch (InvalidDataException e)
            {
                Check(e.Message.Contains("nested more than"), "100,000 levels of nesting refused, not a stack overflow: " + e.Message);
            }
        }

        private static void Files()
        {
            string folder = Path.Combine(Path.GetTempPath(), "LightGreen-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Combine(folder, "settings.json");
                SafeFile.WriteText(path, "first");
                SafeFile.WriteText(path, "second");
                Check(File.ReadAllText(path) == "second" && !File.Exists(path + ".tmp"), "a file written twice holds the second text and leaves no temp file");
                var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string u1 = SafeFile.UniquePath(folder, "LightGreen_shot", ".png", taken.Contains);
                taken.Add(u1);
                string u2 = SafeFile.UniquePath(folder, "LightGreen_shot", ".png", taken.Contains);
                taken.Add(u2);
                string u3 = SafeFile.UniquePath(folder, "LightGreen_shot", ".png", taken.Contains);
                Check(Path.GetFileName(u1) == "LightGreen_shot.png" &&
                      Path.GetFileName(u2) == "LightGreen_shot_2.png" &&
                      Path.GetFileName(u3) == "LightGreen_shot_3.png",
                      "SafeFile.UniquePath avoids filename collisions with _2, _3 suffixes");
                Check(SafeFile.ReadText(path, 100) == "second", "a small file reads under its limit");
                Check(SafeFile.ReadText(path, 6) == "second", "a file at its exact byte limit reads cleanly");
                byte[] rawBytes = SafeFile.ReadBytes(path, 6);
                Check(rawBytes.Length == 6 && System.Text.Encoding.UTF8.GetString(rawBytes) == "second", "SafeFile.ReadBytes reads exact byte limit");
                try
                {
                    SafeFile.ReadBytes(path, 5);
                    Check(false, "SafeFile.ReadBytes refuses a file over its limit");
                }
                catch (InvalidDataException e)
                {
                    Check(e.Message.Contains("6 B") && e.Message.Contains("5 B"), "SafeFile.ReadBytes reports accurate byte sizes: " + e.Message);
                }
                using (var nonSeek = new NonSeekableStream(System.Text.Encoding.UTF8.GetBytes("0123456789")))
                {
                    try
                    {
                        SafeFile.ReadStreamBounded(nonSeek, 5);
                        Check(false, "BoundedStream refuses non-seekable stream over limit");
                    }
                    catch (InvalidDataException e)
                    {
                        Check(e.Message.Contains("LightGreen reads files up to 5 B"), "BoundedStream enforces byte cap on non-seekable streams: " + e.Message);
                    }
                }
                // Minor #4 regression test: +1 B over 4 MB must never print identical "4 MB; ... up to 4 MB".
                string over4MbMsg = SafeFile.TooBigMessage(SafeFile.MaxSettingsBytes + 1, SafeFile.MaxSettingsBytes);
                Check(!over4MbMsg.Contains("is 4 MB; LightGreen reads files up to 4 MB") && over4MbMsg.Contains("4 MB"),
                    "SafeFile.TooBig distinguishes +1 B over 4 MB from the 4 MB cap: " + over4MbMsg);
                // Minor #6 regression test: FilterChoices rejects whitespace-only strings consistently with Clamp().
                var choices = new FilterChoices();
                Check(!choices.IsValid("   ") && !choices.IsValid("") && choices.IsValid("Noir") &&
                      (string)choices.Clamp("   ") == FilterStore.NoFilter,
                    "FilterChoices.IsValid rejects whitespace-only names consistently with Clamp");
                try
                {
                    SafeFile.ReadText(path, 3);
                    Check(false, "a file over its limit is refused");
                }
                catch (InvalidDataException e)
                {
                    Check(e.Message.Contains("LightGreen reads files up to") && !e.Message.Contains("up to 0 MB"),
                        "a file over its limit is refused with accurate size formatting: " + e.Message);
                }
                try
                {
                    using (SafeFile.OpenText(path, 3)) { }
                    Check(false, "OpenText refuses a file over its limit");
                }
                catch (InvalidDataException e)
                {
                    Check(e.Message.Contains("LightGreen reads files up to"), "OpenText refuses a file over its limit: " + e.Message);
                }
                var file = new JsonFile(Path.Combine(folder, "filters.json"));
                file.Write(DefaultFilters.Create());
                var read = (FilterFile)Json.FromTree(typeof(FilterFile), file.Read(), "");
                Check(read.filters.Length == DefaultFilters.Create().filters.Length, "a settings file written and read back");
                // Critical #1 regression test: a failed Read() under a transient sharing lock must NOT mark the new write time as seen.
                File.SetLastWriteTimeUtc(file.Path, File.GetLastWriteTimeUtc(file.Path).AddSeconds(5));
                Check(file.IsDirtyOnDisk(), "JsonFile detects updated file write time before read");
                bool lockThrew = false;
                using (new FileStream(file.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try { file.Read(); }
                    catch (IOException) { lockThrew = true; }
                }
                Check(lockThrew && file.IsDirtyOnDisk(), "JsonFile stays dirty after IOException sharing lock so Poll retries");
                file.Read();
                Check(!file.IsDirtyOnDisk(), "JsonFile clears dirty state once Read succeeds after lock release");
                string backup = file.Backup(3);
                Check(backup.EndsWith(".v3.bak", StringComparison.Ordinal) && File.Exists(backup), "a settings file backed up by version");
                string cube = Path.Combine(folder, "two.cube");
                File.WriteAllText(cube, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
                Check(FilterStore.ReadCube(cube).Size == 2, "a .cube file read as the worker thread reads it");
                Check(FilterStore.CubeName(Path.Combine(folder, "Omega Derry .cube")) == "Omega Derry",
                      "a .cube file named with a space before .cube makes a filter without it");
                Check(FilterStore.CubeName(" Warm  .cube") == "Warm" && FilterStore.CubeName("  .cube") == "",
                      "spaces at either end of a .cube name are dropped; a name of spaces only is no filter");
                Check(FilterStore.CubeName("Film.v1.2.cube") == "Film.v1.2" &&
                      FilterStore.CubeName("Film.v1.2.CUBE") == "Film.v1.2" &&
                      FilterStore.CubeName("Film.v1.2") == "Film.v1.2" &&
                      FilterStore.CubeName(Path.Combine(folder, "Film.v1.2.cube")) == "Film.v1.2",
                      "dotted .cube names keep their dots and strip only a trailing .cube");
                Check(FilterStore.SanitizeName("My\r\n[General]\nFilter\t\x7fName") == "My[General]FilterName",
                      "control characters and newlines are stripped from filter names");
                var badPreset = new PhotoFilterPreset { name = "Bad", contrast = float.NaN, saturation = float.PositiveInfinity, fade = float.NaN };
                var badStrip = new Rgb[8 * 8 * 8];
                LutBuilder.Fill(FilterStore.ToSpec(badPreset, null), 8, badStrip);
                Check(badStrip.All(x => !float.IsNaN(x.R) && !float.IsInfinity(x.R) && x.R >= 0f && x.R <= 1f),
                      "non-finite filter preset fields are sanitized before building the colour table");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void Pixels()
        {
            Check(TextureArt.ToByte(float.NaN) == 0 && TextureArt.ToByte(-1f) == 0 && TextureArt.ToByte(2f) == 255, "pixel bytes of NaN and out-of-range values");
            Check(TextureArt.ToByte(0.5f) == 128 && TextureArt.ToByte(1f) == 255 && TextureArt.ToByte(0f) == 0, "pixel bytes round as before");
            Color32[] pixels = TextureArt.ToPixels(new[] { 1f, 0f, 0.5f, 1f, 0f, 1f, 0f, 0f });
            Check(pixels.Length == 2 && pixels[0].r == 255 && pixels[0].b == 128 && pixels[1].g == 255 && pixels[1].a == 0, "pixels from RGBA floats");
        }

        private static void PresetIndex()
        {
            BiomePreset snow = PresetStore.ForBiome(Biome.Snow);
            Check(snow != null && string.Equals(snow.biome, "Snow", StringComparison.OrdinalIgnoreCase), "the Snow biome's preset");
            Check(ReferenceEquals(snow, PresetStore.ForBiome(Biome.Snow)), "the same preset each time (no new one each frame)");
            BiomePreset lava = PresetStore.ForBiome(Biome.Lava);
            Check(lava != null && string.Equals(lava.biome, "Lava", StringComparison.OrdinalIgnoreCase), "the Lava biome's preset");
            Check(ReferenceEquals(lava, PresetStore.ForBiome(Biome.Lava)), "the Lava preset is cached");
            Check(BiomeDetection.FromScenePath("Assets/Scenes/Holes/Coast/Cove.unity") == Biome.Coast &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/Forest/TreeHouse.unity") == Biome.Forest &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/Desert/Dunes.unity") == Biome.Desert &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/Snow/Snow 13.unity") == Biome.Snow &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/City/Causeway.unity") == Biome.City &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/Lava/Heatwave.unity") == Biome.Lava &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Driving range.unity") == Biome.DrivingRange &&
                  BiomeDetection.FromScenePath("Assets/Scenes/Holes/FutureBiome/Test.unity") == Biome.Unknown &&
                  BiomeDetection.FromScenePath("Assets/Scenes/MainMenu.unity") == Biome.None &&
                  BiomeDetection.FromScenePath("") == Biome.None,
                  "BiomeDetection.FromScenePath resolves all biomes, DrivingRange, Unknown and non-hole scenes");
            TimePreset noon = PresetStore.ForTime(TimeOfDay.Noon);
            Check(noon != null && noon.name == "Noon" && ReferenceEquals(noon, PresetStore.ForTime(TimeOfDay.Noon)), "the Noon preset, the same each time");

            TimePreset holeDefault = PresetStore.ForTime(TimeOfDay.HoleDefault);
            TimePreset halfFromDefault = TimePreset.Lerp(holeDefault, noon, 0.5f);
            Check(Near(halfFromDefault.sunWeight, 0.5f) && Near(halfFromDefault.sunElevation, noon.sunElevation),
                  "TimePreset.Lerp from HoleDefault keeps target sun angles while blending sunWeight");

            var blend = new TimePreset();
            TimePreset night = PresetStore.ForTime(TimeOfDay.Night);
            TimePreset into = TimePreset.Lerp(noon, night, 0.5f, blend);
            TimePreset fresh = TimePreset.Lerp(noon, night, 0.5f);
            Check(ReferenceEquals(into, blend) && Near(into.night, fresh.night) && Near(into.sunIntensity, fresh.sunIntensity) &&
                  into.name == fresh.name, "a blend written into a reused preset matches a new one");
            TimePreset self = TimePreset.Lerp(blend, night, 1f, blend);
            Check(Near(self.night, night.night) && Near(self.exposure, night.exposure), "a blend into one of its own ends");
        }

        private static void Skylines()
        {
            // Equirectangular sphere mesh: valid unit vertices, UVs in 0..1, and inward-facing winding for Cull Back.
            SkyDomeData dome = SkyDomeMesh.BuildSphereData(32, 16);
            bool domeOk = dome.Vertices.Length == 33 * 17 && dome.Uvs.Length == dome.Vertices.Length && dome.Triangles.Length == 32 * 16 * 6;
            for (int i = 0; domeOk && i < dome.Vertices.Length; i++)
            {
                Vector3 v = dome.Vertices[i];
                Vector2 uv = dome.Uvs[i];
                domeOk &= Math.Abs(v.magnitude - 1f) < 1e-4f && uv.x >= 0f && uv.x <= 1f && uv.y >= 0f && uv.y <= 1f;
            }
            for (int i = 0; domeOk && i < dome.Triangles.Length; i += 3)
            {
                int a = dome.Triangles[i], b = dome.Triangles[i + 1], c = dome.Triangles[i + 2];
                domeOk &= a >= 0 && a < dome.Vertices.Length && b >= 0 && b < dome.Vertices.Length && c >= 0 && c < dome.Vertices.Length;
                Vector3 va = dome.Vertices[a], vb = dome.Vertices[b], vc = dome.Vertices[c];
                Vector3 cross = Vector3.Cross(vb - va, vc - va);
                if (cross.sqrMagnitude > 1e-8f)
                    domeOk &= Vector3.Dot(cross, va + vb + vc) <= 1e-5f;
            }
            Check(domeOk, "SkyDomeMesh.BuildSphereData builds a unit inward-facing equirectangular sphere");

            // Hemisphere sky-dome UVs map horizon (y == 0) to v == 0 and zenith/nadir (|y| == 1) to v == 1.
            SkyDomeData hemi = SkyDomeMesh.BuildSphereData(32, 16, hemisphere: true);
            bool hemiOk = SkyDomeMesh.IsHemisphereTexture(16384, 4096) &&
                          SkyDomeMesh.IsHemisphereTexture(8192, 2048) &&
                          !SkyDomeMesh.IsHemisphereTexture(4096, 2048);
            int horizonRow = 8 * 33;
            int zenithRow = 16 * 33;
            hemiOk &= Near(hemi.Vertices[horizonRow].y, 0f) && Near(hemi.Uvs[horizonRow].y, 0f) &&
                      Near(hemi.Vertices[zenithRow].y, 1f) && Near(hemi.Uvs[zenithRow].y, 1f) &&
                      Near(hemi.Vertices[0].y, -1f) && Near(hemi.Uvs[0].y, 1f);
            Check(hemiOk, "SkyDomeMesh hemisphere mode maps horizon to v=0 and zenith/nadir to v=1");

            // Fog-safe radius stays inside fogStart and respects VR stereo floor and near clip (even when nearClip > 11.25).
            Check(Near(SkyDomeMesh.SafeDomeRadius(200f, 0.3f, false), 45f) &&
                  Near(SkyDomeMesh.SafeDomeRadius(40f, 0.3f, false), 30f) &&
                  Near(SkyDomeMesh.SafeDomeRadius(0f, 0.3f, false), 5f) &&
                  Near(SkyDomeMesh.SafeDomeRadius(0f, 0.3f, true), 12f) &&
                  Near(SkyDomeMesh.SafeDomeRadius(200f, 15f, false), 60f),
                  "SkyDomeMesh.SafeDomeRadius stays inside fogStart and outside near clip");

            // Stepping cycles Off -> custom skies -> Off cleanly in both directions, and stays Off when none are installed.
            string[] list = { "Aurora", "Nebula" };
            Check(SkyDomeMesh.StepName("Off", Array.Empty<string>(), 1) == "Off" &&
                  SkyDomeMesh.StepName("Missing", Array.Empty<string>(), 1) == "Off" &&
                  SkyDomeMesh.StepName("Off", list, 1) == "Aurora" &&
                  SkyDomeMesh.StepName("Aurora", list, 1) == "Nebula" &&
                  SkyDomeMesh.StepName("Nebula", list, 1) == "Off" &&
                  SkyDomeMesh.StepName("Off", list, -1) == "Nebula" &&
                  SkyDomeMesh.StepName("Aurora", list, -1) == "Off",
                  "SkyDomeMesh.StepName wraps cleanly forward and backward across Off and custom skies");

            // Fog harmonization preserves HoleDefault stock fog while dimming bright daytime stock fog at twilight/night.
            Color desertStock = new Color(0.98f, 0.72f, 0.48f, 1f);
            Color dayHor = new Color(0.64f, 0.69f, 0.70f, 1f);
            Color nightHor = new Color(0.22f, 0.275f, 0.345f, 1f);
            Color sunsetHor = new Color(0.38f, 0.355f, 0.405f, 1f);
            Color holeDefFog = SkyDomeMesh.HarmonizeFogColor(desertStock, dayHor, 0.5f, 0f, 0f, 1f, 1f);
            Color expectedHoleDef = Color.Lerp(desertStock, dayHor, 0.25f);
            Color desertNightFog = SkyDomeMesh.HarmonizeFogColor(desertStock, nightHor, 0.5f, 0.8f, 1f, 1f, 1f);
            Color desertSunsetFog = SkyDomeMesh.HarmonizeFogColor(desertStock, sunsetHor, 0.5f, 0.6f, 1f, 1f, 1f);
            Color zeroHazeFog = SkyDomeMesh.HarmonizeFogColor(desertStock, nightHor, 0.5f, 0.8f, 1f, 0f, 1.2f);
            Color cityStock = new Color(0.15f, 0.18f, 0.28f, 1f);
            Color cityNoonFog = SkyDomeMesh.HarmonizeFogColor(cityStock, dayHor, 0.4f, 0.3f, 1f, 1f, 1f);
            Color expectedCityNoon = Color.Lerp(cityStock, dayHor, 0.35f);
            Check(Near(holeDefFog.r, expectedHoleDef.r) && Near(holeDefFog.g, expectedHoleDef.g) && Near(holeDefFog.b, expectedHoleDef.b) &&
                  desertNightFog.grayscale <= nightHor.grayscale + 0.04f &&
                  desertSunsetFog.grayscale <= sunsetHor.grayscale + 0.05f &&
                  Near(zeroHazeFog.r, desertStock.r * 1.2f) && Near(zeroHazeFog.b, desertStock.b * 1.2f) &&
                  Near(cityNoonFog.r, expectedCityNoon.r) && Near(cityNoonFog.b, expectedCityNoon.b),
                  "SkyDomeMesh.HarmonizeFogColor dims bright midday stock fog at twilight/night without altering HoleDefault or dark-to-day maps");

            // AUD-05: PNG IHDR and JPEG SOF header dimension parsing + decompression-bomb rejection.
            byte[] png4k = {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                0x00, 0x00, 0x10, 0x00, // width = 4096
                0x00, 0x00, 0x08, 0x00, // height = 2048
            };
            Check(SkyDomeMesh.TryReadImageSize(png4k, out int pw, out int ph) && pw == 4096 && ph == 2048 &&
                  SkyDomeMesh.IsSafeImageSize(pw, ph, 16384),
                  "SkyDomeMesh.TryReadImageSize reads valid PNG IHDR dimensions");

            byte[] pngBomb = {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                0x00, 0x00, 0xFF, 0xFF, // width = 65535
                0x00, 0x00, 0xFF, 0xFF, // height = 65535
            };
            Check(SkyDomeMesh.TryReadImageSize(pngBomb, out int bw, out int bh) && bw == 65535 && bh == 65535 &&
                  !SkyDomeMesh.IsSafeImageSize(bw, bh, 16384),
                  "SkyDomeMesh.IsSafeImageSize rejects decompression-bomb PNG dimensions");

            byte[] jpeg8k = {
                0xFF, 0xD8,
                0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, // dummy APP0 (length 4)
                0xFF, 0xC2, 0x00, 0x0B, 0x08,       // SOF2 progressive (length 11, precision 8)
                0x10, 0x00,                         // height = 4096
                0x20, 0x00,                         // width = 8192
                0x03, 0x01, 0x11, 0x00
            };
            Check(SkyDomeMesh.TryReadImageSize(jpeg8k, out int jw, out int jh) && jw == 8192 && jh == 4096 &&
                  SkyDomeMesh.IsSafeImageSize(jw, jh, 16384) && !SkyDomeMesh.IsSafeImageSize(jw, jh, 4096),
                  "SkyDomeMesh.TryReadImageSize reads JPEG SOF2 dimensions and respects GPU max texture size");

            Check(!SkyDomeMesh.TryReadImageSize(new byte[] { 1, 2, 3 }, out _, out _) &&
                  !SkyDomeMesh.TryReadImageSize(null, out _, out _) &&
                  !SkyDomeMesh.IsSafeImageSize(12000, 12000, 16384),
                  "SkyDomeMesh rejects null/truncated image headers and square sizes exceeding MaxImagePixels");
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly byte[] _data;
            private int _pos;
            public NonSeekableStream(byte[] data) => _data = data;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(Math.Min(count, 3), _data.Length - _pos);
                Buffer.BlockCopy(_data, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class FakeFeature : IFeature
        {
            public string Name { get; set; }
            public bool ThrowOnApply;
            public int ApplyCalls, RestoreCalls;
            public void Apply() { ApplyCalls++; if (ThrowOnApply) throw new InvalidOperationException("boom"); }
            public void Restore() => RestoreCalls++;
        }

        private static void FaultIsolation()
        {
            // AUD-39: Curve.FromPairs rejects non-finite x and handles extreme y safely.
            Check(Curve.FromPairs(new[] { float.NaN, 0f, 1f, 1f }) == null &&
                  Curve.FromPairs(new[] { float.PositiveInfinity, 0f, 1f, 1f }) == null,
                  "Curve.FromPairs rejects non-finite x coordinates");
            Curve extreme = Curve.FromPairs(new[] { 0f, 0f, 0.0001f, 1e35f, 1f, 1f });
            float evalExtreme = extreme != null ? extreme.Evaluate(0.5f) : 0.5f;
            Check(!float.IsNaN(evalExtreme) && !float.IsInfinity(evalExtreme) && evalExtreme >= 0f && evalExtreme <= 1f,
                  "Curve.FromPairs clamps extreme y values without producing NaN/Infinity");

            // AUD-38: FeatureHost skips already-failed features on Restore() and RestoreAll().
            var host = new FeatureHost();
            var bad = new FakeFeature { Name = "Bad", ThrowOnApply = true };
            var good = new FakeFeature { Name = "Good" };
            host.Add(bad);
            host.Add(good);
            host.Apply();
            Check(bad.ApplyCalls == 1 && bad.RestoreCalls == 1 && good.ApplyCalls == 1, "FeatureHost isolates and restores failing feature once");
            host.Restore();
            host.RestoreAll();
            Check(bad.RestoreCalls == 1 && good.RestoreCalls == 2, "FeatureHost.Restore skips already-failed features");

            // AUD-31: CoreLog.FailedOnce handles null exception without throwing and Reset clears state.
            bool nullExOk = true;
            try
            {
                CoreLog.FailedOnce("test:null-ex", "null exception test", null);
                CoreLog.Reset();
                CoreLog.FailedOnce("test:null-ex", "null exception test", null);
            }
            catch { nullExOk = false; }
            Check(nullExOk, "CoreLog.FailedOnce handles null Exception safely and Reset clears state");

            // AUD-31: PatchGuard latches on first Fail.
            var guard = new PatchGuard("test-guard");
            Check(!guard.Broken, "PatchGuard starts unbroken");
            guard.Fail(new Exception("fail"));
            Check(guard.Broken, "PatchGuard latches Broken after Fail");
        }

        private static void CartLensPatch()
        {
            const int w = TextureArt.CartLensWidth;
            const int h = TextureArt.CartLensHeight;
            Check(w == 25 && h == 26, "Cart lens patch dimensions are 25x26");

            Color[] tail = TextureArt.BuildCartLensPatch(braking: false);
            Color[] brake = TextureArt.BuildCartLensPatch(braking: true);
            Check(tail.Length == w * h && brake.Length == w * h, "Cart lens patches contain 650 pixels");

            int[] corners = { 0, w - 1, (h - 1) * w, h * w - 1 };
            bool cornersZero = true;
            foreach (int c in corners)
            {
                if (tail[c].a != 0f || tail[c].r != 0f || tail[c].g != 0f || tail[c].b != 0f ||
                    brake[c].a != 0f || brake[c].r != 0f || brake[c].g != 0f || brake[c].b != 0f)
                    cornersZero = false;
            }
            Check(cornersZero, "Cart lens patch corners have zero alpha and zero RGB so surrounding atlas stays untouched");

            int center = (h / 2) * w + (w / 2);
            Check(tail[center].a > 0.24f && tail[center].a <= 0.281f && Near(tail[center].a, brake[center].a),
                $"Cart lens patch center matches v0.6.0 mask curve (a={tail[center].a:F3})");
            Check(tail[center].r >= 0.40f && tail[center].r <= 0.55f, $"Tail center HDR red matches v0.6.0 ({tail[center].r:F3})");
            Check(brake[center].r >= 1.9f && brake[center].r <= 2.5f, $"Brake center HDR red matches v0.6.0 ({brake[center].r:F3})");
            Check(brake[center].r > tail[center].r * 4f, "Brake lens core is significantly brighter HDR than tail lens core");

            bool allValid = true;
            for (int i = 0; i < tail.Length; i++)
            {
                Color t = tail[i];
                Color b = brake[i];
                if (t.a < 0f || t.a > 1f || b.a < 0f || b.a > 1f ||
                    float.IsNaN(t.r) || float.IsInfinity(t.r) || t.r < 0f || t.g < 0f || t.b < 0f ||
                    float.IsNaN(b.r) || float.IsInfinity(b.r) || b.r < 0f || b.g < 0f || b.b < 0f)
                {
                    allValid = false;
                    break;
                }
            }
            Check(allValid, "All cart lens patch pixels have valid finite non-negative HDR RGB and [0,1] alpha");
        }

        private static void SkyRowFlip()
        {
            // 2x2 image: top row (srcRowIndex=0) has BGR (10,20,30) and (40,50,60); bottom row (srcRowIndex=1) has (70,80,90) and (100,110,120).
            byte[] dst = new byte[2 * 2 * 3];
            TextureArt.CopyBgr24RowToRgb24Flipped(new byte[] { 10, 20, 30, 40, 50, 60 }, 2, 0, 2, dst);
            TextureArt.CopyBgr24RowToRgb24Flipped(new byte[] { 70, 80, 90, 100, 110, 120 }, 2, 1, 2, dst);
            byte[] expected = { 90, 80, 70, 120, 110, 100, 30, 20, 10, 60, 50, 40 };
            Check(dst.SequenceEqual(expected), "2x2 top-down BGR24 flips vertically to bottom-up RGB24");

            // Odd width 3x2 with 4-byte padded stride (12 bytes per row, 9 valid + 3 padding bytes 0xAA, 0xBB, 0xCC).
            byte[] paddedDst = new byte[3 * 2 * 3];
            byte[] row0Padded = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0xAA, 0xBB, 0xCC };
            byte[] row1Padded = { 11, 12, 13, 14, 15, 16, 17, 18, 19, 0xDD, 0xEE, 0xFF };
            TextureArt.CopyBgr24RowToRgb24Flipped(row0Padded, 3, 0, 2, paddedDst);
            TextureArt.CopyBgr24RowToRgb24Flipped(row1Padded, 3, 1, 2, paddedDst);
            byte[] paddedExpected = {
                13, 12, 11, 16, 15, 14, 19, 18, 17,
                3, 2, 1, 6, 5, 4, 9, 8, 7,
            };
            Check(paddedDst.SequenceEqual(paddedExpected), "Odd-width padded BGR24 stride ignores trailing pad bytes cleanly");

            bool threwRow = false;
            try { TextureArt.CopyBgr24RowToRgb24Flipped(row0Padded, 3, 2, 2, paddedDst); }
            catch (ArgumentOutOfRangeException) { threwRow = true; }
            Check(threwRow, "CopyBgr24RowToRgb24Flipped rejects out-of-range srcRowIndex");

            bool threwSmall = false;
            try { TextureArt.CopyBgr24RowToRgb24Flipped(new byte[5], 2, 0, 2, dst); }
            catch (ArgumentException) { threwSmall = true; }
            Check(threwSmall, "CopyBgr24RowToRgb24Flipped rejects undersized source row buffer");
        }

        private static void RainSplashBatch()
        {
            int count = RainArt.ComputeSplashBatchCount(0.5f, 1200f, 1f, 1f / 60f, 1500, 0, 60, out float nextDebt);
            Check(count == 20 && Near(nextDebt, 0.5f), $"60fps splash batch yields 20 and preserves 0.5 debt (got {count}, debt={nextDebt:F3})");

            int clamped = RainArt.ComputeSplashBatchCount(0f, 1200f, 1f, 0.25f, 1500, 0, 60, out float clampDebt);
            Check(clamped == 60 && clampDebt <= 60f, $"Slow frame clamps splash batch to 60 and caps debt (got {clamped}, debt={clampDebt:F3})");

            int full = RainArt.ComputeSplashBatchCount(10f, 1200f, 1f, 0.5f, 1500, 1498, 60, out float fullDebt);
            Check(full == 0 && fullDebt <= 60f, $"Full splash pool returns 0 without unbounded debt growth (got {full}, debt={fullDebt:F3})");

            int tight = RainArt.ComputeSplashBatchCount(0f, 1200f, 1f, 0.1f, 1500, 1485, 60, out _);
            Check(tight == 5, $"Splash batch respects remaining particle headroom / 3 (got {tight})");

            int zeroStrength = RainArt.ComputeSplashBatchCount(0f, 1200f, 0f, 0.1f, 1500, 0, 60, out float zeroDebt);
            Check(zeroStrength == 0 && Near(zeroDebt, 0f), "Zero strength produces zero splash raycasts");

            int nanDt = RainArt.ComputeSplashBatchCount(1f, 1200f, 1f, float.NaN, 1500, 0, 60, out float nanDebt);
            Check(nanDt == 0 && !float.IsNaN(nanDebt) && Near(nanDebt, 1f), "NaN dt yields 0 splash raycasts without corrupting debt");

            int infStrength = RainArt.ComputeSplashBatchCount(1f, 1200f, float.PositiveInfinity, 0.016f, 1500, 0, 60, out float infDebt);
            Check(infStrength == 0 && !float.IsInfinity(infDebt) && Near(infDebt, 1f), "Infinity strength yields 0 splash raycasts without int.MinValue overflow");

            int nanDebtIn = RainArt.ComputeSplashBatchCount(float.NaN, 1200f, 1f, 1f / 60f, 1500, 0, 60, out float recoveredDebt);
            Check(nanDebtIn == 20 && !float.IsNaN(recoveredDebt), "NaN incoming debt resets cleanly to 0 before computing batch");
        }

        private static void ScanBackoffAndHudFastPath()
        {
            Check(Near(MaterialEdits.NextScanDelay(0), 3f), "Material scan 0 delay is 3 s");
            Check(Near(MaterialEdits.NextScanDelay(1), 3f), "Material scan 1 delay is 3 s");
            Check(Near(MaterialEdits.NextScanDelay(2), 3f), "Material scan 2 delay is 3 s");
            Check(Near(MaterialEdits.NextScanDelay(3), 6f), "Material scan 3 delay backs off to 6 s");
            Check(Near(MaterialEdits.NextScanDelay(4), 15f), "Material scan 4 delay backs off to 15 s");
            Check(Near(MaterialEdits.NextScanDelay(5), 45f), "Material scan 5 delay backs off to 45 s");
            Check(Near(MaterialEdits.NextScanDelay(100), 45f), "Material scan steady-state delay caps at 45 s");

            int[] allDefault = { 100, 100, 100, 100 };
            int[] oneScaled = { 100, 99, 100, 100 };
            int[] oneHidden = { 100, 100, 0, 100 };
            Check(!HudMath.HasActiveHudOverride(hideAll: false, allDefault), "Default 100% HUD with !HideAll skips HUD scan/apply");
            Check(HudMath.HasActiveHudOverride(hideAll: true, allDefault), "HideAll activates HUD override even when all scales are 100%");
            Check(HudMath.HasActiveHudOverride(hideAll: false, oneScaled), "Any non-100% scale activates HUD override");
            Check(HudMath.HasActiveHudOverride(hideAll: false, oneHidden), "Any 0% scale activates HUD override");
        }

        private static void ReviewFixHardening()
        {
            // Important #5: Negative stride (bottom-up DIB) and stride magnitude validation.
            Check(TextureArt.TryMapBgr24SourceRow(0, 2, 6, 6, out int posRow0) && posRow0 == 0,
                "Positive stride maps y=0 to srcRowIndex=0 (top row flips to bottom-up top)");
            Check(TextureArt.TryMapBgr24SourceRow(0, 2, -6, 6, out int negRow0) && negRow0 == 1,
                "Negative bottom-up stride maps y=0 to srcRowIndex=height-1 (lands at dst row 0)");
            Check(TextureArt.TryMapBgr24SourceRow(1, 2, -6, 6, out int negRow1) && negRow1 == 0,
                "Negative bottom-up stride maps y=height-1 to srcRowIndex=0 (lands at dst top row)");
            Check(!TextureArt.TryMapBgr24SourceRow(0, 2, 4, 6, out _),
                "Rejects positive stride smaller than rowBytes");
            Check(!TextureArt.TryMapBgr24SourceRow(0, 2, -4, 6, out _),
                "Rejects negative stride whose magnitude is smaller than rowBytes");
            Check(!TextureArt.TryMapBgr24SourceRow(0, 2, long.MinValue, 6, out _),
                "Rejects long.MinValue stride without OverflowException");

            // End-to-end negative stride copy: bottom-up row 0 stays at bottom of Unity RGB24 buffer.
            byte[] negDst = new byte[2 * 2 * 3];
            byte[] bottomRowBgr = { 10, 20, 30, 40, 50, 60 };
            byte[] topRowBgr = { 70, 80, 90, 100, 110, 120 };
            TextureArt.TryMapBgr24SourceRow(0, 2, -6, 6, out int r0);
            TextureArt.TryMapBgr24SourceRow(1, 2, -6, 6, out int r1);
            TextureArt.CopyBgr24RowToRgb24Flipped(bottomRowBgr, 2, r0, 2, negDst);
            TextureArt.CopyBgr24RowToRgb24Flipped(topRowBgr, 2, r1, 2, negDst);
            byte[] negExpected = { 30, 20, 10, 60, 50, 40, 90, 80, 70, 120, 110, 100 };
            Check(negDst.SequenceEqual(negExpected), "Bottom-up negative-stride bitmap preserves upright orientation");

            // Important #6: RAM-aware guard for off-thread 16K skyline decoding.
            Check(SkyDomeMesh.CanUseOffThreadDecode(8192, 4096, systemMemoryMb: 8192),
                "8K skyline uses off-thread decode even on 8 GB systems");
            Check(SkyDomeMesh.CanUseOffThreadDecode(8192, 4096, systemMemoryMb: 16384),
                "8K skyline uses off-thread decode on 16 GB systems");
            Check(!SkyDomeMesh.CanUseOffThreadDecode(16384, 8192, systemMemoryMb: 8192),
                "16K skyline falls back to lower-RAM Unity decode on 8 GB systems");
            Check(!SkyDomeMesh.CanUseOffThreadDecode(16384, 8192, systemMemoryMb: 16384),
                "16K skyline falls back to lower-RAM Unity decode on 16 GB systems");
            Check(SkyDomeMesh.CanUseOffThreadDecode(16384, 8192, systemMemoryMb: 32768),
                "16K skyline uses off-thread decode on 32 GB systems");
            Check(SkyDomeMesh.CanUseOffThreadDecode(16384, 8192, systemMemoryMb: 0),
                "Unknown systemMemorySize (0) permits off-thread decode");

            // Important #2: Throttled retry cooldown for RenderTexture.Create() failures.
            Check(TextureArt.ShouldRetryAfterCooldown(now: 5f, nextRetryTime: 0f), "Initial RT build is allowed");
            Check(!TextureArt.ShouldRetryAfterCooldown(now: 5.5f, nextRetryTime: 6f), "Retry suppressed during cooldown");
            Check(TextureArt.ShouldRetryAfterCooldown(now: 6f, nextRetryTime: 6f), "Retry allowed once cooldown expires");
        }

        private static void CartLensDirtySkip()
        {
            Check(!TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: false, lensTargetsReady: true),
                "Steady headlight-on cart skips redundant ApplyCartLens native calls");
            Check(!TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: true, braking: true, lensTargetsReady: true),
                "Steady braking cart skips redundant ApplyCartLens native calls");
            Check(TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: true, lensTargetsReady: true),
                "Transition to braking triggers ApplyCartLens");
            Check(TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: false, lensTargetsReady: false),
                "GPU device reset (!lensTargetsReady) triggers ApplyCartLens rebuild");
            Check(TextureArt.ShouldApplyCartLens(active: true, wasOverridden: false, wasBraking: false, braking: false, lensTargetsReady: true),
                "First-time activation triggers ApplyCartLens");
            Check(TextureArt.ShouldApplyCartLens(active: false, wasOverridden: true, wasBraking: false, braking: false, lensTargetsReady: true),
                "Turning headlights off triggers RestoreCartLens");
            Check(!TextureArt.ShouldApplyCartLens(active: false, wasOverridden: false, wasBraking: false, braking: false, lensTargetsReady: true),
                "Already-off cart skips ApplyCartLens");
        }

        private static void LiveQueuePolicy()
        {
            Check(!QueuePolicy.ShouldCompactAndTrim(liveCount: 300, cap: 300, now: 10.5f, lastCompactTime: 0f, minSlack: 16, cooldownSeconds: 0.25f),
                "At or below cap never compacts");
            Check(!QueuePolicy.ShouldCompactAndTrim(liveCount: 305, cap: 300, now: 10.10f, lastCompactTime: 10.0f, minSlack: 16, cooldownSeconds: 0.25f),
                "Slightly over cap within 0.25s cooldown defers O(cap) compaction");
            Check(QueuePolicy.ShouldCompactAndTrim(liveCount: 305, cap: 300, now: 10.25f, lastCompactTime: 10.0f, minSlack: 16, cooldownSeconds: 0.25f),
                "Over cap once 0.25s cooldown elapses triggers compaction and converges back to <= cap");
            Check(QueuePolicy.ShouldCompactAndTrim(liveCount: 337, cap: 300, now: 10.01f, lastCompactTime: 10.0f, minSlack: 16, cooldownSeconds: 0.25f),
                "Burst hitting cap + max(minSlack, cap/8) triggers immediate compaction");
            Check(!QueuePolicy.ShouldCompactAndTrim(liveCount: 67, cap: 60, now: 10.01f, lastCompactTime: 10.0f, minSlack: 8, cooldownSeconds: 0.25f),
                "Scorch queue below cap + minSlack defers within cooldown");
            Check(QueuePolicy.ShouldCompactAndTrim(liveCount: 68, cap: 60, now: 10.01f, lastCompactTime: 10.0f, minSlack: 8, cooldownSeconds: 0.25f),
                "Scorch queue hitting cap + minSlack triggers immediately");
        }

        private static void HudApplyFastPath()
        {
            Check(HudMath.CanSkipHudApply(knownHeld: false, outerScaled: false, scale: 1f),
                "Unheld unscaled element with unscaled outer skips native Transform reads");
            Check(!HudMath.CanSkipHudApply(knownHeld: true, outerScaled: false, scale: 1f),
                "Previously held element returning to 100% must run restore path");
            Check(!HudMath.CanSkipHudApply(knownHeld: false, outerScaled: true, scale: 1f),
                "Unscaled child inside scaled outer must run compensation path");
            Check(!HudMath.CanSkipHudApply(knownHeld: false, outerScaled: false, scale: 0.9f),
                "Scaled element must run Apply path");
            Check(!HudMath.CanSkipHudApply(knownHeld: false, outerScaled: false, scale: HudMath.Hidden),
                "Hidden element must run Apply path");
        }

        private static void EmissiveAndBoundedOrigins()
        {
            // ToonEmissive 9-bit mask matching against the 5 compiled EmissiveBases sets.
            Check(ToonEmissive.HasVariantMask(0), "Plain UV toon material (mask 0) has emissive variant");
            Check(ToonEmissive.HasVariantMask(1 << 2), "_USE_1STAS2ND_ON alone has emissive variant");
            Check(ToonEmissive.HasVariantMask((1 << 5) | (1 << 2)), "_TINTMASKENABLE_ON + _USE_1STAS2ND_ON has emissive variant");
            Check(ToonEmissive.HasVariantMask((1 << 6) | (1 << 2)), "_BLOATENABLE_ON + _USE_1STAS2ND_ON has emissive variant");
            Check(ToonEmissive.HasVariantMask((1 << 4) | (1 << 6) | (1 << 2)), "_ALPHACUTOFFENABLE_ON + _BLOATENABLE_ON + _USE_1STAS2ND_ON has emissive variant");
            Check(!ToonEmissive.HasVariantMask(1 << 7), "_SNOWENABLE_ON has no emissive variant");
            Check(!ToonEmissive.HasVariantMask((1 << 1) | (1 << 2)), "_UVMODE_TRIPLANAR + _USE_1STAS2ND_ON has no emissive variant");
            Check(!ToonEmissive.HasVariantMask(1 << 8), "_FRESNELENABLE_ON has no emissive variant");

            // MaterialEdits.Origins<T> ref-counted latest-value tracking stays bounded over 10,000 continuous steps.
            var origins = new MaterialEdits.Origins<int>();
            origins.Remember(100, 1);
            int prev = 200;
            origins.Remember(prev, 2);
            for (int step = 1; step <= 10000; step++)
            {
                int next = 200 + step;
                origins.Replace(prev, next, 2);
                prev = next;
            }
            Check(origins.Count <= 2, $"Origins stays bounded <= active materials after 10,000 continuous steps (Count={origins.Count})");
            Check(origins.TryGet(100, out int s1) && s1 == 1, "Static origin is never evicted by continuous blend steps");
            Check(origins.TryGet(prev, out int s2) && s2 == 2, "Latest blend value resolves to its stock");
            Check(!origins.TryGet(201, out _), "Superseded historical blend value is evicted");

            // Ambiguity when two materials share the same written value with different stocks, then clear when one moves off.
            origins.Remember(500, 10);
            origins.Remember(500, 20);
            Check(!origins.TryGet(500, out _), "Conflicting stocks on same written value are marked ambiguous");
            origins.Replace(500, 501, 20);
            Check(origins.TryGet(500, out int resolved) && resolved == 10, "Value becomes unambiguous again when conflicting owner moves off");
            Check(origins.TryGet(501, out int moved) && moved == 20, "Moved owner registers its new value cleanly");
        }

        private static void SkyColorModifierParity()
        {
            var stock = new Color(0.2f, 0.4f, 0.8f, 0.9f);
            var target = new Color(0.9f, 0.5f, 0.2f, 1f);
            var snowColor = new Color(0.62f, 0.76f, 0.97f, 1f);
            var mistColor = new Color(0.55f, 0.72f, 0.86f, 1f);
            var cityGlow = new Color(0.45f, 0.26f, 0.13f, 1f);

            // Reference sequential operations matching SkyLook's Blend -> Grey -> Snow -> Mist -> CityGlow -> Scale.
            Color expected = Color.Lerp(stock, target, 0.6f);
            expected.a = stock.a;
            float g = expected.grayscale * 0.9f;
            expected = Color.Lerp(expected, new Color(g, g, g, expected.a), 0.35f);
            expected = Color.Lerp(expected, snowColor, 0.2f);
            expected.a = stock.a;
            expected = Color.Lerp(expected, mistColor, 0.1f);
            expected.a = stock.a;
            expected = Color.Lerp(expected, cityGlow, 0.25f);
            expected.a = stock.a;
            Color preScaleExpected = expected;
            expected = new Color(expected.r * 1.15f, expected.g * 1.15f, expected.b * 1.15f, expected.a);

            Color preScale = TextureArt.ApplySkyColorModifiers(stock, target, 0.6f, 0.35f, snowColor, 0.2f, mistColor, 0.1f, cityGlow, 0.25f);
            Color scaled = TextureArt.ScaleRgb(preScale, 1.15f);
            Check(Near(preScale.r, preScaleExpected.r) && Near(preScale.g, preScaleExpected.g) &&
                  Near(preScale.b, preScaleExpected.b) && Near(preScale.a, stock.a),
                "ApplySkyColorModifiers matches SkyLook sequential Blend->Grey->Snow->Mist->ExtraTint exact order");
            Check(Near(scaled.r, expected.r) && Near(scaled.g, expected.g) &&
                  Near(scaled.b, expected.b) && Near(scaled.a, expected.a),
                "ScaleRgb preserves alpha while scaling RGB identically to SkyLook.Scale");

            // Identity case: zero blend/overcast/tints preserves stock verbatim.
            Color identity = TextureArt.ApplySkyColorModifiers(stock, target, 0f, 0f, snowColor, 0f, mistColor, 0f, cityGlow, 0f);
            Check(Near(identity.r, stock.r) && Near(identity.g, stock.g) && Near(identity.b, stock.b) && Near(identity.a, stock.a),
                "Zero modifier weights preserve stock sky color verbatim");
        }

        private static void IoAndChoicesCaching()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "LightGreen-task6-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // SafeFile.ReadBytes direct-read path: empty, exact limit, over limit.
                string emptyPath = Path.Combine(tempDir, "empty.bin");
                File.WriteAllBytes(emptyPath, Array.Empty<byte>());
                Check(SafeFile.ReadBytes(emptyPath, 16).Length == 0, "SafeFile.ReadBytes reads 0-byte file cleanly");

                byte[] exact = { 1, 2, 3, 4, 5, 6, 7, 8 };
                string exactPath = Path.Combine(tempDir, "exact.bin");
                File.WriteAllBytes(exactPath, exact);
                Check(SafeFile.ReadBytes(exactPath, exact.Length).SequenceEqual(exact), "SafeFile.ReadBytes reads exact-limit file verbatim");

                bool rejected = false;
                try { SafeFile.ReadBytes(exactPath, exact.Length - 1); }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected, "SafeFile.ReadBytes rejects file exceeding maxBytes");

                // JsonFile.IsDirtyOnDisk single-syscall sentinel on missing vs existing file.
                string missingPath = Path.Combine(tempDir, "does-not-exist.json");
                var missingJson = new JsonFile(missingPath);
                Check(!missingJson.IsDirtyOnDisk(), "JsonFile.IsDirtyOnDisk returns false for nonexistent path without throwing");
                File.WriteAllText(missingPath, "{}");
                Check(missingJson.IsDirtyOnDisk(), "JsonFile.IsDirtyOnDisk detects newly created file");
                missingJson.Seen();
                Check(!missingJson.IsDirtyOnDisk(), "JsonFile.Seen records current write time");

                // FilterChoices.ToDescriptionString caches per Revision.
                var choices = new FilterChoices();
                string d1 = choices.ToDescriptionString();
                string d2 = choices.ToDescriptionString();
                Check(ReferenceEquals(d1, d2), "FilterChoices.ToDescriptionString returns cached string reference within same Revision");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void CpuSweepReviewFixes()
        {
            // Critical #1: Multi-cart Alt-Tab / GPU device-loss recovery with monotonic lens generation.
            Check(TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: false,
                    lensTargetsReady: true, cartLensGeneration: 1, currentLensGeneration: 2),
                "Second active cart with stale lens generation must rebind even after first cart rebuilt RTs");
            Check(!TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: false,
                    lensTargetsReady: true, cartLensGeneration: 2, currentLensGeneration: 2),
                "Active cart matching current lens generation skips steady-state ApplyCartLens");
            Check(TextureArt.ShouldApplyCartLens(active: true, wasOverridden: true, wasBraking: false, braking: false,
                    lensTargetsReady: false, cartLensGeneration: 2, currentLensGeneration: 2),
                "Lost RT targets still force ApplyCartLens even when generations match");

            // Important #1: Pooled TimerBarUi resolves settings dynamically rather than caching HudPart by Transform.
            object giantSettings = new object();
            object wallSettings = new object();
            Check(!HudMath.IsWallTimerSettings(giantSettings, wallSettings), "Pooled bar with GiantTimer settings resolves non-wall");
            Check(HudMath.IsWallTimerSettings(wallSettings, wallSettings), "Same pooled bar checked out with WallStaff settings resolves wall");
            Check(!HudMath.IsWallTimerSettings(null, wallSettings), "Null timer settings never resolves wall");

            // Important #2: Menu/lobby F8 or Clean Screenshot (HideAll) triggers rescan when _targets was cleared.
            Check(HudMath.ShouldRescanForHideAll(hideAll: true, wasHideAll: false, targetCount: 0),
                "Entering HideAll in menu with empty targets must trigger rescan");
            Check(!HudMath.ShouldRescanForHideAll(hideAll: true, wasHideAll: true, targetCount: 0),
                "Repeated frame while already in HideAll does not loop rescans");
            Check(!HudMath.ShouldRescanForHideAll(hideAll: true, wasHideAll: false, targetCount: 5),
                "Entering HideAll in-hole with cached targets reuses cache without forced rescan");
            Check(!HudMath.ShouldRescanForHideAll(hideAll: false, wasHideAll: false, targetCount: 0),
                "Normal menu frame without HideAll does not trigger HideAll rescan");

            // Important #3: EffectLights overflow drain removes dropped items BEFORE checking membership.
            var incoming = new List<int> { 101, 102, 103, 104 };
            var followIds = new HashSet<int> { 101, 102, 103, 104 };
            QueuePolicy.DropIncomingOverflow(incoming, room: 2, droppedId =>
            {
                if (!incoming.Contains(droppedId)) followIds.Remove(droppedId);
            });
            Check(incoming.Count == 2 && incoming[0] == 101 && incoming[1] == 102,
                "DropIncomingOverflow keeps exactly 'room' leading entries");
            Check(followIds.Contains(101) && followIds.Contains(102),
                "Kept follow IDs remain tracked in followIds");
            Check(!followIds.Contains(103) && !followIds.Contains(104),
                "Dropped overflow follow IDs are removed because they are no longer in incoming");

            // Duplicate ID kept in surviving prefix must NOT be removed when its duplicate overflows.
            var dupIncoming = new List<int> { 201, 201 };
            var dupIds = new HashSet<int> { 201 };
            QueuePolicy.DropIncomingOverflow(dupIncoming, room: 1, droppedId =>
            {
                if (!dupIncoming.Contains(droppedId)) dupIds.Remove(droppedId);
            });
            Check(dupIncoming.Count == 1 && dupIds.Contains(201),
                "Duplicate follow ID still present in kept prefix stays in followIds");
        }

        private static void GpuAoAndDepthPolicy()
        {
            Check(GpuPolicy.GrassFreeDepthMinQueue == 1500,
                "GrassFreeDepthMinQueue excludes background sky queues (1000..1001) while keeping opaque geometry (>= 2000)");
            Check(GpuPolicy.UseSsaoForQuality(0), "AOQuality.Low (0) routes to lightweight SSAO mode");
            Check(!GpuPolicy.UseSsaoForQuality(1), "AOQuality.Medium (1) uses GTAO");
            Check(!GpuPolicy.UseSsaoForQuality(2), "AOQuality.High (2) uses GTAO");
            Check(GpuPolicy.GtaoBoxPassCount(1) == 1, "AOQuality.Medium uses 1 spatial box filter pass");
            Check(GpuPolicy.GtaoBoxPassCount(2) == 2, "AOQuality.High uses 2 spatial box filter passes");

            Check(GpuPolicy.ShouldSkipHTraceObjectMotionPasses(aoActive: true, useSimpleRejection: true, isGameCamera: true),
                "Skip MSAA HTrace object motion passes when LightGreen GTAO SimpleRejection drives Game camera");
            Check(!GpuPolicy.ShouldSkipHTraceObjectMotionPasses(aoActive: false, useSimpleRejection: true, isGameCamera: true),
                "Never skip HTrace object motion passes when LightGreen AO is inactive");
            Check(!GpuPolicy.ShouldSkipHTraceObjectMotionPasses(aoActive: true, useSimpleRejection: false, isGameCamera: true),
                "Never skip HTrace object motion passes without SimpleRejection");
            Check(!GpuPolicy.ShouldSkipHTraceObjectMotionPasses(aoActive: true, useSimpleRejection: true, isGameCamera: false),
                "Never skip HTrace object motion passes on non-Game cameras");

            Check(GpuPolicy.ShouldSuppressScreenSpaceOcclusion(aoActive: true, afterOpaque: true),
                "Suppress global _SCREEN_SPACE_OCCLUSION when LightGreen AfterOpaque AO is active");
            Check(!GpuPolicy.ShouldSuppressScreenSpaceOcclusion(aoActive: false, afterOpaque: true),
                "Do not suppress _SCREEN_SPACE_OCCLUSION when LightGreen AO is inactive");
            Check(!GpuPolicy.ShouldSuppressScreenSpaceOcclusion(aoActive: true, afterOpaque: false),
                "Do not suppress _SCREEN_SPACE_OCCLUSION if AO is not AfterOpaque");
        }

        private static void SkylineEarlyZAndCachePolicy()
        {
            Check(Near(SkyDomeMesh.FarDomeRadius(1000f, 0.3f), 980f),
                "FarDomeRadius places dome at 98% of far clip plane for Early-Z behind terrain");
            Check(SkyDomeMesh.FarDomeRadius(10000f, 0.3f) <= 4000f,
                "FarDomeRadius clamps extreme farClipPlane to 4000 m");
            Check(SkyDomeMesh.FarDomeRadius(0f, 0.3f) > 10f && SkyDomeMesh.FarDomeRadius(float.NaN, 0.3f) > 10f,
                "FarDomeRadius handles invalid/zero farClipPlane safely");
            Check(SkyDomeMesh.FarDomeRadius(5f, 3f) >= 6f,
                "FarDomeRadius stays safely beyond nearClipPlane");

            Check(GpuPolicy.SkylineCacheLimit(crossfading: false, loadPending: false) == 1,
                "Idle skyline pins at most 1 texture in VRAM");
            Check(GpuPolicy.SkylineCacheLimit(crossfading: true, loadPending: false) == 2,
                "Crossfading skyline permits 2 textures in VRAM");
            Check(GpuPolicy.SkylineCacheLimit(crossfading: false, loadPending: true) == 2,
                "Pending async load permits 2 textures in VRAM");

            Check(!GpuPolicy.ShouldReleaseSkylineCache(inHole: true, modEnabled: true, skylineOff: false),
                "Mid-hole F8 toggle keeps skyline texture cached in VRAM");
            Check(GpuPolicy.ShouldReleaseSkylineCache(inHole: false, modEnabled: true, skylineOff: false),
                "Leaving a hole frees skyline VRAM cache");
            Check(GpuPolicy.ShouldReleaseSkylineCache(inHole: true, modEnabled: false, skylineOff: false),
                "Disabling LightGreen in config frees skyline VRAM cache");
            Check(GpuPolicy.ShouldReleaseSkylineCache(inHole: true, modEnabled: true, skylineOff: true),
                "Setting Skyline = Off frees skyline VRAM cache");
        }

        private static void LightingShadowAndVrPolicy()
        {
            Check(!GpuPolicy.AllowAdditionalLightShadow(Biome.City, vr: false, requested: true, intensity: 10f, distSq: 100f, behindOutsideRange: false),
                "City biome disables additional-light shadows (ToonShader has 0 _ADDITIONAL_LIGHT_SHADOWS variants)");
            Check(!GpuPolicy.AllowAdditionalLightShadow(Biome.Forest, vr: true, requested: true, intensity: 10f, distSq: 100f, behindOutsideRange: false),
                "VR disables additional-light shadows");
            Check(!GpuPolicy.AllowAdditionalLightShadow(Biome.Forest, vr: false, requested: true, intensity: 1.0f, distSq: 100f, behindOutsideRange: false),
                "Dim fading light (< 1.5 intensity) cannot claim a shadow slot");
            Check(!GpuPolicy.AllowAdditionalLightShadow(Biome.Forest, vr: false, requested: true, intensity: 10f, distSq: 60f * 60f, behindOutsideRange: false),
                "Distant light (> 50 m) cannot claim a shadow slot");
            Check(!GpuPolicy.AllowAdditionalLightShadow(Biome.Forest, vr: false, requested: true, intensity: 10f, distSq: 400f, behindOutsideRange: true),
                "Light behind camera outside its range cannot claim a shadow slot");
            Check(GpuPolicy.AllowAdditionalLightShadow(Biome.Forest, vr: false, requested: true, intensity: 10f, distSq: 400f, behindOutsideRange: false),
                "Nearby bright desktop light on terrain biome can claim a shadow slot");

            Check(GpuPolicy.IsBehindCameraOutsideRange(Vector3.forward, new Vector3(0f, 0f, -30f), 900f, 10f),
                "Light 30 m behind camera with 10 m range is behind-outside-range");
            Check(!GpuPolicy.IsBehindCameraOutsideRange(Vector3.forward, new Vector3(0f, 0f, -5f), 25f, 10f),
                "Light 5 m behind camera with 10 m range overlaps camera and is kept");
            Check(!GpuPolicy.IsBehindCameraOutsideRange(Vector3.forward, new Vector3(0f, 0f, 30f), 900f, 10f),
                "Light in front of camera is never flagged behind-outside-range");

            Check(GpuPolicy.ItemBoxDaylightScale(0f) == 0f && GpuPolicy.ItemBoxDaylightScale(0.07f) == 0f,
                "Bright daylight disables item box dynamic lights");
            Check(GpuPolicy.ItemBoxDaylightScale(0.25f) == 1f && GpuPolicy.ItemBoxDaylightScale(1f) == 1f,
                "Twilight/night keeps full item box dynamic light intensity");
            float midScale = GpuPolicy.ItemBoxDaylightScale(0.165f);
            Check(midScale > 0.45f && midScale < 0.55f, "Item box daylight fade interpolates smoothly between 0.08 and 0.25");

            GpuPolicy.CapSunShadowOverride(4096, 200f, vr: false, out int dRes, out float dDist);
            Check(dRes == 4096 && Near(dDist, 200f), "Desktop sun shadows keep configured values");
            GpuPolicy.CapSunShadowOverride(4096, 200f, vr: true, out int vrRes, out float vrDist);
            Check(vrRes == 2048 && Near(vrDist, 150f), "VR caps LightGreen sun shadow override at 2048 px / 150 m");
            GpuPolicy.CapSunShadowOverride(0, 0f, vr: true, out int zeroRes, out float zeroDist);
            Check(zeroRes == 0 && zeroDist == 0f, "VR preserves 0 (game default) without forcing override");
            GpuPolicy.CapSunShadowOverride(1024, 100f, vr: true, out int lowRes, out float lowDist);
            Check(lowRes == 1024 && Near(lowDist, 100f), "VR respects user values already below the VR cap");

            Check(GpuPolicy.EffectiveLightPoolSize(24, vr: false) == 24 && GpuPolicy.EffectiveLightPoolSize(24, vr: true) == 12,
                "VR caps LightPool size to 12 while desktop stays 24");
        }

        private static void FootprintBatchPolicy()
        {
            Check(GpuPolicy.FootprintBatchIndex(1f) == 0 && GpuPolicy.FootprintBatchIndex(0f) == 0,
                "Non-negative X scale routes to unflipped footprint batch (0)");
            Check(GpuPolicy.FootprintBatchIndex(-1f) == 1,
                "Negative X scale routes to horizontally flipped footprint batch (1)");

            Vector3 giant = GpuPolicy.FootprintEmitSize(new Vector3(-2.5f, 2.5f, 2.5f), new Vector3(0.4f, 0.4f, 0.4f));
            Check(Near(giant.x, 1f) && Near(giant.y, 1f) && Near(giant.z, 1f),
                "FootprintEmitSize preserves positive magnitudes for mirrored Jumbo Burger footprints");

            Vector3 zeroX = GpuPolicy.FootprintEmitSize(Vector3.zero, new Vector3(0.4f, 0.5f, 0.6f));
            Check(Near(zeroX.x, 0.4f) && Near(zeroX.y, 0.5f) && Near(zeroX.z, 0.6f),
                "FootprintEmitSize matches VfxManager default scale (1,1,1) when localScale.x == 0");

            Check(GpuPolicy.FootprintTrimCount(300, 300) == 0, "At cap trims 0 footprints");
            Check(GpuPolicy.FootprintTrimCount(312, 300) == 12, "Over cap returns exact excess to trim");
            Check(GpuPolicy.FootprintTrimCount(5, 0) == 5, "Zero cap trims all live footprints");
        }

        private static void TireAndDecalGpuPolicy()
        {
            Check(Near(GpuPolicy.TireMinVertexDistance(20f), 0.16f),
                "Default 20 s tire tracks use 0.16 m minimum point spacing");
            Check(Near(GpuPolicy.TireMinVertexDistance(5f), 0.12f),
                "Short tire tracks clamp to 0.12 m minimum spacing floor");
            Check(Near(GpuPolicy.TireMinVertexDistance(120f), 0.30f),
                "Max 120 s tire tracks clamp to 0.30 m spacing ceiling");

            Check(!GpuPolicy.ShouldSkipDecalUpdate(initialized: false, timer: 0f),
                "Uninitialized decal must run frame-1 height snap and Base_Map binding even if timer == 0");
            Check(!GpuPolicy.ShouldSkipDecalUpdate(initialized: true, timer: 2.5f),
                "Actively fading decal updates _Tint and _Erosion_XFactor");
            Check(GpuPolicy.ShouldSkipDecalUpdate(initialized: true, timer: 0f),
                "Settled initialized decal (timer <= 0) skips per-frame Update completely");
        }

        private static void WeatherHudAndFlareGpuPolicy()
        {
            Check(FlakeArt.CrispRadius >= 0.78f && FlakeArt.CrispScaleCompensation < 0.80f,
                "Crisp snowflakes use tighter radius with proportional scale compensation (~40% less quad area)");
            float[] crisp = FlakeArt.Atlas(64, 2, 0.03f, 17);
            float[] soft = FlakeArt.Atlas(64, 2, 0.35f, 29);
            // Verify every 64x64 tile's outer 1-pixel border stays alpha == 0 (zero edge clipping at CrispRadius/SoftRadius).
            bool crispBorderClean = true, softBorderClean = true;
            for (int ty = 0; ty < 2; ty++)
            for (int tx = 0; tx < 2; tx++)
            for (int i = 0; i < 64; i++)
            {
                int x0 = tx * 64, y0 = ty * 64;
                if (crisp[((y0 + 0) * 128 + (x0 + i)) * 4 + 3] > 0f || crisp[((y0 + 63) * 128 + (x0 + i)) * 4 + 3] > 0f ||
                    crisp[((y0 + i) * 128 + (x0 + 0)) * 4 + 3] > 0f || crisp[((y0 + i) * 128 + (x0 + 63)) * 4 + 3] > 0f)
                    crispBorderClean = false;
                if (soft[((y0 + 0) * 128 + (x0 + i)) * 4 + 3] > 0f || soft[((y0 + 63) * 128 + (x0 + i)) * 4 + 3] > 0f ||
                    soft[((y0 + i) * 128 + (x0 + 0)) * 4 + 3] > 0f || soft[((y0 + i) * 128 + (x0 + 63)) * 4 + 3] > 0f)
                    softBorderClean = false;
            }
            Check(crispBorderClean, "Crisp flake atlas keeps 1 px transparent border on all tiles (zero clipping)");
            Check(softBorderClean, "Soft flake atlas keeps 1 px transparent border on all tiles (zero clipping)");

            Check(!GpuPolicy.HasActiveBloomForFlare(0f, 0f, 0f),
                "ScreenSpaceLensFlare stays inactive on non-bloom courses (avoids wasted 16-blit Bloom pyramid)");
            Check(GpuPolicy.HasActiveBloomForFlare(0.7f, 0f, 0f),
                "ScreenSpaceLensFlare runs when course Bloom is active");
            Check(GpuPolicy.HasActiveBloomForFlare(0f, 0.5f, 0f),
                "ScreenSpaceLensFlare runs when night Bloom is active");
            Check(GpuPolicy.HasActiveBloomForFlare(0f, 0f, 0.2f),
                "ScreenSpaceLensFlare runs when photo-filter Bloom is active");
        }

        private static void GpuSweepReviewFixes()
        {
            // Critical #1: URP 17 additional-light shadow tiers use Low (0) / Medium (1), never Custom (-1).
            int spotTier = GpuPolicy.AdditionalLightShadowResolutionTier(isSpot: true);
            int pointTier = GpuPolicy.AdditionalLightShadowResolutionTier(isSpot: false);
            Check(spotTier == 1 && pointTier == 0 && spotTier >= 0 && pointTier >= 0,
                "URP additional-light shadow resolution uses Medium (1) for Spots and Low (0) for Points, never Custom (-1)");

            // Critical #2: Unity ParticleSystem.EmitParams.rotation3D expects negated Euler angles (-euler).
            Vector3 neg = GpuPolicy.FootprintEmitRotation3D(new Vector3(15f, 45f, -30f));
            Check(Near(neg.x, -15f) && Near(neg.y, -45f) && Near(neg.z, 30f),
                "FootprintEmitRotation3D negates Euler angles for Unity ParticleSystem.rotation3D");

            // Important #3: Local child transform composition ignores root runtime negative-X mirroring.
            var childRot = new Quaternion(0f, 0.7071068f, -0.7071068f, 0f);
            var childPos = new Vector3(0.05f, 0.01f, -0.02f);
            GpuPolicy.ComposeChildStep(childPos, childRot, Vector3.zero, Quaternion.identity, Vector3.one,
                out Vector3 composedPos, out Quaternion composedRot);
            Check(Near(composedPos.x, childPos.x) && Near(composedPos.y, childPos.y) && Near(composedPos.z, childPos.z) &&
                  Near(Quaternion.Dot(composedRot, childRot), 1f),
                "ComposeChildStep preserves direct-child local pos/rot unaffected by root negative-X scale");

            // Important #5: Mono frustum culling bypassed in stereo VR to prevent peripheral eye popping.
            Check(GpuPolicy.ShouldFrustumCullTrail(cameraStereoEnabled: false, vrRunning: false),
                "Desktop mono camera runs AraTrail frustum culling");
            Check(!GpuPolicy.ShouldFrustumCullTrail(cameraStereoEnabled: true, vrRunning: false),
                "Stereo camera bypasses mono AraTrail frustum culling");
            Check(!GpuPolicy.ShouldFrustumCullTrail(cameraStereoEnabled: false, vrRunning: true),
                "VR mode bypasses mono AraTrail frustum culling");

            // Important #6: Runtime Harmony optimization patches respect [1. General] Enabled = false.
            Check(GpuPolicy.ShouldRunRuntimePatch(modEnabled: true), "Runtime patches active when Enabled = true");
            Check(!GpuPolicy.ShouldRunRuntimePatch(modEnabled: false), "Runtime patches stand down when Enabled = false");
        }

        private static float SrgbToLinear(float c) =>
            c <= 0.04045f ? c / 12.92f : (float)Math.Pow((c + 0.055f) / 1.055f, 2.4);

        private static float LinearHdrLuma(Color srgb, float energy) =>
            (0.2126f * SrgbToLinear(srgb.r) + 0.7152f * SrgbToLinear(srgb.g) + 0.0722f * SrgbToLinear(srgb.b)) * energy;

        private static void CheckpointScreenReadability()
        {
            TextureArt.CheckpointScreenLook(active: true, darkness: 0f,
                out Color actDayBg, out Color actDayIcon, out float actDayEnergy, out float actPix);
            TextureArt.CheckpointScreenLook(active: true, darkness: 1f,
                out Color actNightBg, out Color actNightIcon, out float actNightEnergy, out _);
            TextureArt.CheckpointScreenLook(active: false, darkness: 0f,
                out Color inactDayBg, out Color inactDayIcon, out float inactDayEnergy, out float inactPix);
            TextureArt.CheckpointScreenLook(active: false, darkness: 1f,
                out Color inactNightBg, out Color inactNightIcon, out float inactNightEnergy, out _);

            // Backgrounds sit in the controlled HDR bloom band (1.0..2.2 on primary channel) so the screen keeps
            // its lush colored glow halo without clipping to white like vanilla's 5.0.
            float actDayBgMax = Math.Max(SrgbToLinear(actDayBg.r), Math.Max(SrgbToLinear(actDayBg.g), SrgbToLinear(actDayBg.b))) * actDayEnergy;
            float actNightBgMax = Math.Max(SrgbToLinear(actNightBg.r), Math.Max(SrgbToLinear(actNightBg.g), SrgbToLinear(actNightBg.b))) * actNightEnergy;
            float inactDayBgMax = Math.Max(SrgbToLinear(inactDayBg.r), Math.Max(SrgbToLinear(inactDayBg.g), SrgbToLinear(inactDayBg.b))) * inactDayEnergy;
            float inactNightBgMax = Math.Max(SrgbToLinear(inactNightBg.r), Math.Max(SrgbToLinear(inactNightBg.g), SrgbToLinear(inactNightBg.b))) * inactNightEnergy;
            Check(actDayBgMax >= 1.2f && actDayBgMax <= 2.0f && actNightBgMax >= 1.0f && actNightBgMax <= 1.6f,
                $"Active checkpoint screen backdrop keeps a soft green bloom halo without white-out (day={actDayBgMax:F2}, night={actNightBgMax:F2})");
            Check(inactDayBgMax >= 1.4f && inactDayBgMax <= 2.2f && inactNightBgMax >= 1.1f && inactNightBgMax <= 1.7f,
                $"Inactive checkpoint screen backdrop keeps a soft red bloom halo without salmon wash (day={inactDayBgMax:F2}, night={inactNightBgMax:F2})");

            // High linear luminance contrast between glowing icon and CRT glass backdrop (stock green was ~1.02:1).
            float actDayContrast = LinearHdrLuma(actDayIcon, actDayEnergy) / LinearHdrLuma(actDayBg, actDayEnergy);
            float actNightContrast = LinearHdrLuma(actNightIcon, actNightEnergy) / LinearHdrLuma(actNightBg, actNightEnergy);
            float inactDayContrast = LinearHdrLuma(inactDayIcon, inactDayEnergy) / LinearHdrLuma(inactDayBg, inactDayEnergy);
            float inactNightContrast = LinearHdrLuma(inactNightIcon, inactNightEnergy) / LinearHdrLuma(inactNightBg, inactNightEnergy);
            Check(actDayContrast >= 3.0f && actNightContrast >= 3.5f,
                $"Active checkpoint icon contrast stays high (day={actDayContrast:F1}x, night={actNightContrast:F1}x)");
            Check(inactDayContrast >= 6.0f && inactNightContrast >= 8.0f,
                $"Inactive checkpoint icon contrast stays high (day={inactDayContrast:F1}x, night={inactNightContrast:F1}x)");

            // Hues remain unmistakably emerald green (active) and ruby red (inactive), with bright HDR icons.
            Check(actDayBg.g > actDayBg.r * 3f && actDayBg.g > actDayBg.b * 2f && Near(actDayBg.a, 1f),
                "Active checkpoint screen backdrop keeps saturated green hue");
            Check(inactDayBg.r > inactDayBg.g * 3f && inactDayBg.r > inactDayBg.b * 3f && Near(inactDayBg.a, 1f),
                "Inactive checkpoint screen backdrop keeps saturated red hue");
            Check(LinearHdrLuma(actNightIcon, actNightEnergy) >= 2.5f && LinearHdrLuma(inactNightIcon, inactNightEnergy) >= 2.3f,
                "Both checkpoint icons stay brightly luminous at night");

            // Night deepens the screen slightly compared to daylight, and out-of-range darkness clamps cleanly.
            Check(actNightEnergy < actDayEnergy && actNightBg.g < actDayBg.g && inactNightBg.r < inactDayBg.r,
                "Nighttime trims screen energy and deepens CRT glass compared to daylight");
            TextureArt.CheckpointScreenLook(active: true, darkness: -1f, out Color clampLowBg, out _, out float clampLowE, out _);
            TextureArt.CheckpointScreenLook(active: true, darkness: 2f, out Color clampHighBg, out _, out float clampHighE, out _);
            Check(Near(clampLowBg.g, actDayBg.g) && Near(clampLowE, actDayEnergy) &&
                  Near(clampHighBg.g, actNightBg.g) && Near(clampHighE, actNightEnergy),
                "Darkness clamps cleanly to [0, 1]");

            // Both active and inactive icons share the sharper 40-step pixelization grid.
            Check(Near(actPix, 40f) && Near(inactPix, 40f),
                "Active checkpoint screen sharpens pixelization to match inactive (40)");
        }

        private static void HiddenMetadataFileFilter()
        {
            Check(SafeFile.IsHiddenOrMetadataFile("._elite color 400.cube"),
                "macOS AppleDouble .cube resource fork is ignored");
            Check(SafeFile.IsHiddenOrMetadataFile("._sky_16k.png"),
                "macOS AppleDouble skyline resource fork is ignored");
            Check(SafeFile.IsHiddenOrMetadataFile(".DS_Store"),
                "Hidden dotfiles are ignored");
            Check(SafeFile.IsHiddenOrMetadataFile("") && SafeFile.IsHiddenOrMetadataFile(null) && SafeFile.IsHiddenOrMetadataFile("   "),
                "Empty/null/whitespace filenames are ignored");
            Check(!SafeFile.IsHiddenOrMetadataFile("elite color 400.cube"),
                "Normal .cube filename is accepted");
            Check(!SafeFile.IsHiddenOrMetadataFile("Film.v1.2.cube"),
                "Dotted version .cube filename is accepted");
            Check(!SafeFile.IsHiddenOrMetadataFile("meow_16k.png"),
                "Normal custom skyline filename is accepted");
        }

        private static void FolderGuideFiles()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "LightGreen-guide-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                bool created = SafeFile.EnsureGuide(tmp, SafeFile.GuideFileName, FilterStore.GuideText);
                string guidePath = Path.Combine(tmp, SafeFile.GuideFileName);
                Check(created && File.Exists(guidePath), "EnsureGuide writes HOW_TO_USE.txt when missing");
                string written = File.ReadAllText(guidePath);
                Check(written.Contains(".cube") && written.Contains("F11") && written.Contains("96 MB"),
                    "Filter folder guide covers .cube format, F11 cycling, and 96 MB limit");

                // Existing user-edited guide must not be overwritten.
                File.WriteAllText(guidePath, "custom user note");
                bool createdAgain = SafeFile.EnsureGuide(tmp, SafeFile.GuideFileName, FilterStore.GuideText);
                Check(!createdAgain && File.ReadAllText(guidePath) == "custom user note",
                    "EnsureGuide leaves an existing guide file untouched");
            }
            finally
            {
                if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
            }

            string skyGuide = SkyDomeMesh.SkylineGuideText;
            Check(skyGuide.Contains("Poly Haven") && skyGuide.Contains("polyhaven.com") &&
                  skyGuide.Contains("ambientCG") && skyGuide.Contains("ambientcg.com"),
                "Skyline folder guide recommends Poly Haven and ambientCG with links");
            Check(skyGuide.Contains("2:1") && skyGuide.Contains("4:1") && skyGuide.Contains("128 MB") && skyGuide.Contains("16K"),
                "Skyline folder guide covers 2:1/4:1 aspect ratios, 128 MB limit, and 16K support");
        }

        private static void PlanarWaterReflectionMath()
        {
            // Quality & VR tier resolution + screen clamping.
            PlanarQualitySpec qOff = PlanarReflectionMath.ResolveQuality(0, vr: false, 1920, 1080);
            PlanarQualitySpec qLow = PlanarReflectionMath.ResolveQuality(1, vr: false, 1920, 1080);
            PlanarQualitySpec qMed = PlanarReflectionMath.ResolveQuality(2, vr: false, 1921, 1081);
            PlanarQualitySpec qHigh = PlanarReflectionMath.ResolveQuality(3, vr: false, 1920, 1080);
            PlanarQualitySpec qVr = PlanarReflectionMath.ResolveQuality(3, vr: true, 1920, 1080);
            PlanarQualitySpec qTiny = PlanarReflectionMath.ResolveQuality(2, vr: false, 0, -10, maxTextureSize: 8192);
            PlanarQualitySpec qHuge = PlanarReflectionMath.ResolveQuality(3, vr: false, 20000, 12000, maxTextureSize: 8192);

            Check(!qOff.Enabled && qOff.MaxPlanarGroups == 0, "Quality Off disables planar cameras");
            Check(qLow.Enabled && qLow.Downscale == 4 && qLow.MaxPlanarGroups == 1 && !qLow.RenderShadows && qLow.Width == 480 && qLow.Height == 270,
                "Quality Low resolves to quarter-res, 1 plane, no reflection shadows");
            Check(qMed.Enabled && qMed.Downscale == 2 && qMed.MaxPlanarGroups == 2 && !qMed.RenderShadows && qMed.Width == 961 && qMed.Height == 541,
                "Quality Medium resolves to half-res (ceil rounding matching ValidateRenderTexture), 2 planes, no shadows");
            Check(qHigh.Enabled && qHigh.Downscale == 1 && qHigh.MaxPlanarGroups == 2 && qHigh.RenderShadows && qHigh.Width == 1920 && qHigh.Height == 1080,
                "Quality High resolves to full-res, 2 planes, shadows enabled");
            Check(!qVr.Enabled && qVr.MaxPlanarGroups == 0, "VR forces planar reflection cameras off even on High");
            Check(qTiny.Width == 1 && qTiny.Height == 1 && qHuge.Width == 8192 && qHuge.Height == 8192,
                "Degenerate and oversized screen dimensions clamp safely to [1, maxTextureSize]");

            // Horizontal reflection matrix properties.
            Matrix4x4 r = PlanarReflectionMath.BuildHorizontalReflectionMatrix(5f);
            Matrix4x4 rr = r * r;
            bool isIdentity = true;
            for (int row = 0; row < 4; row++)
                for (int col = 0; col < 4; col++)
                    if (!Near(rr[row, col], row == col ? 1f : 0f)) isIdentity = false;
            float det = r.m00 * r.m11 * r.m22 * r.m33;
            Check(isIdentity && Near(det, -1f) && Near(r.m11, -1f) && Near(r.m13, 10f),
                "Reflection matrix is an involution (R^2 = I) with determinant -1");

            Vector3 onPlane = r.MultiplyPoint3x4(new Vector3(3f, 5f, -2f));
            Vector3 abovePlane = r.MultiplyPoint3x4(new Vector3(3f, 8f, -2f));
            Vector3 mirrored = PlanarReflectionMath.MirrorPosition(new Vector3(1f, 8f, -4f), 5f);
            Check(Near(onPlane.x, 3f) && Near(onPlane.y, 5f) && Near(onPlane.z, -2f), "Points on y=H stay fixed");
            Check(Near(abovePlane.x, 3f) && Near(abovePlane.y, 2f) && Near(abovePlane.z, -2f), "Points above y=H mirror across y=H");
            Check(Near(mirrored.x, 1f) && Near(mirrored.y, 2f) && Near(mirrored.z, -4f), "MirrorPosition reflects Y across y=H");

            // Oblique clip plane + grazing / below-plane guards (pure managed translation matrix: no Unity ECalls).
            Matrix4x4 camView = Matrix4x4.identity;
            camView.m03 = 0f;
            camView.m13 = -10f;
            camView.m23 = 10f;
            Matrix4x4 view = camView * r;
            Check(!PlanarReflectionMath.TryCalculateObliqueClipPlane(view, planeY: 10f, cameraY: 10f, clipOffset: 0.05f, out _),
                "Oblique clip plane skips when cameraY == planeY");
            Check(!PlanarReflectionMath.TryCalculateObliqueClipPlane(view, planeY: 10f, cameraY: 10.03f, clipOffset: 0.05f, out _),
                "Oblique clip plane skips within 0.05 m grazing clearance");
            Check(PlanarReflectionMath.TryCalculateObliqueClipPlane(view, planeY: 2f, cameraY: 10f, clipOffset: 0.05f, out Vector4 clip),
                "Oblique clip plane succeeds when camera is comfortably above water");
            float normLen = Mathf.Sqrt(clip.x * clip.x + clip.y * clip.y + clip.z * clip.z);
            Check(Mathf.Abs(normLen - 1f) < 1e-4f && !float.IsNaN(clip.w) && !float.IsInfinity(clip.w),
                "Oblique clip plane has unit normal and finite offset");

            // Elevation clustering, priority scoring, planar top-slice vs SSPR bottom-slice partitioning.
            var candidates = new List<PlaneCandidate>
            {
                new PlaneCandidate { Height = 0.0f, BoundsCenter = new Vector3(0f, 0f, 10f), BoundsSize = new Vector3(40f, 1f, 40f), Visible = true },  // big ocean (score high)
                new PlaneCandidate { Height = 0.15f, BoundsCenter = new Vector3(15f, 0.15f, 12f), BoundsSize = new Vector3(10f, 1f, 10f), Visible = true }, // coplanar within 0.25m
                new PlaneCandidate { Height = 4.0f, BoundsCenter = new Vector3(0f, 4f, 15f), BoundsSize = new Vector3(12f, 1f, 12f), Visible = true },  // mid pond
                new PlaneCandidate { Height = 9.0f, BoundsCenter = new Vector3(0f, 9f, 50f), BoundsSize = new Vector3(6f, 1f, 6f), Visible = true },    // far overflow pond
                new PlaneCandidate { Height = 15.0f, BoundsCenter = new Vector3(0f, 15f, 10f), BoundsSize = new Vector3(20f, 1f, 20f), Visible = true }, // above camera -> -1
                new PlaneCandidate { Height = 1.0f, BoundsCenter = new Vector3(0f, 1f, -50f), BoundsSize = new Vector3(20f, 1f, 20f), Visible = false }, // culled -> -1
            };
            var slots = new List<PlanarSlot>();
            var ssprHeights = new List<float>();
            var assigned = new int[candidates.Count];
            PlanarReflectionMath.GroupAndAssignSlices(
                candidates, new Vector3(0f, 12f, 0f), maxPlanarGroups: 2, allowSsprOverflow: true,
                totalSlices: 32, elevationTolerance: 0.25f, slots, ssprHeights, assigned, out int ssprCount);

            Check(slots.Count == 2 && slots[0].SliceIndex == 31 && slots[1].SliceIndex == 30,
                "Top 2 elevation groups take planar slices 31 and 30");
            Check(assigned[0] == 31 && assigned[1] == 31,
                "Coplanar planes within 0.25 m share planar slice 31");
            Check(assigned[2] == 30 && assigned[3] == 0 && ssprCount == 1 && ssprHeights.Count == 1 && Near(ssprHeights[0], 9.0f),
                "Second elevation takes slice 30 and third overflows cleanly to SSPR slice 0 with representative height");
            Check(assigned[4] == -1 && assigned[5] == -1,
                "Above-camera and frustum-culled planes always receive slice -1");

            // Overflow cluster representative height must reflect largest-area plane, not last-iterated plane.
            var overflowCluster = new List<PlaneCandidate>
            {
                new PlaneCandidate(1.0f, new Vector3(0f, 1f, 30f), new Vector3(80f, 1f, 80f), true),   // large lake at y=1.0
                new PlaneCandidate(1.24f, new Vector3(5f, 1.24f, 32f), new Vector3(4f, 1f, 4f), true), // small pond at y=1.24 appended after
            };
            var overflowAssigned = new int[2];
            PlanarReflectionMath.GroupAndAssignSlices(
                overflowCluster, new Vector3(0f, 12f, 0f), maxPlanarGroups: 0, allowSsprOverflow: true,
                totalSlices: 32, elevationTolerance: 0.25f, slots, ssprHeights, overflowAssigned, out int clusterSspr);
            Check(clusterSspr == 1 && ssprHeights.Count == 1 && Near(ssprHeights[0], 1.0f),
                "Overflow SSPR cluster height uses largest-area representative plane rather than iteration order");

            // Overflow policy when in-game SSR is Off.
            PlanarReflectionMath.GroupAndAssignSlices(
                candidates, new Vector3(0f, 12f, 0f), maxPlanarGroups: 2, allowSsprOverflow: false,
                totalSlices: 32, elevationTolerance: 0.25f, slots, ssprHeights, assigned, out int ssprOffCount);
            Check(ssprOffCount == 0 && ssprHeights.Count == 0 && assigned[3] == -1 && assigned[0] == 31 && assigned[2] == 30,
                "When in-game SSR is Off, overflow planes receive -1 and SSPR dispatch count is 0");

            // 40 distinct visible elevations never overflow 32 slices or collide with planar slices 31/30.
            var many = new List<PlaneCandidate>(40);
            for (int i = 0; i < 40; i++)
                many.Add(new PlaneCandidate { Height = i * 1.0f, BoundsCenter = new Vector3(0f, i, 20f + i), BoundsSize = new Vector3(5f, 1f, 5f), Visible = true });
            var manyAssigned = new int[40];
            PlanarReflectionMath.GroupAndAssignSlices(
                many, new Vector3(0f, 100f, 0f), maxPlanarGroups: 2, allowSsprOverflow: true,
                totalSlices: 32, elevationTolerance: 0.25f, slots, ssprHeights, manyAssigned, out int manySspr);
            int negCount = 0;
            bool validRange = true;
            for (int i = 0; i < manyAssigned.Length; i++)
            {
                int s = manyAssigned[i];
                if (s == -1) negCount++;
                else if (s < 0 || s >= 32) validRange = false;
            }
            Check(slots.Count == 2 && manySspr == 30 && ssprHeights.Count == 30 && negCount == 8 && validRange,
                "40 visible elevations cap cleanly at 2 planar (31..30) + 30 SSPR (0..29) and -1 for the rest");

            // Mirrored camera transform axes (proper upright rotation matching horizontal mirror without 180-deg roll).
            Vector3 downFwd = new Vector3(0f, -0.5f, 0.8660254f);
            Vector3 downUp = new Vector3(0f, 0.8660254f, 0.5f);
            Check(PlanarReflectionMath.TryGetMirroredAxes(downFwd, downUp, out Vector3 reflFwd, out Vector3 reflUp),
                "TryGetMirroredAxes succeeds for pitched gameplay camera");
            Vector3 reflRight = Vector3.Cross(reflUp, reflFwd);
            Check(Near(reflFwd.x, 0f) && Near(reflFwd.y, 0.5f) && Near(reflFwd.z, 0.8660254f) &&
                  Near(reflUp.x, 0f) && Near(reflUp.y, 0.8660254f) && Near(reflUp.z, -0.5f) &&
                  Near(reflRight.x, 1f) && Near(reflRight.y, 0f) && Near(reflRight.z, 0f) &&
                  Mathf.Abs(Vector3.Dot(reflFwd, reflUp)) < 1e-4f,
                "Mirrored camera axes pitch upward while staying upright (+Y) with right axis preserved");
            Check(!PlanarReflectionMath.TryGetMirroredAxes(Vector3.zero, Vector3.up, out _, out _),
                "TryGetMirroredAxes rejects zero forward vector");

            // Owned resultRenderTexture & downscale override retention across graphics settings changes.
            Check(PlanarReflectionMath.ShouldRetainOwnedResultRt(ssprExists: true, ssprEnabled: false, sameRenderTextureReference: true),
                "Unrelated graphics setting change while in-game SSR stays Off retains owned resultRenderTexture");
            Check(!PlanarReflectionMath.ShouldRetainOwnedResultRt(ssprExists: true, ssprEnabled: true, sameRenderTextureReference: true),
                "Enabling in-game SSR hands off resultRenderTexture ownership to vanilla SSPR");
            Check(!PlanarReflectionMath.ShouldRetainOwnedResultRt(ssprExists: true, ssprEnabled: false, sameRenderTextureReference: false),
                "Detached resultRenderTexture reference is not retained");
            Check(!PlanarReflectionMath.ShouldClearDownscaleOverride(ssprExists: true, ssprEnabled: false) &&
                  PlanarReflectionMath.ShouldClearDownscaleOverride(ssprExists: true, ssprEnabled: true),
                "Downscale override clears only when vanilla UpdateQuality rewrites downscale (sspr.enabled == true)");

            // _ReflectionFade strength curve under Off vs Active planar modes.
            Check(Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 1f, planarActive: false), 0.25f),
                "Planar Off at strength 1 preserves stock _ReflectionFade verbatim");
            Check(Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 0f, planarActive: false), 0f) &&
                  Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 2f, planarActive: false), 0.90f),
                "Planar Off scales smoothly from 0 to 0.90 across strength 0..2");
            Check(Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 0f, planarActive: true), 0.25f) &&
                  Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 1f, planarActive: true), 0.55f) &&
                  Near(PlanarReflectionMath.ComputeReflectionFade(0.25f, 2f, planarActive: true), 0.90f),
                "Planar On lifts default strength 1 to 0.55, with 0 = stock and 2 = 0.90");
            float nanFade = PlanarReflectionMath.ComputeReflectionFade(0.25f, float.NaN, planarActive: true);
            float hiFade = PlanarReflectionMath.ComputeReflectionFade(0.25f, 99f, planarActive: true);
            float loFade = PlanarReflectionMath.ComputeReflectionFade(0.25f, -5f, planarActive: false);
            Check(!float.IsNaN(nanFade) && nanFade >= 0f && nanFade <= 1f && Near(hiFade, 0.90f) && Near(loFade, 0f),
                "Invalid/out-of-range WaterReflectionStrength clamps safely");

            // URP 17 reflection camera type & renderer routing (prevents leaking passes onto unexecuted Renderer 1).
            Check(PlanarReflectionMath.ResolveReflectionCameraType(hasSecondaryRenderer: true) == CameraType.Game,
                "Secondary renderer uses CameraType.Game so URP honours UniversalAdditionalCameraData and clears Renderer 1");
            Check(PlanarReflectionMath.ResolveReflectionCameraType(hasSecondaryRenderer: false) == CameraType.Reflection,
                "Fallback without Secondary renderer uses CameraType.Reflection so HTraceAO skips it on Renderer 0");
            Check(PlanarReflectionMath.UsesAdditionalCameraDataRenderer(CameraType.Game) &&
                  PlanarReflectionMath.UsesAdditionalCameraDataRenderer(CameraType.VR) &&
                  !PlanarReflectionMath.UsesAdditionalCameraDataRenderer(CameraType.Reflection) &&
                  !PlanarReflectionMath.UsesAdditionalCameraDataRenderer(CameraType.Preview),
                "Only Game and VR cameras execute UniversalAdditionalCameraData.scriptableRenderer in URP");

            // Skyline camera guard: allow reflection camera and main game camera, reject auxiliary Game cameras (e.g. TV camera).
            Check(PlanarReflectionMath.ShouldRecordSkylineForCamera(isReflectionCamera: true, CameraType.Game, hasMainCamera: true, isMainCamera: false),
                "Skyline pass records for LightGreen's reflection camera even though it is not GameManager.Camera");
            Check(PlanarReflectionMath.ShouldRecordSkylineForCamera(isReflectionCamera: true, CameraType.Reflection, hasMainCamera: true, isMainCamera: false),
                "Skyline pass records for fallback Reflection camera");
            Check(PlanarReflectionMath.ShouldRecordSkylineForCamera(isReflectionCamera: false, CameraType.Game, hasMainCamera: true, isMainCamera: true),
                "Skyline pass records for main game camera");
            Check(!PlanarReflectionMath.ShouldRecordSkylineForCamera(isReflectionCamera: false, CameraType.Game, hasMainCamera: true, isMainCamera: false),
                "Skyline pass skips auxiliary Game cameras such as DrivingRangeStaticCamera");
            Check(!PlanarReflectionMath.ShouldRecordSkylineForCamera(isReflectionCamera: false, CameraType.Reflection, hasMainCamera: false, isMainCamera: false),
                "Skyline pass skips foreign non-Game cameras");

            // Oblique culling preflight: avoid URP RenderSingleCamera early-return that leaves passes un-cleared.
            Check(PlanarReflectionMath.ResolvePlanarProjectionAction(true, true, true, true) == PlanarProjectionAction.UseOblique,
                "Valid finite cullable oblique projection is used");
            Check(PlanarReflectionMath.ResolvePlanarProjectionAction(true, true, false, true) == PlanarProjectionAction.UseBase,
                "Uncullable oblique projection falls back to cullable base projection");
            Check(PlanarReflectionMath.ResolvePlanarProjectionAction(true, false, false, true) == PlanarProjectionAction.UseBase,
                "Non-finite oblique projection falls back to cullable base projection");
            Check(PlanarReflectionMath.ResolvePlanarProjectionAction(false, false, false, true) == PlanarProjectionAction.UseBase,
                "Skipped oblique projection uses cullable base projection");
            Check(PlanarReflectionMath.ResolvePlanarProjectionAction(true, true, false, false) == PlanarProjectionAction.SkipRender &&
                  PlanarReflectionMath.ResolvePlanarProjectionAction(false, false, false, false) == PlanarProjectionAction.SkipRender,
                "Uncullable base projection skips Render() so URP never abandons enqueued passes");
        }

        private static void BallTrailColorLogic()
        {
            // 1. Default color is LightGreen mint (#A8DCABFF)
            Check(BallTrailColorMath.SameColor(BallTrailColorMath.DefaultColor, new Color(168f / 255f, 220f / 255f, 171f / 255f, 1f)),
                "DefaultColor matches LightGreen #A8DCABFF");

            // 2. SanitizeColor preserves valid sRGB and clamps NaN / Infinity / out-of-range
            Color exact = new Color(0.25f, 0.5f, 0.75f, 0.8f);
            Check(BallTrailColorMath.SameColor(BallTrailColorMath.SanitizeColor(exact), exact),
                "SanitizeColor preserves exact valid RGBA");
            Color bad = BallTrailColorMath.SanitizeColor(new Color(float.NaN, -0.5f, 2.5f, float.PositiveInfinity));
            Check(BallTrailColorMath.SameColor(bad, new Color(1f, 0f, 1f, 1f)),
                "SanitizeColor replaces NaN/Infinity with 1 and clamps out-of-range channels to [0, 1]");

            // 3. Override eligibility truth table (Enabled + OwnOnly + OverrideTeam)
            Check(!BallTrailColorMath.ShouldOverride(enabled: false, ownOnly: false, isLocalBall: true, overrideTeam: true, hasTeamColor: false),
                "disabled toggle never overrides");
            Check(BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: false, isLocalBall: false, overrideTeam: false, hasTeamColor: false),
                "enabled color overrides non-local neutral ball when OwnOnly is false");
            Check(!BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: true, isLocalBall: false, overrideTeam: false, hasTeamColor: false),
                "OwnOnly=true skips other players' balls");
            Check(BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: true, isLocalBall: true, overrideTeam: false, hasTeamColor: false),
                "OwnOnly=true overrides local player's neutral ball");
            Check(!BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: false, isLocalBall: true, overrideTeam: false, hasTeamColor: true),
                "OverrideTeam=false leaves team-colored balls unchanged");
            Check(BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: false, isLocalBall: false, overrideTeam: true, hasTeamColor: true),
                "OverrideTeam=true overrides team-colored balls");
            Check(!BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: true, isLocalBall: false, overrideTeam: true, hasTeamColor: true) &&
                  BallTrailColorMath.ShouldOverride(enabled: true, ownOnly: true, isLocalBall: true, overrideTeam: true, hasTeamColor: true),
                "OwnOnly=true + OverrideTeam=true overrides only local player's team ball");

            // 4. Byte-accurate SameColor comparison
            Check(BallTrailColorMath.SameColor(new Color(0.5f, 0.25f, 0.75f, 1f), new Color(0.5f, 0.25f, 0.75f, 1f)),
                "SameColor returns true for identical colors");
            Check(!BallTrailColorMath.SameColor(new Color(100f / 255f, 0f, 0f, 1f), new Color(101f / 255f, 0f, 0f, 1f)),
                "SameColor detects 1/255 channel difference");

            // 5. Team-update live-particle revert & degraded TeamPatch hook safety
            Check(BallTrailColorMath.ShouldRetintLiveParticlesToStock(wasOverridden: true, nowOverridden: false),
                "team update reverting an overridden trail must retint alive particles back to stock");
            Check(!BallTrailColorMath.ShouldRetintLiveParticlesToStock(wasOverridden: true, nowOverridden: true) &&
                  !BallTrailColorMath.ShouldRetintLiveParticlesToStock(wasOverridden: false, nowOverridden: false),
                "team update does not spuriously retint when override remains active or was never active");
            Check(BallTrailColorMath.ShouldTrackAtInit(teamHookLive: true) &&
                  !BallTrailColorMath.ShouldTrackAtInit(teamHookLive: false),
                "when TeamPatch is unavailable, defer tracking past Initialize so Awake White never overwrites Start team color");

            // 6. Duration math (BallTrailSeconds: 0..15 s, vanilla 0.75 s, 0 = hidden)
            Check(Near(BallTrailColorMath.SanitizeSeconds(float.NaN), BallTrailColorMath.VanillaSeconds) &&
                  Near(BallTrailColorMath.SanitizeSeconds(float.PositiveInfinity), BallTrailColorMath.VanillaSeconds) &&
                  Near(BallTrailColorMath.SanitizeSeconds(-3f), BallTrailColorMath.MinSeconds) &&
                  Near(BallTrailColorMath.SanitizeSeconds(99f), BallTrailColorMath.MaxSeconds) &&
                  Near(BallTrailColorMath.SanitizeSeconds(2.5f), 2.5f),
                "SanitizeSeconds handles NaN/Infinity and clamps to [0, 15]");
            Check(BallTrailColorMath.IsVanillaDuration(0.75f) &&
                  !BallTrailColorMath.IsVanillaDuration(0.74f) &&
                  !BallTrailColorMath.IsVanillaDuration(0.76f) &&
                  !BallTrailColorMath.IsVanillaDuration(0f) &&
                  !BallTrailColorMath.IsVanillaDuration(5f),
                "IsVanillaDuration matches 0.75 s only");
            Check(BallTrailColorMath.IsHiddenDuration(0f) &&
                  BallTrailColorMath.IsHiddenDuration(0.004f) &&
                  !BallTrailColorMath.IsHiddenDuration(0.05f) &&
                  !BallTrailColorMath.IsHiddenDuration(0.75f),
                "IsHiddenDuration detects 0 s hide threshold cleanly");
            Check(BallTrailColorMath.SameSeconds(1.5f, 1.5002f) &&
                  !BallTrailColorMath.SameSeconds(1.5f, 1.51f),
                "SameSeconds compares within 1 ms tolerance");
            Check(BallTrailColorMath.TargetMaxParticles(1000, 0.75f) == 1000 &&
                  BallTrailColorMath.TargetMaxParticles(1000, 15f) == BallTrailColorMath.MaxParticlesCap &&
                  BallTrailColorMath.TargetMaxParticles(3000, 15f) == 3000,
                "TargetMaxParticles preserves stock minimum and caps long-duration scaling at 2048");
            Check(Near(BallTrailColorMath.RescaleRemainingLife(0.5f, 1f, 4f), 2f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(5f, 10f, 0.5f), 0.25f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(0.5f, 1f, 0f), 0f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(-1f, 1f, 2f), 0f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(2f, 1f, 4f), 4f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(float.NaN, 1f, 2f), 0f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(0.5f, float.NaN, 2f), 0.5f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(0.5f, 1f, float.PositiveInfinity), 0f) &&
                  Near(BallTrailColorMath.RescaleRemainingLife(5f, 0f, 2f), 2f),
                "RescaleRemainingLife preserves fade progress and handles edge values safely");
            Check(BallTrailColorMath.ShouldResetEmitterOnUnhide(wasHidden: true, isPlaying: true) &&
                  !BallTrailColorMath.ShouldResetEmitterOnUnhide(wasHidden: true, isPlaying: false) &&
                  !BallTrailColorMath.ShouldResetEmitterOnUnhide(wasHidden: false, isPlaying: true),
                "ShouldResetEmitterOnUnhide resets rateOverDistance emitter only when unhiding a playing system");
        }
    }
}
