# Open Madness — Agent & Developer Guide (`AGENTS.md`)

Welcome to **Open Madness**, a clean-room, open-source Unity 6 LTS (`6000.3.27f2`, Universal Render Pipeline) game engine reimplementation for **Midtown Madness 2** (2000), **Midtown Madness 1** (1999), and community `.ar` mods.

This document captures the architectural rules, binary format specifications, coordinate conventions, physics behaviors, and hard-won engineering lessons from building the project. **AI coding agents and contributors must read and follow these guidelines before modifying the codebase.**

---

## 1. Clean-Room, Legal & Distribution Guardrails (CRITICAL)

Open Madness is a **Bring Your Own `.ar` Archives** engine reimplementation. Every change must preserve the repository's clean-room status:

1. **Zero Proprietary Game Assets in Git or Builds:**
   - **Never** commit or bundle `.ar` archives, extracted `.pkg`/`.psdl`/`.bms`/`.tex`/`.dds`/`.bai`/`.wav` assets, or retail save files (`.dat`, `.sav`, `.rec`, `players.dir`) in the repository or inside `Assets/Resources/` or `Assets/StreamingAssets/`.
   - All game assets load dynamically at runtime from `<ProjectRootOrBuildDir>/resources/`.
   - `.gitignore` excludes `/resources/*.ar`, `/resources/players/`, and `/settings.json`.
   - Standalone builds (`MM2StandaloneBuilder`, `MM2ResourcesBuildProcessor`) ship an **empty** `resources/` and `resources/players/` directory with a `README.txt` instructing players to copy in their own `.ar` files and optional `players/` save folder.

2. **Code & Comment Hygiene:**
   - **Never** hardcode licensed car manufacturer brand names (`Ford`, `Aston Martin`, `Ferrari`, `Audi`, `Panoz`, `Freightliner`, `Volkswagen`, etc.) or verbatim copyrighted vehicle marketing blurbs in C# source files or scenes. Always use internal `.ar` basenames (`vpmustang99`, `vpbullet`, `vpdb7`, `vpbug`, etc.) and read display names/descriptions dynamically from mounted `.ar` archives (`tune/vehicle.csv`, `localize/*.str`, `mm1_car_names.txt`) with generic fallbacks (`"Default Vehicle"`, `"Default City"`).
   - **Never** hardcode developer-specific absolute paths in code or comments.

3. **Zero Assumptions About Installed Archives (Graceful Degradation):**
   - Users may run Open Madness with **only MM2**, **only MM1**, **both MM1 + MM2**, or **custom community mod `.ar` files** (including when zero archives are present).
   - Every system must degrade gracefully when specific cities, vehicles, or modes are missing, for example we:
     - Hide the `CRASH COURSE` button if `MM2RuntimeCityLoader.GetCrashCourseCities().Count == 0` (e.g., MM1-only installs).
     - Hide individual race mode tabs (`BLITZ`, `CIRCUIT`, `CHECKPOINT`) if the selected city defines 0 events for that mode.
     - If the live 3D menu background city is not installed, fall back automatically to the static gradient background.
     - If a city lacks a `hudmap_<city>` texture, synthesize the placeholder preview sprite in `MM2MenuController`.

4. **Third-Party Licensing & Attribution (`THIRD_PARTY_NOTICES.md`):**
   - `THIRD_PARTY_NOTICES.md` is the **single source of truth** for third-party notices (bundled Open Sans UI fonts under SIL OFL 1.1 and the MIT-licensed `mmclone_v2` vehicle physics port in `AuthenticMM2PhysicsEngine.cs`). Use the concise `Files` / `Source` / `Copyright` / `License` structure in `THIRD_PARTY_NOTICES.md` and place granular upstream file/revision links as comments in the relevant source file.
   - `MM2MenuController` reads `THIRD_PARTY_NOTICES.md` dynamically at runtime for the Help/About screen (`LoadThirdPartyNoticesForHelpScreen()`)—**never** duplicate third-party license text in C# UI strings. Both `THIRD_PARTY_NOTICES.md` and `Assets/Resources/Fonts/OFL.txt` are automatically copied into standalone build output directories.

---

## 2. Project & Scene Architecture

### Scenes (`Assets/Scenes/`)
- **`MenuSystem.unity` (Build Index 0):** Startup scene containing `MM2_MenuSystem` (`MM2MenuController`). If the user runs `GoDrive.unity` first in the Editor without going through the menu, `MM2MenuBootstrap` redirects to `MenuSystem.unity` on startup.
- **`GoDrive.unity` (Build Index 1):** Active driving scene containing `PlayerVehicle` (`ArcadeVehicleController`, `VehiclePaintjob`, `MM2VehicleDamage`, `VehicleAudio`), `Main Camera` (`ArcadeChaseCamera`), and `Directional Light`. Everything else (city geometry, sky, lighting, props, traffic, cops, opponents, pedestrians, HUD) is constructed dynamically at runtime from `.ar` archives.

