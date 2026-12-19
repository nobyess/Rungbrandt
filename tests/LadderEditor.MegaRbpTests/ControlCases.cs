using System.Formats.Cbor;
using LadderEditor.Core;
using static LadderEditor.MegaRbpTests.Program;
using static LadderEditor.MegaRbpTests.SerialCases;

namespace LadderEditor.MegaRbpTests;

internal static class ControlCases
{
    internal static NativeLadderBuild Build(LadderProject project)
    {
        var routine = project.Routines[0];
        var button = new Tag { Name = "Trigger", Type = new(Catalog.Bool) };
        var seen = new Tag { Name = "Seen", Type = new(Catalog.Bool) };
        project.GlobalTags.Insert(0, new() { Name = "Sensor", IoScope = IoDirection.Input, Type = new(Catalog.Bool) });
        project.GlobalTags.AddRange([button, new() { Name = "Manual", Type = new(Catalog.Bool) },
            new() { Name = "Flags", Type = new(Catalog.Udint), Value = new() { Scalar = "4294967295" } }]);
        routine.PrivateTags.AddRange([seen, new() { Name = "PrivateCount", Type = new(Catalog.Dint) },
            new() { Name = "PrivateFlags", Type = new(Catalog.Udint) }]);
        var rung = new Rung();
        var press = new Instruction { Definition = "BTN", Operands = { ["Tag"] = new(button.Id, []) } };
        rung.Body.Elements.Add(press);
        rung.Body.Elements.Add(new Instruction { Definition = "OTE", Operands = { ["Tag"] = new(seen.Id, []) } });
        routine.Rungs.Add(rung);
        var build = NativeLadderCompiler.Compile(project);
        Check(build.ButtonSlots.Count == 1 && build.ButtonSlots[press.Id] ==
            build.Watches.Single(w => w.Name == "Global.Trigger").Id, "Missing compiled BTN mapping.");
        if (project.Target == Esp32ProgramImage.Target)
        {
            var tcp = NativeLadderCompiler.CompileRbpStandardTcp(project);
            Check(tcp.ButtonSlots.Count == 0 && !tcp.SketchSource.Contains("#define RBP_BUTTON_LEASE 1"),
                "USB button control leaked onto Standard TCP.");
        }
        return build;
    }

