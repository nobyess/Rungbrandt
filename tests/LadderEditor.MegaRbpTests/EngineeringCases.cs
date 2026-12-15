using System.Formats.Cbor;
using LadderEditor.Core;
using static LadderEditor.MegaRbpTests.Program;
using static LadderEditor.MegaRbpTests.SerialCases;

namespace LadderEditor.MegaRbpTests;

internal static class EngineeringCases
{
    internal static NativeLadderBuild Build(LadderProject project)
    {
        var routine = project.Routines[0];
        var offset = project.GlobalTags.Single(t => t.Name == "Offset");
        offset.Value.Scalar = "1";
        var bank = new Tag { Name = "Bank", Type = new(Catalog.Dint, 224) };
        bank.Value.AtPath([new IndexStep(1)], true)!.Scalar = "-17";
        var value = new Tag { Name = "Selected", Type = new(Catalog.Dint) };
        routine.PrivateTags.AddRange([bank, value,
            new() { Name = "Scale", Type = new(Catalog.Real), Value = new() { Scalar = "-1.25" } }]);
        var rung = new Rung();
        rung.Body.Elements.Add(new Instruction { Definition = "XIC",
            Operands = { ["Tag"] = new(offset.Id, [new BitStep(0)]) } });
        rung.Body.Elements.Add(new Instruction { Definition = "MOV", Operands =
        {
            ["Source"] = new(bank.Id, [new IndexStep(null, offset.Id)]),
            ["Destination"] = new(value.Id, [])
        } });
        routine.Rungs.Add(rung);

        var build = NativeLadderCompiler.Compile(project);
        var watches = build.RbpEngineeringWatches;
        Check(build.RbpSerial && !build.RbpStandardTcp && !build.SketchSource.Contains("#include <WiFi.h>") &&
            build.SketchSource == BuildCenter.PrepareNativeBuild(project, BuildCenter.ActiveTarget(project)!).SketchSource &&
            watches.Count == 232 && watches.Take(227).All(w => w.RoutineId == routine.Id) &&
            watches.Take(227).Select(w => (int)w.Id).SequenceEqual(Enumerable.Range(34, 227)) &&
            watches[225].Binding.TagId == value.Id && watches[226].Type.Id == Catalog.Real &&
            watches[227].Id == 262 && watches[227].Binding.TagId == bank.Id &&
            watches.TakeLast(4).All(w => w.Binding.TagId == Catalog.SystemTag.Id) &&
            build.Watches.Count == 34 && build.RbpPublishedTags.Count == 34,
            "USB slots must match native IDs without publishing engineering watches or enabling Wi-Fi.");
        return build;
    }