### Core Script Modules (`Assets/Scripts/`)
| Directory | Script | Responsibility |
| :--- | :--- | :--- |
| `Archive/` | `MM2ArchiveSystem.cs` | Virtual File System (VFS) mounting `.ar` files from `resources/` (`DAVE`, `ARES`, `PKZIP`, and `AR-locked PKZIP`). Base archives mount first; mod archives mount second so mods override retail assets. |
| `Archive/` | `MM2RuntimeDecoders.cs` | Runtime binary decoders for `.tex` (14-byte header + BGRA palette), `.tga`, `.dds` (MM1 16/24/32-bit + `.lut` palettes), `.bmp`/`.jpg`/`.png`, and `.wav` (PCM & 4-bit IMA ADPCM -> `AudioClip`). |
| `Archive/` | `MM2RuntimePkgLoader.cs` | Parses MM2 `PKG3` (`.pkg`) and MM1 `3HSM` (`.bms`) 3D meshes and 48-byte `.mtx` wheel/pivot matrices into 32-bit `UnityEngine.Mesh` and URP materials (including dashboard sub-parts and detachable body parts). |
| `Archive/` | `MM2RuntimeCityLoader.cs` | Discovers cities (`tune/*.cinfo`), races, Crash Courses (`mmcrashdata.csv`, `crash*data.csv`), Cruise spawn mods (`city/spawn_<city>_*.txt`), and rewards (`*_rewards.csv`). Builds 3D cities at runtime from MM2 `.psdl`/`.inst`/`.pathset` or MM1 `.ptl`/`.cells`/`cull*.bms`/`.fcd`/`.bng`/`.gizmo`, plus `MM2DrawbridgeGroup` and `MM2SkyDomeFollower`. |
| `Archive/` | `MM2RoomVisibilityManager.cs` | Parses MM2 `city/<map>.cpvs` visibility bitsets and toggles batched `4×4` PSDL spatial room clusters (auto-split at `<= 120` submeshes for `GPUResidentDrawer`) plus distance-culled (`165–300m`) per-room dormant street props recursively (`1 Hop`, `2 Hops`, `3 Hops`, or `Full Map`) while keeping physics colliders active. |
| `Archive/` | `MM2AmbientCityLife.cs` | Spawns and animates ambient harbor ferries, sailboats, Chicago River boats (`anim_boat.csv`), and curbside parked cars (independent of `TrafficDensity`). |
| `Archive/` | `MM2BangerSystem.cs` | Interactive crashable street props, trees, traffic lights, procedural sidewalk props (`proprules.csv`/`propdefs.csv`), and breakable glass (`tune/banger/*.dgBangerData` & MM1 `*.mmbangerdata`). |
| `Archive/` | `MM2EnvironmentManager.cs` | 16-condition (`4 TimeOfDay × 4 Weather`) lighting (`.lt00..15`), linear fog (`_fog.csv`), sky dome textures (`.sky`), `_fa` wet road / `_ni` night window swapping, `.movie` animated city/water textures, subterranean tunnel ceiling probing, optional reflection cubemap, rain particles (`rain.asBirthRule`), weather audio, and wet-road friction scaling. |
| `Archive/` | `MM2PlayerManager.cs` | Binary-compatible reader/writer for `resources/players/` (`players.dir`, `playerN.sav`, `<city>/playerN.rec`, `<city>/amateur.dat`, `<city>/pro.dat`) with CRC-32 validation (`0xEDB8B23B`). Automatically creates a clean Amateur `DriverX` profile if `resources/players/` is missing. *(Note: MM1 savegames are not supported.)* |
| `Vehicle/` | `MM2CarSim.cs` | Authentic vehicle simulation (`MM2Engine`, `MM2Transmission`, `MM2Drivetrain`, `MM2Wheel`, `MM2Aero`, `MM2Gyro`, `MM2CarSim`) driven by `.vehcarsim`/`.mmcarsim` and `.vehGyro`. |
| `Vehicle/` | `IVehiclePhysicsEngine.cs`, `ArcadePhysicsEngine.cs`, `AuthenticMM2PhysicsEngine.cs` | Pluggable vehicle physics backends selectable in Options (`settings.json`): Open Madness Arcade (`WheelCollider`) and Authentic MM2 (AGE brush-tire & raycast suspension). |
| `Vehicle/` | `ArcadeVehicleController.cs` | Thin `MonoBehaviour` vehicle facade delegating physics to the active `IVehiclePhysicsEngine`, plus input reading, 4-wheel surface-specific particle emitters (rain spray, water splash, grass, dirt, snow, smoke), and dynamic lights (`L` headlight toggle, brake/reverse lights). |
| `Vehicle/` | `VehiclePaintjob.cs` | `VehicleCatalog` discovery (`tune/*.info`), paintjob material switcher, and runtime mesh/wheel-collider/audio/dashboard configurator. |
| `Vehicle/` | `MM2VehicleDashboard.cs` | 3D cockpit POV dashboard (`*_dash.pkg`, `*_dash.asNode`, `.mtx` pivots) with rotating steering wheel, analog needles, gear indicator, and HUD rear-view mirror (`Backspace`, hidden by default). |
| `Vehicle/` | `MM2VehicleDamage.cs`, `MM2DetachablePart.cs` | Speed/mass-based collision damage (`.vehcardamage`), directional `_dmg` texture swapping, detachable hoods/doors/bumpers/spoilers, material-keyed impact audio (`default_impacts.csv`), progressive engine smoke (`fxpt8.tex`), wheel detachment on total, and Cruise-mode auto-repair. |
| `Vehicle/` | `MM2UnderCarShadow.cs`, `MM2SkidmarkSystem.cs`, `MM2CollisionEffects.cs` | Ground-hugging URP contact shadow quad (`RaycastNonAlloc`), persistent tire skidmarks, and collision spark/debris bursts. |
| `Vehicle/` | `VehicleAudio.cs` | Multi-sample CSV engine audio (`aud/cardata/player/<basename>.csv`) with 2-clip fallback, gear-shift/reverse whine, surface-aware tire squeal/roll, suspension thump, heavy-vehicle air-brakes, subterranean tunnel `AudioReverbFilter`, horn (`H`/`Enter`), and police siren toggle. |
| `AI/` | `MM2AiMapData.cs` | Parses MM2 `CAI1` `.bai` and MM1 `.bai` road networks, `.aimap` configs, and `.opp` opponent routes. Provides elevation-aware road snapping and U-turn-penalized race route finding. |
| `AI/` | `MM2TrafficManager.cs` | Ambient rail-following traffic (`va_*`) with lane following, Hermite intersection turns, traffic light/stop sign compliance, turn signals (`SLIGHT0_L`/`SLIGHT1_L`), post-collision steer-back lane recovery, and multi-lane obstacle-avoidance lane changes. |
| `AI/` | `MM2PoliceManager.cs` | `vpcop` and Crash Course pursuer AI (`StationaryWatch`, `Patrol`, `Pursuit` states) with coordinated multi-cop pursuit roles (`LeadTail`, `LeftFlank`, `RightFlank`, `AheadIntercept`), dynamic traffic avoidance, wedged-stuck reverse recovery, roof lightbars (`SIREN0_L`/`SIREN1_L`), and 3D sirens. |
| `AI/` | `MM2OpponentManager.cs` | Checkpoint & Circuit race opponents (`1..7`) and Crash Course target/follow cars. |
| `AI/` | `MM2PedestrianManager.cs` | Sidewalk pedestrians decoded from `.skel`/`.mod`/`.anim` (MM2 `anim/` and MM1 `rex/`) with outfit palettes, screams, dive-away animations, and hard vehicle exclusion so they can never be struck. |
| `AI/` | `MM2SpecialTrafficManager.cs` | San Francisco Cable Cars (`va_cablecar_f`), London Underground trains (`va_ug_l`), and Chicago Elevated "L" trains (`r_l_train`), independent of `TrafficDensity`. |
| `UI/` | `MM2MenuController.cs` | Widescreen-responsive menu UI (`ScreenMatchMode.Expand`), Driver profiles/stats/records, Races & Starting Point picker, Crash Course Hub, Select Vehicle 3D turntable & `640x480` Showcase modal, Options (`settings.json`), Help/About, and Event Results. |
| `UI/` | `MM2GameplayHud.cs` | Digital/needle gauges, checkpoint/lap/place counters, timer, 3D green guidance arrow (`hudarrow01.pkg`), rotating minimap (`hudmap_<map>.pkg`; `E` zoom, `Tab` toggle, `F` orientation), and optional rear-view mirror (`Backspace`). |
| `UI/` | `MM2RaceManager.cs` | Orchestrates Cruise, Blitz, Checkpoint, Circuit, and Crash Course rules, gates (`pt_check.pkg` / `check_f.bms`), water hazards, announcers, music, and progression unlocks. |
| `UI/` | `MM2BenchmarkRunner.cs` | Deterministic CLI Benchmark Mode (`--benchmark`) with `.bai` road-following autopilot, frame-phase & per-script `MM2PerfProfiler` timing, `FrameTimingManager` CPU/RT/GPU stats, draw-call/GC/scene audits, and JSON report export. |
| `Camera/` | `ArcadeChaseCamera.cs` | Near/Far chase, bumper, and 3D cockpit POV views (`C` key) scaled to vehicle bounds, velocity-trail drift angle, steep downhill pitch elevation, terrain anti-clipping, and post-event/water-sinking/totaled 3/4 orbit zoom-out. |
| `Editor/` | `MM2StandaloneBuilder.cs` | CLI/menu standalone build pipeline (`OpenMadness/Build/`) and `ShaderKeepAlive` material generator to prevent URP shader variant stripping. |

