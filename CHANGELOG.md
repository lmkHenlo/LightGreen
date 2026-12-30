# Changelog

All notable changes to LightGreen are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions use `Major.Minor.Patch`.

## [Unreleased]

## [0.6.2] - 2026-12-30

### Added

- **Airborne golf ball trail colour (`[4. Weather & Trails]` `BallTrailColorEnabled`, `BallTrailColor`, `BallTrailOwnOnly`, `BallTrailOverrideTeam`):** optionally override Super Battle Golf's white airborne golf ball trail with any exact sRGB/RGBA colour (`UnityEngine.Color`, showing a live colour picker in ReConfig and ConfigurationManager). Leaves ground putting trails, shared materials, and Red/Blue team trails untouched by default, with opt-in toggles for own-ball-only and team-colour override, live in-flight particle updates, and exact restore on disable, `F8` off, or pool return.
- **Airborne golf ball trail duration (`[4. Weather & Trails]` `BallTrailSeconds`):** set how long airborne golf ball trails stay visible across all balls (`0–15 s`, default `0.75 s` matching vanilla; `0` hides airborne trails cleanly without catch-up streaks). Works independently of custom trail colour, scales `maxParticles` headroom safely for long drives, and rescales live in-flight particles smoothly when adjusted.

### Changed

- **Config readability & ReConfig polish:** added human-readable display names (`ConfigurationManagerAttributes.DispName`) for every setting across all 9 sections, formatted `[9. HUD]` sliders as percentages (`0%–100%`), marked `TimingLog` as advanced, ordered `BallTrailSeconds` above the custom colour settings, and replaced internal rendering jargon (`HTrace`, `SSPR`) with plain-language descriptions (zero breaking config key changes).
- **License:** relicensed from MIT to MIT No Attribution (`MIT-0`).

## [0.6.1] - 2026-12-29

### Added

- **21 new built-in photo filters (`DefaultFilters` v5, 48 built-ins total):** expanded `LightGreen.filters.json` with original parametric film, cinema, monochrome, cross-process, and mood presets (`Silver Matte`, `Selenium`, `Cinema Print`, `Cinema Teal`, `Silver Cinema`, `Moody Print`, `Velvet Slide`, `Vivid Slide`, `Retro Negative`, `Warm Portrait`, `Archival Slide`, `Vintage 90s`, `Peel Instant`, `Autochrome`, `Golden Hour Soft`, `Golden Hour Deep`, `Twilight Violet`, `Emerald Shade`, `Cross Emerald`, `Cross Aqua`, `Soft Pastel`), ordered cleanly by visual family for flat `F11` cycling while preserving all 27 existing filter names verbatim. Existing `LightGreen.filters.json` files back up and upgrade automatically on launch.
- **True mirrored planar water reflections (`[8. Quality]` `WaterReflectionQuality`, `[5. World & Lens]` `WaterReflectionStrength`):** optional real mirrored water reflections (`Off` by default; `Low` quarter-res 1 plane, `Medium` half-res up to 2 planes, `High` full-res with shadows up to 2 planes; always `Off` in VR) rendered through SBG's clean `Secondary Camera Renderer` into `Water 2.0`'s `_SSPRTexResult` array with zero custom shaders—reflecting off-screen trees, cliffs, players, dynamic lights, City night windows, and custom 2D skylines while preserving waves, refraction, Fresnel, and shore foam. Overflow water elevations on multi-tier courses fall back seamlessly to fixed SSPR when in-game SSR is enabled.

### Fixed

- **Vanilla water reflection slice-swapping & plane leaks (`PlanarReflections`):** fixed three built-in `ScreenSpacePlanarReflections` bugs whenever LightGreen is enabled (even with `WaterReflectionQuality = Off`): eliminated 1-frame `_SsprIndex` slice-swapping when water planes enter or leave the frustum (especially noticeable under Blue Hour + Rain), reset elevated planes to `-1` when the camera dips below them instead of keeping stale indices, and pruned destroyed `SsprPlaneObject` entries from `ActivePlanes` across holes.

## [0.6.0] - 2026-12-25

### Added

- **Custom 2D skylines (`[5. World & Lens]` `Skyline`, `SkylineExposure`, `[2. Keys]` `SkyKey`):** optional custom equirectangular sky domes (`Off` by default, no bundled photos so the plugin stays lightweight). Drop any 2:1 full-sphere or 4:1 upper-hemisphere `.jpg`/`.png` panorama into `BepInEx/config/LightGreen.skies/` (decoded off the main thread, hot-reloaded every 2 s in-hole / 5 s in menus, 128 MB / 16K per-file cap) and cycle installed skylines with **I** (**Shift+I** reverses). Rendered at far-clip radius in an Early-Z `BeforeRenderingSkybox` URP pass with fog suppression, smooth dual-dome crossfades, weather/Lava tinting, and tight VRAM cache eviction.
- **Clean screenshot key (`[2. Keys]` `ScreenshotKey`, default `P`):** hides all HUD canvases, worldspace markers, name tags, chat, and LightGreen's own notices for one frame, captures a full-resolution HUD-free PNG to `Pictures/Super Battle Golf/` (with automatic `_2`, `_3` collision avoidance), and restores the exact prior HUD state on the next frame.
- **Custom folder guides (`HOW_TO_USE.txt`):** automatically writes plain-text instructions into `BepInEx/config/LightGreen.filters/` (`.cube` LUT setup, hotkeys, size limits, and sRGB/Rec.709 tips) and `BepInEx/config/LightGreen.skies/` (equirectangular aspect ratios, `8K`/`16K` guidance, and free CC0 sky sources including Poly Haven and ambientCG) on startup without overwriting existing user edits.

