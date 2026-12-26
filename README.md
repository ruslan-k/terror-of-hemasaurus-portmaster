# Terror of Hemasaurus — Native ARM64 PortMaster Port

Native 64-bit ARM (`aarch64`) Linux PortMaster port of **Terror of Hemasaurus** (Loren Lemcke / Digerati, Steam `AppID 1016180`, MonoGame 3.8 DesktopGL) running on the official PortMaster Mono 6.12 ARM64 runtime (`mono-6.12.0.122-aarch64.squashfs`) with **native OpenGL ES 3.0** and **LLVM-AOT** pre-compiled ARM64 libraries — **zero Box64, zero Wine, and zero gl4es**.

Tested end-to-end across all **34 / 34 stages** on both **Anbernic RG Vita PRO** (RK3576, 1920×1080, Mali-G52, ROCKNIX) and **R36S** (RK3326, 640×480, 768 MB RAM, Mali-G31, Arch-R 3.3.1).

> **No copyrighted game files or game-derived binaries are included in this repository.**
> You must own a legitimate Steam copy of **Terror of Hemasaurus** (`AppID 1016180`). The included `build.sh` patches your local copy's `TerrorOfHemasaurus.exe` and `MonoGame.Framework.dll` and assembles a ready-to-play PortMaster folder.

---

## Highlights & Technical Architecture

- **Mesa-Safe Mono 6.12 ARM64 Launcher (`tools/toh_mono/toh_mono.c` → `toh_mono`, `GLIBC_2.17`):**
  - PortMaster's official `mono-6.12.0.122-aarch64.squashfs` statically links LLVM 6.0 and exports 14,516 global `llvm::*` symbols, causing a `SIGSEGV` crash when modern Mesa 24/25+ later `dlopen`s `libLLVM.so.19+`.
  - `toh_mono` pre-loads system Mesa EGL/GLES/DRI with `RTLD_NOW | RTLD_LOCAL` *before* loading `libmonosgen-2.0.so.1` (`RTLD_LAZY | RTLD_GLOBAL`), isolating Mesa's LLVM cleanly across ROCKNIX, Arch-R, muOS, ArkOS, and KNULLI using the unmodified official Mono squashfs runtime.
- **100% Native OpenGL ES 3.0 (`tools/TohPatcher`):**
  - Patches 4 spots in `MonoGame.Framework.dll` (`SDL_GL_CONTEXT_PROFILE_ES` 3.0, `GL.BoundApi = RenderApi.ES`, `"OpenGL ES 3.x"` version fallback, skipping desktop-only `GL.PolygonMode`).
  - All 12 compiled game shaders (including `Bloom.xnb`, `Distortion.xnb`, `lightingEffect.xnb`, and `BasicEffect`) natively contain `#ifdef GL_ES` paths and validate with **0 errors, 0 heavy fragments, and 0 stack spilling** on both `malioc:Mali-G52` and `malioc:Mali-G31` — eliminating `gl4es` completely.