---

## 3. Binary Formats & Virtual File System Gotchas

### `.ar` Archive Containers (`MM2ArchiveSystem`)
`MM2ArchiveSystem` detects container types by header magic rather than filename:
1. **`DAVE` (`0x45564144` / `DAVE`):** Standard MM2 archive (`0x800` header, 16-byte MFT entries, null-terminated string table). When `real_size != ar_size`, decompress using raw Deflate (`DeflateStream`, equivalent to `zlib` window bits `-15`).
2. **`ARES` (`0x53455241` / `ARES`):** Standard MM1 archive (`ui.ar`, `core.ar`, `audio.ar`). Uses a 16-byte header, 12-byte bitpacked hierarchical directory tree entries, uncompressed 16-byte aligned payloads, and `\x01` integer token substitution in the string table.
3. **Standard `PKZIP` (`PK\x03\x04`):** Used by most community `.ar` vehicle and city mods.
4. **`AR-locked PKZIP` (`AR\x00\x00` or zeroed local headers with a valid `PK\x05\x06` End of Central Directory):** Used by protected community mods. Parse directly from the Central Directory at the end of the file and calculate payload start past the 30-byte Local File Header.

### `.tex` & `.dds` Textures (`MM2RuntimeDecoders`)
- **`.tex` Header is Strictly 14 Bytes:** `uint16 width, height, format, mipCount, pad; uint32 flags`. Do **not** read 16 or 28 bytes before the palette—doing so shifts palette indices and corrupts colors.
- **BGRA Palette & Bottom-Up Scanlines:** Paletted `.tex` formats (`1` P8, `2` P8A8, `14` PA8, `15` P4, `16` PA4) store 4-byte palette entries in **BGRA** order (`B, G, R, A`), and image rows are stored bottom-to-top.
- **MM1 `.dds` Textures:** MM1 `.dds` files are *not* DXT1/DXT5 compressed; they are uncompressed 16-bit (`ARGB4444`, `RGB565`, `ARGB1555`), 24-bit, or 32-bit textures, or 8-bit paletted textures paired with external `.lut` lookup tables.
- **Texture Wrap Modes & Alpha Bleeding:**
  - **City `.tex` textures** must force `TextureWrapMode.Repeat` even when header `flags & 0x2` is set. Clamping city textures causes stretched "barcode" stripes on PSDL building walls and roads that tile UVs outside `[0, 1]`.
  - **UI textures (`LoadUiTexture`), foliage (`treesmall*`), and light glow sprites** must use `TextureWrapMode.Clamp` and bleed opaque neighbor RGB colors into `alpha == 0` pixels so bilinear filtering and mipmaps do not produce dark fringes or top/bottom border lines.
  - **3D Dashboard `.tga` Orientation:** Dashboard materials (`MM2RuntimePkgLoader.GetOrCreateDashboardMaterial`, `MM2VehicleDashboard.BuildGearVariantMaterials`) must use `MM2RuntimeDecoders.LoadTexture` (3D `.pkg` UV orientation), **not** `LoadUiTexture`—`LoadUiTexture` flips `.tga` vertically and renders modded dashboards upside down.
- **`.movie` Animated City & Water Textures:** Scripts at `tune/<stem>.movie` define `rate <fps>` and play frame sequences named `<stem>-0001..NNNN` (plus night variants `<stem>-0001_ni..NNNN_ni`, e.g. `s_ocean`, `s_thames`, `s_pond`, `s_water`, and animated billboard mods). Register materials (including horizon water in `BuildRuntimeHorizonWater`) via `MM2EnvironmentManager.RegisterDynamicMaterial` so frame cycling runs automatically.

### `.pkg` (`PKG3`) & `.bms` (`3HSM`) 3D Models (`MM2RuntimePkgLoader`)
- **Model-Type Precedence (`PKG3` over `3HSM`):** When a vehicle basename exists in both MM2 `PKG3` (`.pkg`) and MM1 `3HSM` (`.bms`) formats (e.g., `vpbug`, `vpmustang99`, `vpcop`, `vpbus`, `vpsemi`), **always prioritize `PKG3` (`.pkg`) based on model format** (`HasMm2PkgModel` over `HasMm1BmsModel`), regardless of archive filename.
- **Triangle Lists, Not Strips:** Despite the field name `nStrips` in `PKG3` documentation, geometry index buffers are standard **Triangle Lists** (`3` indices per face).
- **Shader Count Header & City Compact Shaders:**
  - In `.pkg` `shaders` chunks, the first `uint32` is a header flag (`132`/`133`) and the second `uint32` is `nShadersPerPaintjob`.
  - In city `.pkg` props (`nPaintjobs & 0x80` set), shader entries use a compact **16-byte** tail after the null-terminated texture name instead of the 68-byte vehicle shader layout.