    internal static void CheckWire(string executable, NativeLadderBuild build, bool lite)
    {
        using var serial = new SerialHarness(executable);
        byte[] hash = Convert.FromHexString(build.BuildId);
        var hello = Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E");
        int tx = 0;
        var sid = Open();
        int Slot(string name) => build.Watches.Concat(build.RbpEngineeringWatches).Single(w => w.Name == name).Id;
        var trigger = Slot("Global.Trigger");
        var manual = Slot("Global.Manual");
        var sensor = Slot("Input.Sensor");
        var gain = Slot("Global.Gain");
        var acc = Slot("Global.Cycle.ACC");
        var count = Slot("Main.PrivateCount");
        var seen = Slot("Main.Seen");
        var flags = Slot("Global.Flags");
        var privateFlags = Slot("Main.PrivateFlags");
        var system = Slot("System.ScanTime");
        var onTime = Slot("System.OnTime");

        // Every control service requires the full matching build ID and exact shape.
        hash[^1] ^= 1;
        Call(12, Write(manual, 0, 1), 7);
        Call(13, Args(0), 7);
        Call(14, Args(trigger, true, 1), 7);
        hash[^1] ^= 1;
        Call(12, [.. Write(manual, 0, 1), 0], 2);
        Call(13, [.. Args(0), 0], 2);
        Call(14, [.. Args(trigger, true, 1), 0], 2);
        Call(14, Args(trigger, 1, 1), 2);
        Call(14, Args(trigger, true, 0), 9);
        Call(14, Args(manual, true, 1), 7);
        Call(12, Write(manual, 1, 0, 1), 8);
        Call(12, Write(manual, 0, 0, 2), 9);
        Call(12, Write(manual, 0, 1, 1), 9);
        Call(12, Write(manual, 0, 1, 0, 2), 9);
        Call(12, Write(manual, 0, 4), 2);
        Call(12, Write(ushort.MaxValue, 0, 0), 6);
        Call(12, Write(trigger, 0, 1), 7);
        Call(12, Write(sensor, 0, 1), 7);
        Call(12, Write(system, 1, 0), 7);
        Call(12, Write(onTime, 8, 0), 7);
        Call(12, Write(onTime, 8, 3, 0, 31), 7);
        Call(12, Write(flags, 1, 0), 8);
        Call(12, Write(flags, 8, 1), 8);
        Call(12, Write(flags, 8, 3, 0, 32), 9);
        Call(12, Write(count, 8, 0), 8);
        Call(12, Write(gain, 2, 0, 0x7fc00000), 9);
        Call(12, Write(gain, 2, 0, 0xff800000), 9);
        Call(12, Write(gain, 2, 2, 1), 8);
        Call(12, Write(count, 1, 2, 2), 9);
        Call(12, Write(count, 1, 3, 0, 32), 9);
        Call(12, Write(count, 1, 3, 1), 9);
        Call(12, Write(acc, 1, 0, uint.MaxValue), 9);
        Call(12, Write(acc, 1, 2, 1, 31), 9);
        Call(13, Args(2), 9);
        Read(manual, false);
        Read(trigger, false);
        Read(acc, 0);
        Read(count, 0, local: true);
        Read(flags, uint.MaxValue);
        Call(12, Write(flags, 8, 3, 0, 31));
        Read(flags, 0x7fffffffu);
        Call(12, Write(privateFlags, 8, 0, 0x7fffffff));
        Call(12, Write(privateFlags, 8, 2, 1, 31));
        Read(privateFlags, uint.MaxValue, local: true);

        var toggle = Write(manual, 0, 1);
        var original = Call(12, toggle);
        Check(Call(12, toggle, repeat: true).SequenceEqual(original), "Toggle retry changed the reply.");
        Read(manual, true);
        Call(12, Write(count, 1, 2, 1, 31));
        Read(count, int.MinValue, local: true);
        Call(12, Write(count, 1, 3, 0, 31));
        Read(count, 0, local: true);
        Call(12, Write(acc, 1, 0, 120));
        Read(acc, 120, elapsed: 20); // A write replaces elapsed time for exactly one scan.
        Read(acc, 140, elapsed: 20);

        // A quick press lasts a scan. Replays don't extend a lease.
        Call(14, Args(trigger, true, 1));
        Call(14, Args(trigger, false, 1));
        Read(seen, true, local: true, elapsed: 20);
        Read(trigger, false);
        Call(14, Args(trigger, true, 1), 7);
        var hold = Args(trigger, true, 2);
        original = Call(14, hold);
        Check(Call(14, hold, repeat: true, elapsed: 500).SequenceEqual(original), "Lease replay changed.");
        Read(trigger, false, elapsed: 250);
        Call(14, hold, 7);
        Call(14, Args(trigger, true, 3));
        Call(14, Args(trigger, true, 3), elapsed: 500);
        Call(14, Args(trigger, false, 2));
        Call(14, Args(trigger, true, 4), 7);
        Read(trigger, true, elapsed: 300);
        Call(13, Args(0), mode: 0);
        Read(trigger, false, mode: 0);
        Call(14, Args(trigger, true, 4), 13);
        Call(13, Args(1));
        Call(14, Args(trigger, true, 4));
        hello[^3] ^= 1;
        hello = WithCrc(hello[..^2]);
        sid = Open(); // A new session immediately releases active buttons.
        Read(trigger, false);
        Call(14, Args(trigger, true, 5));
        Call(12, toggle, 5, repeat: true); // Conflicting transaction invalidates the session.
        sid = Open();
        Read(trigger, false);

        // Reboot with the very same nonce, then replay stale traffic.
        var old = sid;
        serial.Simulate("reboot");
        sid = Open();
        Check(!old.SequenceEqual(sid), "Reboot reused a USB session.");
        (old, sid) = (sid, old);
        Call(12, toggle, 3);
        sid = old;
        tx = 0;
        Read(manual, true);
        serial.Simulate("fault");
        Call(12, toggle, 13);
        Call(13, Args(1), 13);
        Call(14, Args(trigger, true, 7), 13);
        serial.Simulate("storageFailure");
        sid = Open(0x7df);
        Call(12, toggle, 1);
        Call(13, Args(0), 1);
        Call(14, Args(trigger, true, 8), 1);
        Read(manual, true, mode: 2);
        Read(count, 0, local: true, mode: 2);
        Console.WriteLine("PASS USB control validation, retries, lease expiry, Stop, reboot and storage failure");

        byte[] Open(int services = 0x3fdf)
        {
            tx = 0;
            var frame = serial.Exchange(hello);
            var identity = new CborReader(Payload(frame)[13..].ToArray(), allowMultipleRootLevelValues: true);
            for (int n = 0; n < 4; ++n) identity.SkipValue();
            // Lite omits WATCH and CHANGES even when controls are unavailable.
            Check(identity.ReadInt32() == (lite ? services & ~0xc0 : services), "Incorrect USB control service mask.");
            return Session(frame);
        }

        byte[] Write(int slot, int kind, int op, uint raw = 0, int bit = 0) => Args(slot, kind, op, raw, bit);

        byte[] Args(params object[] values)
        {
            var w = new CborWriter();
            w.WriteStartArray(1 + values.Length);
            w.WriteByteString(hash);
            foreach (var value in values)
                if (value is bool held) w.WriteBoolean(held);
                else w.WriteUInt32(Convert.ToUInt32(value));
            w.WriteEndArray();
            return w.Encode();
        }

        void Read(int slot, object expected, bool local = false, int elapsed = 0, int mode = 1)
        {
            var w = new CborWriter();
            if (local) { w.WriteStartArray(2); w.WriteByteString(hash); }
            w.WriteStartArray(1);
            w.WriteInt32(slot);
            w.WriteEndArray();
            if (local) w.WriteEndArray();
            var data = Call(local ? 11 : 5, w.Encode(), elapsed: elapsed, mode: mode);
            var r = new CborReader(data);
            Check(r.ReadStartArray() == 1 && r.ReadStartArray() == 2 && r.ReadInt32() == 0 &&
                (expected switch
                {
                    bool bit => r.ReadBoolean() == bit,
                    uint word => r.ReadUInt32() == word,
                    _ => r.ReadInt32() == (int)expected
                }),
                $"Unexpected control readback at slot {slot}, tx {tx}.");
        }

        byte[] Call(int service, byte[] args, int result = 0, int elapsed = 0, bool repeat = false, int mode = 1)
        {
            var w = new CborWriter();
            w.WriteStartArray(4);
            w.WriteByteString(sid);
            w.WriteInt32(repeat ? tx : ++tx);
            w.WriteInt32(service);
            // Append raw argument bytes so the tests can also exercise malformed frames.
            w.WriteNull();
            w.WriteEndArray();
            var request = w.Encode()[..^1];
            var frame = WithCrc([0x52, 0x42, 1, 0, 0, (byte)(request.Length + args.Length), .. request, .. args]);
            var response = serial.Exchange(frame, elapsed);
            var r = new CborReader(Payload(response).ToArray());
            Check(r.ReadStartArray() == 4 && r.ReadByteString().SequenceEqual(sid) && r.ReadInt32() == tx &&
                r.ReadInt32() == result, $"Unexpected result for service {service}, tx {tx}: {Convert.ToHexString(response)}.");
            if (result != 0) r.ReadNull();
            else
            {
                Check(r.ReadStartArray() == (service is 5 or 11 ? 3 : 2) && r.ReadInt32() == mode, "Wrong mode.");
                r.ReadUInt32();
                if (service is 5 or 11) return r.ReadEncodedValue().ToArray();
                r.ReadEndArray();
            }
            r.ReadEndArray();
            Check(r.BytesRemaining == 0, "Trailing command response data.");
            return response;
        }
    }
}
