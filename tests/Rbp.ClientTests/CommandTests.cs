using Rbp.Client;

internal static partial class EngineeringTests
{
    private static async Task RejectCommands(Connection c, CancellationToken token)
    {
        Check(!c.SupportsEngineeringWrites && !c.SupportsModeControl && !c.SupportsButtonLeases,
            "A read-only connection reported command capabilities.");
        await Reject<InvalidDataException>(() => c.WriteEngineeringAsync(1, Scalar.BOOL, 1, 0, 0, token));
        await Reject<InvalidDataException>(() => c.SetModeAsync(true, token));
        await Reject<InvalidDataException>(() => c.SetButtonLeaseAsync(1, true, 1, token));
    }

    private static async Task CheckCommands(Func<byte[], ushort, byte[]> hello,
        Func<byte[], byte[], byte, byte[]> reply, Func<byte[], byte[]> stamp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        ScriptedSerial Usb(Action<ScriptedSerial, byte[]> respond, ushort services = 0x3fdf) => new((wire, request) =>
        {
            Check(stamp(request.ToArray()).SequenceEqual(request), "Bad USB command checksum.");
            switch (request[17])
            {
                case 1: wire.Receive(hello(request, services)); break;
                case 10: wire.Receive(reply(request, [0x81, 0x58, 32, .. Build], 0)); break;
                case 12 or 13 or 14: respond(wire, request); break;
                default: throw new Exception($"Unexpected USB service {request[17]}.");
            }
        });

        // Independently check the wire encoding including unsigned bit patterns, CBOR
        // booleans, the exact build and the full width of slot IDs, leases and scans.
        Queue<(byte Service, byte Array, byte[] Tail)> expected = new();
        expected.Enqueue((12, 0x86, [8, 0, 0, 1, 0]));
        expected.Enqueue((12, 0x86, [8, 0, 1, 0, 0]));
        expected.Enqueue((12, 0x86, [0x18, 255, 1, 0, 0x1a, 255, 255, 255, 214, 0]));
        expected.Enqueue((12, 0x86, [0x18, 255, 1, 2, 1, 0x18, 31]));
        expected.Enqueue((12, 0x86, [0x18, 255, 1, 3, 0, 0]));
        expected.Enqueue((12, 0x86, [9, 8, 0, 0x1a, 255, 255, 255, 255, 0]));
        expected.Enqueue((12, 0x86, [9, 8, 3, 0, 0x18, 31]));
        expected.Enqueue((12, 0x86, [0x19, 255, 255, 2, 0, 0x1a, 0xbf, 0xc0, 0, 0, 0]));
        expected.Enqueue((13, 0x82, [0]));
        expected.Enqueue((13, 0x82, [1]));
        expected.Enqueue((14, 0x84, [0x19, 255, 255, 0xf5, 0x1a, 255, 255, 255, 255]));
        expected.Enqueue((14, 0x84, [0x19, 255, 255, 0xf4, 0x1a, 255, 255, 255, 255]));
        using (var serial = Usb((wire, request) =>
        {
            var (service, array, tail) = expected.Dequeue();
            byte[] args = [service, array, 0x58, 32, .. Build, .. tail];
            Check(request.AsSpan(17, request.Length - 19).SequenceEqual(args), $"Incorrect bytes for service {service}.");
            byte mode = service == 13 ? tail[0] : (byte)1;
            wire.Receive(reply(request, [0x82, mode, 0x1a, 255, 255, 255, 255], 0));
        }))
        using (var c = new Connection())
        {
            await c.OpenAsync(serial, token);
            Check(c.SupportsEngineeringWrites && c.SupportsModeControl && c.SupportsButtonLeases,
                "Missing USB command capabilities.");
            await Reject<InvalidOperationException>(() => c.WriteEngineeringAsync(8, Scalar.BOOL, 0, 1, 0, token));
            await Reject<InvalidOperationException>(() => c.SetModeAsync(true, token));
            await Reject<InvalidOperationException>(() => c.SetButtonLeaseAsync(8, true, 1, token));
            await c.VerifyBuildAsync(BuildId, token);
            var before = c.Metrics;
            foreach (var (type, op, raw, bit) in new (Scalar, int, uint, int)[]
            {
                (Scalar.INT, 0, 1, 0), (Scalar.BOOL, -1, 0, 0), (Scalar.DINT, 4, 0, 0),
                (Scalar.DINT, 1, 0, 0), (Scalar.BOOL, 2, 1, 1), (Scalar.REAL, 3, 0, 1),
                (Scalar.BOOL, 0, 2, 0), (Scalar.BOOL, 1, 1, 0), (Scalar.DINT, 2, 2, 0),
                (Scalar.DINT, 3, 1, 0), (Scalar.DINT, 0, 1, 1), (Scalar.BOOL, 1, 0, 1),
                (Scalar.UDINT, 1, 0, 0), (Scalar.UDINT, 3, 0, 32), (Scalar.UDINT, 2, 2, 0),
                (Scalar.DINT, 2, 1, 32), (Scalar.DINT, 3, 0, -1), (Scalar.REAL, 0, 0x7f800000, 0)
            })
                await Reject<ArgumentException>(() => c.WriteEngineeringAsync(8, type, op, raw, bit, token));
            await Reject<ArgumentException>(() => c.SetButtonLeaseAsync(8, false, 0, token));
            await Reject<OperationCanceledException>(() => c.SetModeAsync(false, new(canceled: true)));
            Check(c.Metrics == before, "Invalid command emitted bytes.");
            Check(await c.WriteEngineeringAsync(8, Scalar.BOOL, 0, 1, 0, token) == new CommandResult("Run", uint.MaxValue),
                "Invalid write result.");
            await c.WriteEngineeringAsync(8, Scalar.BOOL, 1, 0, 0, token);
            await c.WriteEngineeringAsync(255, Scalar.DINT, 0, unchecked((uint)-42), 0, token);
            await c.WriteEngineeringAsync(255, Scalar.DINT, 2, 1, 31, token);
            await c.WriteEngineeringAsync(255, Scalar.DINT, 3, 0, 0, token);
            await c.WriteEngineeringAsync(9, Scalar.UDINT, 0, uint.MaxValue, 0, token);
            await c.WriteEngineeringAsync(9, Scalar.UDINT, 3, 0, 31, token);
            await c.WriteEngineeringAsync(65535, Scalar.REAL, 0, BitConverter.SingleToUInt32Bits(-1.5f), 0, token);
            Check(await c.SetModeAsync(false, token) is { Mode: "Stop" }, "Expected Stop.");
            Check(await c.SetModeAsync(true, token) is { Mode: "Run" }, "Expected Run.");
            await c.SetButtonLeaseAsync(65535, true, uint.MaxValue, token);
            await c.SetButtonLeaseAsync(65535, false, uint.MaxValue, token);
            await Reject<InvalidDataException>(() => c.VerifyBuildAsync(BuildId[..^2] + "00", token));
            await Reject<InvalidOperationException>(() => c.SetModeAsync(false, token));
            Check(expected.Count == 0 && c.Metrics.Requests == 15, "Incorrect command count.");
            serial.CheckBytes(c.Metrics);
        }

        foreach (ushort services in new ushort[] { 0x7df, 0x3bdf, 0x1fdf })
        {
            using var c = new Connection();
            await c.OpenAsync(Usb((_, _) => throw new Exception("Unsupported command sent."), services), token);
            await c.VerifyBuildAsync(BuildId, token);
            if (services == 0x1fdf)
            {
                Check(c.SupportsEngineeringWrites && c.SupportsModeControl && !c.SupportsButtonLeases,
                    "Button-less program reported incorrect capabilities.");
                await Reject<InvalidDataException>(() => c.SetButtonLeaseAsync(1, true, 1, token));
            }
            else await RejectCommands(c, token);
            Check(c.Metrics.Requests == 2, "Probed unavailable command.");
        }

        // A verified rejection consumes one transaction but leaves the connection usable.
        byte code = 0;
        using (var c = new Connection())
        {
            await c.OpenAsync(Usb((wire, request) =>
                wire.Receive(reply(request, code == 11 ? [1] : [0xf6], code))), token);
            await c.VerifyBuildAsync(BuildId, token);
            foreach (byte rejection in new byte[] { 2, 7, 8, 9, 11, 13 })
            {
                code = rejection;
                try
                {
                    await c.SetModeAsync(true, token);
                    throw new Exception("Controller rejection reported success.");
                }
                catch (CommandRejectedException ex) when (ex.Code == code && ex.Message.Length > 0) { }
            }
            Check(c.Metrics is { Requests: 8, Errors: 6, Retries: 0 }, "Rejected command was repeated.");
        }

        foreach (var (result, body) in new (byte, byte[])[]
        {
            (0, [0x82, 3, 1]), (0, [0x82, 1, 2, 0]), (7, [0xf6, 0]), (7, [1]), (0, [0x81, 1])
        })
        {
            using var c = new Connection();
            await c.OpenAsync(Usb((wire, request) => wire.Receive(reply(request, body, result))), token);
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<InvalidDataException>(() => c.SetModeAsync(false, token));
            await Reject<InvalidOperationException>(() => c.StatusAsync(token));
        }

        foreach (var service in new[] { 12, 13, 14 })
        {
            using var c = new Connection();
            await c.OpenAsync(Usb((wire, request) =>
            {
                // A late confirmation for a different transaction cannot settle this one.
                var wrong = reply(request, [0x82, 1, 0], 0);
                wrong[16]--;
                wire.Receive(stamp(wrong));
                wire.Receive(null);
            }), token);
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<TimeoutException>(() => service switch
            {
                12 => c.WriteEngineeringAsync(8, Scalar.BOOL, 1, 0, 0, token),
                13 => c.SetModeAsync(true, token),
                _ => c.SetButtonLeaseAsync(8, true, 1, token)
            });
            await Reject<InvalidOperationException>(() => c.SetModeAsync(false, token));
            await Reject<InvalidOperationException>(() => c.StatusAsync(token));
            Check(c.Metrics is { Requests: 3, Timeouts: 1, Retries: 0, Unmatched: 1 }, "Unconfirmed command was repeated.");
        }
        using (var c = new Connection())
        using (var cancel = new CancellationTokenSource())
        {
            await c.OpenAsync(Usb((_, _) => cancel.Cancel()), token);
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<OperationCanceledException>(() => c.SetButtonLeaseAsync(8, true, 1, cancel.Token));
            await Reject<InvalidOperationException>(() => c.SetButtonLeaseAsync(8, false, 1, token));
            Check(c.Metrics is { Requests: 3, Retries: 0 }, "A canceled command left its session usable.");
        }
        foreach (byte codeLost in new byte[] { 3, 4, 5 })
        {
            using var c = new Connection();
            await c.OpenAsync(Usb((wire, request) => wire.Receive(reply(request, [0xf6], codeLost))), token);
            await c.VerifyBuildAsync(BuildId, token);
            await Reject<IOException>(() => c.WriteEngineeringAsync(8, Scalar.BOOL, 1, 0, 0, token));
            await Reject<InvalidOperationException>(() => c.StatusAsync(token));
        }
        Console.WriteLine("PASS USB command encoding, access, rejections and no replay on uncertain outcomes");
    }
}
