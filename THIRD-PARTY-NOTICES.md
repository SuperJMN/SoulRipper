# Third-Party Notices

The SoulRipper tool package bundles the emulator libraries it runs on, which
include third-party code. Their authors and copyright holders keep their
ownership; the full notices and license texts ship with each library.

## Zafiro.GameBoy.Debug.Emulator

https://github.com/SuperJMN/Zafiro.GameBoy.Debug (MIT)

- **CoreBoy** by David Whitney (https://github.com/davidwhitney/CoreBoy), a C#
  port of **coffee-gb** by Tomasz Rękawek (https://github.com/trekawek/coffee-gb).
  MIT License.

## Zafiro.Nes.Debug.Emulator

https://github.com/SuperJMN/Zafiro.Nes.Debug (MIT)

- **AprNes** (https://github.com/erspicu/AprNes). WTFPL.
- **TriCNES** by Chris "100th_Coin" Siebert (https://github.com/100thCoin/TriCNES),
  referenced and ported behavior in the AprNes tree. MIT License.
- **Mesen2** (https://github.com/SourMesen/Mesen2), referenced and ported
  behavior in the AprNes tree. GPL-3.0-or-later.
- **emu2413** (https://github.com/digital-sound-antiques/emu2413). MIT License.

## Zafiro.MegaDrive.Debug.Emulator

https://github.com/SuperJMN/Zafiro.MegaDrive.Debug (MIT)

- **mdSharp** by Paul Demers (https://github.com/PaulMDemers/mdSharp). MIT License.

## Game_Music_Emu

Super NES rendering uses a separately installed copy of
[Game_Music_Emu](https://github.com/libgme/game-music-emu) through its C API.
SoulRipper does not bundle the shared library.

## Online data

Online hints can download and cache No-Intro DAT files from
libretro-database, NSF and GBS sets from joshw.info and VGM packs from
vgmrips.net. The package excludes these data files. They belong to their
respective authors. Use `--offline` to disable lookups. Super NES
extraction always runs offline.
