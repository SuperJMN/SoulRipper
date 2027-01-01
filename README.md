# SoulRipper

SoulRipper extracts music, jingles and sound effects from console ROMs.
It discovers how the game requests each sound and writes a separate file
for each distinct capture. Profiles are optional. [Online hints](#online-hints)
can supply track names for NES, Game Boy and Mega Drive.

| System | ROM formats | Output |
|---|---|---|
| NES / Famicom | `.nes` | APU register log including captured DMC samples |
| Game Boy / Game Boy Color | `.gb`, `.gbc` | DMG register log |
| Mega Drive / Genesis | `.md`, `.bin`, `.gen`, `.smd` | YM2612 and SN76489 register log with sub-frame DAC timing |
| [Super NES](#super-nes) | `.sfc`, `.smc` | Music only, as SPC snapshots and stereo mixes from supported N-SPC uploads |

Most register writes are timed by frame. Playback depends on the
player's chip emulation. Super NES uses a separate offline extraction
path and requires libgme.

## Install

Use .NET 10 to install the global tool.

```bash
dotnet tool install -g SoulRipper.Tool
```

You can also use `dnx SoulRipper.Tool game.gb --offline`. To run the
version in this checkout, see [Build](#build).

## Usage

```bash
soulripper game.gb --offline --out sounds
soulripper rip game.nes --jobs 1 --vgm --out uncompressed
```

`rip` is the default command. A ZIP or 7z archive must contain exactly
one supported ROM. By default, SoulRipper creates a directory named after
the game. Use a fresh directory for each run to keep earlier files and
indexes separate.

- `music/`, `jingles/` and `sfx/` contain the captured sounds. Files
  normally use `NN - Name.vgz`. VGZ is gzip-compressed VGM.
- `sounds.json` lists request addresses (`queue` or `routine`), values,
  aliases, durations, end conditions and output paths. `loop_seconds`
  appears when a loop was found. A skipped suspect has `suspect: true`
  and `file: null`.
- `profile.json` is a draft [profile](#profiles) for a later run.
  It groups jingles with music and omits suspect captures.

[Super NES](#super-nes) groups short cues with music and adds SPC snapshots.

| Option | Effect |
|---|---|
| `--out DIR` | Choose the output folder. |
| `--profile PATH` | Load a JSON profile in place of automatic profile selection. SNES uses metadata and names only. |
| `--max-seconds S` | Limit each capture to 240 seconds by default. SNES accepts 1–262 seconds. |
| `--vgm` | Write uncompressed VGM files. SPC snapshots are unchanged. |

The remaining options apply to NES, Game Boy and Mega Drive.

| Option | Effect |
|---|---|
| `--boot N` | Boot for N frames before automatic probing (default 600). A profile's `reach` takes precedence. |
| `--keep-suspect` | Write doubtful captures to a `suspect/` subfolder under each kind. |
| `--region R` | Override automatic TV timing with `ntsc` or `pal` on NES and Mega Drive. |
| `--offline` | Skip online lookups. Built-in profiles still work. |
| `--jobs N` | Use N workers. The default is the processor count minus one, bounded to 1–16. Use 1 for in-process discovery. |
| `--no-rebase` | Skip the search for a silent base state during discovery. |

Runtime depends on the game, available workers and how many requests
reach the capture limit.

## Super NES

Install [Game_Music_Emu](https://github.com/libgme/game-music-emu) 0.6.3
or later as a shared library (`libgme0` on Debian/Ubuntu). Then run

```bash
soulripper "A Link to the Past.zip" --out zelda
```

The supported layout is the N-SPC driver used by *The Legend of Zelda:
A Link to the Past* (USA). The [recorded run](ROADMAP.md#done) yielded
33 distinct tracks, including 25 with loops.

SoulRipper reads the SPC uploads from the cartridge, locates the song table
in the driver's code and applies alternate banks over the initial image.
It preserves the song request on port 0 during driver startup. For a looping
song, two additional runs stop at the repeat point and at the jump. The
first differing samples locate the intro and loop in the original mix.

- `music/` holds stereo VGZ files (or VGM with `--vgm`). The
  [VGM specification](https://github.com/vgmrips/vgmplay-legacy/blob/master/VGMPlay/vgmspec171.txt)
  has no S-DSP device. The files carry the rendered 32 kHz, 16-bit mix
  on two YMZ280B voices. Use a player with YMZ280B support such as
  [libvgm](https://github.com/ValleyBell/libvgm). Tracks longer than
  about 131 seconds use two chips. These files are much larger than register logs.
- `spc/` holds playable SPC snapshots with the driver, samples and sequences.
  Each file keeps the intro and loop lengths in xid6 tags for conversion
  with [SoulConverter](https://github.com/SuperJMN/SoulConverter).
  Use the SPC file for conversion or for isolating voices in an SPC player.
  For example, with the USA Zelda profile, the title snapshot is
  `zelda/spc/01 - Title Screen.spc`.
- `sounds.json` and `profile.json` use the CPU-side port address `0x2140`
  and the song ID. Names for the USA Zelda ROM come from a built-in profile.

SNES support is offline and music-only. It handles the N-SPC upload and
phrase format above. Other drivers, sound effects and the advanced emulator
commands are unsupported. The capture limit is 240 seconds by default,
adjustable with `--max-seconds` from 1 to 262 seconds. The command accepts
`.sfc` and `.smc`, including a 512-byte copier header.

## How it works

On NES, Game Boy and Mega Drive, the discovery engine runs the game
inside an emulator.

1. **Find the driver.** Track code that writes to the sound chip and the
   RAM it reads. If the driver is idle, try pressing Start up to three
   times and keep the idle state for later.
2. **Probe requests.** Restore a saved state, try values in each candidate
   byte and watch the chip. If a probe gets a response, try the remaining
   byte values. Drivers often clear or rewrite a request after reading it.
   This helps distinguish a queue from channel state.
3. **Isolate sounds.** Look for a stop request or a quiet starting state.
   Check that the driver still responds after going silent. If RAM probing
   finds no suitable queues, cannot silence the driver or finds little
   music, the engine can also try calling likely sound routines directly.
4. **Capture.** Group requests with identical starts. Freeze game-owned
   RAM where possible to keep demo timers from interrupting playback.
   Record until the sound ends, loops or hits the time limit. Loop
   detection checks driver state and register writes, with a fallback
   for repeating write patterns.
5. **Classify.** Captures with at least 150 frames and two or more
   channels count as musical. A musical capture that ends is a jingle.
   One that loops or reaches the limit is music. Other audible captures
   are effects. Effects retain the writes that differ from the reference.

The filter flags likely invalid IDs, including sparse requests beyond a
gap, combined flags on single-bit queues and requests missing from a
known list. It can also flag very short loops and some unnamed captures
that hit the limit. Use `--keep-suspect` to inspect these results.

Each worker runs its own emulator. The tool uses
[Zafiro.GameBoy.Debug](https://github.com/SuperJMN/Zafiro.GameBoy.Debug)
(CoreBoy), [Zafiro.Nes.Debug](https://github.com/SuperJMN/Zafiro.Nes.Debug)
(AprNes) and [Zafiro.MegaDrive.Debug](https://github.com/SuperJMN/Zafiro.MegaDrive.Debug)
(mdSharp).

### Online hints

For NES, Game Boy and Mega Drive, SoulRipper normally looks up the ROM's
CRC32 in No-Intro DATs from [libretro-database](https://github.com/libretro/libretro-database).
After identifying a game it can use two sources of hints.

- On NES and Game Boy, playlists in NSF and GBS sets from
  [joshw.info](https://joshw.info) provide names. Playing the set can
  reveal additional request bytes. The engine pairs tracks with captures
  by request or by their register writes.
- On all three systems, packs from [vgmrips.net](https://vgmrips.net) can
  fill gaps in the names. Matching uses pitch changes per channel to
  tolerate differences between players. Weak matches remain unnamed.

The cache lives under `$XDG_CACHE_HOME/soulripper` when set. Otherwise
it uses `~/.cache/soulripper` or the local application data directory on
Windows. Pass `--offline` to skip these lookups entirely.

## Profiles

A profile can supply metadata, a sequence of button presses and sound
names. All top-level fields are optional. Save a profile as plain JSON.

```json
{
  "name": "Super Mario Land",
  "author": "Hirokazu Tanaka",
  "date": "1989",
  "reach": {
    "boot": 240,
    "presses": [ { "buttons": ["Start"], "hold": 8 } ],
    "settle": 40
  },
  "sfx": [ { "name": "Jump", "queue": "0xDFE0", "value": 1 } ]
}
```

`reach` runs from power-on. All times are in frames. With an explicit
`reach`, omitted `boot` and `settle` default to zero and omitted `hold`
defaults to four. An empty `buttons` array waits without input.

In `music` and `sfx`, pair a `value` with either a RAM `queue` or a
`routine` address and give it a `name`. Use numbers or strings such as
`"0xDFE0"`. A normal rip adds profile queues to the search. A routine entry
names a discovered call without adding that address to the RAM search.
SNES profiles use `queue` set to `"0x2140"` and the song ID as `value`.
Removing an entry from the profile does not exclude it from discovery.

A rip automatically selects an embedded profile if its `crc` list matches
the ROM. The profiles for Link's Awakening and the USA version of A Link
to the Past have CRC lists. The former names effects using constants from
the [disassembly](https://github.com/zladx/LADX-Disassembly).
The repository also includes profiles for Super Mario Land, Super Mario
Land 2 and Super Mario Bros. 3. Select these explicitly, for example
with `--profile profiles/sml.json` from the repository root. Profile
names override online names for the same request.

## Advanced commands

These commands run offline on NES, Game Boy and Mega Drive. Address lists
are hexadecimal, with or without a `0x` prefix.

```bash
soulripper discover game.gb --out report.json --queues DFE0,DFE8
soulripper discover game.nes --out extended.json --extra 04F5 --no-rebase
soulripper bench game.md --frames 600
soulripper access game.gb --addr DFE0,DFE8 --frames 60
```

- `discover` requires an output **file**. It reports driver addresses,
  the candidate count, responsive addresses and raw captures. `--queues`
  replaces the candidate list and disables routine discovery. `--extra`
  extends automatic discovery and is ignored with `--queues`.
- `bench` measures emulation speed over 600 frames by default. It compares
  300 frames of chip writes before and after restoring a saved state.
- `access` reports the instructions that read or write the requested
  addresses and those that write the chip. It observes 60 frames by default.

`discover` and `access` accept `--profile` for its `reach` only.

## Limitations

- **Context-dependent sounds.** Sounds that only play in a given game state
  may stay silent at boot. A profile's `reach` can get the game there first.
- **Sustained effects** that must be re-requested every frame yield only
  their first frame.
- **Unrecognized dispatch.** The engine can miss events that use neither
  a discoverable queue nor a recognizable direct call.
- **Loop detection.** Repeating passages can look like short loops.
  A track marked `max` ran out of capture time without a confirmed end.

## Build

```bash
dotnet build
dotnet test
dotnet run --project src/SoulRipper -- game.gb --offline
```

The tests use synthetic inputs and need no commercial ROMs.

Releases are published to NuGet by
[DotnetDeployer](https://github.com/SuperJMN/DotnetDeployer) (`deployer.yaml`)
on every merge to `master`.

## License

SoulRipper uses the [MIT license](LICENSE). The tool package declares
`MIT AND WTFPL AND GPL-3.0-or-later`. See the [third-party notices](THIRD-PARTY-NOTICES.md)
for the bundled emulator cores.
