# AGENTS.md

Guidance for coding agents working in this repository (`CLAUDE.md` imports this file).

SoulRipper is a .NET 10 global tool (`soulripper`, NuGet package `SoulRipper.Tool`) that extracts music, jingles and effects from NES, Game Boy and Mega Drive ROMs to VGM. Supported Super NES N-SPC uploads yield music as SPC snapshots and stereo VGM. `README.md` explains the user-facing behaviour and the discovery algorithm; `ROADMAP.md` records what is done, the measured state on the test ROMs and what is left — update it when a change moves one of its items.

## Commands

```bash
dotnet build
dotnet test
dotnet test --filter "FullyQualifiedName~SuspectsTests"        # one class
dotnet test --filter "FullyQualifiedName~SuspectsTests.<Method>" # one test
dotnet run --project src/SoulRipper -- game.gb --offline --jobs 1
dotnet run --project src/SoulRipper -- discover game.gb --out report.json --queues DFE0,DFE8
dotnet run --project src/SoulRipper -- game.sfc --out music-export
dotnet run --project src/SoulRipper -- bench game.gb    # emulation speed + savestate replay check
dotnet run --project src/SoulRipper -- access game.gb --addr DFE0   # code that reads/writes bytes
```

- The xUnit suite uses synthetic inputs and needs no external ROMs. It includes emulator integration tests, Mega Drive register and timing checks, and synthetic SNES uploads and output checks. `tests/SoulRipper.Tests/Sounds.cs` builds `Sound` fixtures and `FakeMachine` runs the prober without an emulator. `NesMachineTests` runs AprNes on a few bytes of NROM built in code; the core is static, so keep every NES test in that one class. `GameBoyMachineTests` does the same on CoreBoy, through a temporary file because CoreBoy only loads cartridges from disk.
- Checking the engine itself means running the tool on a real ROM. ROMs and outputs are git-ignored (copyrighted data); never commit them. `--offline` avoids network lookups; `--jobs 1` runs everything in-process (easier to debug than the worker pool).
- SNES music rendering runs offline and needs libgme 0.6.3 or later.
- Do not rebuild while a rip is running: the worker processes start from the built executable, so a rebuild mid-run can break or skew it.
- Every merge to `master` is a release: DotnetDeployer.Fleet (`deployer.yaml`, GitVersion) packs and pushes to NuGet. The release gate is `dotnet test SoulRipper.slnx -c Release --nologo -m:1`; run exactly that before merging.
- The Fleet project pins the package inventory to `SoulRipper.Tool`. Changing the `PackageId`, or making another project packable (the test project must stay non-packable), fails the release until the project's expected package IDs are updated in Fleet, before merging.

## Architecture

Single project `src/SoulRipper`, everything `internal` (tests get `InternalsVisibleTo`). `Program.cs` dispatches the subcommands `rip` (default), `discover`, `bench`, `access` and the hidden `worker`; `Options.cs` is a hand-rolled parser (boolean flags must be listed in `Options.IsFlag`).

**Machines** (`Machines/`): `IMachine` reduces a console to what discovery needs — run frames, save/load whole-machine state, peek/poke, bus read/write observers with the PC, and an `Audible` flag measured on the audio output. `NesMachine` wraps AprNes (`Zafiro.Nes.Debug.Emulator`), whose core is static: only one NES machine can live in a process, which is why parallel work runs in worker processes rather than threads. `GameBoyMachine` wraps CoreBoy (`Zafiro.GameBoy.Debug.Emulator`); CoreBoy has no savestates, so `ObjectGraphSnapshot` snapshots its object graph by reflection. `MegaDriveMachine` wraps mdSharp (`Zafiro.MegaDrive.Debug.Emulator`) and maps 68000 and Z80 RAM into a 24-bit address space. `SoundChip` describes each chip's register map (owned addresses, channel per register, note-trigger registers, FPS). Emulator internals live in the sibling repos Zafiro.Nes.Debug / Zafiro.GameBoy.Debug / Zafiro.MegaDrive.Debug, consumed as NuGet packages.

**Engine** (`Engine/`):
- `Reach` is how to get from power-on to the base state (boot frames, button presses, settle). `Program.ReachFor` presses Start when the driver is idle and keeps that idle state for silencing.
- `Prober` runs experiments on one machine from a base state: `Analyze` (find driver PCs that write the chip and the RAM they read → candidate bytes), `Sweep` (poke values, a request byte is *consumed* by the driver), `IsSilentAfter`, `Capture` (record until the sound ends or loops; loops are detected on driver state and confirmed on register writes). Tunables are in `DiscoverySettings`.
- `Discovery` coordinates the sweep, silence search, isolation of game-owned RAM and capture. It can fall back to `IMachine.RoutineCandidates` and `Call` when RAM probing misses the music. `Prober.Capture` classifies the results.
- `IWorkPool` parallelises sweep/capture: `LocalPool` (in-process) or `ProcessPool`, which spawns `soulripper worker` processes speaking one JSON line per request/response over stdin/stdout (`Wire` encodes/decodes, `ProberOps` executes). Each worker replays the same `Reach` and applies the same `ProbeContext`; the context carries a base-state checksum and the worker fails if it differs, so **everything that builds the base state must be deterministic**. Workers redirect `Console.Out` to stderr because the cores print to stdout. Any new prober operation or context field must go through `ProberOps`/`Wire` as well.

**Super NES** (`Snes/`) runs offline through `SnesRip` for `rip` only. `NSpc` reconstructs the driver, song table and banks. `SpcCapture` measures loops and endings through `SpcPlayer` (libgme). `SnesRip` writes tagged SPC snapshots and stereo YMZ280B mixes. This path bypasses `IMachine` and the worker pool.

**Hints** (`Hints/`, `Rips/`) use `GameHints.Lookup` to identify NES, Game Boy and Mega Drive ROMs by CRC32 in the No-Intro DATs. For NES and Game Boy, NSF/GBS sets from joshw.info provide playlist names and candidate request bytes through `NsfPlayer` and `GbsPlayer`. `TrackPairing` and `SequenceMatcher` match tracks to captures. VGM packs from vgmrips.net can supply missing names by melody on all three systems.

**Output** (`Output/`): `RipWriter` writes `music/`, `jingles/`, `sfx/` (`.vgz` by default, `.vgm` with `--vgm`), `sounds.json` and a draft `profile.json`; `Suspects` decides which captures are doubtful (past a gap in the ID table, multi-bit values on flag queues, values the community rip never requests) and are skipped unless `--keep-suspect`. `Report.cs` at the project root writes the raw `discover` JSON.

**Profiles** (`Profile.cs`, `profiles/`) supply metadata, an optional `reach` and `music`/`sfx` entries. A matching `crc` selects an embedded profile unless `--profile` is explicit. For emulator rips, `queue` adds a RAM candidate and `routine` only names a discovered call. SNES uses port 0 (`0x2140`) as the queue. Names are keyed by address and `value`. Older fields such as `isolate`, `capture_frames` and `id` are ignored.

## Conventions

- Comments explain *why* in short prose (often naming the game that motivated a rule, e.g. SMB1, SML2); keep that style and that density.
- Commits and docs are in English. Commit messages are plain sentences in the imperative ("End effects when they stop being heard"), no conventional-commit prefixes.