### Changed

- **GPU & CPU workload optimization:**
  - **Ambient occlusion & depth:** `AmbientOcclusionQuality = Low` now uses lightweight HTrace SSAO (zero motion-vector passes or GTAO temporal RTs); `Medium` / `High` GTAO skip HTrace's redundant MSAA object motion-mask/delta passes in favor of URP's 1x motion vectors, suppress the unused opaque `_SCREEN_SPACE_OCCLUSION` keyword under AfterOpaque AO, and render `GrassFreeDepth` as a depth-only pass without a discarded color attachment.
  - **Lingering trails & weather:** consolidated up to 2,000 pooled footprint GameObjects into 2 world-space batched `ParticleSystem` draw calls; frustum-culled off-screen golf cart `AraTrail` mesh updates; skipped settled per-frame `TerrainExplosionDecal` updates; pipelined rain splash raycasts onto PhysX worker threads (`RaycastCommand.ScheduleBatch`); and tightened crisp snowflake quad overdraw with inner-cylinder clearance.
  - **Dynamic lights & VR caps:** budgeted URP additional-light shadows using URP's `Low`/`Medium` tiers (disabled on City where `Custom/ToonShader` has no additional-light shadow variants, disabled in VR, and gated for dim/distant/behind-camera lights); faded item-box lights off in bright daylight; composited golf cart taillight lenses purely on GPU with mipmaps; and capped VR overrides (`2048 px` / `150 m` sun shadows, `12` concurrent pooled lights).
  - **Steady-state CPU & PostFX:** gated `ScreenSpaceLensFlare` when bloom is inactive, replaced per-frame name-tag reflection with an IL transpiler, dirty-gated steady-state native writes across sky/sun/volumes/AO/particles/HUD, backed off steady-state material sweeps and menu folder polls, and moved screen notices to an on-demand `OnGUI` component.
- **Checkpoint screen readability (`MaterialTuner`, `TextureArt.CheckpointScreenLook`):** tuned `checkpoint_screen_active` and `checkpoint_screen_inactive` CRT backdrop/icon contrast, controlled HDR glow (`_Energy`), and `40`-step pixelization so the active `↻` and inactive `X` icons stay sharp and legible in both daylight and night while preserving the soft colored glow halo (restored cleanly on `F8` / disable).
- **Config readability polish:** moved opt-in `Skyline` and `SkylineExposure` to the bottom of `[5. World & Lens]` beside `Vignette` and `ChromaticAberration`, clarified `AmbientOcclusionQuality`, `ScorchSeconds`, `Stars`, `Vignette`, and `ChromaticAberration` tooltips, tightened `2`-max slider suffixes, and standardized US spelling (`color`, `meters`) in config descriptions.
- Verified on **Super Battle Golf 1.5.1-868** (Unity `6000.3.27f2`).

### Fixed

- **Twilight and night distance fog glow (`VolumeLayer`, `SkyDomeMesh.HarmonizeFogColor`):** dimmed bright daytime stock fog (such as Desert sand and Snow white) and let time-of-day fog color blend take full effect on `Dawn`, `Sunset`, `BlueHour`, and `Night` overrides so distant pyramids, mountains, and castles blend naturally into darker skies instead of glowing like midday cutouts, while keeping `HoleDefault` stock fog unchanged.
- **Transient material sweep guard (`MaterialTuner`):** skipped `HideFlags.DontSave` materials during material scans so LightGreen's own runtime sky and VFX materials are never modified.
- **Hidden & macOS AppleDouble files in custom folders (`SafeFile.IsHiddenOrMetadataFile`, `FilterStore`, `SkyStore`):** skipped hidden dotfiles and `._*` macOS resource-fork metadata files when scanning `LightGreen.filters/` and `LightGreen.skies/` so unpacked ZIP metadata never clogs `F11`/`I` cycling or produces no-op LUT loads.
- **Audit & stability fixes:** synced weather particles right after `CameraModuleController.OnPostLateBUpdate` so cuts never show a dry frame, smoothed `Sunset → BlueHour` horizon darkness transitions, hardened multi-cart taillight lens recovery and `TireTracks` restore fading, prevented clean-screenshot filename races, ignored Ctrl/Alt-modified hotkey combos, and reset static state cleanly on unload.