    internal static void CheckWire(string executable, NativeLadderBuild build, bool lite)
    {
        using var serial = new SerialHarness(executable);
        var hello = serial.Exchange(Convert.FromHexString("5242010000168448000000000000000000018148F0F1F2F3F4F5F6F74F3E"));
        var sid = Session(hello);
        var hash = Convert.FromHexString(build.BuildId);
        var watches = build.RbpEngineeringWatches;
        ushort hidden = watches[0].Id, selected = watches[^7].Id, scale = watches[^6].Id, projection = watches[^5].Id;
        ushort firstScan = watches[^4].Id, scanTime = watches[^1].Id;
        Check(projection > 255 && projection == scale + 2, "Expected a gap for the bit alias.");
        byte tx = 0;
        Call(10, [0x80], 0, [0x81, 0x58, 32, .. hash]);
        Call(10, [0x80, 0], 2);
        Call(11, [0x82, 0x58, 31, .. hash[..31], 0x81, 0], 2);
        var wrong = hash.ToArray();
        wrong[^1] ^= 1;
        Call(11, Args(wrong, hidden), 7);
        Call(11, Args(hash), 2);
        Call(11, Args(hash, hidden, hidden), 2, [1]);
        Call(11, Args(hash, hidden, ushort.MaxValue), 6, [1]);
        Call(11, Args(hash, 0), 6, [0]); // Global slot.
        Call(11, Args(hash, scale + 1), 6, [0]); // Bit alias.
        Call(11, Args(hash, 65536), 2);
        Call(11, Args(hash, Enumerable.Range(hidden, lite ? 9 : 17).ToArray()), 10);
        Call(5, [0x81, 0x18, (byte)hidden], 6, [0]);
        if (!lite) Call(7, [0x82, 0, 0x81, 0x82, 0x18, (byte)hidden, 0xf6], 6, [0]);
        Call(11, Args(hash, hidden, selected, scale, projection, firstScan, scanTime), 0,
            Convert.FromHexString("830101868200F58200308200FABFA000008200308200F5820011"));
        // The index changes between polls, without running another scan.
        var last = Args(hash, projection);
        Call(11, last, 0, Convert.FromHexString("83010181820030"));
        serial.SetScalar(8, uint.MaxValue);
        --tx; // An identical retry must replay the prior value.
        Call(11, last, 0, Convert.FromHexString("83010181820030"));
        Call(11, Args(hash, projection, selected), 0, Convert.FromHexString("830101828201F6820030"));
        serial.SetScalar(8, 224);
        Call(11, Args(hash, projection), 0, Convert.FromHexString("830101818201F6"));
        serial.SetScalar(8, 0);
        Call(11, Args(hash, projection), 0, Convert.FromHexString("83010181820000"));
        Call(12, SetZero(projection), 7, [0xf6]); // A variable-index alias is read-only.
        Call(12, SetZero(scale + 1), 7, [0xf6]); // Bits require a fixed parent slot.
        sid[0] ^= 1;
        Call(11, Args(hash, selected), 3);
        sid[0] ^= 1;

        // The full 32-bit transaction number and eight 16-bit slots must fit
        // together in a single Lite read, even with the 32-byte build hash.
        serial.Simulate("lastTx");
        var slots = watches.Where(w => w.Id > 255).Take(8).Select(w => (int)w.Id).ToArray();
        byte[] payload = [0x84, 0x48, .. sid, 0x1a, 0xff, 0xff, 0xff, 0xff, 11, .. Args(hash, slots)];
        Check(payload.Length == 76, "Missing maximum-width engineering request fixture.");
        var request = WithCrc([0x52, 0x42, 1, 0, 0, (byte)payload.Length, .. payload]);
        var result = serial.Exchange(request);
        var read = new CborReader(Payload(result).ToArray());
        Check(result.Length <= 128 + 8 && read.ReadStartArray() == 4 && read.ReadByteString().SequenceEqual(sid) &&
            read.ReadUInt32() == uint.MaxValue && read.ReadInt32() == 0 && read.ReadStartArray() == 3 &&
            read.ReadInt32() == 1 && read.ReadUInt32() == 1 && read.ReadStartArray() == 8 &&
            serial.Exchange(request).SequenceEqual(result), "Maximum-width engineering read or retry failed.");
        foreach (var slot in slots)
        {
            Check(read.ReadStartArray() == 2 && read.ReadInt32() == 0, $"Missing sample from slot {slot}.");
            read.SkipValue();
            read.ReadEndArray();
        }
        read.ReadEndArray();
        read.ReadEndArray();
        read.ReadEndArray();
        Check(read.BytesRemaining == 0, "Trailing data in maximum-width engineering reply.");

        byte[] SetZero(int slot) => [0x86, 0x58, 32, .. hash, 0x19, (byte)(slot >> 8), (byte)slot, 1, 0, 0, 0];

        static byte[] Args(byte[] id, params int[] slots)
        {
            var args = new CborWriter();
            args.WriteStartArray(2);
            args.WriteByteString(id);
            args.WriteStartArray(slots.Length);
            foreach (var slot in slots) args.WriteInt32(slot);
            args.WriteEndArray();
            args.WriteEndArray();
            return args.Encode();
        }

        void Call(byte service, byte[] args, byte result, byte[]? expected = null)
        {
            ++tx;
            var frame = WithCrc([0x52, 0x42, 1, 0, 0, (byte)(12 + args.Length), 0x84, 0x48, .. sid, tx, service, .. args]);
            var reply = Payload(serial.Exchange(frame));
            Check(reply.SequenceEqual<byte>([0x84, 0x48, .. sid, tx, result, .. expected ?? [0xf6]]),
                $"Unexpected engineering reply on transaction {tx}: {Convert.ToHexString(reply)}.");
        }
    }
}
