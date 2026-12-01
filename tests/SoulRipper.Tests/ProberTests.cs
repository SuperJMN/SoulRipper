namespace SoulRipper.Tests;

public class ProberTests
{
    [Fact]
    public void A_crashed_capture_leaves_the_machine_observed_as_before()
    {
        var machine = new FakeMachine(crashAt: (0x0300, 0x01));
        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings());
        var observer = machine.Write;

        Assert.ThrowsAny<Exception>(() => prober.Capture(0x0300, 0x01));

        Assert.Same(observer, machine.Write);
    }

    [Fact]
    public void Analyze_includes_ram_read_near_a_banked_drivers_caller()
    {
        var machine = new FakeMachine { Stack = new[] { ((uint)0xC12A, (uint)0x8000) } };
        machine.OnFrame = (m, _) =>
        {
            // Fixed-bank dispatcher reads queue byte, then banked driver writes APU.
            m.BusRead(0x00C9, 0xC112);
            m.BusRead(0x0050, 0xE000); // unrelated game code far from caller
            m.BusWrite(0x4001, 0x08, 0x823F);
        };
        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { AnalysisFrames = 4 });

        var analysis = prober.Analyze();

        Assert.Contains((uint)0x00C9, analysis.Candidates);
        Assert.DoesNotContain((uint)0x0050, analysis.Candidates);
        Assert.Equal(new uint[] { 0x823F }, analysis.ApuPcs);
    }

    [Fact]
    public void Analyze_walks_nested_driver_calls_and_prioritizes_driver_ram_over_caller_ram()
    {
        var machine = new FakeMachine
        {
            // Inner call inside the driver ($8200 -> $84C0), outer call from fixed bank ($C12A -> $8000).
            Stack = new[] { ((uint)0x8200, (uint)0x84C0), ((uint)0xC12A, (uint)0x8000) },
        };
        machine.OnFrame = (m, _) =>
        {
            m.BusRead(0x00C9, 0xC112); // zero-page byte read near external caller
            m.BusRead(0x0370, 0x84CB); // high-address byte read inside the driver
            m.BusWrite(0x4002, 0x10, 0x84F8);
        };
        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { AnalysisFrames = 4, MaxCandidates = 1 });

        var analysis = prober.Analyze();

        // Driver-read RAM ($0370) is kept ahead of lower-addressed caller RAM ($00C9).
        Assert.Equal(new uint[] { 0x0370 }, analysis.Candidates);
    }

    [Fact]
    public void External_consumer_rule_only_allows_its_own_idle_clear()
    {
        var machine = new FakeMachine();
        machine.Poke(0x00C9, 0x88);
        machine.Poke(0x00CA, 0x88);
        machine.OnFrame = (m, f) =>
        {
            if (f == 0)
            {
                // Allowed: external consumer clears $00C9 back to idle $88.
                m.BusWrite(0x00C9, 0x88, 0xC11B);
                // Blocked: same PC writing a non-idle value to $00C9.
                m.BusWrite(0x00C9, 0x05, 0xC11B);
                // Blocked: same PC writing idle $88 to a different guarded address ($00CA).
                m.BusWrite(0x00CA, 0x88, 0xC11B);
            }
            m.BusWrite(0x4001, 0x08, 0x823F);
        };
        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings
        {
            ReferenceFrames = 2,
            MaxFrames = 2,
        });
        var ctx = new ProbeContext(
            new uint[] { 0x823F }, 0x01F0, 0x01FF,
            new uint[] { 0x00C9, 0x00CA },
            new (uint, byte)[] { (0x00C9, 0x01), (0x00CA, 0x02) },
            new(), 0,
            new[] { new ConsumerRule(0x00C9, 0xC11B, 0x88) });

        prober.Apply(ctx);

        // $00C9 was cleared to $88 (then the non-idle write 0x05 was undone);
        // $00CA kept 0x02 because $C11B is only authorized to clear $00C9.
        Assert.Equal((byte)0x88, machine.Peek(0x00C9));
        Assert.Equal((byte)0x02, machine.Peek(0x00CA));
    }

    [Fact]
    public void Sweep_does_not_treat_changing_channel_state_as_a_trigger()
    {
        var machine = new FakeMachine();
        machine.Poke(0x037A, 0xBE);
        machine.OnFrame = (m, f) =>
        {
            var pitch = m.BusRead(0x037A, 0x84CB);
            m.BusWrite(0x4002, pitch, 0x84F8);
            if (f == 1) m.BusWrite(0x037A, 0x40, 0x8777); // next note overwrites pitch
        };
        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { ProbeFrames = 4 });

        var report = prober.Sweep(new uint[] { 0x037A })[0];

        Assert.False(report.IsTrigger);
    }

    [Fact]
    public void Discovery_rebases_a_ring_buffer_queue_and_drops_channel_state_false_triggers()
    {
        // Models a banked driver (APU writes at $823F/$84F8) dispatched from the
        // fixed bank ($C110-$C12A) via an 8-byte ring buffer at $00C8-$00CF
        // (empty sentinel $88, read index $00C7) plus a channel-pitch byte $037B
        // that is overwritten with 0 while music plays.
        const byte Empty = 0x88;
        var machine = new FakeMachine { Stack = new[] { ((uint)0xC12A, (uint)0x8000) } };
        machine.Poke(0x00C7, 1);
        for (uint a = 0x00C8; a <= 0x00CF; a++) machine.Poke(a, Empty);
        machine.Poke(0x0300, 1); // active track: 1 = title music, 0 = silent, 2 = sfx

        machine.OnFrame = (m, f) =>
        {
            // Fixed-bank ring-buffer dispatcher at $C110-$C12A.
            var idx = m.BusRead(0x00C7, 0xC110);
            var slot = (uint)(0x00C8 + (idx & 7));
            var req = m.BusRead(slot, 0xC112);
            if (req != Empty)
            {
                m.BusWrite(slot, Empty, 0xC11B);
                m.BusWrite(0x00C7, (byte)((idx + 1) & 7), 0xC121);
                if (req == 0xFF)
                {
                    m.BusWrite(0x0300, 0, 0x8192);
                    m.BusWrite(0x0301, 0, 0x8192);
                }
                else if (req is 0x01 or 0x02)
                {
                    m.BusWrite(0x0300, req, 0x8034);
                    m.BusWrite(0x0301, 4, 0x8034);
                }
            }

            // Driver update at $823F-$877B.
            var track = m.BusRead(0x0300, 0x824C);
            var timer = m.BusRead(0x0301, 0x8250);
            m.Audible = track != 0;
            if (track == 1)
            {
                // Playing music: $037B affects $4002 and is reset to 0 on frame 1.
                var detune = m.BusRead(0x037B, 0x84D6);
                m.BusWrite(0x4002, (byte)((f & 0x0F) + detune), 0x84F8);
                if (f % 3 == 1) m.BusWrite(0x037B, 0x00, 0x877B);
            }
            else if (track == 2 && timer > 0)
            {
                m.BusWrite(0x4003, (byte)(0x10 + timer), 0x84F8);
                timer--;
                m.BusWrite(0x0301, timer, 0x8255);
                if (timer == 0) m.BusWrite(0x0300, 0, 0x8255);
            }
            else
            {
                m.BusWrite(0x4001, 0x08, 0x823F);
            }
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 30,
            MaxFrames = 60,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var pool = new LocalPool(prober);
        var discovery = new Discovery(prober, pool, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Equal("00C9 = FF", discovery.Rebased);
        Assert.Equal(new[] { "00CA_01", "00CA_02" }, sounds.Select(s => s.Id).Order().ToArray());
        Assert.Contains(discovery.Addresses, a => a.Address == 0x037B && !a.IsTrigger);
    }

    [Fact]
    public void Discovery_falls_back_to_sound_routines_and_rejects_game_object_spawners()
    {
        // Models a game with no RAM request queue (Kirby's Adventure style):
        // $F859 starts music directly inside the driver (and $FF silences it),
        // $F826 starts SFX directly, and $CBA2 is a game object spawner that
        // writes dozens of WRAM bytes and happens to touch a bank variable.
        var machine = new FakeMachine
        {
            Routines = new uint[] { 0xF859, 0xF826, 0xCBA2 },
        };
        machine.Poke(0x0600, 1); // title music playing initially

        machine.OnCall = (m, addr, arg) =>
        {
            if (addr == 0xF859)
            {
                if (arg == 0xFF) m.BusWrite(0x0600, 0, 0x8105);
                else if (arg is 0x00 or 0x01) m.BusWrite(0x0600, (byte)(arg + 1), 0x8105);
                return true;
            }
            if (addr == 0xF826)
            {
                if (arg is 0x00 or 0x01)
                {
                    m.BusWrite(0x0601, (byte)(arg + 1), 0x8028);
                    m.BusWrite(0x0602, 3, 0x8028);
                }
                return true;
            }
            if (addr == 0xCBA2)
            {
                // Touches bank variable $0048 plus >8 game-state bytes outside the driver.
                m.BusWrite(0x0048, 0x1D, 0xCBA5);
                for (uint a = 0x0500; a < 0x0514; a++)
                    m.BusWrite(a, arg, 0xCBB6);
                return true;
            }
            return false;
        };

        machine.OnFrame = (m, f) =>
        {
            var song = m.BusRead(0x0600, 0x8158);
            var sfx = m.BusRead(0x0601, 0x8160);
            var timer = m.BusRead(0x0602, 0x8165);
            m.Audible = song != 0 || timer > 0;
            if (song != 0)
            {
                m.BusWrite(0x4002, (byte)((f & 0x07) + song * 16), 0x81D8);
                m.BusWrite(0x4006, (byte)((f & 0x03) + song * 8), 0x81F8);
            }
            if (timer > 0)
            {
                m.BusWrite(0x400E, (byte)(sfx * 4 + timer), 0x8235);
                m.BusWrite(0x0602, (byte)(timer - 1), 0x8169);
            }
            else if (song == 0)
            {
                m.BusWrite(0x4017, 0xC0, 0x8155);
            }
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 30,
            MaxFrames = 60,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var pool = new LocalPool(prober);
        var discovery = new Discovery(prober, pool, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Equal("F859 = FF", discovery.Rebased);
        Assert.Equal(new[] { "F826_00", "F826_01", "F859_00", "F859_01" }, sounds.Select(s => s.Id).Order().ToArray());
        Assert.DoesNotContain(sounds, s => s.Address == 0xCBA2);
    }

    [Fact]
    public void Sweep_accepts_a_small_enqueue_routine_writing_driver_read_ram()
    {
        // Models Mega Man 2's $C051: writes only buffer + count (2 bytes),
        // without directly calling the banked driver during Call.
        var machine = new FakeMachine();
        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xC051) return false;
            var count = m.Peek(0x0066);
            m.BusWrite((uint)(0x0580 + count), arg, 0xC057);
            m.BusWrite(0x0066, (byte)(count + 1), 0xC05A);
            return true;
        };
        machine.OnFrame = (m, _) =>
        {
            var count = m.BusRead(0x0066, 0xD0AD);
            if (count > 0)
            {
                var req = m.BusRead((uint)(0x057F + count), 0xD0B1);
                m.BusWrite(0x0066, (byte)(count - 1), 0xD0BD);
                m.BusWrite(0x4002, req, 0x84EA);
            }
        };

        var settings = new DiscoverySettings { ProbeFrames = 4 };
        var prober = new Prober(machine, machine.SaveState(), settings);
        prober.Apply(new ProbeContext(
            new uint[] { 0x84EA }, 0x01F0, 0x01FF, Array.Empty<uint>(), null, new(), 0,
            CallMode: true, DriverReads: new uint[] { 0x0066 }));

        var report = prober.Sweep(new uint[] { 0xC051 })[0];

        Assert.True(report.IsTrigger);
        Assert.True(report.IsCall);
    }

    [Fact]
    public void Capture_in_call_mode_records_chip_writes_and_dmc_samples_made_during_call()
    {
        var machine = new FakeMachine();
        machine.Poke(0xC000, 0xAA);
        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xF826) return false;
            // Synchronous APU writes + DMC sample start inside Call itself.
            m.BusWrite(0x4003, arg, 0x8028);
            m.BusWrite(0x4012, 0x00, 0x8028);
            m.BusWrite(0x4013, 0x00, 0x8028);
            m.BusWrite(0x4015, 0x1F, 0x8028);
            m.Audible = true;
            return true;
        };
        machine.OnFrame = (m, f) =>
        {
            if (f >= 2) m.Audible = false;
        };

        var settings = new DiscoverySettings { ReferenceFrames = 10, MaxFrames = 30, QuietFrames = 4 };
        var prober = new Prober(machine, machine.SaveState(), settings);
        prober.Apply(new ProbeContext(
            new uint[] { 0x8028 }, 0x01F0, 0x01FF, Array.Empty<uint>(), null, new(), 0,
            CallMode: true));

        var sound = prober.Capture(0xF826, 0x07);

        Assert.True(sound.IsCall);
        Assert.Equal("sfx", sound.Kind);
        Assert.Contains((0, (uint)0x4003, (byte)0x07), sound.Writes);
        Assert.Contains(sound.Samples!, s => s.Frame == 0 && s.Address == 0xC000 && s.Data[0] == 0xAA);
    }

    [Fact]
    public void Sweep_in_call_mode_rejects_non_driver_routines_that_write_hardware_registers()
    {
        // Models Journey to Silius $C6ED (MMC1 PRG bank switch): writes a
        // driver-read RAM variable ($00F1) plus mapper register $FFFF without
        // ever entering the sound driver.
        var machine = new FakeMachine();
        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xC6ED) return false;
            m.BusWrite(0x00F1, arg, 0xC6EE);
            m.BusWrite(0xFFFF, arg, 0xC6F6); // cartridge mapper register
            return true;
        };
        machine.OnFrame = (m, _) =>
        {
            var bank = m.BusRead(0x00F1, 0xC120);
            m.BusWrite(0x4002, bank, 0x8353);
        };

        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { ProbeFrames = 4 });
        prober.Apply(new ProbeContext(
            new uint[] { 0x8353 }, 0x01F0, 0x01FF, Array.Empty<uint>(), null, new(), 0,
            CallMode: true, DriverReads: new uint[] { 0x00F1 }));

        var report = prober.Sweep(new uint[] { 0xC6ED })[0];

        Assert.Empty(report.Responses);
        Assert.False(report.IsTrigger);
    }

    [Fact]
    public void Sweep_in_call_mode_accepts_a_bank_switching_trampoline_that_enters_the_driver()
    {
        // A trampoline (Kirby $F859 / GB bank-0 trampoline) writes a mapper
        // register before calling into the driver's bank; that must be accepted
        // because execution enters the driver itself.
        var machine = new FakeMachine();
        machine.Poke(0x8105, 0x8D);
        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xF859) return false;
            m.BusWrite(0x8000, 0x1E, 0xF85B); // bank switch
            m.BusWrite(0x0600, arg, 0x8105);  // inside driver bank
            return true;
        };
        machine.OnFrame = (m, _) =>
        {
            var song = m.BusRead(0x0600, 0x8158);
            m.BusWrite(0x4002, song, 0x81D8);
        };

        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { ProbeFrames = 4 });
        prober.Apply(new ProbeContext(
            new uint[] { 0x81D8 }, 0x01F0, 0x01FF, Array.Empty<uint>(), null, new(), 0,
            CallMode: true, DriverBanks: new[] { new DriverBank(0x8105, 0x0000008Du) }));

        var report = prober.Sweep(new uint[] { 0xF859 })[0];

        Assert.True(report.IsTrigger);
        Assert.True(report.IsCall);
    }

    [Fact]
    public void Discovery_keeps_ram_state_when_early_routine_probe_finds_no_silencing_routine()
    {
        // When RAM has unsilenced triggers and routines fail to silence (or
        // find nothing), Discovery falls back to RAM capture and keeps RAM's
        // Addresses and Rebased state.
        var machine = new FakeMachine { Routines = new uint[] { 0xE000 } };
        machine.Poke(0x0600, 1); // active music, no stop command anywhere
        machine.OnCall = (_, _, _) => false;
        machine.OnFrame = (m, f) =>
        {
            var sfx = m.BusRead(0x0040, 0x8200);
            if (sfx != 0)
            {
                m.BusWrite(0x0040, 0, 0x8204);
                if (sfx is 0x01 or 0x02) m.BusWrite(0x400E, sfx, 0x8210);
            }
            m.Audible = true;
            m.BusWrite(0x4002, (byte)(f & 0x07), 0x8220);
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 20,
            MaxFrames = 30,
            QuietFrames = 4,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var pool = new LocalPool(prober);
        var discovery = new Discovery(prober, pool, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Null(discovery.Rebased);
        Assert.Contains(discovery.Addresses, a => a.Address == 0x0040 && a.IsTrigger);
        Assert.Equal(new[] { "0040_01", "0040_02" }, sounds.Select(s => s.Id).Order().ToArray());
    }

    [Fact]
    public void GameOwnedRam_freezes_writes_from_other_banks_sharing_the_drivers_address_window()
    {
        // Models Mr. Gimmick: bank 7 (sound driver) and bank $1B (intro logic)
        // both map into $8000-$9FFF. Writes from $8200 while another bank is
        // mapped must be frozen as game RAM, while driver writes stay unfrozen.
        var machine = new FakeMachine();
        void MapBank(byte b0, byte b1, byte b2, byte b3)
        {
            machine.Poke(0x849E, b0);
            machine.Poke(0x849F, b1);
            machine.Poke(0x84A0, b2);
            machine.Poke(0x84A1, b3);
        }

        MapBank(0x8D, 0x00, 0x40, 0xEA);
        machine.OnFrame = (m, f) =>
        {
            // Sound driver bank mapped at $8000-$9FFF.
            MapBank(0x8D, 0x00, 0x40, 0xEA);
            m.BusWrite(0x0600, (byte)(f & 0x0F), 0x8100);
            m.BusWrite(0x4002, 0x20, 0x849E);

            // Game intro bank mapped into the exact same $8000-$9FFF window.
            MapBank(0xA9, 0x01, 0x85, 0x42);
            m.BusWrite(0x0042, (byte)(f & 0xFF), 0x8200);
        };

        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { AnalysisFrames = 4 });
        var analysis = prober.Analyze();
        prober.Apply(new ProbeContext(analysis.ApuPcs, analysis.MinSp, analysis.MaxSp,
            Array.Empty<uint>(), null, new(), 0, DriverBanks: analysis.DriverBanks));

        var frozen = prober.GameOwnedRam();

        Assert.True(frozen.ContainsKey(0x0042));
        Assert.False(frozen.ContainsKey(0x0600));
    }

    [Fact]
    public void GameOwnedRam_keeps_tempo_divider_unfrozen_while_freezing_adjacent_game_counters()
    {
        // Models Mr. Gimmick's PAL 5/4 tempo divider ($0060 at $EA92/$EAA9)
        // alongside an unrelated game frame counter ($0061) written right next
        // to JSR $8009 (only 4 bytes away) and an NMI timer ($00ED). Only the
        // byte whose freezing alters per-frame driver entry cadence stays live.
        var machine = new FakeMachine { Stack = new[] { ((uint)0xEA9E, (uint)0x8009) } };
        machine.OnFrame = (m, f) =>
        {
            m.BusWrite(0x00ED, (byte)f, 0xEA67);                          // NMI timer -> freeze
            m.BusWrite(0x0061, (byte)(m.Peek(0x0061) + 1), 0xEA9A);       // adjacent counter (4 bytes from JSR) -> freeze
            var div = (byte)(m.Peek(0x0060) + 1);
            m.BusWrite(0x0060, div, 0xEA92);                              // PAL 5/4 divider -> keep live
            m.BusWrite(0x4002, 0x20, 0x849E);                             // 1st driver call
            if (m.BusRead(0x0060, 0xEAA1) >= 4)
            {
                m.BusWrite(0x0060, 0, 0xEAA9);
                m.BusWrite(0x4002, 0x21, 0x849E);                         // 2nd driver call on every 4th frame
            }
        };

        var prober = new Prober(machine, machine.SaveState(), new DiscoverySettings { AnalysisFrames = 8 });
        var analysis = prober.Analyze();
        prober.Apply(new ProbeContext(analysis.ApuPcs, analysis.MinSp, analysis.MaxSp,
            Array.Empty<uint>(), null, new(), 0, DriverBanks: analysis.DriverBanks));

        var frozen = prober.GameOwnedRam();

        Assert.True(frozen.ContainsKey(0x00ED));
        Assert.True(frozen.ContainsKey(0x0061));
        Assert.False(frozen.ContainsKey(0x0060));
    }

    [Fact]
    public void GameOwnedRam_keeps_all_game_counters_frozen_when_driver_cadence_is_uniform_or_lagging()
    {
        // Uniform 1x/frame NTSC driver: adjacent game counter stays frozen.
        var uniform = new FakeMachine { Stack = new[] { ((uint)0xEA9E, (uint)0x8009) } };
        uniform.OnFrame = (m, f) =>
        {
            m.BusWrite(0x0061, (byte)f, 0xEA9A);
            m.BusWrite(0x4002, 0x20, 0x849E);
        };
        var p1 = new Prober(uniform, uniform.SaveState(), new DiscoverySettings { AnalysisFrames = 6 });
        var a1 = p1.Analyze();
        p1.Apply(new ProbeContext(a1.ApuPcs, a1.MinSp, a1.MaxSp, Array.Empty<uint>(), null, new(), 0, DriverBanks: a1.DriverBanks));
        Assert.True(p1.GameOwnedRam().ContainsKey(0x0061));

        // Lag frame triggered by game timer (min == 0, freezing prevents lag):
        // conservative guard keeps the timer frozen rather than unfreezing it.
        var lagging = new FakeMachine { Stack = new[] { ((uint)0xEA9E, (uint)0x8009) } };
        lagging.OnFrame = (m, _) =>
        {
            var t = (byte)(m.Peek(0x0050) + 1);
            m.BusWrite(0x0050, t, 0xEA67);
            if (t == 10) return; // one lag frame skips the driver
            m.BusWrite(0x4002, 0x20, 0x849E);
        };
        var p2 = new Prober(lagging, lagging.SaveState(), new DiscoverySettings { AnalysisFrames = 6 });
        var a2 = p2.Analyze();
        p2.Apply(new ProbeContext(a2.ApuPcs, a2.MinSp, a2.MaxSp, Array.Empty<uint>(), null, new(), 0, DriverBanks: a2.DriverBanks));
        Assert.True(p2.GameOwnedRam().ContainsKey(0x0050));
    }

    [Fact]
    public void Discovery_caps_slow_silence_probes_and_tries_routines_before_unsilenced_ram_capture()
    {
        // Models Sunsoft drivers (Journey to Silius): multiple channel-state
        // false triggers produce >64 non-silencing distinct responses in RAM
        // while music plays, whereas routine $EA67 silences on $FF and plays
        // real music.
        var machine = new FakeMachine { Routines = new uint[] { 0xEA67 } };
        machine.Poke(0x0600, 1); // title music playing

        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xEA67) return false;
            if (arg == 0xFF) m.BusWrite(0x0600, 0, 0x80A5);
            else if (arg is 0x01 or 0x02) m.BusWrite(0x0600, (byte)(arg + 1), 0x80A5);
            return true;
        };

        machine.OnFrame = (m, f) =>
        {
            var song = m.BusRead(0x0600, 0x816D);
            m.Audible = song != 0;
            if (song != 0)
            {
                // 4 false channel-state bytes ($00EB..$00EE): each yields 30
                // distinct chip perturbations (120 total > 64 cap) and resets
                // to 0, without ever silencing the active music.
                byte mix = 0;
                for (uint a = 0x00EB; a <= 0x00EE; a++)
                {
                    var v = m.BusRead(a, 0x8189);
                    if (v is >= 1 and <= 30) mix ^= v;
                    if (v != 0) m.BusWrite(a, 0, 0x818D);
                }
                m.BusWrite(0x4002, (byte)((f & 0x07) + song * 16 + mix), 0x8353);
                m.BusWrite(0x4006, (byte)((f & 0x03) + song * 8), 0x8358);
            }
            else
            {
                m.BusWrite(0x4015, 0x00, 0x8353);
            }
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 30,
            MaxFrames = 60,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var inner = new LocalPool(prober);
        var spy = new SpyPool(inner);
        var discovery = new Discovery(prober, spy, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Equal("EA67 = FF", discovery.Rebased);
        Assert.Equal(new[] { "EA67_01", "EA67_02" }, sounds.Select(s => s.Id).Order().ToArray());
        // Slow silence probing on the 120 unsilenced RAM responses was capped at 64.
        Assert.InRange(spy.RamSilentItems, 1, 80);
        // None of the unsilenced false RAM triggers were captured.
        Assert.DoesNotContain(spy.CapturedAddresses, a => a is >= 0x00EB and <= 0x00EE);
    }

    [Fact]
    public void Discovery_falls_back_to_routines_when_ram_trigger_produces_no_looping_music()
    {
        // Models Mr. Gimmick $0071: a RAM mode/pause flag silences on $FE and
        // replays non-looping jingle variants (0 looping music), hiding the
        // real sound routine $F2A3.
        var machine = new FakeMachine { Routines = new uint[] { 0xF2A3 } };
        machine.Poke(0x0600, 1);    // active track (1..3)
        machine.Poke(0x0601, 0xFF); // looping music initially so base state is not silent

        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xF2A3) return false;
            if (arg == 0xFF)
            {
                m.BusWrite(0x0600, 0, 0x8077);
                m.BusWrite(0x0601, 0, 0x8077);
            }
            else if (arg is 0x01 or 0x02)
            {
                m.BusWrite(0x0600, (byte)(arg + 1), 0x80FC);
                m.BusWrite(0x0601, 0xFF, 0x80FC); // looping song
            }
            return true;
        };

        machine.OnFrame = (m, f) =>
        {
            var flag = m.BusRead(0x0071, 0x8246);
            if (flag == 0xFE)
            {
                m.BusWrite(0x0600, 0, 0x824A);
                m.BusWrite(0x0071, 0, 0x824E);
            }
            else if (flag is 0x01 or 0x03)
            {
                // Resumes a finite jingle (24 frames -> jingle, not looping music).
                m.BusWrite(0x0600, (byte)(flag == 0x01 ? 10 : 11), 0x824A);
                m.BusWrite(0x0601, 24, 0x824C);
                m.BusWrite(0x0071, 0, 0x824E);
            }

            var song = m.BusRead(0x0600, 0x8250);
            var rem = m.BusRead(0x0601, 0x8254);
            m.Audible = song != 0 && rem > 0;
            if (song != 0 && rem > 0)
            {
                m.BusWrite(0x4002, (byte)((f & 0x07) + song * 8), 0x849E);
                m.BusWrite(0x4006, (byte)((f & 0x03) + song * 4), 0x84BA);
                if (rem != 0xFF) m.BusWrite(0x0601, (byte)(rem - 1), 0x8258);
            }
            else
            {
                m.BusWrite(0x4015, 0x00, 0x849E);
            }
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 30,
            MaxFrames = 60,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var pool = new LocalPool(prober);
        var discovery = new Discovery(prober, pool, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Equal("F2A3 = FF", discovery.Rebased);
        Assert.Equal(new[] { "F2A3_01", "F2A3_02" }, sounds.Select(s => s.Id).Order().ToArray());
        Assert.All(sounds, s => Assert.Equal("music", s.Kind));
    }

    [Fact]
    public void Capture_confirms_single_loop_under_pal_5_4_tempo_divider_when_tick_period_is_not_divisible_by_5()
    {
        // Models Mr. Gimmick PAL: fixed-bank NMI runs the sound driver 5 times
        // every 4 frames via $0060. A song with a 64-tick loop (64 % 5 = 4)
        // repeats driver RAM after 51 frames (~51.2 frames), while the 4-frame
        // double-tick cadence shifts phase so per-frame write hashes differ.
        var machine = new FakeMachine();
        machine.OnFrame = (m, _) =>
        {
            var div = (byte)(m.Peek(0x0060) + 1);
            m.BusWrite(0x0060, div, 0xEA92);
            var ticks = div >= 4 ? 2 : 1;
            if (div >= 4) m.BusWrite(0x0060, 0, 0xEAA9);

            var active = m.Peek(0x0300);
            m.Audible = active != 0;
            if (active == 0)
                return;

            var step = m.Peek(0x0301);
            for (var t = 0; t < ticks; t++)
            {
                m.BusWrite(0x4002, (byte)(0x20 + step), 0x849E);
                m.BusWrite(0x4006, (byte)(0x80 + (step & 0x0F)), 0x84BA);
                step = (byte)((step + 1) % 64);
            }
            m.BusWrite(0x0301, step, 0x8200);
        };

        var settings = new DiscoverySettings
        {
            ReferenceFrames = 16,
            MaxFrames = 260,
            QuietFrames = 20,
            MusicMinFrames = 30,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);

        var sound = prober.Capture(0x0300, 0x01);

        Assert.Equal("loop", sound.End);
        Assert.Equal("music", sound.Kind);
        // 64 ticks at 5/4 ticks/frame = 51.2 frames -> 51-frame loop (not 5x = 256 frames / max).
        Assert.InRange(sound.LoopFrames!.Value, 51, 52);
    }

    [Fact]
    public void Capture_rejects_false_state_repeat_when_write_stream_diverges()
    {
        // Models a song whose static RAM repeats once mid-track (A-B-A-C) before
        // diverging into a different write stream: pending confirmation must cancel.
        var machine = new FakeMachine();
        machine.OnFrame = (m, f) =>
        {
            // Keep $0302 changing during reference so it is excluded from stateRam.
            m.BusWrite(0x0302, (byte)(f & 0xFF), 0x8100);
            var active = m.Peek(0x0300);
            m.Audible = active != 0;
            if (active == 0)
                return;

            // Driver state $0301 repeats every 40 frames, but writes change after frame 50.
            m.BusWrite(0x0301, (byte)(f % 40), 0x8200);
            var pitch = f < 50 ? (byte)(0x10 + (f % 40)) : (byte)(0x90 + (f % 73));
            m.BusWrite(0x4002, pitch, 0x849E);
            m.BusWrite(0x4006, (byte)(0x40 + (f % 5)), 0x84BA);
        };

        var settings = new DiscoverySettings
        {
            ReferenceFrames = 16,
            MaxFrames = 220,
            QuietFrames = 20,
            MusicMinFrames = 30,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);

        var sound = prober.Capture(0x0300, 0x01);

        Assert.Equal("max", sound.End);
        Assert.Null(sound.LoopFrames);
    }

    [Fact]
    public void Capture_rejects_false_state_repeat_when_write_stream_drifts_past_one_frame()
    {
        // Emits the exact same write sequence on the second pass, but at half
        // speed (every other frame): the cursor falls >1 frame behind f - ll,
        // so the +/-1 frame drift bound must cancel pending confirmation.
        var machine = new FakeMachine();
        machine.OnFrame = (m, f) =>
        {
            m.BusWrite(0x0302, (byte)(f & 0xFF), 0x8100);
            var active = m.Peek(0x0300);
            m.Audible = active != 0;
            if (active == 0)
                return;

            // State repeats at frame 40 (matching frame 0), then emits the same
            // write sequence at half tempo so cursor lags by >1 frame within 4 frames.
            m.BusWrite(0x0301, f <= 40 ? (byte)(f % 40) : (byte)(100 + (f & 0x7F)), 0x8200);
            if (f <= 40)
            {
                m.BusWrite(0x4002, (byte)(0x20 + f), 0x849E);
                m.BusWrite(0x4006, (byte)(0x80 + (f & 0x0F)), 0x84BA);
            }
            else if ((f - 40) % 2 == 1)
            {
                var step = (f - 40 + 1) / 2;
                m.BusWrite(0x4002, (byte)(0x20 + step), 0x849E);
                m.BusWrite(0x4006, (byte)(0x80 + (step & 0x0F)), 0x84BA);
            }
        };

        var settings = new DiscoverySettings
        {
            ReferenceFrames = 16,
            MaxFrames = 200,
            QuietFrames = 20,
            MusicMinFrames = 30,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);

        var sound = prober.Capture(0x0300, 0x01);

        Assert.Equal("max", sound.End);
        Assert.Null(sound.LoopFrames);
    }

    [Theory]
    [InlineData(10, 40)] // standard frame-aligned intro + loop
    [InlineData(0, 1)]   // ll == 1 boundary (clamped maxEnd = f - 1)
    [InlineData(3, 2)]   // ll == 2 boundary
    public void Capture_confirms_exact_loop_start_and_length_for_frame_aligned_loops(int intro, int period)
    {
        var machine = new FakeMachine();
        machine.OnFrame = (m, f) =>
        {
            var active = m.Peek(0x0300);
            m.Audible = active != 0;
            if (active == 0)
                return;

            var state = f < intro ? f : intro + ((f - intro) % period);
            m.BusWrite(0x0301, (byte)state, 0x8200);
            m.BusWrite(0x4002, (byte)(0x20 + state), 0x849E);
            m.BusWrite(0x4006, (byte)(0x80 + (state & 0x0F)), 0x84BA);
        };

        var settings = new DiscoverySettings
        {
            ReferenceFrames = 16,
            MaxFrames = 260,
            QuietFrames = 20,
            MusicMinFrames = 30,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);

        var sound = prober.Capture(0x0300, 0x01);

        Assert.Equal("loop", sound.End);
        Assert.Equal(intro + 1, sound.LoopStart);
        Assert.Equal(period, sound.LoopFrames);
    }

    [Fact]
    public void Discovery_deduplicates_identical_sweep_signatures_across_twin_queues_before_capturing()
    {
        // Models twin SFX queues ($008C and $008D in NewZealand Story): both
        // trigger identical SFX for values 1 and 2, so Capture must only run
        // once per distinct sound instead of capturing both queues.
        var machine = new FakeMachine();
        machine.OnFrame = (m, _) =>
        {
            var r1 = m.BusRead(0x008C, 0x8200);
            var r2 = m.BusRead(0x008D, 0x8204);
            var req = r1 != 0 ? r1 : r2;
            if (r1 != 0) m.BusWrite(0x008C, 0, 0x8208);
            if (r2 != 0) m.BusWrite(0x008D, 0, 0x820C);
            if (req is 1 or 2)
            {
                m.BusWrite(0x0300, req, 0x8210);
                m.BusWrite(0x0301, 4, 0x8214);
            }
            var sfx = m.BusRead(0x0300, 0x8220);
            var rem = m.BusRead(0x0301, 0x8224);
            m.Audible = rem > 0;
            if (rem > 0)
            {
                m.BusWrite(0x4002, (byte)(sfx * 16 + rem), 0x849E);
                m.BusWrite(0x0301, (byte)(rem - 1), 0x8228);
            }
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 16,
            MaxFrames = 40,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var spy = new SpyPool(new LocalPool(prober));
        var discovery = new Discovery(prober, spy, settings, _ => { });

        var sounds = discovery.Run(queues: new uint[] { 0x008C, 0x008D });

        Assert.Equal(2, sounds.Count);
        Assert.Equal(2, spy.CapturedAddresses.Count);
        Assert.Contains("008D_01", sounds.Single(s => s.Id == "008C_01").Aliases);
        Assert.Contains("008D_02", sounds.Single(s => s.Id == "008C_02").Aliases);
    }

    [Fact]
    public void MergeTwinEntries_collapses_duplicate_entries_differing_only_by_frame0_reset_writes()
    {
        // Models Ufouria's $E8E5 vs $E8FA: identical from frame 1 onward, with
        // $E8E5 prepending silence-reset writes on frame 0.
        var body = new List<(int, uint, byte)>
        {
            (0, 0x4002, 0x50), (0, 0x4003, 0x08),
            (1, 0x4002, 0x60), (2, 0x4002, 0x70), (3, 0x4002, 0x80), (4, 0x4002, 0x90),
        };
        var withReset = new List<(int, uint, byte)>
        {
            (0, 0x4000, 0x10), (0, 0x4004, 0x10), (0, 0x4015, 0x0F),
        };
        withReset.AddRange(body);

        var e8e5 = Sounds.Of(0xE8E5, 0x01, "music", frames: 5, loopStart: 1, writes: withReset);
        var e8fa = Sounds.Of(0xE8FA, 0x01, "music", frames: 5, loopStart: 1, writes: body);
        var other = Sounds.Of(0xE8FA, 0x02, "music", frames: 5, loopStart: 1, writes: new()
        {
            (0, 0x4002, 0x50), (1, 0x4002, 0xAA), (2, 0x4002, 0xBB), (3, 0x4002, 0xCC), (4, 0x4002, 0xDD),
        });

        var list = new List<Sound> { e8e5, e8fa, other };
        Discovery.MergeTwinEntries(list);

        Assert.Equal(2, list.Count);
        var kept = Assert.Single(list, s => s.Value == 0x01);
        Assert.Equal("E8FA_01", kept.Id); // cleaner entry (without extra frame-0 resets) wins
        Assert.Contains("E8E5_01", kept.Aliases);

        // Must NOT merge sounds on the same queue or of different Kind.
        var sameQueue = Sounds.Of(0xE8FA, 0x03, "music", frames: 5, loopStart: 1, writes: withReset);
        var diffKind = Sounds.Of(0xE8E5, 0x04, "jingle", frames: 5, loopStart: 1, writes: withReset);
        var guardedList = new List<Sound> { e8fa, sameQueue, diffKind };
        Discovery.MergeTwinEntries(guardedList);
        Assert.Equal(3, guardedList.Count);
    }

    [Fact]
    public void Discovery_compares_unsilenced_routines_when_unsilenced_ram_finds_music_bleed_through()
    {
        // Models Terminator 2: RAM SFX queue $03C9 cannot silence title music
        // and yields 2 looping bleed-through "musics", while unsilenced routine
        // $C79D replaces the music with 3 real songs.
        var machine = new FakeMachine { Routines = new uint[] { 0xC79D } };
        machine.Poke(0x0600, 1); // title music playing, no stop value anywhere

        machine.OnCall = (m, addr, arg) =>
        {
            if (addr != 0xC79D) return false;
            if (arg is 1 or 2 or 3) m.BusWrite(0x0600, (byte)(arg + 1), 0x8006);
            return true;
        };
        machine.OnFrame = (m, f) =>
        {
            var sfx = m.BusRead(0x03C9, 0x8200);
            if (sfx != 0)
            {
                m.BusWrite(0x03C9, 0, 0x8204);
                if (sfx is 1 or 2) m.BusWrite(0x0601, sfx, 0x8208); // sticks on, looping with title music
            }
            var song = m.BusRead(0x0600, 0x8210);
            var bleed = m.BusRead(0x0601, 0x8214);
            m.Audible = true;
            m.BusWrite(0x4002, (byte)((f & 0x07) + song * 16 + bleed), 0x849E);
            m.BusWrite(0x4006, (byte)((f & 0x03) + song * 8), 0x84BA);
        };

        var settings = new DiscoverySettings
        {
            AnalysisFrames = 6,
            ProbeFrames = 4,
            ReferenceFrames = 24,
            MaxFrames = 50,
            QuietFrames = 6,
            MusicMinFrames = 20,
        };
        var prober = new Prober(machine, machine.SaveState(), settings);
        using var pool = new LocalPool(prober);
        var discovery = new Discovery(prober, pool, settings, _ => { });

        var sounds = discovery.Run();

        Assert.Equal(new[] { "C79D_01", "C79D_02", "C79D_03" }, sounds.Select(s => s.Id).Order().ToArray());
    }

    private sealed class SpyPool(IWorkPool inner) : IWorkPool
    {
        public int RamSilentItems { get; private set; }
        public List<uint> CapturedAddresses { get; } = new();

        public List<System.Text.Json.Nodes.JsonNode?> Map(string op, ProbeContext ctx,
            IReadOnlyList<System.Text.Json.Nodes.JsonNode?> items, Action<int, System.Text.Json.Nodes.JsonNode?>? done = null)
        {
            if (op == "silent" && !ctx.CallMode)
                RamSilentItems += items.Count;
            if (op == "capture")
                CapturedAddresses.AddRange(items.Where(i => i is not null).Select(i => (uint)(long)i![0]!));
            return inner.Map(op, ctx, items, done);
        }

        public void Dispose() => inner.Dispose();
    }
}
