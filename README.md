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
  - **Proper BloomFilter Mip Pyramid + Half-Res + Zero-Strength Skip:** Fixes an upstream bug where all 6 bloom mips were allocated at full `1920×1080` (~48 MB VRAM, 11 fullscreen passes) and executed even when `BloomStrengthMultiplier == 0`. Allocates a proper `960×540 → 30×16` pyramid on 1080p (`320×240 → 10×7` on low-RAM R36S — exact 1:1 native pixel-art grid, ~16× less bloom fragment work) and fixes Story cutscene bloom stretching.
  - **Off-Screen Building & Ambient/Light Draw Culling (`WorldManager.Draw`, `AmbientObject.Draw`/`DrawLights`):** Skips submitting `SpriteBatch` quads for buildings (`±420 px` margin) and 500+ ambient props/shadows/300×300 lights (`±320 px` margin) completely outside the visible viewport — cutting ~72% of off-screen building draws and ~85% of off-screen ambient draws on 35-building stages.
  - **Untouched Sleeping `BuildingBlock.Update()` Fast-Skip:** Skips redundant per-tick math on undamaged, sleeping, non-burning, non-shaking blocks once stage settling finishes (`WorldTimer > 6s`) — skipping ~99.5% of the 1,791 blocks on `Phoenix2` until disturbed.
  - **Zero-Allocation In-Place `PeopleManager` Sort:** Replaces 60 Hz LINQ `personList.OrderBy(x => x.worldLocation.Y).ToList()` allocations (which previously ran in un-AOT'd `System.Core.dll` and triggered SGen GC stalls) with an in-place insertion sort (`PeopleManager.SortPersonListInPlace()`).
  - **Bounded `ParticleManager` Pools (`TOH_OPT_PARTICLES=1`):** Caps the ring-buffer pools from `7,500 / 2,500 / 2,500 / 2,500` (15,000 scanned slots/tick) to `2,000 / 800 / 800 / 400` on `>= 1.5 GB` devices and `800 / 350 / 350 / 200` on `< 1.5 GB` devices (R36S) — cutting heavy-combat particle CPU by **3.7×** (`223 ms/s → 60 ms/s`) with identical on-screen blood, fire, and rubble density.
  - **Physics Solver & Adaptive Timestep Guard:** Disables unused `SolveTOI` CCD (`Settings.ContinuousPhysics = false`; zero bodies in the game set `IsBullet = true`), avoiding scanning 5,500+ sleeping building contacts twice per tick (`World.Step`: `11.5–154 ms → 1.4–2.3 ms`), while keeping stock solver iterations (`VelocityIterations = 8, PositionIterations = 3`). Uses `MaxElapsedTime = 100 ms` during initial stage settling (`WorldTimer < 5s`) and switches to `34 ms` (high-RAM) or `20 ms` (low-RAM R36S) in live gameplay to prevent multi-update VSync cliffs.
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
| **v1.1.0 Port** *(+ particle caps, ambient cull, sleeping-block skip, zero-alloc sort, R36S half-res bloom)* | **`2.66 s`** (**5.1× faster**) | **`338–367 MB`** (**−55%**) | **`53.5–58.1 / 37.4 / 62.3 FPS`** *(0 frames < 30)* | **`1.4–2.3 ms`** | **`206–225 MB` RSS**; `Phoenix2` **`35.8 / 51.1 FPS`**, `EndlessMode` **`40.8 / 32.6 min / 49.8 FPS`** |

### Dual-Device Sign-Off (v1.1.0)

| Metric | Anbernic RG Vita PRO (`1920×1080`, ROCKNIX) | R36S (`640×480`, Arch-R 3.3.1) |
|---|---|---|
| Native Resolution & Scaling | `1920×1080` (`zoom=4.0`, `resolution_ok: true`) | `640×480` 4:3 (`zoom=2.0`, `resolution_ok: true`) |
| Gameplay FPS (Menu / Tutorial / Standard) | **60.0 avg / 59.7 p1_low / 60.6 max FPS** | **60.1 avg / 57.9 p1_low / 62.9 max FPS** |
| Heavy Stage `Phoenix2` (35 Skyscrapers) | **53.5–58.1 avg / 37.4 p1_low / 62.3 max FPS** (`338 MB` RSS) | **35.8 avg / 51.1 max FPS** active combat, **44–49 FPS** idle (`206 MB` RSS; up from `13–17 FPS` in v1.0.0!) |
| Final Stage #34 `EndlessMode` Combat | **34 / 34 PASS**, 0 exceptions, `332–481 MB` RSS | **40.8 avg / 32.6 p1_low / 49.8 max FPS** mid-collapse (`225 MB` RSS) |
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
- `TOH_PHYSICS_CCD=0|1` — FarseerPhysics `Settings.ContinuousPhysics` (`0` default)
- `TOH_MAX_ELAPSED_MS=20|34` — Live gameplay `Game.MaxElapsedTime` cap (`20` on `< 1536 MB` RAM, `34` otherwise; automatically relaxes to `100 ms` during initial stage settling)

---

## License

Source code, launcher scripts, and patcher tools in this repository are licensed under the [MIT License](LICENSE). See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for third-party library licenses.