## [0.5.3] - 2026-12-21

### Added

- **Golf cart tail & brake lights (day & night):** both rear taillight lenses on `Golf_Cart_01` now glow via per-renderer HDR emissive overrides, paired with twin rear-facing spot lights pitched upward and outward (`±10–12°`) so they illuminate straight back and slightly to the sides without painting red cones onto flat ground. Reversing/braking flares both lenses and boosts the rear beam closer to headlight intensity. Nearby remote/spectated carts (`≤ 45 m`) render both left and right lights instead of a single center light.
- **Longer-lasting explosion scorch marks (`[4. Weather & Trails]` `ScorchSeconds`, `ScorchMax`):** optionally extends `ExplosionDecal` and `IceExplosionDecal` lifetime up to 180 s (capped at 60 active by default). Defaults to `5` s to match vanilla explosion scorch timing (`0` leaves both scorch at 5 s and ice blasts at 3 s untouched).
- **Longer-lasting golf cart tire tracks (`[4. Weather & Trails]` `TireTrackSeconds`):** extends `GolfCartTireTrailVfx` trail duration (default `20` s, `0` keeps vanilla's ~2 s).
- **Shadow cascades (`[8. Quality]` `SunShadowCascades`):** configures URP sun shadow cascades (`1`–`4`, default `4`, `0` keeps the game's setting) with monotonic split clamping so close shadows stay sharper at long shadow distances.

### Changed

- **Reorganized config layout into 9 numbered sections** (`[1. General]` through `[9. HUD]`) with concise descriptions and automatic lossless migration from pre-0.5.3 `com.lightgreen.cfg` files (one-time backup saved as `com.lightgreen.cfg.v052.bak`).
  - Renamed `Keys.RainKey` → `[2. Keys] WeatherKey`.
  - Renamed `Brightness.Day` / `Brightness.Night` → `[3. Time & Brightness] DayBrightness` / `NightBrightness`.
  - Moved `Shading.Grass` → `[8. Quality] Grass`, and grouped `Effects.*` into `[4. Weather & Trails]`, `[5. World & Lens]`, and `[6. Lighting & Night]`.

## [0.5.2] - 2026-12-14

### Added

- Soft, low-priority ground lighting beneath active item boxes (`ItemSpawnerVisuals`) within 100 m, colour-matched to each box type's in-game palette (lavender-periwinkle Regular boxes, coral pink-red Mobility boxes, warm golden-yellow Jump boxes) and hidden while taken/respawning.

### Changed

- Extended longer-lasting, surface-matched footprints (`Effects.Footprints`, `Effects.FootprintSeconds`, `Effects.FootprintMax`) from snow only to all 4 vanilla footprint surface groups: snow (cool blue-grey), sand (warm shaded ochre), dirt paths (deep earthy umber), and volcanic ash/lava roads (dark charcoal ash), preserving vanilla surface eligibility and smoke-bomb invisibility protection.
- Synced armed landmine dynamic lighting 1:1 to `MineVfx.emission` so each light pulse matches the mine's actual blink duration, and softened blink and arming intensities to read like a realistic LED indicator.
- Matched item box spawn/pickup flash colours (`ItemBox*`, `MobilityBox*`, `JumpBox*`) to each box's real in-game colour.
- Tuned `FlashCameraActivation` to a warmer halogen-style flash, `ThunderstormStrikeAnticipation` to a more saturated electric cyan-blue matching the lightning bolts, `RocketDriverTrail` to match the warm Rocket Driver swing thruster without blowing out the player model, and `FreezeBombImpact` to a richer icy blue matching Freeze Bomb travel.

## [0.5.1] - 2026-12-09

### Changed

- Tuned dynamic lighting on burning players (`FireBurningStart`, `FireBurningIdle`), overcharged club swings (`SwingOverchargedClub`, `JumboBurgerGiantSwingOverchargedClub`), and Rocket Driver thrusters to use a warmer amber-orange tint, softer intensity, and higher vertical lift so they illuminate player models warmly without blowing out their colours.

## [0.5.0] - 2026-12-09

### Added

- **Super Battle Golf 1.5.0-850 & Lava biome support:** added `Biome.Lava` with a dedicated Lava preset (`DefaultPresets.Version` bumped to 7), self-lit lava material exclusion in `MaterialTuner`, cave volume profile support, and compatibility with SBG 1.5.0's `EnvironmentController` intensity lerp and vanilla grass-off AO check.
- **Expanded `[HUD]` coverage & dedicated HUD toggle:**
  - Added `[HUD]` scale settings for `TeeOffCountdown`, `HoleTimer`, `StatusMessages`, `VoteKick`, and `WallTimer` (`TimerBarUiManager`), and folded world `[E]` interaction prompts into `ControlPrompts`, the flyover banner into `HoleBanner`, `BallDeflection` and `CustomizationMenu` into `OtherMarkers`, and `disallowedReticle` into `Reticles`.
  - Added `Keys.HudKey` (unassigned by default) to toggle between HUD and no-HUD while staying in the current look (LightGreen or vanilla).
- **Expanded dynamic effect lighting (`Effects.EffectLights`):**
  - Golf cart high-beam spotlights at night (dual beams on nearby local and remote carts within 60 m, single centered beam farther out), replacing the vanilla cartoon cone meshes and weak stock spotlights while dynamic lighting is active and restoring them cleanly when turned off.
  - Travelling shadowed Fireball light and boosted Fireball charge glow, warm amber-orange Railgun charge/beam/overload/hit lights (team-aware for Blue team), and a cool-blue `ElectromagnetShield` tint light that illuminates the shield without blowing out the player.
  - Dynamic lights for Orbital Laser, Flash Camera (softened when `CameraFlashesOff` or VR is active), burning players, Switcheroo projectiles and tethers, Rocket Driver thrusters and hits, armed Mine blinks, Metal and Lava Geysers, overcharged clubs, checkpoints, jump pads, item/mobility/jump boxes, and walls.

### Changed

- In the two no-HUD views (`on, no HUD` and `off, no HUD`), the chat box now hides automatically after LightGreen's notice fades out, and stays visible while typing in chat (`TextChatUi.IsOpen`).
- Improved runtime performance and reduced per-frame overhead in `BallGlow`, `HudScaler`, `FilterStore`, and `LightPool` (including spotlight rotation support and a bounded `LightPool.Score()` priority tiebreaker).

### Fixed

- Daytime cycles (`F9`) on Lava and other night-sky holes now display the sun instead of the moon.
- Remote golf carts driven by other players now render both headlight beams instead of a single light.
- Fixed a one-frame flash of the hole banner in no-HUD mode before it disappeared.
- Resolved edge-case bugs found during a full codebase audit across presets, JSON/file I/O, HUD scaling, dynamic light pooling, weather, and post-processing lifecycle cleanup.

## [0.4.2] - 2026-12-04

### Added

- Two no-HUD views in the **F8** (`Keys.ToggleKey`) cycle: `on, no HUD` (LightGreen visuals with all gameplay HUD hidden except chat; `F9`–`F11` remain active) and `off, no HUD` (vanilla visuals with all gameplay HUD hidden except chat).
- **Shift+F8** steps backward through the `Keys.ToggleKey` views (matching **Shift+F11**).

### Changed

- **F8** now cycles `on` → `HUD only` → `off` → `on, no HUD` → `off, no HUD` → `on`, and the `HUD only` and `off` notices no longer append `(the game's own look)`.
- Faster HUD scans and instant `F8` toggles: non-singleton HUD components are collected in a single canvas pass with O(1) singleton canvas lookup, and stepping `F8` through `off` on the same hole reuses cached HUD targets instead of rescanning.

### Fixed

- In-game config editors that batch edits with `SaveOnConfigSet = false` and call `ConfigFile.Save()` directly (such as ReConfig) no longer trigger redundant `"Config reloaded."` polls a second later.

## [0.4.1] - 2026-12-04

### Changed

- Hotkeys (`F8`–`F11`) are ignored while typing in chat or an input field (such as a config editor overlay), so typing doesn't toggle effects or step filters.
- Faster HUD scaling scans: singleton HUD panels are looked up directly instead of scanning every component under the UI canvases, and the final post-load check still catches late-appearing panels.
- Less per-frame work and memory use: ambient occlusion skips its extra grass-free depth pass and releases its render textures when grass is hidden or AO is off; City nights reuse the material tuner's renderer sweep and walk loaded scenes incrementally instead of finding every transform at once; steady skies, ball glow and pooled lights skip redundant native writes; weather particle layers and procedural textures are created only when that weather is first turned on.
- Live config edits made in-game (such as through a config overlay) no longer trigger an unnecessary config-file reload on the next poll.

### Fixed

- Rapidly stepping through many `.cube` photo filters (`F11`) no longer launches concurrent reads for every passed file or retains skipped cubes in memory; at most one `.cube` read runs at a time, and only the active filter's `.cube` stays loaded.
- `.cube` files with dots in their names (such as `Film.v1.2.cube`) now resolve properly instead of failing to match, and uppercase `.CUBE` files are discovered on all filesystems.
- Filter names with control characters or newlines can no longer break the config file's acceptable-values comment, and on-screen notices render plain text rather than rich-text markup.
- Changing the game's own Shadow Quality while LightGreen's sun shadow override is active now updates the saved baseline, so turning LightGreen off restores the newly chosen setting instead of the older one.
- Dynamic HUD lock-on reticles and giant-form timers are no longer mistakenly treated as stale and reset mid-frame, and turning off HUD scaling restores world markers once without touching them again while inactive.
- Transitioning from Night back to `HoleDefault` now fades the moon out in place instead of swinging it across the sky, and crosses the horizon without a sun-disc pop.
- Weather overcast clearing no longer bleeds into the next hole, and overcast cloud cutoff never thins skies that already have thicker clouds than overcast.
- Rain splashes stop simulating when rain turns off, delayed effect-light trails that never start are dropped cleanly, and footprints in snow fail closed for smoke-bomb invisibility, clear on biome change, and compact expired entries before enforcing `Effects.FootprintMax`.
- Turning `NoticeDelay` to `0` no longer posts duplicate chat notices when switching weather; debounced hotkey saves no longer overwrite concurrent external config edits; and material instance adoption only matches actual `(Instance)` copies.
- Post-processing volumes and ambient occlusion clean up their owned sub-assets on restore/unload, `LightPool` bounds queued requests if disabled, `.cube` parsing caps single-line length, JSON rejects overflowing/non-finite numbers and accepts explicit `null` arrays, and `SafeFile` enforces size limits on the opened stream while cleaning up temp files on failure.

## [0.4.0] - 2026-11-26

### Added

- A moon at night. The sky draws its moon with its sun disc (as the game's own night skies do), but LightGreen left the disc pointing at the sun below the horizon, so LightGreen's nights had moonlight and no moon. After sunset the disc now goes where the moonlight comes from, drawn as the game's own night sky draws its moon (its size, phase and faint glow), growing in over the first degrees below the horizon. The presets' `moonPhase` is no longer used.
- `Effects.Stars` (default 2): brighter stars at night, up to 4; higher also brings out fainter ones. They come out late at dusk, and rain, snow and cartoon rain's cloud hides them. Holes the game sets at night get theirs scaled the same way.
- Thicker cloud in rain and snow (half as much under cartoon rain's mist), from the sky's own clouds.
- City holes at night: a faint warm glow on the horizon from the streets, with `Effects.CityNight`.
- Size limits: `.cube` files over 96 MB, and presets or filters files over 4 MB, are refused with their size in the log.
- `build.ps1 -Test` runs offline checks (`tests/Tests.cs`) for the parts that work without the game: the `.cube` reader, the filter maths, the presets and filters files and the 27 built-in filters, the preset lookup, LightGreen's file handling (size limits, whole-file writes), the HUD maths, the weather art and pixels, LightGreen's random numbers and the material copy lookup. The build stops if one fails.
- `General.TimingLog` also counts the garbage collections in each 10 s (Mono's collector stops the whole game while it runs), says when one fell in the worst or the longest frame, and gives the managed heap's size. The worst frame's line splits Time of day and Materials into steps (`[steps: Time of day: capture …, Materials: tune …]`), to find what a one-frame cost is made of.

### Changed

- If a game update breaks one of LightGreen's hooks while it runs, the hook now logs the error once and stands down, instead of throwing inside the game's own code every frame (the HUD markers, name tags and pop-up words, the grass, footprint, effect and lightning hooks). A renamed field the HUD markers read now leaves them at the game's size, with a line in the log.
- The presets and filters files are written to a temporary file first, which then replaces the old one, so a crash or power cut while writing can't leave a cut-off file. A JSON file nested more than 64 levels deep is refused instead of closing the game.
- Failures LightGreen used to pass over in silence (the camera mode, the course's own grading, the pipeline's colour table size, the `.cube` folder check) are logged once, with the error, so a game update that breaks one shows in the log. Errors are logged in full where only their message was.
- A key in `[Keys]` the keyboard doesn't have is reported once in the log, instead of failing quietly every frame.
- Less work and garbage every frame: the presets are looked up once per load instead of by name three times a frame, the time-of-day blend reuses one preset, lights are ranked once before they're sorted, and name matching is ordinal. Footprint fades now reach every particle of a print, however many it has.
- The search for City lampposts now runs a little each frame (at most 0.5 ms), like the search for glowing windows, instead of looking at every object on the map in one frame at the start of a night City hole. Until it's done, the lamps of the hole before stay lit.
- LightGreen's lightning flicker and rain splashes take their random numbers from LightGreen's own generator, so they no longer move the game's.
- `.cube` filters are read on a worker thread: picking a big one (F11) no longer stops the game while it's read (a 65-point cube took about a tenth of a second or more). The filter before stays on screen until the new one is ready, a frame or two later. Every filter's colour table is worked out there too: picking any filter took 6.7-7.6 ms in its frame. Stepping past filters quickly skips working out the ones passed. Reading a `.cube` file makes about 3 MB of garbage instead of 24 MB for a 65-point cube (a string for each of its 274,625 lines), which brought on garbage collections, 16-18 per 10 s while stepping through filters.
- Inside: the weather's sky, the sky and ambient light, the three weathers' shared frame logic, the one-weather rule and the JSON and texture helpers are each one class (`WeatherSky`, `SkyLook`, `FallingWeather`, `Weather`, `JsonFile`, `TextureArt`), and features hear about map and hole changes from the feature host (`IMapAware`).
- The READMEs now say that `Quality.SunShadowResolution` and `Quality.SunShadowDistance` never go below the game's own values (to lower the shadow cost, set them to 0 and lower the game's own Shadow quality), cover the night sky, the `.cube` background read and the file size limits, and name Super Battle Golf 1.4.1-823, the version tested. The log's warning about a different Unity version names it too.
- The timing log measures each frame's length with LightGreen's own clock. The game's frame time didn't match the work timed in that frame around loads ("21.5 ms … in a 2.8 ms frame").
- Ball glow finds the balls from a list the game's own `GolfBall.Awake` adds to, instead of looking through the whole scene once a second (2.2-3.8 ms each time on City maps). A new ball glows from its first frame instead of within a second. If the hook doesn't fit a game update, the search once a second is used, as before.
- The HUD's later looks after a load (at 1, 3 and 6 s) are skipped when the HUD hasn't changed since the first: the same canvases, with as many objects under each. A look went through all of the HUD's components, 2.7-13 ms.
- F9, F10 and F11 change their setting at once, but the config file is written once, half a second after the last key press (and when the game quits), instead of on each press: BepInEx rewrites the whole file each time, 1.9-5.1 ms an F11 press while stepping through filters. A config edit isn't reloaded while such a save waits.

### Fixed

- A `.cube` file with `NaN` or `Infinity` in it was refused with "N entries, but size needs M" instead of naming the line; it now names the line and the value. A `NaN` in `DOMAIN_MIN` or `DOMAIN_MAX`, or a number too big for a float, was read, and broke the filter when it was picked; those files are now refused too. A broken value from the filter maths can no longer reach the colour table either.
- HUD name tags (`HUD.NameTags`) would stop working after a game update: the hook named the game's function with the number the compiler gave it, which changes when the game adds a method. The function is now found by its name alone.
- Footprints in snow: after more than 4,096 prints were given the snow look in one session, LightGreen forgot which ones to put back, so a print reused off snow could keep the snow look. Only the prints the game has destroyed are forgotten now.
- Ball glow: a ball's renderer without a property block of its own had any block taken off when the glow ended, so one the game put on it during the glow would be lost. The block is only taken off when it's still the glow's.
- Materials: when nothing had been tuned, putting the materials back (at a map change, with F8, or off a hole) kept hold of the materials already looked at, and a look for materials cut short didn't start again until the next timed one, up to 10 s later.
- Materials the game copies from a tuned one ("… (Instance)") are now given the original's stock values by name. They were matched by value alone, and two materials tuned to the same value but with different stock values could give a copy the wrong one after F8 or a map change.
- Ambient occlusion without the grass: the grass-free depth was kept for the rest of the frame, so a camera rendered twice in one frame would have reused a texture from its first render. It's now drawn again for each render.
- The City's street lamps, lit windows and night bloom, and ball glow, came on by day in rain, snow or cartoon rain; they now come on at night only. The weather dims the sun, and LightGreen counted that as dusk: with rain on a sunny hole, the lamps and glow came on part way (about a third). Day and night brightness, and the weather's own colours, still follow how dark the weather makes the scene, as before.
- A `.cube` file with a space at either end of its name ("Omega Derry .cube") couldn't be picked: it was "not in the folder", and the next F11 went back to the first filter. Its filter is now named without the space. Two files whose names differ only by those spaces make one filter, with a line in the log.

### Removed

- An unused hook on the game's camera mode, and an unused time-of-day label.

## [0.3.1] - 2026-11-21

### Added

- `General.TimingLog` (off by default), for finding hitches: every 10 s, the log notes the frames that took much longer than usual, whatever caused them, and how much of the longest one was LightGreen's own work. Frames where LightGreen's own work takes over 2 ms are noted even with it off, with the time each part took.

### Fixed

- A crash (since 0.1.0's footprints): LightGreen kept the game's footprint fade to put back on prints off snow, but Unity's getter hands out a gradient that points into that one print's own memory. Once that print's memory was freed, every footprint off snow was given whatever was there; a print with 120 gradient keys (8 is the most) overran Unity's particle job and the game closed without a crash report (memory dump of 2026-11-21: 3 of 12 footprint prints with broken fades). The game's values are now copied into gradients and curves LightGreen owns, and they're only put back on prints LightGreen changed.
- A hitch every second with many `.cube` filters: checking the `LightGreen.filters` folder for changes listed every file and read its size and date on the game's thread (10–15 ms with 439 files). The folder is now checked on a background thread every 2 s.
- A 30 ms hitch when weather starts or the camera jumps (hole start, spectating): refilling the rain or snow around the new view ran the particles forward a whole fall in hundreds of small steps. They're now placed straight into the view at random ages.
- Hitching with many `.cube` filters: every `.cube` file in `LightGreen.filters/` was read into memory at start (with 439 files, about 200 MB), and the game's garbage collections grew long enough to hitch. Now a `.cube` file is read when its filter is picked, and only the one in use is kept. A `.cube` file that can't be read is reported in the log when its filter is picked, not at start.
- Stutter with weather on, and a regular hitch that grew over a long session. The game copies each player's materials on every hole and leaves the copies behind; LightGreen looked through every material in memory and kept each one it tuned, so after two hours of hosting it held about 32,000. That could keep Unity from freeing them, and it made LightGreen's look for new materials every 20 s hitch (50 to 80 ms), and made re-tuning while the weather or time of day blended take about 30 ms a frame. Now only materials on objects in the world are tuned, all of them are let go at each map change, and a blend re-tunes them at most ten times a second.
- Ball glow let go of the last balls it lit only when they glowed again: after dark ended, the destroyed ball of a player who had left stayed referenced. It now lets go of every ball and material when the glow stops and at each map change.
- A slight hitch every 10 s: looking for new materials went through every renderer in one frame (3–5 ms on a City map), and at night on City maps the search for glowing windows did the same every 15 s. Both now go through the renderers a little each frame (at most 0.5 ms), and ball glow no longer makes a new list for each ball every frame.

## [0.3.0] - 2026-11-21

### Added

- HUD sizes: a `[HUD]` section with a size for each part of the HUD, from 0 (hidden) to 100 % (the game's size): the top-left corner (progress bar, wind and stroke count), hole and ball markers, restart prompt, item bar, power meter, swing wind, angle selector, control prompts, name tags, teammate and other markers, pop-up words, chat box, kill feed, scoreboard, voice chat icons, hole banner, objective message, team score, stamina wheel, spectator prompts, quick chat wheel, crosshairs, the giant-form timer, and the game's tip pop-ups. Screen elements shrink toward the side they sit at. The hole's beam and the aim line keep the game's size.
- Cartoon rain (`Effects.CartoonRain`, off by default): bold, bright white streaks, easier to see than the rain but still rain, slanted with the wind, and a soft blue mist that keeps the colours bright. About 1,950 streaks, fewer than the rain's 2,800, with none passing right by the camera.
- Snow (`Effects.Snow`, off by default): soft, round cartoon flakes drawn in code, swaying, turning and drifting with the wind, a few big soft ones passing close to the camera, a bright, pale blue sky, blue-white fog, and slightly colder, less saturated colours. About 4,850 flakes, against the rain's 2,800. Nothing settles on the ground.
- Messages in the game's chat box: what F8–F11 or a config edit changed ("LightGreen: Filter: Noir", like a player's message) now shows as a line in your chat, seen only by you; nothing is sent. Quick presses are merged into one line per kind of change after `General.NoticeDelay` (0.5 s). With no chat box, the message shows in the top-left corner as before.
- `General.Notices` (`Chat`, `Screen` or `Off`) and `General.NoticeDelay`.
- `Filters.Filter` is a dropdown in r2modman's config editor and other config editors, listing None, the built-in filters, the ones in `LightGreen.filters.json` and your `.cube` files. The config file's list is updated when filters are added, removed or renamed, and a name that isn't in it is kept rather than reset to None.

### Changed

- **F8** (`Keys.ToggleKey`) steps through three views: LightGreen on, HUD only (the game's own look with the `[HUD]` sizes), and off (the game's own look and HUD). Its message reads `on`, `HUD only (the game's own look)` or `off (the game's own look)`.
- **F10** (`Keys.RainKey`) steps the weather: clear, rain, cartoon rain, snow, then clear again. Only one weather shows at a time: turning one on turns the others off, and if more than one is on at start, snow is kept, then cartoon rain. Its message reads `Weather: rain (1)`, `Weather: cartoon rain (1)`, `Weather: snow (1)` or `Weather: clear`.
- LightGreen's messages go to the chat box by default instead of the top-left corner; set `General.Notices = Screen` for the old behaviour.
- `Filters.Filter`'s description no longer lists the filters' names; the dropdown does.
- Rain (`Effects.Rain`) is easier to see: its streaks are a little wider and more opaque (half opaque up close, from about a third), so it reads as rain rather than haze. Its far drops no longer fall right past the camera, and it draws about 2,800 streaks, from 3,800, with the same look.

## [0.2.0] - 2026-11-19

### Added

- Photo filters, on top of the rest of the look: Mono, Mono Red, Noir, Sepia, Cyanotype, Faded Film, Instant Film, Bleach Bypass, Two-Strip, Vivid, Warm, Cool, Teal & Orange, Cross Process, Day for Night, Duotone, Poster, GameBoy, Solarize, Negative, Thermal, Night Vision, Toy Camera and Dreamy, plus Protanopia, Deuteranopia and Tritanopia to check how the game looks with colour blindness. **F11** steps through them (**Shift+F11** goes back) and saves the choice to `Filters.Filter`; `Filters.Strength` fades them. The HUD isn't filtered.
- Your own `.cube` LUTs as photo filters: put them in `BepInEx/config/LightGreen.filters/`. The built-in filters are in `BepInEx/config/LightGreen.filters.json`, which reloads when saved.

### Changed

- `LightGreen.presets.json` and `LightGreen.filters.json`: colours are written as `[r, g, b]` (the old `{"r": …}` form still reads), and `//` comments and trailing commas are allowed. A mistake is reported in the log with its line and column (or the setting, e.g. `filters[0].saturation`); while you play, the previous presets or filters stay until it's fixed, and at start the built-in ones are used.

### Fixed

- `LightGreen.presets.json` is written in full, and editing it works. Earlier versions saved only its version number there, so the built-in presets were always used and edits did nothing. On the first start, the old file is kept as `LightGreen.presets.json.v6.bak` and replaced with the full presets.

## [0.1.1] - 2026-11-18

### Added

- **F10** switches the rain off and on, coming back as heavy as it last was (or 1), and saves it to `Effects.Rain` (`Keys.RainKey`).
- `Brightness.Day` and `Brightness.Night` make days and nights brighter or darker on every hole, including at the hole's own time of day. The sun or moon, fill light, sky and haze change together; lit windows, lampposts, glowing balls and explosions keep their brightness.

### Changed

- Effects can be turned up past 2. Each has its own most, where turning it up further stops making a difference or starts to look broken, flash too hard or cost too much: 4 for most, 3 for `ColorGrading`, `WaterTuning`, `IceGlints`, `BallGlow`, `Lightning` and `Rain`, and still 2 for `TiltShift` and `Footprints`.

### Fixed

- On Snow holes at Dawn, Morning, Golden hour and Sunset, the undersides of snow and ice no longer turn yellow-green: the time of day changes how bright the fill light is, not its colour.

## [0.1.0] - 2026-11-18

The first release.

### Added

- Time of day: **F9** steps through Dawn, Morning, Noon, Golden hour, Sunset, Blue hour and Night, and back to the hole's own; the sun, sky, light, haze and water follow, blending over a few seconds (`TimeOfDay.*`).
- Colour grading and distance haze for each biome and time of day, with the colours in `LightGreen.presets.json`.
- Shadows that lean toward the biome's hue, cool in Snow and warm in Desert, with players and their cosmetics left as they are (`Effects.ShadowTint`).
- Sun highlights on water that follow the time of day, and more sparkle on snow (`Effects.WaterTuning`, `Effects.IceGlints`).
- Sharper sun shadows that reach further: at least 4096 px, out to 200 m (`Quality.SunShadowResolution`, `Quality.SunShadowDistance`).
- A lens flare toward a low sun, a miniature (tilt-shift) look for the hole overview flyover, and depth of field in photo mode; vignette and chromatic aberration, off by default.
- Ambient occlusion on every course through the game's own HTrace AO, worked out without the grass blades so open grass stays even (`Effects.AmbientOcclusion`, `Quality.AmbientOcclusionQuality`).
- `Shading.Grass` to hide the grass blades.
- Light from explosions, muzzle flashes and rocket and freeze-bomb trails, gentler with the game's Explosion flashes option off (`Effects.EffectLights`).
- Light from the Thunderstorm item's lightning strikes (`Effects.Lightning`).
- Balls glow evenly at night, your own the brightest (`Effects.BallGlow`, `Effects.BallGlowOwnOnly`).
- City holes at night: building windows and vehicle lights glow, lampposts light the street, and bright lights bloom (`Effects.CityNight`).
- Footprints in snow last longer and show as blue-grey dents (`Effects.Footprints`, `Effects.FootprintSeconds`, `Effects.FootprintMax`).
- Optional rain: streaks, splashes and a grey overcast sky, off by default (`Effects.Rain`).
- **F8** switches LightGreen off and on to compare with the game's own look (`Keys.ToggleKey`), and `General.Enabled` turns it off entirely.
- The settings file is reloaded within a second of being saved.

[unreleased]: https://github.com/lmkHenlo/LightGreen/compare/v0.6.2...HEAD
[0.6.2]: https://github.com/lmkHenlo/LightGreen/compare/v0.6.1...v0.6.2
[0.6.1]: https://github.com/lmkHenlo/LightGreen/compare/v0.6.0...v0.6.1
[0.6.0]: https://github.com/lmkHenlo/LightGreen/compare/v0.5.3...v0.6.0
[0.5.3]: https://github.com/lmkHenlo/LightGreen/compare/v0.5.2...v0.5.3
[0.5.2]: https://github.com/lmkHenlo/LightGreen/compare/v0.5.1...v0.5.2
[0.5.1]: https://github.com/lmkHenlo/LightGreen/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/lmkHenlo/LightGreen/compare/v0.4.2...v0.5.0
[0.4.2]: https://github.com/lmkHenlo/LightGreen/compare/v0.4.1...v0.4.2
[0.4.1]: https://github.com/lmkHenlo/LightGreen/compare/v0.4.0...v0.4.1
[0.4.0]: https://github.com/lmkHenlo/LightGreen/compare/v0.3.1...v0.4.0
[0.3.1]: https://github.com/lmkHenlo/LightGreen/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/lmkHenlo/LightGreen/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/lmkHenlo/LightGreen/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/lmkHenlo/LightGreen/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/lmkHenlo/LightGreen/releases/tag/v0.1.0