- **Zero-Visual-Loss Handheld Optimizations (`tools/TohPortHelper` + `tools/TohPatcher`):**
  - **Lazy On-Demand Music (`LazyMusic.cs`):** Defers preloading all 22 uncompressed PCM `.xnb` music tracks (`436.1 MiB`), loading only the active track on demand (~30 MiB) — saving **~405 MiB RAM** and cutting load time **5.1×** with identical audio quality.
  - **Temporary BootUp `ContentManager`:** Unloads the `200.7 MiB` intro splash textures (`6800×6800` `specialeffect.xnb` + `gamesbylorenlogo.xnb`) upon entering the main menu. On low-RAM devices (`< 1536 MB`, such as R36S), automatically skips the `176.4 MiB` boot shimmer texture to prevent GPU CMA/VRAM OOM.
  - **Proper BloomFilter Mip Pyramid + Half-Res + Cheap 2-Downsample Mode on R36S + Zero-Strength Skip:** Fixes an upstream bug where all 6 bloom mips were allocated at full `1920×1080` (~48 MB VRAM, 11 fullscreen passes) and executed even when `BloomStrengthMultiplier == 0` or `BloomEnabled == false`. Allocates a proper `960×540 → 30×16` pyramid on 1080p, and uses the game's own 2-downsample `BloomPresets.Cheap` (`320×240 → 160×120 → 80×60`, 5 FBO passes instead of 11) on low-RAM R36S — cutting Mali-G31 FBO switches in half with crisp glow.
  - **Idle `distortionTarget` + `combinedTarget2` FBO Skip (`Game1.Draw`):** Native zero-reflection `DistortionManager.HasActiveDistortion()` skips both fullscreen distortion render targets and the fullscreen displacement shader on ~95% of frames when no roar/explosion shockwave or rain is active — **0% pixel difference**, eliminating 2 fullscreen FBO passes per frame on both R36S and 1080p RG Vita PRO.
  - **Off-Screen Building, Ambient, Road-Tile & People Draw Culling (`WorldManager`, `AmbientObject`, `PeopleManager`):** Culls off-screen buildings (`±420 px`), 500+ ambient props/lights (`±320 px`), 300 road tiles (`→ ~30`), and off-screen pedestrians/corpses, plus fast-skips untouched sleeping `BuildingBlock.Update()` and `AmbientObject.Update()` calls and skips single-player `MonsterManager` LINQ sorting.
  - **Zero-Allocation In-Place `PeopleManager` Sort:** Replaces 60 Hz LINQ `personList.OrderBy(x => x.worldLocation.Y).ToList()` allocations with an in-place insertion sort (`PeopleManager.SortPersonListInPlace()`).
  - **Bounded `ParticleManager` Pools (`TOH_OPT_PARTICLES=1`) + Collapse SFX Flood Throttle (`TOH_OPT_AUDIO_THROTTLE=1`):** Caps particle ring buffers (`800/350/350/200` on `< 1.5 GB` RAM, `2000/800/800/400` on `>= 1.5 GB` RAM — **3.7×** faster particle CPU) and adds 40 ms / 60 ms cooldowns on `PlayRandomExplosion` / `PlayPeopleScream`, preventing `InstancePlayLimitException` stack-unwind storms and OpenAL Soft overload when 90 skyscraper blocks explode at once.
  - **Adaptive Physics Solver & Timestep Guard (`TOH_OPT_ADAPTIVE_PHYSICS=1`):** Disables unused `SolveTOI` CCD (`Settings.ContinuousPhysics = false`; zero bodies set `IsBullet = true`). Keeps stock solver iterations (`8 / 3`) during initial settling (`WorldTimer < 6s`) and standing gameplay, and dynamically scales down ONLY while dozens of building blocks are actively collapsing (`awake >= 60` → `2/1`, `awake >= 30` → `3/2` on R36S; `awake >= 90` → `4/2` on RG Vita PRO), cutting peak skyscraper-collapse `World.Step` from **`26.8 ms → 6.1–7.9 ms` (`3.8×` faster)** with rock-solid multi-tower domino collapse physics. Uses `MaxElapsedTime = 100 ms` during initial settling (`WorldTimer < 5s`), then `20 ms` (R36S) / `34 ms` (high-RAM) in live play.
  - **Native Handheld Resolutions (`ViewManager`):** Adds `640×480` (`zoom=2.0`), `720×720`, `854×480`, `800×480`, `960×544`, `1280×960`, `1080×1080`, plus dynamic `CurrentDisplayMode` registration.
  - **Full ARM64 LLVM-AOT Support:** Pre-compiling the 5 managed assemblies (`TerrorOfHemasaurus.exe`, `MonoGame.Framework.dll`, `FarseerPhysics MonoGame.dll`, `KFFramework.dll`, `TohPortHelper.dll`) with `mono --aot=llvm` eliminates JIT stutter and accelerates heavy multi-skyscraper physics by 3–10×.

---

## Verified QA & Optimization Benchmarks

Measured on headless QEMU + VirGL `portmaster-bench` profiles with headless Mesa `GALLIUM_HUD` FPS telemetry, `malioc` shader validation, and ALSA/PipeWire PCM dropout analysis:

### Before vs After Optimizations (`Phoenix2` — Heaviest Stage: 35 Skyscrapers, 1,792 Bodies, 5,572 Contacts, 1920×1080)