- **Untextured Diffuse-Color Shaders:** Some `.pkg` models (such as San Francisco's ferry `sp_carferry01_f.pkg`) have empty texture names (`""`) and rely on the shader's `DiffuseColor` RGB values. Synthesize `__color_RRGGBB` solid-color materials rather than skipping sections with empty texture names.
- **Left/Right Split Damage Sections:** Several vehicles (`vpbullet`, `vpdb7`) split `BODY_H` into left and right halves where one half references `*_dmg` shader slots by default. Remap `*_dmg` shader indices to their clean counterparts during initial load and swap them dynamically in `MM2VehicleDamage` only when that zone takes damage.
- **Dynamic Light Chunks & Additive Glow Sprites (`HLIGHT_*`, `TLIGHT_*`, `BLIGHT_*`, `RLIGHT_*`, `fxltcone`, `fxltglow*`):** Never merge `HLIGHT_H`/`_L` or `TLIGHT_H`/`_L` into static `Body_Mesh` (many mod cars use flat billboard quads for `HLIGHT_H`). Build them as separate child GameObjects under `VehicleLights`. For light glow sprites and headlight cones (`glow`, `toplight`, `sirlight`, `fxltcone`), use `Universal Render Pipeline/Unlit` with additive `SrcAlpha One`, `ZWrite Off`, and luminance-masked alpha (`GetOrCreateAdditiveGlowTexture`) so black texture corners with `A=255` never render as grey fog-tinted prisms.
- **3D Dashboard `.mtx` Pivots & Gear Indicator:** Dashboard `.mtx` files store the authored rotation pivot origin in bytes `24..35` (`mtx.Size`), which equals `Center` on retail cars but differs on many mod interiors. Always pivot steering wheels and gauge needles around `mtx.Size` in `MM2VehicleDashboard.BuildPivotedDashPart`, and read `GearPivotOffset` (falling back to `GearOffset`) from `*_dash.asNode` to position `gear_indicator_H`.
- **Opt-In Glossy Vehicle Reflections:** Vehicle clearcoat smoothness/metallic tuning and reflections are gated behind `MM2GameSession.VehicleReflectionMode` (`0 = Off` default, `1 = Static Sky` procedural cubemap, `2 = Real-Time` time-sliced car `ReflectionProbe`, persisted in `settings.json` with backward-compatible `EnableVehicleReflections` accessor). Include reflection enabled state in `MM2RuntimePkgLoader`'s material cache key; `MM2UnderCarShadow` remains active regardless of reflection mode.

---

## 4. Coordinate Systems, Handedness & Rotation Conventions

The original Angel Game Engine (AGE) is **Right-Handed** (`-Z` forward, `+Y` up, `-X` left / `+X` right). Unity is **Left-Handed** (`+Z` forward, `+Y` up, `-X` left / `+X` right).

### Runtime Vehicles (`.pkg`, `.bms`, `.mtx`)
- **Vertices:** `(x, y, -z)`
- **Normals:** `(nx, ny, -nz)`
- **Triangle Winding:** Reverse `(i0, i2, i1)`
- **Wheel `.mtx` Pivot Offsets:** `(pos.x, pos.y, -pos.z)`
> **WARNING:** Do **not** negate `X` (`(-x, y, -z)`) when building vehicle `Mesh` objects in memory at runtime! Negating both `X` and `Z` was only used in legacy offline `.obj` exporters because Unity's `.obj` file importer automatically negates `X` a second time. Negating both `X` and `Z` in runtime `Mesh` construction mirrors the vehicle left-to-right (putting the steering wheel on the wrong side and flipping asymmetric textures).

### Runtime Cities, Props, AI Roads & Waypoints (`.psdl`, `.inst`, `.pathset`, `.bai`, `waypoints.csv`)
- **World Positions:** Convert AGE `(x, y, z)` to Unity `(-x, y, z)`.
- **3x3 Transform Matrices (`.inst`, `.bng`, `.gizmo`, `.opp`):** Convert a right-handed basis `(right, up, back)` into Unity by mapping `unityRight = (-r.x, r.y, r.z)`, `unityUp = (-u.x, u.y, u.z)`, and `unityForward = (b.x, -b.y, -b.z)` (since AGE forward is `-back`).
- **Yaw Angles Across File Types:**
  - **`waypoints.csv` (Column 3 `a`):** Stores `-yawDeg` in AGE space -> Unity rotation is `Quaternion.Euler(0f, a + 180f, 0f)`.
  - **`.opp` Opponent Files (Row 0, Column 3), `.aimap` `[Police]`, and Cruise `spawn_*.txt`:** Store `+yawDeg` -> Unity rotation is `Quaternion.Euler(0f, 180f - col3, 0f)`.
  - **Checkpoint Arches (`pt_check.pkg`):** Arches are symmetric and frequently authored 180° reversed relative to street direction in `waypoints.csv`. When snapping checkpoints to `.bai` lanes in `MM2AiMapData.BuildRaceRouteThroughAnchors`, treat gate forward vectors as **unsigned** (`Mathf.Abs(Vector3.Dot(laneDir, gateFwd)) >= 0.35f`).

---

## 5. City Loading, Water, Bridges & Bangers

### MM2 (`.psdl`) vs. MM1 (`.ptl` / `.cells` / `.fcd`) Cities
- **MM2 Cities:** Built from `city/<map>.psdl` (rooms, road strips, crosswalks, tunnels, facade slivers), `city/<map>.inst` (static & breakable prop placements), and `city/<map>*.pathset` (extra props such as Crash Course ramps, ferries, slalom cars, and London's movable Tower Bridge spans `london_bridge.pathset`).
- **MM1 Cities (e.g., Chicago):** Built from `<map>.ptl` + `<map>.cells` + `cull*.bms`. Static cell geometry is split across `_h.bms`, `_h2.bms`, `_a.bms`, and `_a2.bms` across both `<map>city` and `<map>lm` archives. Facades (`.fcd`) require rendering `GRND_*` ground plazas alongside `BLDG_*`, `UPPER_*`, and `TOP_*` chunks so city blocks have solid ground beneath buildings.
- **Z-Fighting Prevention:** Enable backface culling (`BackfaceCulledBucketSuffix`) on opaque MM2 PSDL and MM1 `.bms` city geometry (including bridge-approach `RINTER` underpasses), alongside coplanar wall bias and a tight camera near/far clip range, to prevent flickering on overlapping facades and underpasses.

### Water Planes & Deep Water vs. Driveable Ponds
- **Deep Water vs. Shallow Water:** Only `deepwater` textures (`s_ocean`, `s_thames`, `l3water`, and MM1's `t_water` at or below lake level `Y <= 0.05m` in `cull81_a2..cull95_a2.bms`) should have their `MeshCollider` stripped and trigger `"Sleep with the fishes!"` water sinking. Shallow `water` textures (`s_pond`, `s_water` used in Hyde Park Lake and Palace of Fine Arts lagoon, as well as elevated fountain basins like MM1's Buckingham Fountain `cull36_h.bms` at `Y = +0.15m`) must retain solid `MeshCollider`s so vehicles can splash and drive across them.
- **`.water` Sea Level Parsing:** `city/<map>.water` contains the sea-level elevation on line 0 followed by integer room indices on subsequent lines. Parse **only line 0**, and ignore sloped coastal boundary triangles (`maxY - minY > 1.2f`) when computing water elevation so the horizon water plane is never lifted into the sky (e.g., on mod maps like Manhattan).
- **Post-Race Water Physics:** Keep `CheckWaterHazard()` active even after `raceFinished` triggers so a car flying into the bay/river as time expires still floats/sinks instead of falling endlessly through the stripped ocean floor.

### Interactive Props ("Bangers" — `MM2BangerSystem`)
- **Dormant Trigger Until Impact:** Breakable props (`MM2BangerProp`) use a **trigger** `BoxCollider` (shifted by `spec.CG`) while dormant. When a vehicle hits the trigger, the prop either spawns `BREAK01..0N` shards or enables a solid `BoxCollider` + dynamic `Rigidbody` and applies impulse from the car's pre-impact velocity. This prevents streetlights, cones, trees, and mailboxes from stopping the player's car for 1 physics frame on impact.
- **Cantilevered Pole & Streetlight Base Colliders:** Tall streetlights, traffic lights, and poles (`tpltst`, `opstlite_*`, `tplttrafc*`, `tptpole`) have overhanging horizontal arms extending over traffic lanes. Compute `BaseBounds` (`y <= minY + 2.8m`) and fit the dormant trigger collider strictly to the ground-level vertical pole shaft so tall buses and trucks driving in their lanes never clip the overhead mast arm.
- **Debris Chain-Reaction Prevention:** `MM2BangerProp.OnTriggerEnter` ignores collisions from other `MM2BangerProp` rigidbodies—only vehicles can knock down dormant props.
- **Trees & Poles Are Breakable:** Never classify trees, foliage, lampposts, traffic lights, or signs as `IsImmovableObstacle` even if their `.dgBangerData` mass/impulse threshold is high. Only massive structural obstacles (`sp_fwy*` freeway pillars, `lp_gantry*`, bridge spans, ferries, and solid buildings) remain immovable.
- **Procedural Sidewalk Props:** `MM2RuntimeCityLoader` populates sidewalk trees, streetlights, trash cans, benches, and meters along PSDL block perimeters using `tune/city/<map>/proprules.csv` and `propdefs.csv`, with intersection corner clearance (`>= 6m`), road triangle overlap rejection, and `Physics.Raycast` grounding.

### AI Traffic, Police & Subterranean Audio Zones
- **MM1 & Motorway `.bai` Routing Rules (`MM2AiMapData` / `MM2TrafficManager`):**
  - Exclude MM1 `nSw == 0` off-road park shortcuts from ambient traffic spawning and routing.
  - Trim converged MM1 `.bai` intersection-center endpoints (`section 0` and `section nSec - 1`) from driving lanes, forbid motorway central-reservation crossings, MM1 `TwinPathId` U-turns, wrong-way one-sided `u12` ramps, and phantom traffic lights on `controlType == 3` motorway interchanges, and merge 1-lane on-ramps into the nearest outer motorway lane.
  - Keep transit and ambient city life (`MM2SpecialTrafficManager` cable cars/trains and `MM2AmbientCityLife` ferries/river boats) independent of `MM2GameSession.TrafficDensity`.
- **Traffic Recovery & Police Formation:** `MM2TrafficManager` recovers settled knocked-off-rail vehicles smoothly back onto the nearest lane and performs multi-lane obstacle-avoidance lane changes (or single-lane lateral swerving) around stopped/wrecked vehicles. `MM2PoliceManager` assigns coordinated roles (`LeadTail`, `LeftFlank`, `RightFlank`, `AheadIntercept`) across active pursuers, applies cop-to-cop separation, avoids non-target ambient vehicles via feelers, and triggers reverse recovery when wedged.
- **Subterranean Tunnel Audio Zones (`MM2EnvironmentManager` / `VehicleAudio`):** `MM2EnvironmentManager` casts 3 upward rays (`>= 2` static downward-facing ceiling hits) to update `IsPlayerUnderground` and `SubterraneanFactor01`, suppressing rain particles and attenuating outdoor weather audio underground while engaging a concrete tunnel `AudioReverbFilter` on `VehicleAudio` (disabled outdoors for zero DSP overhead).

### URP Transparency, Glass & Billboards
- **Breakable Glass, Contact Shadows & Smoke Particles in URP:** When configuring transparent materials (`s_glass.tex`, `kp_harrod_winbot_*`, `MM2UnderCarShadow`, or `Universal Render Pipeline/Particles/Unlit` smoke/spray), explicitly set `_Surface = 1`, `SrcAlpha` / `OneMinusSrcAlpha`, `ZWrite = 0`, enable `_SURFACE_TYPE_TRANSPARENT`, and call `mat.SetShaderPassEnabled("DepthOnly", false)`. If `DepthOnly` is left enabled in URP, transparent quads write to the depth buffer and render as opaque rectangles.
- **Tree Billboard Normals:** Assign uniform upward vertex normals (`Vector3.up`) on `X`-shaped tree billboard meshes (`treesmall*`, `sp_tree*`, `lp_tree*`, `t_*`) so the two intersecting planes receive identical directional lighting without a harsh 90° shadow seam.

### URP Performance & Intentionally Disabled Features (4K Optimization)
Several unused URP pipeline features are intentionally disabled in `Assets/Settings/PC_RPAsset.asset`, `Assets/Settings/PC_Renderer.asset`, and enforced at runtime in `MM2EnvironmentManager.ApplyUrpPerformanceSettings()` to maximize high-resolution (4K) frame rates. **If future features or shaders rely on any of these, re-enable them in both the URP asset and `ApplyUrpPerformanceSettings()`:**
- **Camera Depth Texture (`m_RequireDepthTexture: 0` / `supportsCameraDepthTexture = false`):** Disabled because no active shaders sample `_CameraDepthTexture`. Re-enable if adding depth-fade water, soft particles, or depth-based post-processing.
- **Camera Opaque Texture (`m_RequireOpaqueTexture: 0` / `supportsCameraOpaqueTexture = false`):** Disabled because no shaders perform screen-space refraction or sample `_CameraOpaqueTexture`. Re-enable if adding refractive glass/water or heat-haze distortion.
- **Opt-In HDR Color Buffers (`m_SupportsHDR: 0` by default / toggled dynamically via `HdrBloomMode`):** Disabled when `MM2GameSession.HdrBloomMode == 0` to halve 4K color-buffer memory bandwidth (`RGBA8` vs. `RGBA16F`), and enabled automatically at runtime when HDR/Bloom (`Low`/`Medium`/`High`) is selected.
- **Forward+ Rendering Path (`m_RenderingMode: 2` on both `PC_Renderer.asset` and `PC_Renderer_SSAO.asset`):** Required for Unity 6's `GPUResidentDrawer` (`m_GPUResidentDrawerMode: 1`), which GPU-batches the ~6,800 street props per city, and also provides clustered per-pixel additional lighting for opt-in dynamic headlights and police strobes. Do **not** switch any URP renderer in `m_RendererDataList` to Standard Forward (`0`), as doing so silently disables `GPUResidentDrawer` across the entire pipeline. On Linux standalone builds, `MM2StandaloneBuilder` configures `[Vulkan, OpenGLCore]` so players get native Vulkan + `kGfxThreadingModeClientWorkerNativeJobs` rather than OpenGL-over-Zink translation.
- **Additional Light Shadows (`m_AdditionalLightShadowsSupported: 0`) & Soft Shadow Quality (`m_SoftShadowQuality: 1`):** Additional-light shadows are disabled because no headlights, sirens, or fill lights cast shadows (`LightShadows.None`); re-enable if future spot/point lights need shadows. Soft shadow filtering uses 4-tap PCF (`Low`) instead of 7x7 tent (`High`) to avoid heavy 4K fragment cost, and main-light shadow quality is configurable under **Options → Video → Shadow Quality** (`Off`, `Low`, `Medium [Default: 2048px, 2 cascades, 160m]`, `High`, `Ultra`).
- **Screen-Space Ambient Occlusion (`ScreenSpaceAmbientOcclusion` `m_Active: 0` by default):** Kept disabled on default renderer `PC_Renderer.asset` (`MM2GameSession.EnableSsao = false` in `settings.json`) and exposed as a live toggle under **Options → Video → Ambient Occlusion (SSAO)**. A companion `PC_Renderer_SSAO.asset` (`m_Active: 1`) is registered as renderer index 1 in `PC_RPAsset.asset` so URP's `ShaderBuildPreprocessor` emits `PrefilteringMode.Select` (compiling both SSAO-off and SSAO-on shader variants in standalone builds). Turning SSAO off avoids a full-resolution `DepthNormals` prepass and SSAO blur passes at 4K.
- **AMD FidelityFX Super Resolution 1.0 (FSR) & Opt-In Graphics Enhancements (2-Tab Video Options):**
  - Video Options is organized into `DISPLAY & QUALITY` (Display, Resolution, Window Mode, Culling Depth, Shadow Quality, FSR) and `GRAPHICS` (Anisotropic Filtering `Off/4x/8x/16x`, Anti-Aliasing `Off/FXAA/SMAA/TAA`, Vehicle Reflections `Off/Static Sky/Real-Time`, HDR & Bloom `Off/Low/Med/High`, Dynamic Lights `Off/Player Only/Player + AI`, Surface Detail `Off/Normals Only/Normals + Puddles`), plus left-panel toggles for SSAO, Live 3D UI, FPS Counter, Enhanced Water, and Atmosphere & Grading. Every enhancement defaults to minimal/Off and incurs zero pass or allocation cost when disabled.
  - **Post-Processing Variant Preservation:** `Assets/Settings/UniversalRenderPipelineGlobalSettings.asset` sets `m_StripUnusedPostProcessingVariants: 0` so runtime `MM2_GlobalPostVolume` (`Tonemapping` ACES, selective `Bloom`, `ColorAdjustments`, `Vignette`) works in standalone builds. `renderPostProcessing` is enabled on 3D display cameras only when FSR, AA, HDR/Bloom, or Atmosphere is active; Atmosphere alone keeps `supportsHDR = false` (LDR).
  - **Real-Time Car Reflection Probe:** Mode `2` attaches a time-sliced (`IndividualFaces`, `128×128`, `farClipPlane = 800m` to capture the `~730m` sky dome, excluding Layer `30` minimap & Layer `5` UI) `ReflectionProbe` to the player car and dynamically toggles `QualitySettings.realtimeReflectionProbes` (off in `ProjectSettings/QualitySettings.asset` by default).
  - **Procedural Water & Surface Maps:** Water wave normals, asphalt/facade normal maps, and rainy wet-road puddle `_MetallicGlossMap` textures are synthesized lazily only when enabled; `MM2StandaloneBuilder` preserves `Keep_URP_Lit_Opaque_NormalMap*.mat` variants so standalone builds never strip `_NORMALMAP` or `_METALLICSPECGLOSSMAP`.
  - **Pooled Dynamic AI Lights:** `DynamicVehicleLightsMode = 2` uses a zero-GC 6-slot `LightType.Spot` pool (`LightShadows.None`) in `MM2EnvironmentManager` that snaps to the nearest active-headlight police/opponent/traffic vehicles within `78m` in dark/bad weather (plus boosted police pursuit strobes), while mode `>= 1` enhances player headlight pools and adds lazy rear brake/reverse and player siren strobe lights.
- **CPU & Draw-Call Hygiene (Learned from Profiling):**
  - **Zero Per-Frame Scene Scans:** Never call `FindFirstObjectByType<T>()` or `FindObjectsByType<T>()` inside `Update()`, `FixedUpdate()`, `LateUpdate()`, or `OnGUI()`. In a full city (`~53,000+` loaded objects), each scan costs `~1.5–1.8 ms/frame`. Always use cached O(1) static references such as `MM2MenuController.IsMenuOpen` and `ArcadeVehicleController.ActivePlayerCar`.
  - **120-Submesh Limit for `GPUResidentDrawer`:** Unity 6's `GPUResidentDrawer` rejects any `MeshRenderer` with `> 128` submeshes. `MM2RuntimeCityLoader.AttachVisualMeshesToGameObject` auto-splits `4×4` city clusters and landmarks at `120` submeshes so 100% of static city geometry stays on the GPU-driven path.
  - **Prop Distance & Small-Prop Shadow Culling:** `MM2RoomVisibilityManager` keeps buildings visible to the full CPVS horizon while distance-culling dormant street props beyond `165–300m`, and `MM2BangerSystem` disables directional shadow casting on small props (`< 3.0m`, non-foliage).
  - **Offscreen HUD Camera Isolation:** `Minimap_OrthoCamera` isolates its `hudmap` mesh on dedicated Layer `30` (`cullingMask = 1 << 30`, excluded from `Main Camera`), disables shadows/post-processing/MSAA, and renders manually at `20 Hz`. `HudArrow_PerspectiveCamera` likewise disables shadows/post-processing/MSAA and stays disabled whenever no race guidance arrow is active.
  - **Cache Negative Lookups in Per-Frame Loops:** For example, `MM2EnvironmentManager.UpdateAnimatedTextures` caches `Array.Empty<Texture2D>()` on night-only `.movie` billboards during daytime so they do not re-probe archives or allocate strings every frame.

---

## 6. Vehicle Physics & Handling (`IVehiclePhysicsEngine`, `MM2CarSim` & `ArcadeVehicleController`)

- **Always Use `.vehcarsim` (or `.mmcarsim`) for Physics:** `.info` files contain display-only UI bar numbers (`Mass`, `TopSpeed`, `Horsepower`). Actual simulation parameters—`Mass`, `InertiaBox`, `CenterOfGravity`, `Engine.MaxHorsePower`, `OptRPM`, `MaxRPM`, `Trans.Low`/`High`/`GearBias`, and `Tire.StaticFric`/`SlidingFric`—must be read from `tune/vehicle/<basename>.vehcarsim` (or MM1 `.mmcarsim`).
- **Dual Physics Backends & Strict Isolation (`ArcadePhysicsEngine` vs. `AuthenticMM2PhysicsEngine`):**
  - Open Madness ships two selectable C# backends via `IVehiclePhysicsEngine` (configured in Options / `settings.json`): `ArcadePhysicsEngine` (forgiving `WheelCollider` + arcade assists) and `AuthenticMM2PhysicsEngine` (strict AGE brush-tire / raycast suspension / coupled drivetrain / implicit contact solver port adapted from MIT-licensed `mmclone_v2`).
  - **Keep fixes isolated:** Changes to `AuthenticMM2PhysicsEngine` must not alter `ArcadePhysicsEngine` behavior (and vice versa). Store raw authored `.vehcarsim`/`.vehGyro` values (`RawMass`, `RawCenterOfGravity`, `HasAuthoredAero*`/`RawAero*`, `HasAuthoredGyro`/`RawGyro*`) on `MM2CarSimConfig` so Arcade fallback defaults and `EnsureValidDefaults()` never overwrite intentional zero `Aero` damping or missing `.vehGyro` files (`0f` defaults) on heavy vehicles (`vpbus`, `vpddbus`, `vpsemi`, `vpftruck`, `vpeagle`, `vpmoonrover`).
- **`AuthenticMM2PhysicsEngine` (AGE) Invariants:**
  - **Per-Vehicle 2G Gravity:** Applies extra downward `ForceMode.Acceleration` to reach AGE's native `-19.6 m/s²` on the player vehicle only, leaving world bangers and traffic at `-9.81 m/s²`.
  - **Zero Default Road Drag:** Default asphalt has `materialDrag = 0f` (matching `mmclone_v2`'s `LevelMaterialManager.Init`); adding a non-zero road drag floor severely caps top speed.
  - **60 Hz Drivetrain Inertia Calibration:** Calibrate `dt * AngInertia` to `1/60s` so Open Madness's 50 Hz `FixedUpdate` (`0.02s`) does not add +20% rotational inertia on launch.
  - **Countdown Neutral Revving & Instant Launch:** During `IsCountdownHold`, keep the transmission in Neutral with brakes held so throttle revs the engine freely, and transition straight to 1st gear without `WaitingOnGCL` throttle cut on GO (`SetForwardInstant()`). Never call `ResetPhysicsState()` per-frame inside `MM2RaceManager.HoldCarAtStart`.
  - **Faithful Oversteer / Slide Behavior:** Preserve retail `.vehcarsim` + `vehGyro` handling (for example, drift-tuned RWD cars like `vpbullet` intentionally author much lower rear `SlidingFric`/`OptimumSlipPercent` than front and strong `vehGyro.Drift`, requiring throttle feathering and brief counter-steer taps). Players who prefer forgiving slide recovery should use `ArcadePhysicsEngine`.
- **Gear Ratio Curve & 1st-Gear Rotational Inertia:**
  - `GearRatioFromMPH` uses `Engine.OptRPM` (not `MaxRPM`), and intermediate gears follow `exponent = i + (i * (steps - i) * GearBias) / steps`.
  - In `MM2Engine.UpdateRPM`, clamp `effectiveGearForInertia <= 7.2f` and scale drivetrain inertia by `Mathf.Clamp(carMass / 1400f, 0.75f, 1.35f)` so vehicles with short 1st gears (e.g., `vpcab` with `Low = 17.5`) accelerate briskly (`0–27 mph` in `~1.0s`) instead of bogging down on launch.
- **Steering Filter, Drift & Surface-Specific Wheel Particles:**
  - Keyboard/gamepad steering uses the discrete `.asNode` ramp filter (`SteerRate = 4.0/s` in, `ReturnRate = 4.8/s` center return, speed-sensitive max angle reduction) rather than `Input.GetAxis("Horizontal")` double-smoothing.
  - Full-lock steering at speed (`> 22 mph`) engages dynamic rear-end oversteer slip; holding `Space` (handbrake) locks the rear wheels (`3.5x` yaw torque) for 90°/180° J-turns.
  - Query per-wheel ground contacts via `IVehiclePhysicsEngine.TryGetWheelContact(i, out VehicleWheelContact)` and road surface classification via `VehicleAudio.CurrentRoadSurface` (`Asphalt`, `WetAsphalt`, `Grass`, `DirtOrSand`, `Cobble`, `Snow`, `ShallowWater`) to drive 4-wheel particles (rain roostertail spray, water splashes, grass/dirt/snow plumes, dry drift smoke) and surface-specific tire audio.
- **Multi-Sample CSV Engine & Material-Keyed Impact Audio:**
  - `VehicleAudio` parses `aud/cardata/player/<basename>.csv` into RPM-crossfaded engine `AudioSource` bands plus gear-shift and reverse-whine clips, falling back gracefully to 2-clip idle/drive synthesis for MM1 and mod vehicles without an MM2 engine CSV.
  - `MM2VehicleDamage` lazily parses `aud/cardata/player/default_impacts.csv` (AudioIds `0..23`) to key collision audio to the struck banger's `AudioId` or wall material and impact force band.
- **Curb-Forgiving Colliders & Building Wall Damage:**
  - Keep the vehicle's root `BoxCollider` bottom elevated (`>= 0.42m–0.48m`) with a zero-friction `PhysicsMaterial` (`Minimum` friction combine), `>= 0.26m` suspension travel, and forward wheel raycast probes (`StepCurbClimbAssist`) so cars glide over `15–25cm` sidewalk curbs without snagging.
  - Because roads, curbs, and building walls in a city block often share a single combined district `MeshCollider`, `MM2VehicleDamage` records `preStepVelocity` at the start of `FixedUpdate` and inspects all contact normals in both `OnCollisionEnter` and `OnCollisionStay` (filtering for horizontal wall normals `|normal.y| < 0.35f`) so crashing into a building while already touching the road reliably deals damage and plays impact audio.

---

## 7. Unity Lifecycle, Domain Reload & Build Best Practices

1. **Avoid Unity Fake-Null (`??` and `?.`) Pitfalls:**
   - Never use C#'s null-coalescing operator (`??`) on `UnityEngine.Object` methods such as `GetComponent<T>()` or `Shader.Find()` (e.g., `go.GetComponent<Light>() ?? go.AddComponent<Light>()` fails because a destroyed or missing Unity component returns a "fake-null" wrapper that is non-null in managed C#). Always use explicit `if (comp == null)` checks.
2. **Never Call Unity Constructors in Field Initializers:**
   - Never call `new Texture2D(...)`, `new Material(...)`, or `Resources.Load(...)` in field initializers on `MonoBehaviour` classes—Unity throws `UnityException` during serialization. Initialize them inside `Awake()` or `OnEnable()`.
3. **Domain Reload & Scene Transition Resilience:**
   - When switching between `MenuSystem.unity` and `GoDrive.unity` (or when Unity recompiles scripts during Play Mode), `Awake()`/`Start()` will not re-run on persistent objects.
   - Always subscribe to `SceneManager.sceneLoaded` and maintain self-healing `EnsureInitialized()` checks in `MM2GameplayHud`, `MM2BangerProp`, `MM2EnvironmentManager`, and `ArcadeVehicleController`.
4. **Menu Camera GPU Optimization:**
   - While in `MM2MenuController`, disable 3D scene rendering on `Main Camera` (unless the live 3D city preview is active), enable `TurntableCamera` **only** on `MenuScreen.SelectVehicle`, and keep a lightweight `MM2_MenuDisplay1Camera` (`cullingMask = UI`, `farClipPlane = 1f`) active on Display 1 so Unity's Game View never displays `"Display 1 - No cameras rendering"`.
5. **Prevent URP Shader Stripping in Standalone Builds (`ShaderKeepAlive`):**
   - Any URP shader keyword combination enabled dynamically at runtime (such as `_EMISSION`, `_NORMALMAP`, or `_METALLICSPECGLOSSMAP` on `URP/Lit` Opaque/AlphaClip/Transparent for night windows/signs, enhanced water, procedural surface normals, and rainy puddles; `URP/Unlit` AlphaClip/Transparent for 3D dashboards & contact shadows; or `URP/Particles/Unlit` Transparent for smoke/spray) **must** have a corresponding reference material in `Assets/Resources/ShaderKeepAlive/` (registered in `MM2StandaloneBuilder`), otherwise Unity strips those shader variants during standalone builds even though they appear to work in the Editor.
6. **CLI Compilation Check & Standalone Builds:**
   - Before running CLI `-batchmode` commands, check if an interactive Unity Editor instance is already open (`ps aux | grep Unity`)—Unity only allows one Editor instance per project folder at a time, while Unity Hub must remain running for the licensing daemon.
   - For fast (~2s) C# compile verification without launching Unity, invoke Unity's bundled `<UnityEditor>/Data/NetCoreRuntime/dotnet` + `<UnityEditor>/Data/DotNetSdkRoslyn/csc.dll` using references and defines from `Assembly-CSharp.csproj`.
   - To build standalone binaries from the command line:
     ```bash
     # Build Linux x86_64 standalone binary into Build/Linux-x64/
     Unity -batchmode -nographics -quit -projectPath . -executeMethod MM2.Editor.MM2StandaloneBuilder.BuildLinuxCommandLine -logFile /tmp/unity_build.log
     ```
7. **Performance Regression Verification via CLI Benchmark Mode (`--benchmark`):**
   - **Whenever adding or modifying gameplay, AI, physics, audio, rendering, city-loading, or HUD features**, run the deterministic CLI Benchmark Mode (`MM2BenchmarkRunner`) on a standalone build before and after your change to verify there is no CPU, GPU, draw-call, or GC regression:
     ```bash
     # Example: 10-second deterministic autopilot benchmark in London (writes structured JSON and exits cleanly)
     ./Build/Linux-x64/OpenMadness.x86_64 --benchmark --city london --duration 10 --traffic 45 --cops 100 --peds 20 --out /tmp/mm2_bench.json -logFile /tmp/mm2_bench.log
     ```
   - Supported flags: `--benchmark`, `--city <map>`, `--vehicle <basename>`, `--duration <sec>` (default `10`), `--warmup <sec>` (default `2.5`), `--traffic <0..100>`, `--cops <0..100>`, `--peds <0..100>`, `--culling <0..3>`, `--shadows <0..4>`, `--fsr <0..4>`, `--physics <0..1>`, `--aniso <0..3>`, `--aa <0..3>`, `--reflections <0..2>`, `--bloom <0..3>`, `--water <0|1>`, `--dynlights <0..2>`, `--normals <0..2>`, `--atmosphere <0|1>`, `--time <Morning|Noon|Evening|Night>`, `--weather <Clear|Cloudy|Foggy|Rainy>`, and `--out <json_path>`.
   - Inspect the output JSON for regressions in `summary` (`avgFps`, `onePercentLowFps`, `p50FrameMs`, `p99FrameMs`), `timingsAvgMs` (`activeCpu`, `renderThread`, `gpu`, `presentWait`), `framePhasesAvgMs` (`fixedUpdate`, `fixedToUpdatePhysX`, `update`, `lateUpdate`, `lateUpdateToUrp`, `urpContext`), `scriptsAvgMs`, `renderStats` (`avgDrawCalls`, `avgSetPassCalls`), and `gc` (`gen0`/`gen1`/`gen2`, `netHeapDeltaKBPerFrame`).
   - When adding a new per-frame subsystem, wrap its `Update()` / `FixedUpdate()` / `LateUpdate()` body with `long _pt = MM2PerfProfiler.Begin(); ... MM2PerfProfiler.End("Subsystem.Update", _pt);` (zero overhead when `MM2PerfProfiler.Enabled == false`) so it appears automatically in `scriptsAvgMs`.
