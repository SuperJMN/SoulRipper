# Roadmap

See the [README](README.md) for current commands, supported formats and
limitations. The [completed work](#done) below records measurements from
individual changes across NES, Game Boy, Mega Drive and Super NES. Counts
and timings are historical and can vary by revision, ROM and machine.

Open work covers [rip quality](#1-quality-of-the-rips) and
[additional features](#2-nice-to-have). SML and SML2 refer to Super Mario
Land and its sequel. SMB refers to Super Mario Bros.

## Done

- Super NES music from Zelda-style N-SPC uploads (`.sfc`, `.smc`, archives).
  The USA *A Link to the Past* ROM (CRC32 `777AAC2F`) yields 33 distinct
  tracks, 25 looped and 8 finite, including the 229.3 s ending and 232.9 s
  staff roll. Game_Music_Emu runs the cartridge driver offline. Each track
  has an SPC and a VGM 1.61 stereo PCM mix using YMZ280B. All 33 VGZ files
  were rendered with libvgm, including a second pass of each loop.

- C# tool (`soulripper`, PackageId `SoulRipper.Tool`) replacing the Python
  scripts, FCEUX and `gbsweep`: discovery engine, worker pool, NSF/GBS
  players, online hints (No-Intro + joshw.info), VGM writer, output folders,
  draft profiles and a ROM-free test suite.
- Silencing the base state: request stoppers (`$FF` first), validated so
  that garbage values that hang or reset the game and pause flags are
  rejected; driver-RAM reset as a fallback; set-based silence check (some
  drivers run twice in a frame). SML now rebases on `DFE8 = FF`.
- Captures grouped by identical start (SMB3: 44 captures instead of 1272, 21 s).
- Values a community rip never requests on its queue are marked suspect.
- SMB1 and SML2 rip with no profile: a driver that writes the same
  registers every frame (SMB1 keeps the APU off on its title screen) counts
  as idle, so Start is pressed; the NES stack is page 1 at the real `S`
  (a fixed `0x0100` hid `$00C0-$00FF`, where SMB1 keeps its effect queues).
- Effects end when they stop being heard, not at their last write: both
  machines measure their audio output, so a Game Boy note fading through its
  envelope is kept (SML2's coin: 1.1 s instead of 0.08 s), and requests that
  write the chip but are never heard are dropped (17 garbage SML2 values).
- NES DMC samples: each sample start keeps the bytes it plays, read from
  cartridge memory as banked at that moment, and the VGM loads them into the
  player's APU RAM (data blocks of type `0xC2`) only when it does not already
  hold them; a loop loads its own. SMB3's Music 01 now plays its two final
  samples (bytes match the PRG ROM; 73 blocks across the rip, Music 26 down
  from 49 to 2).
- SMB2 (USA, Rev A) names match its sounds: NSF playlists number tracks
  from 1 and were read from 0, so every name went to the next track's
  request (a 0.65 s effect was "It's just a Dream..."). The 14 names now
  agree with the playlist lengths ("It's just a Dream..." 70.6 s + 29.8 s
  loop = 100.4 s); SMB1's 13 too ("Running About" is the 88.7 s overworld,
  not the 12.6 s underground). Sounds that outlast the 15 s reference no
  longer loop on the idle driver's writes: SMB2's title music is a 28.5 s
  jingle instead of music with a silent one-frame loop. SMB2's 8 files
  that played nothing are DMC-only effects (queue `$0601`); with the DMC
  samples above, all 33 of its files are audible.
- Past the reference, a capture is compared with any frame of the
  reference's last second, not only its last frame: SML's idle driver
  writes `NR51` twice in one frame of 14, and those second writes kept
  Invincible (Can-Can) and Princess Daisy going as music with a silent
  0.23 s loop. They are now jingles that end (16.0 s and 28.0 s; sound
  stops at 15.9 s and 27.7 s); every other SML, SML2 and Tetris file is
  unchanged.
- Deterministic captures: AprNes' savestate leaves out the APU channels
  (timers, volumes, envelopes, sweeps, length counters live in unmanaged
  arrays), so a loaded state kept playing what the previous experiment of
  that process left sounding; `NesMachine` now saves them itself. Both
  machines also drop the audio of a frame cut short by a crash when they
  load a state, and a crashed capture no longer leaves its sample observer
  chained. Before, SMB2 gave an extra 0.02 s effect (`0603_80`) in one of
  three rips and SML a 0.02 s `DFE8_D8` right after the crashing `DFE8_D7`;
  now repeated rips of SMB2, SMB3 and SML, and SMB2 with `--jobs 1`, give
  identical `sounds.json` and byte-identical files. `--jobs 1` works again:
  its items now go through JSON text as they do to workers.
- Track names from vgmrips.net: the game's VGM pack names what the NSF/GBS
  playlists miss, paired with captures by melody (per-channel pitch
  changes), since raw writes from another player barely match (Zelda's
  Overworld: 0.15 on writes, 0.99 on pitches). Zelda (NES), whose NSF has no
  playlists, gets all 15 of its pack's names (5 music, 3 jingles, 7 short
  ones such as Flute and Secret Jingle); on Mega Man II (GB) 17 of 19 pack
  tracks score 0.6-0.99 against the right capture, wrong pairs at most 0.49.
- Built-in profiles: a profile with a `crc` list ships inside the tool and
  is used for those ROMs without `--profile`. Link's Awakening's names its
  effects from the disassembly's `JINGLE_*`, `WAVE_SFX_*` and `NOISE_SFX_*`
  constants: 151 of its 156 effects get a name (the other 5 are the
  `UNKNOWN_*` ones), and its 92 musics keep their GBS playlist names.
- Requests that start the same sound a frame apart are aliases: alias
  hashes count frames from the first one that writes more than every frame
  does. Link's Awakening's effects came out twice, from hJingle `$FFF2`
  and the wActiveJingle `$D360` the driver copies it to (and the same for
  wave and noise): 305 effect files and 41 jingles are now 156 and 37.
  Zelda (NES) gives the same files as before.
- Banked sound drivers with direct fixed-bank dispatchers and sentinel
  ring-buffer queues (DuckTales): `Analyze` walks the CPU call stack to
  include RAM read near direct external calls into the driver (bank-switch
  trampolines and count-indexed buffers like Mega Man 2 remain separate);
  `Probe` requires an idle reference value for `Restored` and records
  per-address consumer rules so fixed-bank dispatchers can clear guarded
  queues during isolation; `RebaseOnSilence` tries common stop values first
  and follows ring-buffer slot advances (`00C9` → `00CA` after `00C9 = FF`).
  DuckTales now rips cleanly in 3.0 min: 11 music (all main themes looped
  and named), 4 jingles, 36 sfx instead of 1859 silent 0.02 s channel-pitch
  artifacts.
- Direct sound-routine invocation (`IMachine.Call` + `RoutineCandidates`):
  the initial implementation scanned for subroutines called with
  distinct immediate values in `A` (`LDA #imm; JSR addr` on NES,
  `LD A,imm; CALL addr` on GB). It probed routines that entered the
  driver or wrote a small queue read by it, looked for a silent base
  state and captured the sounds directly. Kirby's Adventure (HAL, direct calls
  `$F859`/`$F826`, no RAM queue) now rips in ~2-3 min with 39 music (38
  looped), 9 jingles and 92 sfx (49 named) instead of 2 silent 0.08 s
  artifacts; Mega Man 2 (Capcom, count-indexed buffer enqueued via `$C051`)
  now rips 18 music, 7 jingles and 35 sfx (25 named) with `C051 = FF`
  silence rebase.
- Bank-aware driver isolation, bounded silence probing and early routine
  fallback (Sunsoft, Natsume): `Analyze` records 4-byte code fingerprints
  for the sound driver's ROM bank so `InDriver` no longer mistakes game
  code in other switchable banks sharing `$8000-$BFFF` for the driver
  (freezing Mr. Gimmick's intro cutscene timers instead of cutting off all
  14 stage themes at 54.3 s); `RebaseOnSilence` caps non-common silence
  probes at 64 values across triggers; `Discovery` probes sound routines
  before capturing unsilenced RAM triggers and whenever RAM yields fewer
  than two looping music tracks (escaping pause/mode flags like Mr.
  Gimmick `$0071`); `ProbeCall` rejects non-driver hardware/mapper writers
  (Journey to Silius `$C6ED` MMC1 bank switcher), and `ProcessPool`
  respawns workers after native emulator crashes during speculative probes.
  Journey to Silius now rips in 3.7 min (7 music, 8 jingles, 24 sfx, all
  13 names matched, DMC bass preserved), Mr. Gimmick (Mapper 69) in 4.1
  min (17/17 looped music, 6 jingles, 85 sfx), and Shatterhand in 3.5 min
  (12/12 looped music, 4 jingles, 152 sfx via `00F0 = 0F`).
- Online hints for PAL chips and alternative regional titles: `VgmRips`
  now covers PAL/variant chip slugs (`nes-apu-rp2a07`, `nes-apu-n2a07`,
  `game-boy-dmg-lr35092`) and falls back to `/packs/search` filtered by
  chip; `GameHints` searches word initials and remaining letters on
  joshw.info with regional tie-breaking (`Gimmick! EUR [Mr. Gimmick]`);
  `TrackPairing.PairByMelody` falls back to PAL/NTSC clock-scaled semitone
  matching so PAL ROMs pair with NTSC VGM packs (Mr. Gimmick gets 18 of
  20 vgmrips.net track names).
- Native PAL NES (RP2A07, 50 Hz) support (`Zafiro.Nes.Debug.Emulator`
  0.0.14): auto-detects PAL ROMs from NES 2.0 byte 12, clean iNES 1.0
  byte 9, or regional title/filename tags (overridable via `--region
  ntsc|pal`), runs AprNes in `RegionType.PAL` across orchestrator and
  workers, writes VGM headers with the RP2A07 clock (`1662607` Hz), 50 Hz
  rate and exact 50.0070 fps frame waits, bisects game-owned RAM when
  freezing alters a non-uniform per-frame driver entry cadence so only
  actual tempo dividers (Mr. Gimmick's 5/4 divider `$0060`) stay unfrozen
  while adjacent game counters remain frozen, and confirms state loops
  against the flat write stream within ±1 frame so double-tick phase
  shifts do not break loop detection when a track's tick period is not a
  multiple of the divider numerator. Mr. Gimmick (Europe) now rips in
  2.7 min in tune at true 5/4 PAL tempo (17/17 looped music, 5 jingles,
  85 sfx, 19 of 20 vgmrips.net names matched), with NTSC regressions
  checked on SMB1 (1.7 min, 88.7 s overworld / 12.6 s underground) and
  Zelda (1.4 min, 5 music, 3 jingles, 29 sfx, all 15 names).
- Multi-register & bank-wide routine scanning, twin-entry deduplication and
  garbage-music suspect rules: `NesMachine.ScanRoutines` now scans
  `LDA`/`LDX`/`LDY #imm; JSR` across `$8000-$FFFF` (catching MMC3 mode 1
  fixed-bank dispatchers like Konami's TMNT III `$919E` and X-register
  music callers like Terminator 2 `$C79D`, bucketed by register and bank
  half), and `GameBoyMachine.ScanRoutines` covers `A`/`B`/`C`/`E`;
  `Discovery` compares unsilenced routines when RAM failed to silence,
  deduplicates identical sweep signatures across twin queues before
  capturing (`$008C`/`$008D` in The NewZealand Story), and merges twin
  entry points that differ only by frame-0 silence-reset writes (Ufouria
  `$E8E5`/`$E8FA`); `GameHints.KnownRequestsFor` infers a dedicated music
  queue's valid IDs when an NSF pairs >=80% of its tracks onto it by
  signature, and `Suspects` flags unnamed sub-second buzz loops and
  unlooped 240 s `max` captures once a rip has real looping music.
  Measured results: TMNT III (Konami MMC3) goes from 0 music / 1 sfx to
  1.7 min (19 music, 20 jingles, 144 sfx, 29 of 31 named); Ufouria
  (Europe, Sunsoft PAL) drops from 4.5 min with a doubled catalog to
  2.6 min (8 music, 6 jingles, 38 sfx, all 13 named, 0 duplicates);
  The NewZealand Story (Europe, Software Creations PAL) drops from
  6.7 min / 39 music to 3.0 min (6/6 real music, 4 jingles, 43 sfx,
  all 10 named, 108 suspects skipped); Terminator 2 (USA, Software
  Creations) goes from 0/8 to 7/8 tracks named (including the 79.9 s
  Title Screen) and 27 sfx in 3.3 min (91 suspects skipped).
- Emulator libraries published to NuGet (`Zafiro.GameBoy.Debug.Emulator`,
  `Zafiro.Nes.Debug.Emulator`, `Zafiro.MegaDrive.Debug.Emulator`); public
  repository; Fleet project; first release (0.1.0, tagged).
- Sega Mega Drive / Genesis support (`Zafiro.MegaDrive.Debug.Emulator` 0.0.2,
  NTSC and PAL): widened the discovery engine and wire protocol to 24-bit
  addresses (`$000000-$3FFFFF` 68k ROM, `$A00000-$A01FFF` Z80 RAM/PCs,
  `$FF0000-$FFFFFF` 68k WRAM) with virtual sound registers for YM2612 Port 0/1
  and SN76489 PSG. Direct calls also cover 68000 sound dispatchers
  that take a request in `D0`. The VGM 1.61 writer emits YM2612 (`0x52`/`0x53`), SN76489
  (`0x50`) and exact intra-frame sample waits for Z80 DAC (`$2A`) PCM streams;
  `Analyze` ranks candidate bytes by read-frame frequency so DAC sample fetches
  do not crowd out polled queues; `GameOwnedRam` excludes Z80 RAM, driver-touched
  bytes and 1 KB 68k driver blocks and ignores Z80 PCs in `DriverCadence` so
  68k/Z80 interleaving does not unfreeze 68k demo timers; loop confirmation
  ignores raw `$2A` PCM stream jitter while keeping all DAC writes in the VGM;
  `Suspects` keeps dense secondary tables past a gap (SMPS music `$81-$93` +
  SFX `$A0-$D0`) while flagging sparse strays; online hints identify `.bin`/`.md`/
  deinterleaved `.smd` ROMs in the No-Intro Mega Drive DAT and pair tracks from
  vgmrips.net by YM2612 FM melody. Measured results with no profiles: Sonic the
  Hedgehog (SMPS 68k + Z80 DAC) rips in 5.6 min (`FFF00A = E4` silence rebase,
  11 music [9 looped], 9 jingles including the 121.5 s Staff Roll, 46 sfx, 18 of
  19 vgmrips.net names matched); Streets of Rage (SMPS 68k + Z80 DAC) rips in
  6.5 min (`FFF009 = FF` silence rebase, all 16 of 16 vgmrips.net tracks
  captured and named with 15 looped up to 201.9 s, plus 54 sfx); Castlevania:
  Bloodlines (Konami Z80 driver) discovers queue `A01E18` from an idle silent
  base; Sonic 2 (SMPS Z80) discovers queue `A01B89` and savestate replay is
  deterministic (`bench`: 184-355 fps, 1.6-2.1 ms savestates).

## 1. Quality of the rips

0. **Success rate on a batch of games.** Rip some 50 NES and 50 Game Boy
   ROMs with no profile and record which fail and why (no triggers, wrong
   reach, request mechanism the engine does not cover). It tells whether
   the remaining work is a handful of generic strategies or a long tail.
1. **Loop detection on real music.** In an earlier silenced SML run, most tracks
   (`DFE8` 03-09, 0B, 11-13) ran to the 240 s cap without a loop. Check what
   changes in the "static RAM" state hash between periods (frozen bytes,
   counters) and why the write-hash fallback misses them. Conversely, the
   3-repeat write-hash fallback (`FindPeriod(hashes, 120)`) can fire early
   on progressive 4-bar ostinato riffs whose driver state has not repeated
   (Terminator 2 stage themes cutting at 2.1-3.2 s loops).
2. **Time per game.** SML took 11–16 minutes in earlier runs, mostly
   spent on invalid requests and tracks that reached the cap. Try
   prioritizing IDs known from community sets and using a shorter cap
   for the rest. Investigate stopping early on sustained silence or
   writes to unused registers.
3. **Re-check every test ROM** with the current engine and record the
   results here. Include Kirby (GB), SMB1, Zelda, SML2 and Tetris.
   An earlier Tetris run found DFE0/DFE8/DFF0/DFF8, rebased on
   `DFE8 = FF` and classified too many of the 138 sounds as music.
4. **Effect names.** Community sets often leave effects unnamed. Built-in
   profiles keyed by ROM CRC can fill gaps, as in Link's Awakening.
   More games need a disassembly with named constants or curation by ear.
   Inferring names from nearby code, such as a BCD counter increment,
   does not generalize.
5. **NSF rips without playlists** (SMB3, Zelda): names now come from the
   vgmrips.net pack when there is one (Zelda: all 15; SMB3 has a pack but
   is not re-checked yet). Look for NSFe sets (`tlbl` chunk) for games
   without a pack.
6. **Zero-argument stop routines and indirect trampolines.** Terminator 2
   stops music via a zero-argument routine (`$C813`) rather than a stop ID;
   supporting zero-arg stoppers or bank-switch trampolines could silence
   more routine-based engines cleanly.

## 2. Nice to have

- More SNES sound drivers, N-SPC variants with other port and bank layouts,
  and sound effect discovery.

- `--keep-suspect` per kind; a summary of suspects by reason.
- Game Boy Color double speed and other systems (SMS/Game Gear PSG, whose
  debug core already exists in Zafiro.MasterSystem.Debug).
- WAV rendering of each VGM for quick listening.