| Configuration | Asset Load Time | RAM RSS (`toh_mono`) | `Phoenix2` Combat FPS (avg / min / max) | `World.Step` | R36S (768 MB RAM) |
|---|---|---|---|---|---|
| **Baseline** *(no AOT, no helper opts)* | `13.53 s` | `790.0 MB` (+ ~180 MB GPU) | `~15.0` idle → **`0.68 FPS`** collapse | `11.5–154 ms` | OOM / black screen |
| **5× LLVM-AOT only** *(helper opts off)* | `13.53 s` | `790.0 MB` | `46.3 / 27.4 / 54.4 FPS` | `7–22 ms` | OOM (`790 > 768 MB`) |
| **v1.0.0 Port** *(AOT + lazy music/bloom/building cull/CCD)* | **`2.66 s`** (**5.1× faster**) | **`367.7 MB`** (**−53.5%**) | `51.4 / 33.8 / 59.6 FPS` | **`1.4–2.3 ms`** | `179 MB` RSS; `Phoenix2` combat **`13–17 FPS`** |
| **v1.1.0 Port** *(+ particle caps, ambient cull, sleeping-block skip, zero-alloc sort, R36S half-res bloom)* | **`2.66 s`** (**5.1× faster**) | **`338–367 MB`** (**−55%**) | `53.5–58.1 / 37.4 / 62.3 FPS` | **`1.4–2.3 ms`** | `206–225 MB` RSS; `Phoenix2` `35.8` avg (dips to `11–17` on tall collapse) |
| **v1.2.0 Port** *(+ adaptive collapse physics, idle distortion FBO skip, 5-pass R36S bloom, SFX throttle, tile/people cull)* | **`2.66 s`** (**5.1× faster**) | **`338–367 MB`** (**−55%**) | **`53.5–58.1 / 37.4 / 62.9 FPS`** | **`1.4–2.3 ms`** *(collapse `6.1–7.9 ms` vs `26.8 ms`!)* | **`206–225 MB` RSS**; `Phoenix2` dual 15-story collapse **`40.8 avg / 20.4 min / 55.3 max FPS`**; `EndlessMode` 14-story collapse **`45.4 avg / 21.7 min / 57.9 max FPS`** |

### Dual-Device Sign-Off (v1.2.0)

| Metric | Anbernic RG Vita PRO (`1920×1080`, ROCKNIX) | R36S (`640×480`, Arch-R 3.3.1) |
|---|---|---|
| Native Resolution & Scaling | `1920×1080` (`zoom=4.0`, `resolution_ok: true`) | `640×480` 4:3 (`zoom=2.0`, `resolution_ok: true`) |
| Gameplay FPS (Menu / Tutorial / Standard) | **60.0 avg / 59.7 p1_low / 60.6 max FPS** | **60.1 avg / 57.9 p1_low / 62.9 max FPS** |
| Heavy Stage `Phoenix2` (35 Skyscrapers + Dual 15-Story Collapse) | **47.4–58.1 avg / 62.9 max FPS** (`338 MB` RSS) | **40.8 avg / 20.4 min / 55.3 max FPS** across full dual 15-story domino collapse (`48–56 FPS` standing/combat; zero dips `< 20 FPS`!) |
| Final Stage #34 `EndlessMode` (14-Story Collapse + 4 Helicopters) | **34 / 34 PASS**, 0 exceptions, `332–481 MB` RSS | **45.4 avg / 21.7 min / 57.9 max FPS** across full 14-story collapse (`47.2` session avg, `225 MB` RSS) |
| Audio (`44.1 kHz` stereo) | `0` dropouts (>1,270 s recorded) | `0` dropouts (>950 s recorded) |
| Shader Validation (`malioc`) | `Mali-G52`: **12 / 12**, 0 errors, 0 heavy/spill | `Mali-G31`: **12 / 12**, 0 errors, 0 heavy/spill |
| Saves & Teardown | `savedata/` on exFAT, 0 `$HOME` leaks, clean exit | `savedata/` on exFAT, 0 `$HOME` leaks, clean exit |
| `pm_lint_port` | `ok: true`, 0 errors, 0 warnings | `ok: true`, 0 errors, 0 warnings |

---

## Building the Port

### Prerequisites
- Steam copy of **Terror of Hemasaurus** (`AppID 1016180`)
- `.NET 8 SDK` (`dotnet`) on the build machine
- Official PortMaster runtime **`mono-6.12.0.122-aarch64.squashfs`** installed on your handheld (PortMaster Runtime Manager installs it automatically from `port.json`)

