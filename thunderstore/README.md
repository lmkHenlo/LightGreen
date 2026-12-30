# LightGreen

[![license](https://img.shields.io/badge/license-MIT--0-blue.svg?style=flat-square)](https://github.com/lmkHenlo/LightGreen/blob/master/LICENSE)

Lighting, atmosphere, weather and photo filters for Super Battle Golf that keep its cel-shaded look.

Version 0.6.2, tested on Super Battle Golf 1.5.1-868 with BepInEx 5.4.23.5.

LightGreen changes how the game looks for you, using the game's own shaders and effects so it keeps the bright cel-shaded style:

- **Time of day.** **F9** steps through Dawn, Morning, Noon, Golden hour, Sunset, Blue hour and Night, and back to the hole's own. The sun moves, and the sky, light, haze and water follow, blending over a few seconds. Only you see it.
- **Custom 2D skylines.** Optional custom equirectangular sky domes (`Off` by default): drop any 2:1 full-sphere or 4:1 upper-hemisphere `.jpg`/`.png` panorama into `BepInEx/config/LightGreen.skies/` and press **I** (**Shift+I** reverses) to crossfade smoothly between your installed skylines and the vanilla sky.
- **Colour and atmosphere.** Each biome gets its own slight colour grading, distant terrain fades toward the horizon colour, and shadows lean toward the biome's hue: cool in Snow, warm in Desert. Players and their cosmetics keep their colours.
- **Water, ice and shadows.** Sun highlights on water that follow the time of day, fixed vanilla water reflections (no more reflection swapping when panning across water), optional true mirrored planar water reflections (`[8. Quality] WaterReflectionQuality`), more sparkle on snow, and sharper sun shadows (at least 4096 px) that reach further: out to 200 m when the game's own distance is shorter.
- **Ambient occlusion** on every course: soft shading under carts and benches, at the foot of posts, trees and walls, and in corners. Open grass stays even.
- **Light from effects.** Explosions, shield breaks, muzzle flashes, beams, camera flashes, armed mines and item boxes (at twilight/night) light their surroundings (the biggest nearby explosions with shadows); fireballs, trails, burning players, shields, railgun charges, switcheroo tethers, rocket thrusters, lava geysers and golf cart headlights, tail lights and brake lights carry moving lights. The Thunderstorm item's strikes light where they land and flicker.
- **Night.** A moon where the moonlight comes from, and brighter stars (`[6. Lighting & Night] Stars`) that come out late at dusk. Balls glow evenly, your own the brightest. On City holes made dark with F9, building windows and vehicle lights glow, lampposts light the street, bright lights bloom, and the horizon has a faint warm glow.
- **Weather & trails.** Footprints on snow, sand, dirt paths and volcanic ash/lava roads last longer (45 seconds) and show as surface-matched shadow dents; golf cart tire tracks (20 seconds) linger longer too, explosion scorch marks match vanilla by default (5 seconds; adjustable up to 180), and airborne golf ball trails can be customized with any colour (with a live colour picker in ReConfig, own-ball-only and team-override toggles) and duration (`0–15` seconds, `0.75` vanilla default, `0` hidden). Rain, cartoon rain or snow (off by default; **F10** steps clear, rain, cartoon rain, snow): rain brings streaks, splashes and a grey overcast sky with thicker cloud; cartoon rain brings bold white streaks and a soft blue mist; snow brings soft, round cartoon flakes, a few big ones drifting past the camera, a bright, pale blue sky and slightly colder colours.
- **Lens effects.** A lens flare toward a low sun, a miniature (tilt-shift) look for the hole overview flyover, and depth of field in photo mode. Vignette and chromatic aberration are there too, off by default.
- **Photo filters.** 48 built-in photo filters (monochrome, film, cinema, golden hour, cross-process, creative and colour-blindness looks), stepped through with **F11**, on top of the rest of the look. Your own `.cube` LUTs work too. The HUD isn't filtered.
- **HUD sizes.** Each part of the HUD (progress bar, wind, markers, item bar, power meter, chat, scoreboard, name tags and more) has its own size from 0 (hidden) to 100 %.
- **F8** steps between LightGreen on, HUD only, off, on with no HUD, and off with no HUD (**Shift+F8** goes back).

## Table of Contents

- [Install](#install)
- [Usage](#usage)
- [Notes](#notes)
- [Maintainers](#maintainers)
- [Contributing](#contributing)
- [License](#license)

## Install

### Dependencies

- [BepInEx 5](https://github.com/BepInEx/BepInEx) for Windows x64 (`BepInEx-BepInExPack-5.4.2305`, installed for you by mod managers).
- Super Battle Golf 1.5.1-868 (Unity 6000.3.27f2).
- **Client-side only.** Only you need the mod. It works in any lobby, whoever hosts, and other players see no difference.

### With a mod manager

Install `LightGreen` with r2modman or another Thunderstore mod manager.

### By hand

Copy `LightGreen.dll` into the game's BepInEx plugins folder:

```
Super Battle Golf/
└── BepInEx/
    └── plugins/
        └── LightGreen/
            └── LightGreen.dll
```

## Usage

1. Start a hole. LightGreen is on from the start.
2. Press **F9** to change the time of day, **F8** to step views (on, HUD only, off, on no HUD, off no HUD; **Shift+F8** goes back), **F10** to step the weather (clear, rain, cartoon rain, snow), **I** to step through custom 2D skylines in `LightGreen.skies` (**Shift+I** goes back), **F11** to step through the photo filters (**Shift+F11** goes back), and **P** to save a clean HUD-free PNG screenshot to `Pictures/Super Battle Golf/`. Each key says what it changed with a line in the game's chat box ("LightGreen: Filter: Noir", like a player's message), seen only by you; `[1. General] Notices` moves it to the top-left corner or turns it off.
3. Change anything else in `BepInEx/config/com.lightgreen.cfg` (in r2modman: **Config editor**; in-game config overlays such as ReConfig or ConfigurationManager also show readable display names, `%` sliders for `[9. HUD]`, and a live colour picker for `BallTrailColor`). Existing config files from earlier releases migrate automatically into the numbered sections on first launch (a one-time backup is saved as `com.lightgreen.cfg.v052.bak`), and plain-text `HOW_TO_USE.txt` guides are created in `BepInEx/config/LightGreen.filters/` and `BepInEx/config/LightGreen.skies/` without overwriting edits. The config file is reloaded within a second when you save it, so you can tune while you play. For example, to turn rain on:

```ini
[4. Weather & Trails]
Rain = 1
```

| Section / Key | Default | What it does |
|---|---|---|
| `[1. General]` `Enabled` | `true` | `false` turns LightGreen off: the game looks exactly as it does without the mod. |
| `[1. General]` `Notices` | `Chat` | Where LightGreen says what a key or a config edit changed. `Chat`: a line in the game's chat box, seen only by you (with no chat box, the top-left corner). `Screen`: the top-left corner. `Off`: nowhere. |
| `[1. General]` `NoticeDelay` | `0.5` | Chat only: seconds (0–2) to wait after the last change before posting, so stepping through filters posts one line. `0` posts each change at once. |
| `[1. General]` `TimingLog` | `false` | For finding hitches: every 10 s, logs frames much longer than usual, how much of each was LightGreen's, garbage collections and the managed heap size. Frames where LightGreen takes over 2 ms are logged even when off. |
| `[2. Keys]` `ToggleKey` | `F8` | Steps LightGreen while you play (with Shift, the previous step): `on`, `HUD only` (vanilla visuals with `[9. HUD]` sizes), `off` (vanilla visuals and HUD), `on, no HUD` (LightGreen with the HUD hidden; chat hides after notices fade), `off, no HUD` (vanilla visuals with the HUD hidden; chat hides after notices fade). |
| `[2. Keys]` `HudKey` | `None` | Toggles between HUD and no HUD while keeping the current look (LightGreen stays LightGreen, vanilla stays vanilla). `None` disables it. |
| `[2. Keys]` `TimeKey` | `F9` | Steps through the times of day. |
| `[2. Keys]` `WeatherKey` | `F10` | Steps the weather: clear, rain, cartoon rain, snow, then clear again, each as heavy as it last was (or 1). |
| `[2. Keys]` `SkyKey` | `I` | Steps through `Off` and any custom 2D skylines in `BepInEx/config/LightGreen.skies/` (Shift reverses). |
| `[2. Keys]` `FilterKey` | `F11` | Steps to the next photo filter (with Shift, the previous one). |
| `[2. Keys]` `ScreenshotKey` | `P` | Hides the HUD for one frame and saves a full-resolution HUD-free PNG screenshot to `Pictures/Super Battle Golf/`. `None` disables it. |
| `[3. Time & Brightness]` `Time` | `HoleDefault` | `HoleDefault` keeps each hole's own sun and sky; or `Dawn`, `Morning`, `Noon`, `GoldenHour`, `Sunset`, `BlueHour`, `Night`. |
| `[3. Time & Brightness]` `ProgressionMinutes` | `0` | Minutes (0–240) for a full day cycle; 0 keeps the time put. |
| `[3. Time & Brightness]` `TransitionSeconds` | `3` | How long (0–30 s) a change of time of day blends in. |
| `[3. Time & Brightness]` `DayBrightness` | `1` | How bright daylight is, from 0.5 to 1.5, on every hole and at every time of day. |
| `[3. Time & Brightness]` `NightBrightness` | `1` | How bright night is, from 0.25 to 1.5 (lower = darker); dusk falls between the two. Lit windows, lampposts, glowing balls and explosions keep their brightness. |
| `[4. Weather & Trails]` `Rain` | `0` | Rain on every course: streaks, splashes where it lands and a grey overcast sky with thicker cloud; surfaces don't get wet. 0–3, how heavy. One weather at a time, as for snow. |
| `[4. Weather & Trails]` `CartoonRain` | `0` | Cartoon rain on every course: bold, bright white streaks, easier to see than `Rain` but still rain, and a soft blue mist that keeps the colours bright. 0–3, how heavy. One weather at a time, as for snow. |
| `[4. Weather & Trails]` `Snow` | `0` | Cartoon snow on every course: soft, round flakes drifting with the wind, a few big ones close by, a bright, pale blue sky and blue-white fog, and slightly colder colours. Nothing settles on the ground. 0–3, how heavy. Only one weather shows at a time: turning one on turns the others off, and if more than one is on when the game starts, snow is kept, then cartoon rain. |
| `[4. Weather & Trails]` `Footprints` | `1` | Surface-matched shadow footprints on snow, sand, dirt paths and volcanic ash/lava roads, 0–2 (value = darkness). |
| `[4. Weather & Trails]` `FootprintSeconds` | `45` | How long a footprint lasts, from 2 to 180 seconds. |
| `[4. Weather & Trails]` `FootprintMax` | `300` | How many footprints there can be at once, from 20 to 2000; past it the oldest fade out. Lower it for big lobbies on a slower PC. |
| `[4. Weather & Trails]` `ScorchSeconds` | `5` | How long explosion scorch and ice blast decals last, from 0 to 180 seconds (vanilla: 5 s scorch, 3 s ice; 0 leaves both unchanged). |
| `[4. Weather & Trails]` `ScorchMax` | `60` | How many extended explosion decals can stay on the ground at once, from 10 to 300; past it the oldest fade out. |
| `[4. Weather & Trails]` `TireTrackSeconds` | `20` | How long golf cart tire tracks last, from 0 to 120 seconds (0 keeps the game's ~2 s). |
| `[4. Weather & Trails]` `BallTrailSeconds` | `0.75` | Seconds airborne golf ball trails stay visible for all balls, 0–15 (`0.75` = vanilla, `0` = hidden). Works independently of `BallTrailColorEnabled`, `BallTrailOwnOnly`, and `BallTrailOverrideTeam`. |
| `[4. Weather & Trails]` `BallTrailColorEnabled` | `false` | Override the white airborne golf ball trail with `BallTrailColor`. |
| `[4. Weather & Trails]` `BallTrailColor` | `A8DCABFF` | RGBA hex colour (`UnityEngine.Color`, shows a live colour picker in ReConfig) for the white airborne golf ball trail when `BallTrailColorEnabled` is `true`. |
| `[4. Weather & Trails]` `BallTrailOwnOnly` | `false` | Only recolour your own golf ball's airborne trail. |
| `[4. Weather & Trails]` `BallTrailOverrideTeam` | `false` | Also override Red/Blue team ball trail colours in team modes (`false` leaves team trails unchanged). |
| `[5. World & Lens]` `*` | `1` | How strong each effect is: 0 off, 1 as tuned, 2 double, each up to its own most (below). `ShadowTint`, `ColorGrading`, `DistanceHaze`, `WaterTuning`, `IceGlints`, `LensFlare`, `TiltShift`, `PhotoDepthOfField`. |
| `[5. World & Lens]` `WaterReflectionStrength` | `1` | Water reflection visibility, from 0 to 2 (0 subtle/vanilla, 1 balanced, 2 near-mirror). At 1 with `[8. Quality]` `WaterReflectionQuality = Off`, leaves vanilla reflection visibility unchanged. |
| `[5. World & Lens]` `Vignette`, `ChromaticAberration` | `0` | Off unless you turn them up, on the same scale. |
| `[5. World & Lens]` `Skyline` | `Off` | Custom 2D skyline: `Off` (vanilla sky) or any 2:1 / 4:1 equirectangular `.jpg`/`.png` dropped into `BepInEx/config/LightGreen.skies/` (up to 128 MB and 16K). |
| `[5. World & Lens]` `SkylineExposure` | `1` | Brightness multiplier for custom 2D skylines, from 0.5 to 1.5. |
| `[6. Lighting & Night]` `*` | `1` | How strong each effect is: 0 off, 1 as tuned, 2 double, each up to its own most (below). `AmbientOcclusion`, `EffectLights`, `BallGlow`, `Lightning`, `CityNight`. |
| `[6. Lighting & Night]` `BallGlowOwnOnly` | `false` | Only your own ball glows. |
| `[6. Lighting & Night]` `Stars` | `2` | How bright the stars are at night, on the same scale (1 is the sky's own level, up to 4): higher also brings out fainter stars. They come out late at dusk and hide behind rain, snow and cartoon rain's cloud. |
| `[7. Photo Filters]` `Filter` | `None` | The photo filter (below), or the name of one of your `.cube` files. r2modman's config editor shows it as a dropdown of every filter LightGreen has found, sorted A–Z (the config file lists them in F11 order) and kept up to date as filters are added or removed. A `.cube` file whose name has a comma in it shows up split in two there, but F11 still reaches it. |
| `[7. Photo Filters]` `Strength` | `1` | How much of the photo filter shows, from 0 to 1, its vignette, fringes, distortion and glow included. In between, a filter is mixed with the normal picture, so Negative and Solarize turn grey around 0.5. |
| `[8. Quality]` `Grass` | `true` | `false` hides the grass blades; the ground's own colour shows instead. |
| `[8. Quality]` `SunShadowResolution` | `4096` | Sun shadow sharpness: 2048, 4096 or 8192; 0 keeps the game's. Never less sharp than the game's own Shadow quality option. |
| `[8. Quality]` `SunShadowDistance` | `200` | How far (0–500 m) the sun casts shadows; 0 keeps the game's. Never shorter than the game's own. |
| `[8. Quality]` `SunShadowCascades` | `4` | Sun shadow cascades (0–4; 0 keeps the game's). Higher keeps close shadows sharper at long shadow distances. |
| `[8. Quality]` `AmbientOcclusionQuality` | `Medium` | `Low` (lightweight SSAO, fastest), `Medium` (half-res GTAO) or `High` (full-res GTAO). |
| `[8. Quality]` `WaterReflectionQuality` | `Off` | True mirrored planar water reflections: `Off` (game's built-in reflections with artifact fixes only), `Low` (quarter-res, 1 plane), `Medium` (half-res, up to 2 planes) or `High` (full-res with shadows, up to 2 planes). Always `Off` in VR. |

Each effect goes up to its own most: where turning it up further stops making a difference, or where it starts to look broken, flash too hard or cost too much. A higher value is lowered to the most.

| Up to | Effects |
|---|---|
| 4 | `ShadowTint`, `DistanceHaze`, `LensFlare`, `PhotoDepthOfField`, `Vignette`, `ChromaticAberration`, `AmbientOcclusion`, `EffectLights`, `CityNight`, `Stars` |
| 3 | `ColorGrading`, `WaterTuning`, `IceGlints`, `BallGlow`, `Lightning`, `Rain`, `CartoonRain`, `Snow` |
| 2 | `TiltShift`, `Footprints` |

The colours for each biome and time of day are in `BepInEx/config/LightGreen.presets.json`, written on first start. It's reloaded when you save it. A mistake in it is reported in `BepInEx/LogOutput.log` with its line and column, and the previous colours stay until it's fixed. A setting name it doesn't recognise, such as a misspelling, is ignored, and that setting keeps its default. The same goes for `LightGreen.filters.json`. Either file over 4 MB is refused, with its size in the log.

### HUD sizes

Each part of the HUD has its own size in the `[9. HUD]` section, in percent: 100 (the default) is the game's size, 50 is half, 0 hides it. Screen elements shrink toward the side they sit at, so the item bar keeps its bottom-right corner and the progress bar its top-left. Changes show at once. Only you see them. The hole's beam and the aim line can't be changed.

| Setting | What it sizes |
|---|---|
| `ProgressBar` | The top-left corner as one: the hole progress bar (bar, flag, players' portraits), the wind readout and the stroke count |
| `HoleMarker` | The marker over the hole, with its distance and its arrow at the screen's edge |
| `BallMarker` | The marker over your ball, with its distance and arrow |
| `RestartPrompt` | "Hold R to restart" |
| `ItemBar` | The item bar, bottom right: the slots, the item's name and the angle badge |
| `PowerMeter` | The swing power meter |
| `SwingWind` | The wind readout beside the power meter while you swing |
| `AngleSelector` | The swing angle, bottom right while you swing, and the angle arc shown while you change it |
| `ControlPrompts` | Control prompts in the bottom-left corner ("Adjust Angle"), in the middle of the screen, and over nearby items and objects ("[E]") |
| `NameTags` | The names over other players |
| `TeammateMarkers` | The team icons over your teammates |
| `OtherMarkers` | Objective, ball dispenser, homing-missile warning, ball deflection and customization icons |
| `PopupText` | The words that pop up over players |
| `Chat` | The chat box (at 0, LightGreen's own messages show in the top-left corner instead) |
| `KillFeed` | The game's event messages: knockouts, chip-ins, players finishing |
| `Scoreboard` | The scoreboard (Tab) |
| `VoiceChat` | The icons of players speaking on voice chat |
| `HoleBanner` | The hole's name, number and par at the start of a hole, including the flyover banner and "Waiting for players" |
| `TeeOffCountdown` | The tee-off countdown (5 to 1, "GOLF!") in the middle of the screen at the start of a hole |
| `HoleTimer` | The hole countdown and "Overtime" at the top of the screen, and the "Next hole in" countdown after a hole ends |
| `ObjectiveMessage` | The title at the start of a match |
| `StatusMessages` | Gameplay status warnings and notices: out of bounds, ball returned, ahead of ball and team auto-balance |
| `VoteKick` | The vote-kick prompt |
| `TeamScore` | The team scores and pips in team modes |
| `SpeedBoost` | The stamina wheel while sprinting |
| `SpectatorPrompts` | The previous and next prompts while spectating |
| `QuickChat` | The quick chat wheel |
| `Reticles` | Item crosshairs, the interact marker and lock-on markers |
| `GiantTimer` | The Jumbo Burger giant-form countdown |
| `WallTimer` | The Wall Staff wall duration countdown |
| `Hints` | The game's tip pop-ups ("Cancel Swing") and the tutorial's objective box |

**F8** steps through five views (**Shift+F8** goes back): `on` (LightGreen with your HUD sizes), `HUD only` (vanilla visuals with your HUD sizes), `off` (vanilla visuals and HUD), `on, no HUD` (LightGreen with the HUD hidden; chat hides after notices fade), and `off, no HUD` (vanilla visuals with the HUD hidden; chat hides after notices fade). `[2. Keys] HudKey` (unset by default) toggles directly between HUD and no HUD while keeping your current look.

### Photo filters

F11 goes through them in this order. The last three show roughly how the world looks with colour blindness; the HUD isn't filtered, so it isn't included.

| Filter | Look |
|---|---|
| Mono | Neutral black and white |
| Mono Red | Black and white through a red filter: darker skies and water, brighter skin, wood and sand |
| Noir | Hard black and white: deep shadows, bright highlights, dark corners |
| Silver Matte | Fine-art monochrome with luminous foliage and lifted midtones |
| Selenium | Darkroom selenium-toned monochrome: deep blacks, cool blue-silver midtones, crisp whites |
| Sepia | Warm brown monochrome |
| Cyanotype | Prussian blue and white, like a blueprint |
| Cinema Print | Soft theatrical cinema print: teal-lifted shadows, cyan-shifted greens, creamy highlights |
| Cinema Teal | Balanced motion-picture print: crisp cool-teal shadows, rich reds, clean highlights |
| Silver Cinema | Muted cinema bleach bypass: bright lifted midtones, deep blacks, silvery restrained colour |
| Moody Print | Matte moody print film: lifted blacks, punchy warm reds, teal-leaning foliage |
| Velvet Slide | Saturated landscape slide film: deep shadows, bright midtones, lush greens and violet-blues |
| Vivid Slide | Hyper-vivid slide film: bold primaries, rich contrast, gently rolled highlights |
| Retro Negative | Nostalgic colour negative: bright lifted midtones, warm reds, cool cyan-teal greens |
| Warm Portrait | Warm European portrait film: rosy midtones, soft whites, subtle teal greens |
| Archival Slide | Archival heritage slide: warm bronze midtones, muted saturation, classic red emphasis |
| Vintage 90s | Early-90s consumer print: cool teal-blue shadows, bright nostalgic mids, muted colour |
| Faded Film | Lifted blacks, softer contrast, slightly warm |
| Instant Film | Lifted blacks, soft highlights, a slight green-yellow cast |
| Peel Instant | Peel-apart instant film: cool slate-blue lifted blacks, muted tones, milky highlights |
| Autochrome | Early 1900s colour plate: muted warm amber palette, lifted olive blacks, antique cream highlights |
| Bleach Bypass | Silvery, little colour, harsh contrast |
| Two-Strip | Early two-colour film: reds and cyans only |
| Vivid | More contrast and saturation |
| Warm | Golden, sunlit |
| Golden Hour Soft | Soft golden-hour sunlight: warm terracotta shadows, amber mids, peach highlights |
| Golden Hour Deep | Deeper sunset-gold contrast: richer copper shadows and warm sunlit glow |
| Cool | Blue-teal, crisp |
| Twilight Violet | Dusk blue-hour mood: lifted charcoal blacks, violet-magenta midtones, vivid dusk blues |
| Emerald Shade | Lush deep forest green mood: emerald-shifted mids and shadows, muted earthy reds |
| Teal & Orange | Teal shadows, warm highlights |
| Cross Emerald | Cross-processed slide: warm amber shadows, vivid emerald-lime midtones, crisp mint highlights |
| Cross Aqua | Bold cyan-aqua cross-process: deep electric-blue shadows and vibrant aqua-teal mids |
| Cross Process | Yellow-green highlights, blue shadows |
| Day for Night | Daylight graded to look like moonlight: darker, bluer, little colour |
| Duotone | Navy to peach |
| Poster | Fewer colour steps, like a poster or comic |
| GameBoy | Four shades of green, like an old handheld console's screen |
| Solarize | The darkroom effect: the brightest parts turn dark again |
| Negative | Every colour inverted |
| Thermal | False colour from dark blue to white, by brightness (not heat) |
| Night Vision | Green, with glowing highlights and dark corners |
| Toy Camera | Saturated cross-process, dark corners, a bulging lens |
| Dreamy | Pastel and soft, with a glow around bright parts |
| Soft Pastel | Airy pastel print: lifted shadows, bright warm pastel midtones, vivid soft colour |
| Protanopia | Roughly how the game looks without red-sensitive cones |
| Deuteranopia | Roughly how it looks without green-sensitive cones |
| Tritanopia | Roughly how it looks without blue-sensitive cones |

The filters are in `BepInEx/config/LightGreen.filters.json`, which you can edit while you play. To use your own LUTs, put `.cube` files in `BepInEx/config/LightGreen.filters/`: each becomes a filter named after the file, read only when you pick it, so a big collection doesn't slow the game. It's read, and each filter's colours are worked out, in the background: the filter before stays on screen for a frame or two until the new one is ready. A `.cube` file over 96 MB is refused, with its size in the log. In VR, filters keep their colours but not their vignette, distortion or fringes.

## Notes

- **Lights need the game's Dynamic Lighting setting** (Settings > Graphics), which is on by default. With it off, explosions, lightning and City lampposts give no light; everything else still works.
- **VR:** screen-space effects (`LensFlare`, `TiltShift`, `PhotoDepthOfField`, `Vignette`, `ChromaticAberration`, `AmbientOcclusion`, and photo-filter vignette, lens distortion and colour fringes) turn off automatically in VR. `WaterReflectionQuality` also steps down to `Off` (game's built-in reflections with artifact fixes only), `IceGlints` is halved, `Lightning` is a single gentle pulse at half brightness, camera flash lights (`EffectLights`) soften too, `SunShadowResolution` / `SunShadowDistance` overrides cap at `2048 px` / `150 m` (`0` keeps vanilla), and dynamic lighting caps at `12` concurrent lights with additional-light shadows disabled.
- **Frame rate.** Ambient occlusion, sharper shadows and planar water reflections cost some frames per second. If yours drops, try `[8. Quality] AmbientOcclusionQuality = Low`, `[8. Quality] WaterReflectionQuality = Off` or `Low`, `[8. Quality] SunShadowResolution = 0` with a lower Shadow quality in the game's graphics settings, or turning effects down.
- **The time of day is only yours:** other players see the hole as the game has it.
- **The weather is off by default.** It's only a look; rain could be mistaken for the Thunderstorm item, and the big snowflakes near the camera can briefly hide the ball. Only one falls at a time, and nothing settles on the ground.
- **Removing the mod** is safe: nothing it changes is saved, and the game looks as it did the next time it starts.
- **After a game update,** a part of LightGreen that no longer fits the game switches itself off and puts the game back as it was, and the rest keeps working. `BepInEx/LogOutput.log` shows `[FAILED]` with the part's name.

## Maintainers

lmkHenlo, <ps.meiisbei@gmail.com>

## Contributing

Questions, bug reports, suggestions and contributions are welcome by email to <ps.meiisbei@gmail.com>. Please attach `BepInEx/LogOutput.log`, and a screenshot if something looks wrong.

## License

MIT-0 © 2026 lmkHenlo
