using LadderEditor.Core;

namespace LadderEditor.RegressionTests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is not ([] or ["--firmware"]))
        {
            Console.Error.WriteLine("Usage: dotnet run --project tests/LadderEditor.RegressionTests [-- --firmware]");
            return 2;
        }

        (string Name, Action Test)[] cases =
        [
            ("The manual covers every instruction and its operands", ManualCases.CatalogCoverage),
            ("The first-run notice requires explicit acknowledgment per user", FirstRunNoticeCases.Acknowledgment),
            ("Editor themes default to Auto and persist per user", ThemeCases.Preferences),
            ("Ladder zoom fits the widest rung and respects manual limits", LadderZoomCases.ScaleAndStep),
            ("Ladder zoom keeps the user's choice across sessions", LadderZoomCases.Preferences),
            ("Target switching preserves per-target mappings and address", ProjectCases.SwitchTargets),
            ("Board maps preserve Nano and DevKitC header wiring and orientation", BoardPinoutCases.BuiltInMaps),
            ("AVR layouts expose the right contacts and enforce digital pin ownership", BoardPinoutCases.AvrLayouts),
            ("ESP32 layouts expose only their physical GPIOs with the correct capabilities", BoardPinoutCases.Esp32Layouts),
            ("ESP32 layouts enforce shift pin roles and identify Wi-Fi and USB builds", BoardPinoutCases.Esp32NativeBuilds),
            ("C3 and S3 layouts protect reserved pins and build with their own GPIO numbers", BoardPinoutCases.C3AndS3Layouts),
            ("Lite storage reports oversized archives and leaves the choice to the user", NativeArchiveCases.LiteFlash),
            ("Mega archives address flash beyond 64 KiB", NativeArchiveCases.MegaFlash),
            ("Board headers support rows, rotated matrices and shared signals", BoardPinoutCases.HeaderGeometry),
            ("Virtual Machine is simulator-only and legacy settings survive a Native Code switch", ProjectCases.BuildSystemAvailability),
            ("Manual IPv4 accepts optional gateway and DNS settings", OptionalManualNetworkSettings),
            ("Pure serialization and undo snapshots", ProjectCases.SaveAndUndo),
            ("Legacy values and deliberately empty targets", ProjectCases.ImportLegacy),
            ("Controller upload preserves editor target settings", ProjectCases.ImportController),
            ("Traffic Light Sequencer cycles through three exclusive lights", ExampleCases.TrafficLight),
            ("Car Wash Sequencer steps, pauses and returns to Ready", ExampleCases.CarWash),
            ("Lead Lag Pumps stages, replaces a failed pump and rotates the lead", ExampleCases.LeadLagPumps),
            ("Room Controls compares temperatures, limits fan speed and holds cooling between thresholds", ExampleCases.RoomControls),
            ("Batch Counter counts switch edges and resets from its button", ExampleCases.BatchCounter),
            ("A bare path bypasses the Batch Counter switch without creating count edges", ExampleCases.BatchCounterBypass),
            ("Parallel wires preserve series conditions, sibling execution and rung diagnostics", EditingCases.BypassWires),
            ("Supply Fan commands the fan and alarms on missing feedback", ExampleCases.SupplyFan),
            ("Virtual Machine blocks online definition changes and retains live values and stopped downloads", EditingCases.OnlineChangesDisabled),
            ("Online Verify and Apply preserve live and queued values", EditingCases.OnlineRungEdit),
            ("Operand picker offers compatible references and types", EditingCases.OperandPicker),
            ("Project diagnostics retain order and cross-routine ownership checks", EditingCases.ProjectDiagnostics),
            ("Diagnostic levels separate per-target pin warnings from blocking ladder errors", EditingCases.DiagnosticLevels),
            ("Analog mappings accept integer I/O tags", EditingCases.IntegerAnalog),
            ("SRI accepts online definition edits and guards active signal ownership", EditingCases.ShiftInputInstruction),
            ("SRO accepts online definition edits and preserves I/O bindings", EditingCases.ShiftOutputInstruction),
            ("Build and Download prepare the same artifact", FirmwareCases.PrepareArtifacts),
            ("ESP32 build rejects a project without rungs", FirmwareCases.RejectEmptyProgram),
            ("SRI instructions reserve their physical signal pins and require compatible VM firmware", FirmwareCases.SriInputs),
            ("System clocks are read-only and use compatible ESP32 images", FirmwareCases.SystemReferences),
            ("Arithmetic versions preserve legacy results and round exact decimal values", NumericCases.ArithmeticVersions),
            ("UDINT preserves unsigned range, mixed arithmetic, and checked stores", NativeUdintCases.Simulate),
            ("CLR clears writable numeric operands only when powered", NumericCases.Clear),
            ("OSF pulses on release and preserves independent storage and output bits", InstructionCases.FallingEdge),
            ("OSF guards aliases and initializes new bindings on Apply", InstructionCases.FallingEdgeBindings),
            ("MOD, ABS and instance-free SCP preserve precision and live operands", InstructionCases.Arithmetic),
            ("MIN, MAX and CLAMP select values and respect numeric limits", NumericSelectionCases.MinimumMaximumClamp),
            ("HYS holds its output between thresholds and reverses direction", NumericSelectionCases.Hysteresis),
            ("Range definitions validate bounds, operands and online edits", RangeDefinitionCases.Run),
            ("Math faults respect rung power and leave the destination unchanged", InstructionCases.Faults),
            ("Bit counts and logical shifts preserve integer widths and obey rung power", BitInstructionCases.IntegerWidths),
            ("Bitwise logic preserves raw integer patterns and obeys rung power", BitInstructionCases.IntegerLogic),
            ("Bit instructions accept only integer references and signed DINT literals", BitInstructionCases.IntegerOperands),
            ("Counters count edges, report overflow, and reset without recounting", TimerCounterCases.CountAndReset),
            ("Live timer bit writes preserve nonnegative times and scan boundaries", TimerCounterCases.TimerBitWrites),
            ("Timer starting values must be nonnegative", TimerCounterCases.TimerStartingValues),
            ("Retentive timers preserve state and LIM handles both bound orders", TimerCounterCases.RetainAndCompare),
            ("PID updates on sample edges, handles tuning and mode changes, and diagnoses invalid loops", PidCases.SampledControl),
            ("PID accepts a repeating timer on either side of it in scan order", PidCases.TimerOrdering),
            ("SEQ follows command edges, reset, enable and one-hot boundaries", SeqCases.StepAndReset),
            ("SEQ validates instance ownership, configuration and member access", SeqCases.Definition),
            ("SEQ protects status and retains its position across verified edits", SeqCases.OnlineSettings),
            ("LLC validates arrays, ownership, demand, settings and protected status", LeadLagCases.Definition),
            ("LLC stages units, rotates, verifies feedback and applies online settings", LeadLagScanCases.Run),
            ("SW uses maintained BOOL writes and ordinary contact code across runtimes", SwitchCases.MaintainedSwitch),
            ("Native Nano builds preserve typed watches and identify the exact generated project", NativeCases.CompileNano),
            ("Native ESP32 builds preserve profile identity, target mappings, and shared arithmetic", NativeCases.CompileEsp32),
            ("RBP archives recover build identity and omit local editor settings", NativeArchiveCases.RoundTrip)
        ];
        if (args is ["--firmware"])
            cases = [.. cases, ("Host firmware decodes and scans .NET-generated images", FirmwareCases.RunHostDecoder),
                ("Host native sketches handle variable indexes, faults, and Run/Stop", NativeDynamicCases.Run),
                ("Host native sketches verify SEQ, OSF, MOD, ABS and SCP on Nano and ESP32", NativeInstructionCases.Run),
                ("Host native sketches verify LLC staging and failover", NativeLeadLagCases.Run),
                ("Host native sketches match UDINT calculations and faults on Nano and ESP32", NativeUdintCases.Run),
                ("Host native sketches verify MIN, MAX, CLAMP, and HYS against the simulator", NativeSelectionCases.Run)];

        var failures = 0;
        foreach (var (name, test) in cases)
        {
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}\n{error}");
            }
        }
        Console.WriteLine($"{cases.Length - failures}/{cases.Length} checks passed.");
        return failures == 0 ? 0 : 1;
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void OptionalManualNetworkSettings()
    {
        const string password = "test-password";
        var manual = new ControllerNetworkSettings
        {
            WifiSsid = "Test network", AddressMode = ControllerAddressMode.Manual,
            IpAddress = "192.168.1.42", SubnetMask = "255.255.255.0"
        };

        Check(manual.ValidationError(password) is null, "Manual IPv4 without gateway and DNS should be valid.");
        Check((manual with { Gateway = "192.168.1.1" }).ValidationError(password) is null,
            "Manual IPv4 with only a gateway should be valid.");
        Check((manual with { Dns = "192.168.1.53" }).ValidationError(password) is null,
            "Manual IPv4 with only DNS should be valid.");
        Check((manual with { Gateway = "", Dns = " " }).ValidationError(password) is null,
            "Empty optional values in saved settings should be treated as absent.");
        Check((manual with { IpAddress = null }).ValidationError(password) is not null, "Manual IPv4 must have an address.");
        Check((manual with { SubnetMask = null }).ValidationError(password) is not null, "Manual IPv4 must have a subnet mask.");
        Check((manual with { IpAddress = "192.168.1.255" }).ValidationError(password) is not null,
            "An omitted gateway must not bypass controller address validation.");
        Check((manual with { Gateway = "192.168.2.1" }).ValidationError(password) is not null,
            "A supplied gateway must match the controller's subnet.");
        Check((manual with { Gateway = "192.168.1.0" }).ValidationError(password) is not null,
            "A supplied gateway must have a host address.");
        Check((manual with { Dns = "invalid" }).ValidationError(password) is not null,
            "A supplied DNS server must have a valid IPv4 address.");
    }

    internal static void Reject(Action action, string messagePart)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(messagePart, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException($"Expected an InvalidDataException containing '{messagePart}'.");
    }
}