### Build Steps

```bash
git clone https://github.com/ruslan-k/terror-of-hemasaurus-portmaster.git
cd terror-of-hemasaurus-portmaster

./build.sh --game "/path/to/Steam/steamapps/common/Terror of Hemasaurus"
```

Copy `out/portmaster/Terror of Hemasaurus.sh` and `out/portmaster/terrorofhemasaurus/` into your handheld's `ports/` directory (e.g. `/storage/roms/ports/`).

### Optional: Pre-Compiling ARM64 LLVM-AOT `.so` Libraries (Recommended for 35-Building Stages)

On your ARM64 handheld (or ARM64 Linux container) with `mono-6.12.0.122-aarch64.squashfs` mounted at `$MONODIR`:

```bash
cd /roms/ports/terrorofhemasaurus/gamedata
export PATH="$MONODIR/bin:$PATH"
export LD_LIBRARY_PATH="$MONODIR/lib"
export MONO_PATH="$PWD:$MONODIR/lib/mono/4.5"
for f in "FarseerPhysics MonoGame.dll" "KFFramework.dll" "TohPortHelper.dll" "MonoGame.Framework.dll" "TerrorOfHemasaurus.exe"; do
  mono --aot=llvm "$f"
done
```

`toh_mono` automatically loads all `.so` files alongside the managed assemblies on every subsequent launch.

---

## Controls

Native SDL2 gamepad input (standard Xbox / PortMaster layout):

| Input | Action |
|---|---|
| **Left Stick / D-Pad** | Move / Climb buildings / Navigate menus |
| **A** (South) | Jump / Confirm |
| **B** (East) | Kick / Cancel |
| **X** (West) | Punch / Smash |
| **Y** (North) | Roar / Special |
| **LB / RB** | Grab / Eat / Special Alt |
| **Select / Right Stick** | Camera Zoom |
| **Start** | Pause / Options |
| **Select + Start** | Exit cleanly (`gptokeyb`) |

---

## Runtime Environment Overrides (Optional)

All optimizations are enabled by default and can be toggled for debugging or benchmarking:

- `TOH_OPT_LAZY_MUSIC=1|0` — On-demand music loader (~405 MiB RAM savings)
- `TOH_OPT_FREE_BOOT=1|0` — Unload 200.7 MiB boot splash textures on Menu entry
- `TOH_OPT_SKIP_BOOT_FX=1|0` — Auto-enabled when system RAM `< 1536 MB` (skips 176.4 MiB `6800×6800` boot shimmer)
- `TOH_OPT_BLOOM=1|0` & `TOH_OPT_BLOOM_HALFRES=1|0` — Bloom mip pyramid & half-res on `>= 1280px` displays or `< 1536 MB` RAM devices (R36S)
- `TOH_OPT_CULL_DRAW=1|0` — Off-screen building & ambient/light draw culling
- `TOH_OPT_PARTICLES=1|0` — Bounded particle ring buffers (`800/350/350/200` on `< 1536 MB` RAM, `2000/800/800/400` on `>= 1536 MB` RAM)
- `TOH_OPT_ADAPTIVE_PHYSICS=1|0` — Dynamic solver scaling during active tall-skyscraper collapses (`8/3` standing/settling → `3/2` or `2/1` on R36S / `4/2` on high-RAM during active collapse)
- `TOH_OPT_DISTORTION_SKIP=1|0` — Skip idle `distortionTarget` + `combinedTarget2` FBO passes when zero distortion/rain is active
- `TOH_OPT_AUDIO_THROTTLE=1|0` — 40 ms explosion / 60 ms scream throttle preventing `InstancePlayLimitException` storms during skyscraper collapses
- `TOH_PHYSICS_CCD=0|1` — FarseerPhysics `Settings.ContinuousPhysics` (`0` default)
- `TOH_MAX_ELAPSED_MS=20|34` — Live gameplay `Game.MaxElapsedTime` cap (`20` on `< 1536 MB` RAM, `34` otherwise; automatically relaxes to `100 ms` during initial stage settling)

---

## License

Source code, launcher scripts, and patcher tools in this repository are licensed under the [MIT License](LICENSE). See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for third-party library licenses.
