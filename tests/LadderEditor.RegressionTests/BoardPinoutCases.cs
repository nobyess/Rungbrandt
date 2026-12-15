using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class BoardPinoutCases
{
    internal static void AvrLayouts()
    {
        var project = LadderProject.Create();
        var input = Fixtures.AddTag(project, "Request", Catalog.Bool, io: IoDirection.Input);
        var output = Fixtures.AddTag(project, "Fan", Catalog.Bool, io: IoDirection.Output);
        var routine = project.Routines[0];
        routine.Rungs[0].Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Input.Request"),
            Fixtures.WithOperands(project, routine, "OTE", "Output.Fan")
        ]);
        var ids = new HashSet<string>();
        foreach (var (board, count, contacts) in new[]
        {
            (BuildCenter.ArduinoUno, 20, 44), (BuildCenter.ArduinoProMini, 22, 34),
            (BuildCenter.ArduinoMega2560, 70, 98), (BuildCenter.Mega2560Pro, 70, 86),
            (BuildCenter.Mega2560ProEmbed, 70, 86)
        })
        {
            var profile = BoardProfiles.Find(board)!;
            var pads = profile.Pinout!.Headers.SelectMany(header => header.Pins).ToArray();
            Check(pads.Length == contacts && pads.Select(p => p.Number).OfType<int>().ToHashSet().SetEquals(Enumerable.Range(0, count)),
                $"{profile.Name} physical contacts do not cover the expected signals.");
            Check(profile.Pins.Count == count && profile.Pins.All(pin => pin.Functions.Count ==
                (pin.Number < 2 || count == 22 && pin.Number >= 20 ? 0 : 2)), "Serial and analog-only pins must stay reserved.");
            if (contacts == 86)
                Check(profile.Pinout.Headers.Single(header => header.Columns == 5).Pins.Select(pin => pin.Number)
                    .SequenceEqual(new int?[] { 53, 51, 49, 45, 44, 52, 50, 48, 47, 46 }), "Mega Pro corner order changed.");

            var target = BuildCenter.AddTarget(project, profile.Name, BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            var highest = count == 70 ? 69 : 19;
            var high = profile.Pins.Single(pin => pin.Number == highest);
            Check(high.Label == (count == 70 ? "A15" : "A5") &&
                IoConfiguration.MappingError(project, high, IoPinFunction.DigitalInput, output, new()) != null &&
                IoConfiguration.MappingError(project, high, IoPinFunction.DigitalOutput, input, new()) != null &&
                IoConfiguration.MappingError(project, high, IoPinFunction.DigitalInput, input, new() { Pull = IoPull.Down }) != null,
                "AVR capabilities and I/O namespaces must be checked.");
            Fixtures.Assign(project, input, highest, IoPinFunction.DigitalInput);
            Fixtures.Assign(project, output, count == 70 ? 53 : 13, IoPinFunction.DigitalOutput);
            var result = BuildCenter.PrepareNativeBuild(project, target);
            Check(!BuildCenter.SupportsNativeWifi(target) && result.MappedPins == 2 &&
                result.SketchSource.Contains($"digitalRead({highest})") && !result.SketchSource.Contains("gpio_set_level("),
                $"{profile.Name} should use the AVR GPIO code path.");
            Check(ids.Add(result.BuildId), "Different layouts must have distinct firmware identities.");
        }
    }

    internal static void Esp32Layouts()
    {
        // Component-side contacts in order down each header, including supplies and unconnected pads.
        Verify(BuildCenter.Esp32Doit, false,
            [null, 36, 39, 34, 35, 32, 33, 25, 26, 27, 14, 12, 13, null, null],
            [23, 22, 1, 3, 21, 19, 18, 5, 17, 16, 4, 2, 15, null, null]);
        Verify(BuildCenter.Esp32D1Mini, false,
            [null, null, 39, 35, 33, 34, 14, null, 9, 11],
            [null, 36, 26, 18, 19, 23, 5, null, 13, 10],
            [1, 3, 22, 21, 17, 16, null, null, 15, 7],
            [null, 27, 25, 32, 12, 4, 0, 2, 8, 6]);
        Verify(BuildCenter.Esp32D1R32, true,
            [0, null, null, null, null, null, null, null], [2, 4, 35, 34, 36, 39],
            [22, 21, null, null, 18, 19, 23, 5, 13, 12], [14, 27, 16, 17, 25, 26, 1, 3],
            [15, 33, 32], [9, 10, 11, 6, 7, 8]);
        Verify(BuildCenter.Esp32LolinLite, false,
            [36, 39, null, 34, 35, 32, 33, 25, 26, 27, 14, 12, null],
            [null, 22, 19, 23, 18, 5, 17, 16, 4, 0, 2, 15, 13]);

        static void Verify(ControllerTarget board, bool usbAtTop, params int?[][] expected)
        {
            var profile = BoardProfiles.Find(board)!;
            var map = profile.Pinout!;
            var usb = map.Labels.Single(label => label.Text == "USB").Position;
            var pads = new HashSet<BoardPoint>();
            Check(map.Headers.Count == expected.Length, $"{profile.Name} has the wrong number of headers.");
            for (var i = 0; i < expected.Length; i++)
            {
                var header = map.Headers[i];
                Check(header.Pins.Select(p => p.Number).SequenceEqual(expected[i]),
                    $"{profile.Name} GPIO order changed on header {i + 1}.");
                for (var j = 0; j < header.Pins.Count; j++)
                {
                    var pad = header.PositionAt(j);
                    Check(pads.Add(pad) && (usbAtTop ? usb.Y < pad.Y : usb.Y > pad.Y),
                        $"{profile.Name} has an overlapping pad or reversed USB orientation.");
                }
            }
            var exposed = expected.SelectMany(row => row).OfType<int>().ToHashSet();
            Check(exposed.SetEquals(profile.Pins.Select(p => p.Number)) && exposed.Count == profile.Pins.Count,
                $"{profile.Name} must only allow GPIOs on its physical headers.");
            foreach (var pin in profile.Pins)
            {
                var valid = pin.Number switch
                {
                    1 or 3 or (>= 5 and <= 11) or 16 or 17 => pin.Functions.Count == 0,
                    0 or 2 or 12 => pin.Functions is [IoPinFunction.DigitalOutput],
                    15 => pin.Functions is [IoPinFunction.DigitalInput] && !pin.SupportsPull,
                    34 or 35 or 36 or 39 => pin.Functions.Contains(IoPinFunction.DigitalInput) &&
                        !pin.Functions.Contains(IoPinFunction.DigitalOutput) && !pin.SupportsPull,
                    _ => pin.Functions.Contains(IoPinFunction.DigitalInput) && pin.Functions.Contains(IoPinFunction.DigitalOutput)
                };
                Check(valid, $"{profile.Name} has invalid capabilities for GPIO{pin.Number}.");
            }
        }
    }

    internal static void Esp32NativeBuilds()
    {
        var (project, input, output, _) = Fixtures.Digital();
        var ids = new HashSet<string> { NativeLadderCompiler.Compile(project).BuildId };
        var devkit = BoardProfiles.Find(Esp32ProgramImage.Target)!;
        foreach (var board in new[] { BuildCenter.Esp32Doit, BuildCenter.Esp32D1Mini, BuildCenter.Esp32D1R32, BuildCenter.Esp32LolinLite })
        {
            var profile = BoardProfiles.Find(board)!;
            var target = BuildCenter.AddTarget(project, profile.Name, BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            foreach (var missing in devkit.Pins.ExceptBy(profile.Pins.Select(pin => pin.Number), pin => pin.Number))
                Check(IoConfiguration.MappingError(project, missing, IoPinFunction.DigitalOutput, output, new()) != null,
                    $"{profile.Name} accepted the absent GPIO{missing.Number}.");
            Fixtures.Assign(project, input, 36, IoPinFunction.DigitalInput);
            Fixtures.Assign(project, output, 2, IoPinFunction.DigitalOutput);
            Reject(() => BuildCenter.PrepareNativeBuild(project, target), "SRI");
            Fixtures.Assign(project, output, 12, IoPinFunction.DigitalOutput);
            Reject(() => BuildCenter.PrepareNativeBuild(project, target), "SRO");
            Fixtures.Assign(project, output, 18, IoPinFunction.DigitalOutput);
            BuildCenter.ConfigureRbp(target, wifi: true, reader: false);
            var wifi = BuildCenter.PrepareNativeBuild(project, target);
            Check(wifi.RbpSecureTcp && wifi.RbpSerial && !wifi.RbpStandardTcp && wifi.MappedPins == 2 &&
                wifi.SketchSource.Contains("digitalRead(36)") && wifi.SketchSource.Contains("pinMode(18, OUTPUT)") &&
                wifi.SketchSource.Contains("plcNetworkSetup"), $"{profile.Name} must generate ESP32 GPIO and Wi-Fi support.");
            BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
            var usb = BuildCenter.PrepareNativeBuild(project, target);
            Check(usb.RbpSerial && !usb.RbpSecureTcp && !usb.RbpStandardTcp && usb.SketchSource.Contains("plcMonitorPoll") &&
                !usb.SketchSource.Contains("plcNetworkSetup") && usb.ProgramSignature == wifi.ProgramSignature,
                $"{profile.Name} must support USB-only monitoring without changing the ladder.");
            Check(ids.Add(wifi.BuildId) && ids.Add(usb.BuildId), $"{profile.Name} reused a firmware identity.");
        }
    }

    internal static void C3AndS3Layouts()
    {
        var (project, input, output, _) = Fixtures.Digital();
        var ids = new HashSet<string>();
        CheckBoard(BuildCenter.Esp32C3DevKitM, 15, [0, 1, 3, 4, 5, 6, 7, 10], 3, 0);
        CheckBoard(BuildCenter.Esp32C3SuperMini, 8, [0, 1, 3, 4, 5, 6, 7, 10], 1, 0);
        CheckBoard(BuildCenter.XiaoEsp32C3, 7, [3, 4, 5, 6, 7, 10], 3, 10);
        CheckBoard(BuildCenter.Esp32S3DevKitC, 22,
            [1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 21, 39, 40, 41, 42, 47], 42, 47);
        CheckBoard(BuildCenter.XiaoEsp32S3, 7, [1, 2, 4, 5, 6, 7, 8, 9], 1, 2);
        CheckBoard(BuildCenter.Esp32S3SuperMini, 9, [1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], 7, 13);
        CheckBoard(BuildCenter.Esp32S3Zero, 9, [1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13], 2, 12);
        var mini = BoardProfiles.Find(BuildCenter.Esp32S3SuperMini)!.Pinout!.Headers;
        var zero = BoardProfiles.Find(BuildCenter.Esp32S3Zero)!.Pinout!.Headers;
        Check(mini[0].Pins[0].Number == 43 && mini[0].Pins[^1].Number == 7 && mini[1].Pins[0].Label == "5V" &&
            zero[0].Pins[0].Label == "5V" && zero[1].Pins[0].Number == 43 && zero[1].Pins[^1].Number == 7,
            "The S3 SuperMini and Zero have distinct power, UART and GPIO7 positions.");

        void CheckBoard(ControllerTarget board, int perSide, int[] usable, int read, int write)
        {
            var profile = BoardProfiles.Find(board)!;
            var headers = profile.Pinout!.Headers;
            var contacts = headers.SelectMany(h => h.Pins).Where(pin => pin.Number.HasValue).ToArray();
            Check(headers.Count == 2 && headers.All(h => h.Pins.Count == perSide) &&
                contacts.Select(c => c.Number!.Value).Order().SequenceEqual(profile.Pins.Select(p => p.Number)),
                $"{profile.Name} must map each exposed GPIO exactly once.");
            if (board == BuildCenter.XiaoEsp32C3 || board == BuildCenter.XiaoEsp32S3)
            {
                int[] aliases = board == BuildCenter.XiaoEsp32C3 ? [2, 3, 4, 5, 6, 7, 21, 20, 8, 9, 10] :
                    [1, 2, 3, 4, 5, 6, 43, 44, 7, 8, 9];
                for (var i = 0; i < aliases.Length; i++)
                    Check(contacts.Single(c => c.Label == $"D{i}").Number == aliases[i], $"{profile.Name} D{i} moved.");
            }
            var target = BuildCenter.AddTarget(project, profile.Name, BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            foreach (var pin in profile.Pins)
            {
                var available = usable.Contains(pin.Number);
                Check((IoConfiguration.MappingError(project, pin, IoPinFunction.DigitalInput, input, new()) is null) == available &&
                    (IoConfiguration.MappingError(project, pin, IoPinFunction.DigitalOutput, output, new()) is null) == available &&
                    (available || !string.IsNullOrWhiteSpace(pin.Note)), $"{profile.Name} GPIO{pin.Number} access changed.");
            }
            Fixtures.Assign(project, input, read, IoPinFunction.DigitalInput);
            Fixtures.Assign(project, output, write, IoPinFunction.DigitalOutput);
            var usb = BuildCenter.PrepareNativeBuild(project, target);
            BuildCenter.ConfigureRbp(target, wifi: true, reader: false);
            var wifi = BuildCenter.PrepareNativeBuild(project, target);
            Check(wifi.RbpSecureTcp && wifi.RbpSerial && !wifi.RbpStandardTcp && usb.RbpSerial && !usb.RbpSecureTcp &&
                wifi.SketchSource.Contains("plcNetworkSetup") && !usb.SketchSource.Contains("plcNetworkSetup") &&
                usb.SketchSource.Contains($"digitalRead({read})") && usb.SketchSource.Contains($"pinMode({write}, OUTPUT)") &&
                ids.Add(wifi.BuildId) && ids.Add(usb.BuildId), $"{profile.Name} native I/O or firmware identity is incorrect.");
        }

        var shift = LadderProject.Create();
        shift.Target = BuildCenter.Esp32C3SuperMini;
        var routine = shift.Routines.Single();
        Fixtures.AddTag(shift, "Word", Catalog.Dint);
        Fixtures.Assign(shift, Fixtures.AddTag(shift, "Data", Catalog.Bool, io: IoDirection.Input), 4, IoPinFunction.DigitalInput);
        Fixtures.Assign(shift, Fixtures.AddTag(shift, "Clock", Catalog.Bool, io: IoDirection.Output), 5, IoPinFunction.DigitalOutput);
        Fixtures.Assign(shift, Fixtures.AddTag(shift, "Load", Catalog.Bool, io: IoDirection.Output), 0, IoPinFunction.DigitalOutput);
        routine.Rungs[0].Body.Elements.Add(Fixtures.WithOperands(shift, routine, ShiftRegisterInput.Name,
            "Word", "8", "Input.Data", "Output.Clock", "Output.Load"));
        Check(NativeLadderCompiler.Compile(shift).SketchSource.Contains("pinMode(0, OUTPUT);"),
            "An SRI load on C3 GPIO0 must use a normal output. Only classic ESP32 needs open drain on that pin.");
    }

    internal static void BuiltInMaps()
    {
        CheckMap(BuildCenter.ArduinoNano, true,
            [13, null, null, 14, 15, 16, 17, 18, 19, 20, 21, null, null, null, null],
            [12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, null, null, 0, 1]);
        var icsp = BoardProfiles.Find(BuildCenter.ArduinoNano)!.Pinout!.Headers[2];
        Check(icsp.Columns == 3 && icsp.Pins.SequenceEqual(
            [new("5V"), new("MOSI", 11), new("GND"), new("MISO", 12), new("SCK", 13), new("RST")]),
            "Nano ICSP contacts must share D11, D12 and D13 with the side headers.");
        At(icsp, 0, 6.35, 39.2684);
        At(icsp, 5, 11.43, 41.8084);
        CheckMap(Esp32ProgramImage.Target, false,
            [null, null, 36, 39, 34, 35, 32, 33, 25, 26, 27, 14, 12, null, 13, 9, 10, 11, null],
            [null, 23, 22, 1, 3, 21, null, 19, 18, 5, 17, 16, 4, 0, 2, 15, 8, 7, 6]);

        static void CheckMap(ControllerTarget target, bool usbAtTop, int?[] left, int?[] right)
        {
            var profile = BoardProfiles.Find(target)!;
            var map = profile.Pinout ?? throw new InvalidOperationException($"Missing {profile.Name} pin map.");
            var first = map.Headers[0];
            var second = map.Headers[1];
            Check(first.PositionAt(0).X < second.PositionAt(0).X, $"{profile.Name} headers are reversed.");
            var usb = map.Labels.Single(label => label.Text == "USB").Position;
            Check(usbAtTop ? usb.Y < first.PositionAt(0).Y : usb.Y > first.PositionAt(left.Length - 1).Y,
                $"{profile.Name} USB orientation changed.");
            foreach (var (header, expected) in new[] { (first, left), (second, right) })
            {
                Check(header.Pins.Select(pin => pin.Number).SequenceEqual(expected), $"{profile.Name} pin order changed.");
                for (var i = 0; i < expected.Length; i++)
                    At(header, i, header.Origin.X, header.Origin.Y + i * 2.54);
            }
            var numbers = map.Headers.SelectMany(header => header.Pins).Select(pin => pin.Number).OfType<int>();
            Check(numbers.ToHashSet().SetEquals(profile.Pins.Select(pin => pin.Number)),
                $"{profile.Name} physical and electrical pins disagree.");
        }
    }

    internal static void HeaderGeometry()
    {
        var top = new BoardHeader(new(2, 1), 3, [new("D12", 12), new("5V"), new("D13", 13)], PinLabelPosition.Below);
        var inner = new BoardHeader(new(14, 8), 2, [new("MISO", 12), new("5V"), new("SCK", 13), new("GND")],
            PitchX: 2, PitchY: 3, Rotation: 90);
        var map = new BoardPinout([new(0, 0), new(20, 0), new(20, 15), new(0, 15), new(0, 6), new(2, 4), new(0, 2)],
            [top, inner], [new("USB", new(3, 4))]);
        At(map.Headers[0], 2, 7.08, 1);
        At(map.Headers[1], 1, 14, 10);
        At(map.Headers[1], 2, 11, 8);
        At(map.Headers[1], 3, 11, 10);
        Check(map.Headers.SelectMany(header => header.Pins).Count(pin => pin.Number == 12) == 2,
            "Separate header locations should be able to reference the same signal.");
    }

    private static void At(BoardHeader header, int index, double x, double y)
    {
        var point = header.PositionAt(index);
        Check(Math.Abs(point.X - x) < 1e-6 && Math.Abs(point.Y - y) < 1e-6,
            $"Expected {header.Pins[index].Label} at ({x}, {y}), got {point}.");
    }
}
