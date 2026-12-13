using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LadderEditor.Core;

public sealed record NativeWatchTag(ushort Id, Guid RoutineId, OperandBinding Binding, string Name, ScalarType Type);

public sealed record NativeLadderBuild(string SketchSource, string BuildId, string ProgramSignature,
    IReadOnlyList<NativeWatchTag> Watches, int Rungs, int Instructions, int MappedPins, IReadOnlyList<string> Warnings)
{
    public IReadOnlyDictionary<Guid, ushort> ButtonSlots { get; init; } = FrozenDictionary<Guid, ushort>.Empty;
    public int ProjectArchiveBytes { get; init; }
}

public static partial class NativeLadderCompiler
{
    // Keep the legacy identity for sketches generated with the original arithmetic.
    private const int LegacyGeneratorVersion = 3;
    private const int NearestEvenGeneratorVersion = 4;
    private const int DynamicArrayGeneratorVersion = 5;
    private const int RealGeneratorVersion = 6;
    private const int Esp32TagBytes = 320 * 1024;

    public static IReadOnlyList<string> SupportedInstructions { get; } = Array.AsReadOnly(new[]
    {
        "XIC", "XIO", "OTE", "OTL", "OTU", "ONS", "OSF", "TOG", MomentaryButton.Name, MaintainedSwitch.Name, "TON", "TOFF", "RTO",
        "CTU", "CTD", "RES", PidLoop.Name, Sequencer.Name, ShiftRegisterOutput.Name, ShiftRegisterInput.Name,
        "MOV", "CLR", BitInstructions.PopCount, BitInstructions.ShiftLeft, BitInstructions.ShiftRight,
        BitInstructions.And, BitInstructions.Or, BitInstructions.Xor, BitInstructions.Not,
        "ADD", "SUB", "MUL", "DIV", "MOD", "ABS", "SCP", "EQU", "NEQ", "GRT", "LES", "GEQ", "LEQ", "LIM"
    });

    public static bool SupportsTarget(ControllerTarget? target) =>
        BoardProfiles.Find(target) is { Avr: not null } or { Esp32: not null };

    public static bool SupportsWifi(ControllerTarget? target) => BoardProfiles.Find(target)?.Esp32 is not null;

    public static bool SupportsPinFunction(IoPinFunction function) =>
        function is IoPinFunction.DigitalInput or IoPinFunction.DigitalOutput;

    public static NativeLadderBuild Compile(LadderProject targetProject, bool enableWifi = true, bool storeProject = false,
        bool oldBootloader = false)
    {
        var project = ProjectFile.CopyForController(targetProject);
        if (!SupportsTarget(project.Target) || BoardProfiles.Find(project.Target) is not { } board)
            throw new InvalidDataException("Select a supported Arduino AVR or ESP32 board before generating native code.");
        if (ProjectRules.Diagnostics(project).FirstOrDefault(issue => issue.Level == DiagnosticLevel.Error) is { } issue)
            throw new InvalidDataException(issue.BuildMessage);
        if (project.Routines.All(routine => routine.Rungs.Count == 0))
            throw new InvalidDataException("Add at least one rung before building an Arduino sketch.");
        if (IoConfiguration.HardwareError(project) is { } hardwareError)
            throw new InvalidDataException(hardwareError);
        enableWifi &= SupportsWifi(project.Target);
        oldBootloader &= project.Target == BuildCenter.ArduinoNano;
        return new Builder(project, board, enableWifi, storeProject, oldBootloader).Build();
    }

    private sealed record Slot(string Variable, NativeWatchTag Watch, string Initial, bool Writable);
    private sealed record Pin(IoPinFunction Function, int Number, Slot Slot, IoPinSettings Settings)
    {
        public string Level(string value) => Settings.ActiveLow ? $"(({value}) ? LOW : HIGH)" : $"(({value}) ? HIGH : LOW)";
    }

    private readonly record struct BooleanLocation(string Variable, int? Bit)
    {
        public string Read => Bit is int bit ? $"((static_cast<uint32_t>({Variable}) >> {bit}) & UINT32_C(1)) != 0" : Variable;
        public string Write(string value) => Bit is int bit ? $"plcWriteBit({Variable}, {bit}, {value});" : $"{Variable} = {value};";
    }

    private sealed partial class Builder(LadderProject project, BoardProfile board, bool enableWifi, bool storeProject, bool oldBootloader)
    {
        private bool IsAvr => board.Avr is not null;
        private readonly List<Slot> _slots = [];
        private readonly Dictionary<Guid, List<Slot>> _tagSlots = [];
        private readonly List<NativeWatchTag> _bitWatches = [];
        private readonly Dictionary<ushort, int> _timerAccumulators = [];
        private readonly StringBuilder _oneShotInit = new();
        private readonly List<string> _toggles = [];
        private readonly StringBuilder _scan = new();
        private int _tagBytes;
        private int _branchCount;
        private int _instructionCount;

        private int MaximumTagBytes => board.Avr?.SramBytes ?? Esp32TagBytes;
        private string BoardName => project.Target == BuildCenter.ArduinoNano ? "Arduino Nano" : board.Name;
        private bool _usesRealStorage;

        public NativeLadderBuild Build()
        {
            foreach (var tag in project.GlobalTags) AddTag(tag, null);
            foreach (var routine in project.Routines)
            foreach (var tag in routine.PrivateTags) AddTag(tag, routine);
            AddSystemSlots();
            var pins = project.IoBindings.Where(binding => binding.Pin.HasValue).Select(MapPin).ToArray();

            var rungs = 0;
            foreach (var routine in project.Routines)
            foreach (var rung in routine.Rungs)
            {
                Emit(_scan, 1, $"// {routine.Name}, rung {routine.Rungs.IndexOf(rung) + 1}");
                Emit(_scan, 1, "power = true;");
                EmitPath(rung.Body, routine, rung, 1);
                rungs++;
            }

            PrepareDynamicWatches();
            AssignSystemWatches();
            var generatorVersion = _usesRealStorage ? RealGeneratorVersion :
                _dynamicProjections.Count > 0 ? DynamicArrayGeneratorVersion :
                project.Arithmetic == ArithmeticVersion.Legacy ? LegacyGeneratorVersion : NearestEvenGeneratorVersion;
            // The original Nano predated profile IDs in the monitor identity.
            var boardIdentity = project.Target == BuildCenter.ArduinoNano ? "" : $"{board.Id}/{board.Revision}/";
            var transportIdentity = !IsAvr && !enableWifi ? "usb-only/" : "";
            var archiveIdentity = storeProject ? $"project-archive/{NativeMonitorAdapter.ProjectArchiveVersion}/{oldBootloader}/" : "";
            // Monitor versions preserve existing user slot IDs and use this same build identity.
            var fingerprint = storeProject ? ProjectFile.BuildInputFingerprint(project) : ProjectFile.NativeBuildInputFingerprint(project);
            var identity = $"LadderEditor.NativeArduino/{boardIdentity}{transportIdentity}{archiveIdentity}{generatorVersion}/{NativeMonitorAdapter.LegacyVersion}/{fingerprint}";
            var buildId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var projectArchive = storeProject ? NativeProjectArchive.Pack(project, enableWifi, oldBootloader) : [];
            if (board.Avr is { } avr && projectArchive.Length >= avr.FlashBytes)
                throw new InvalidDataException($"The editable project exceeds the {BoardName}'s program flash. Clear Store Project In Download or choose a larger target.");
            var code = new StringBuilder();
            code.AppendLine(project.Target == BuildCenter.ArduinoNano ? "// Generated by Rungbrandt for Arduino Nano (classic ATmega328P)." :
                $"// Generated by Rungbrandt for {BoardName}.");
            code.AppendLine("#include <Arduino.h>");
            code.AppendLine("#include <stdint.h>");
            if (enableWifi) code.AppendLine(NativeMonitorAdapter.NetworkIncludes);
            if (!IsAvr && pins.Any(pin => pin.Function == IoPinFunction.DigitalOutput))
                code.AppendLine("#include <driver/gpio.h>");
            if (_timerAccumulators.Count > 0 || _usesRealStorage) code.AppendLine("#include <string.h>");
            if (_usesRealStorage || _usesFloatingMath) code.AppendLine("#include <math.h>");
            if (_usesFloatingMath) code.AppendLine("#include <float.h>");
            code.AppendLine().AppendLine(RuntimeState);
            if (enableWifi) code.AppendLine("#ifdef ARDUINO_ARCH_ESP32\nstatic void plcNetworkSetup();\n#endif");
            code.AppendLine($"static const char plcMonitorBuildId[] PROGMEM = \"{buildId}\";");
            if (storeProject) WriteProjectArchive(code, projectArchive);
            foreach (var slot in _slots.Concat(SystemSlots))
            {
                code.AppendLine($"static {NativeCppType(slot.Watch.Type)} {slot.Variable} = {slot.Initial}; // {slot.Watch.Name}");
            }
            foreach (var variable in _toggles) code.AppendLine($"static bool {variable} = false;");
            WriteDynamicReferences(code);

            code.AppendLine().AppendLine(RuntimeHelpers);
            code.AppendLine().AppendLine(SystemClockHelpers);
            if (_usesRealStorage) code.AppendLine().AppendLine(RealStorageHelpers);
            WriteTimerAndCounterHelpers(code);
            WritePidHelpers(code);
            if (_usesSequencer) code.AppendLine().AppendLine(SequencerHelper);
            WriteAccumulatorFlags(code);
            if (_shiftInputs.Count > 0) code.AppendLine().AppendLine(ShiftInputDriver);
            WritePins(code, pins.Where(pin => !IsShiftRegisterPin(pin)).ToArray());
            WriteNumericHelpers(code);
            WriteButtonHelpers(code);
            WriteShiftRegisters(code);
            WriteModeControl(code);
            code.AppendLine("static void plcInitializeOneShots() {");
            code.Append(_oneShotInit).AppendLine("}");
            code.AppendLine().AppendLine("static void plcScan(uint32_t elapsed) {");
            Emit(code, 1, "(void)elapsed;");
            Emit(code, 1, "bool power = true;");
            code.Append(_scan).AppendLine("}");

            WriteWatches(code);
            WriteWatchSetters(code);
            code.AppendLine().AppendLine(ScanLoop(HasShiftRegisters, HasButtons, IsAvr, _hasDynamicOneShot, enableWifi))
                .AppendLine(NativeMonitorAdapter.Source(HasButtons, network: enableWifi, projectArchive: storeProject));
            return new(code.ToString(), buildId, ProjectFile.ProgramSignature(project),
                Array.AsReadOnly(_slots.Select(slot => slot.Watch).Concat(_bitWatches).Concat(DynamicWatches)
                    .Concat(SystemSlots.Select(slot => slot.Watch)).ToArray()),
                rungs, _instructionCount, pins.Length, IoConfiguration.HardwareWarnings(project))
            {
                ButtonSlots = _buttonSlots.ToFrozenDictionary(), ProjectArchiveBytes = projectArchive.Length
            };
        }

        private void WriteProjectArchive(StringBuilder code, byte[] archive)
        {
            code.AppendLine($"static const uint32_t plcMonitorProjectBytes = UINT32_C({archive.Length});");
            if (!IsAvr || archive.Length <= short.MaxValue)
            {
                code.AppendLine("static const uint8_t plcMonitorProject[] PROGMEM = {");
                WriteBytes(code, archive);
                code.AppendLine("static uint8_t plcMonitorProjectByte(uint32_t offset) { return pgm_read_byte(plcMonitorProject + offset); }");
                return;
            }

            // AVR-GCC limits each array to 32767 bytes. Place large Mega archives after
            // near PROGMEM so the Arduino core's pin tables stay in the first 64 KiB.
            // Each chunk occupies whole flash words, including the last odd byte.
            const int chunkSize = 16 * 1024;
            var reader = new StringBuilder("static uint8_t plcMonitorProjectByte(uint32_t offset) {\n");
            for (var start = 0; start < archive.Length; start += chunkSize)
            {
                var length = Math.Min(chunkSize, archive.Length - start);
                var name = $"plcMonitorProject{start / chunkSize}";
                code.AppendLine($"static const uint8_t {name}[{length + length % 2}] __attribute__((section(\".text.plcProject\"))) = {{");
                WriteBytes(code, archive.AsSpan(start, length));
                reader.AppendLine($"  if (offset < UINT32_C({start + length})) return pgm_read_byte_far(pgm_get_far_address({name}) + offset - UINT32_C({start}));");
            }
            code.Append(reader).AppendLine("  return 0;").AppendLine("}");
        }

        private static void WriteBytes(StringBuilder code, ReadOnlySpan<byte> archive)
        {
            for (var index = 0; index < archive.Length; index++)
            {
                if (index % 16 == 0) code.Append("  ");
                code.Append("0x").Append(archive[index].ToString("x2", CultureInfo.InvariantCulture)).Append(',');
                if (index % 16 == 15 || index == archive.Length - 1) code.AppendLine();
                else code.Append(' ');
            }
            code.AppendLine("};");
        }

        private void AddTag(Tag tag, Routine? routine)
        {
            var slots = new List<Slot>();
            // The monitor exposes concrete scalar slots. Variable-index aliases may be read, but writes use fixed paths.
            var writable = tag.IoScope != IoDirection.Input && TagReferences.ValueWriteError(project, new(tag.Id, [])) is null;
            _tagSlots.Add(tag.Id, slots);
            Flatten(tag.Type, [], TagReferences.DisplayName(tag));

            void Flatten(TypeUse type, ReferenceStep[] steps, string name)
            {
                if (type.Length is int length)
                {
                    if (length > Math.Min(MaximumTagBytes, ushort.MaxValue))
                        throw new InvalidDataException($"{name} exceeds the {BoardName} tag storage limit.");
                    for (var index = 0; index < length; index++) Flatten(type.Element, [.. steps, new IndexStep(index)], $"{name}[{index}]");
                }
                else if (Catalog.Structure(project, type.TypeId) is { } structure)
                {
                    foreach (var member in structure.Members)
                        Flatten(member.Type, [.. steps, new MemberStep(member.Id)], $"{name}.{member.Name}");
                }
                else if (Catalog.Scalar(type.TypeId) is { } scalar &&
                    (scalar.Id == Catalog.Bool || scalar.Id == Catalog.Dint || scalar.Id == Catalog.Real))
                {
                    var isBoolean = scalar.Id == Catalog.Bool;
                    _usesRealStorage |= scalar.Id == Catalog.Real;
                    _tagBytes += isBoolean ? 1 : 4;
                    if (_tagBytes > MaximumTagBytes)
                        throw new InvalidDataException($"Tag storage exceeds the {BoardName}'s {MaximumTagBytes / 1024} KiB SRAM.");
                    if (_slots.Count >= ushort.MaxValue)
                        throw new InvalidDataException("The sketch exceeds the native watch ID limit.");
                    if (!LiveScalar.TryParse(scalar, tag.IoScope == IoDirection.Input ? null : tag.Value.AtPath(steps)?.Scalar, out var value))
                        throw new InvalidDataException($"{name} has an invalid starting value.");
                    var initial = scalar.Kind switch
                    {
                        ValueKind.Boolean => value.Boolean ? "true" : "false",
                        ValueKind.Real => RealLiteral(value.Single),
                        _ => IntegerLiteral(value.Signed)
                    };
                    if (steps.LastOrDefault() is MemberStep field && value.Signed < 0 && IsTimerValue(field.MemberId))
                        throw new InvalidDataException($"{name} must start at zero or greater.");
                    var watchName = routine is null ? name : $"{routine.Name}.{name}";
                    var watch = new NativeWatchTag((ushort)_slots.Count, routine?.Id ?? Guid.Empty, new(tag.Id, [.. steps]), watchName, scalar);
                    var slot = new Slot($"plcTag{watch.Id}", watch, initial, writable && TagReferences.ValueWriteError(watch.Binding) is null);
                    slots.Add(slot);
                    _slots.Add(slot);
                }
                else
                    throw new InvalidDataException($"{name} uses {Catalog.TypeName(project, type)}. Arduino Native Code supports BOOL, DINT, REAL, and structures and fixed arrays of those types.");
            }
        }

        private static bool IsTimerValue(Guid memberId) => memberId == Catalog.TimerPresetId || memberId == Catalog.TimerAccumulatedId;

        private static string IntegerLiteral(long value) => value == int.MinValue ? "INT32_MIN" :
            value < 0 ? $"-INT32_C({(-value).ToString(CultureInfo.InvariantCulture)})" : $"INT32_C({value.ToString(CultureInfo.InvariantCulture)})";

        private static string RealLiteral(float value)
        {
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? $"{text}f" : $"{text}.0f";
        }

        private static string NativeCppType(ScalarType type) => type.Kind switch
        {
            ValueKind.Boolean => "bool",
            ValueKind.Real => "float",
            _ => "int32_t"
        };

        private Slot FindSlot(Guid tag, IEnumerable<ReferenceStep> steps) => _tagSlots.GetValueOrDefault(tag)?.Find(slot =>
            slot.Watch.Binding.Steps.SequenceEqual(steps)) ?? throw new InvalidDataException(
            "The operand does not select a native BOOL, DINT, or REAL storage location.");

        private Pin MapPin(IoBinding binding)
        {
            if (binding.Function is not { } function || !SupportsPinFunction(function))
                throw new InvalidDataException($"{binding.Channel}: {BoardName} Native Code supports digital I/O only.");
            var settings = binding.Settings ?? new();
            if (IsAvr && settings.Pull == IoPull.Down)
                throw new InvalidDataException($"{binding.Channel}: The {BoardName} does not support an internal pull-down.");
            return new(function, binding.Pin!.Value, FindSlot(binding.GlobalTagId, []), settings);
        }

        private void EmitPath(LadderPath path, Routine routine, Rung rung, int depth)
        {
            foreach (var element in path.Elements)
            {
                if (element is Instruction instruction)
                {
                    _instructionCount++;
                    try { EmitInstruction(instruction, routine, depth); }
                    catch (InvalidDataException error)
                    {
                        throw new InvalidDataException($"{routine.Name}, rung {routine.Rungs.IndexOf(rung) + 1}. {error.Message}", error);
                    }
                }
                else if (element is Branch branch)
                {
                    var id = _branchCount++;
                    Emit(_scan, depth, "{");
                    Emit(_scan, depth + 1, $"const bool incoming{id} = power;");
                    Emit(_scan, depth + 1, $"bool matched{id} = false;");
                    foreach (var child in branch.Paths)
                    {
                        Emit(_scan, depth + 1, $"power = incoming{id};");
                        EmitPath(child, routine, rung, depth + 1);
                        Emit(_scan, depth + 1, $"matched{id} |= power;");
                    }
                    Emit(_scan, depth + 1, $"power = matched{id};");
                    Emit(_scan, depth, "}");
                }
            }
        }

        private void EmitInstruction(Instruction instruction, Routine routine, int depth)
        {
            if (!SupportedInstructions.Contains(instruction.Definition))
                throw new InvalidDataException($"{instruction.Definition} is unavailable on Arduino Native Code.");
            instruction = NumericInstructions.Lower(instruction);
            var definition = Catalog.Instruction(instruction.Definition)!;
            if (BitInstructions.IsInstruction(definition.Name))
            {
                EmitBitOperation(instruction, definition, depth);
                return;
            }
            if (definition.Operands.Any(operand => operand.Numeric))
            {
                EmitNumeric(instruction, definition, depth);
                return;
            }
            if (definition.IsMomentaryButton)
            {
                EmitButton(instruction, depth);
                return;
            }
            if (definition.Name == ShiftRegisterOutput.Name)
            {
                EmitShiftRegister(instruction, depth);
                return;
            }
            if (definition.Name == ShiftRegisterInput.Name)
            {
                EmitShiftRegisterInput(instruction, depth);
                return;
            }
            if (definition.Name == PidLoop.Name)
            {
                EmitPid(instruction, depth);
                return;
            }
            if (definition.Name == Sequencer.Name)
            {
                EmitSequencer(instruction, depth);
                return;
            }
            if (definition.Name == "OSF")
            {
                EmitFallingOneShot(instruction, depth);
                return;
            }

            var operand = definition.Operands[0];
            var binding = instruction.Operands[operand.Name];
            if (operand.Access == OperandAccess.Instance)
            {
                EmitInstanceInstruction(instruction.Definition, routine, operand, binding, depth);
                return;
            }

            if (HasDynamicIndex(binding) && instruction.Definition is ("OTL" or "OTU" or "TOG"))
            {
                EmitDynamicCoil(instruction.Definition, binding, depth);
                return;
            }

            var location = BindBoolean(binding, _scan, depth);
            switch (instruction.Definition)
            {
                case "XIC":
                case MaintainedSwitch.Name:
                    Emit(_scan, depth, $"power &= ({location.Read});");
                    break;
                case "XIO": Emit(_scan, depth, $"power &= !({location.Read});"); break;
                case "OTE": Emit(_scan, depth, location.Write("power")); break;
                case "OTL": Emit(_scan, depth, $"if (power) {location.Write("true")}"); break;
                case "OTU": Emit(_scan, depth, $"if (power) {location.Write("false")}"); break;
                case "ONS":
                    var initialization = location;
                    if (HasDynamicIndex(binding))
                    {
                        _hasDynamicOneShot = true;
                        initialization = BindBoolean(binding, _oneShotInit, 1);
                    }
                    Emit(_oneShotInit, 1, initialization.Write("true"));
                    Emit(_scan, depth, "{");
                    Emit(_scan, depth + 1, $"const bool previous = {location.Read};");
                    Emit(_scan, depth + 1, location.Write("power"));
                    Emit(_scan, depth + 1, "power &= !previous;");
                    Emit(_scan, depth, "}");
                    break;
                case "TOG":
                    var variable = $"plcToggle{_toggles.Count}";
                    _toggles.Add(variable);
                    Emit(_scan, depth, $"if (power && !{variable}) {location.Write($"!({location.Read})")}");
                    Emit(_scan, depth, $"{variable} = power;");
                    break;
            }
        }

        private void EmitFallingOneShot(Instruction instruction, int depth)
        {
            var storage = instruction.Operands["Storage"];
            var output = instruction.Operands["Output"];
            var indexed = HasDynamicIndex(storage) || HasDynamicIndex(output);
            _hasDynamicOneShot |= indexed;
            EmitOperation(_oneShotInit, 1, initialize: true);
            EmitOperation(_scan, depth, initialize: false);

            void EmitOperation(StringBuilder code, int indent, bool initialize)
            {
                // Resolve both addresses before changing either tag, including on unpowered scans.
                var prior = BindBoolean(storage, code, indent);
                var pulse = BindBoolean(output, code, indent);
                if (indexed && storage.TagId == output.TagId && prior.Bit == pulse.Bit)
                    Emit(code, indent, $"if (&{prior.Variable} == &{pulse.Variable}) {{ plcFaulted = true; return; }}");
                Emit(code, indent, pulse.Write(initialize ? "false" : $"!plcSystemFirstScan && !power && ({prior.Read})"));
                Emit(code, indent, prior.Write(initialize ? "false" : "power"));
            }
        }

        private int RegisterAccumulator(ushort slot)
        {
            if (!_timerAccumulators.TryGetValue(slot, out var index))
                _timerAccumulators.Add(slot, index = _timerAccumulators.Count);
            return index;
        }

        private void EmitDynamicCoil(string operation, OperandBinding binding, int depth)
        {
            var toggle = operation == "TOG";
            var previousPower = $"plcToggle{_toggles.Count}";
            if (toggle) _toggles.Add(previousPower);
            var condition = toggle ? $"power && !{previousPower}" : "power";
            Emit(_scan, depth, $"if ({condition}) {{");
            var location = BindBoolean(binding, _scan, depth + 1);
            Emit(_scan, depth + 1, location.Write(operation switch
            {
                "TOG" => $"!({location.Read})",
                "OTL" => "true",
                _ => "false"
            }));
            Emit(_scan, depth, "}");
            if (toggle) Emit(_scan, depth, $"{previousPower} = power;");
        }

        private BooleanLocation BindBoolean(OperandBinding binding, StringBuilder output, int depth)
        {
            if (HasDynamicIndex(binding))
            {
                var bit = binding.Steps.LastOrDefault() as BitStep;
                IReadOnlyList<ReferenceStep> steps = bit is null ? binding.Steps : binding.Steps.Take(binding.Steps.Count - 1).ToArray();
                return new(BindDynamicScalar(GetDynamicLocation(binding.TagId, steps), output, depth), bit?.Bit);
            }
            if (binding.Steps.LastOrDefault() is not BitStep step) return new(FindSlot(binding.TagId, binding.Steps).Variable, null);
            var slot = FindSlot(binding.TagId, binding.Steps.Take(binding.Steps.Count - 1));
            if (!_bitWatches.Any(watch => watch.Binding.TagId == binding.TagId && watch.Binding.Steps.SequenceEqual(binding.Steps)))
            {
                if (_slots.Count + _bitWatches.Count >= ushort.MaxValue)
                    throw new InvalidDataException("The sketch exceeds the native watch ID limit.");
                _bitWatches.Add(new((ushort)(_slots.Count + _bitWatches.Count), slot.Watch.RoutineId, binding,
                    $"{slot.Watch.Name}.{step.Bit}", Catalog.Scalar(Catalog.Bool)!));
            }
            return new(slot.Variable, step.Bit);
        }

        private void WritePins(StringBuilder code, IReadOnlyList<Pin> pins)
        {
            code.AppendLine().AppendLine("static void plcConfigurePins() {");
            InitializeShiftInputPins(code);
            foreach (var pin in pins)
            {
                if (pin.Function == IoPinFunction.DigitalInput) InitializeInputPin(code, pin);
                else InitializeOutputPin(code, pin.Number, pin.Level(Flag(!pin.Settings.Stop.HoldLast && pin.Settings.Stop.Value != 0)));
            }
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcSampleInputs(uint32_t now) {");
            Emit(code, 1, "(void)now;");
            foreach (var pin in pins.Where(pin => pin.Function == IoPinFunction.DigitalInput))
            {
                var sense = $"digitalRead({pin.Number}) == {(pin.Settings.ActiveLow ? "LOW" : "HIGH")}";
                if (pin.Settings is { OnDebounceMs: 0, OffDebounceMs: 0 })
                    Emit(code, 1, $"{pin.Slot.Variable} = {sense};");
                else
                {
                    Emit(code, 1, "{");
                    Emit(code, 2, "static bool candidate = false;");
                    Emit(code, 2, "static uint32_t changedAt = now;");
                    Emit(code, 2, $"const bool raw = {sense};");
                    Emit(code, 2, "if (raw != candidate) { candidate = raw; changedAt = now; }");
                    Emit(code, 2, $"const uint32_t required = raw ? {pin.Settings.OnDebounceMs}UL : {pin.Settings.OffDebounceMs}UL;");
                    Emit(code, 2, $"if (now - changedAt >= required) {pin.Slot.Variable} = raw;");
                    Emit(code, 1, "}");
                }
            }
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcPublishOutputs() {");
            foreach (var pin in pins.Where(pin => pin.Function == IoPinFunction.DigitalOutput))
                Emit(code, 1, $"digitalWrite({pin.Number}, {pin.Level(pin.Slot.Variable)});");
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcApplyFaultOutputs() {");
            foreach (var pin in pins.Where(pin => pin.Function == IoPinFunction.DigitalOutput && !pin.Settings.Fault.HoldLast))
                Emit(code, 1, $"digitalWrite({pin.Number}, {pin.Level(Flag(pin.Settings.Fault.Value != 0))});");
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcApplyStopOutputs() {");
            foreach (var pin in pins.Where(pin => pin.Function == IoPinFunction.DigitalOutput && !pin.Settings.Stop.HoldLast))
                Emit(code, 1, $"digitalWrite({pin.Number}, {pin.Level(Flag(pin.Settings.Stop.Value != 0))});");
            code.AppendLine("}");

            static string Flag(bool value) => value ? "true" : "false";
        }

        private void WriteModeControl(StringBuilder code)
        {
            code.AppendLine().AppendLine("static uint8_t plcMonitorSetMode(uint8_t requested) {");
            Emit(code, 1, $"if (plcFaulted) return {NativeMonitorAdapter.WriteFaulted};");
            Emit(code, 1, $"const bool running = requested == {NativeMonitorAdapter.ModeRun};");
            Emit(code, 1, $"if (running == plcRunning) return {NativeMonitorAdapter.WriteAccepted};");
            Emit(code, 1, "plcRunning = running;");
            Emit(code, 1, "if (running) {");
            Emit(code, 2, "plcStarted = false;");
            foreach (var toggle in _toggles) Emit(code, 2, $"{toggle} = false;");
            Emit(code, 1, "} else {");
            Emit(code, 2, "plcClearSystemFlags();");
            if (HasButtons) Emit(code, 2, "plcCancelButtons();");
            Emit(code, 2, "plcApplyStopOutputs();");
            if (HasShiftRegisters) Emit(code, 2, "plcStopShiftRegisters();");
            Emit(code, 1, "}");
            Emit(code, 1, $"return {NativeMonitorAdapter.WriteAccepted};");
            code.AppendLine("}");
        }

        private void InitializeOutputPin(StringBuilder code, int pin, string level, string mode = "OUTPUT")
        {
            // Arduino ESP32 expects a configured pin for digitalWrite. Preload the GPIO latch directly.
            Emit(code, 1, IsAvr ? $"digitalWrite({pin}, {level});" :
                $"gpio_set_level(static_cast<gpio_num_t>({pin}), {level});");
            Emit(code, 1, $"pinMode({pin}, {mode});");
        }

        private static void InitializeInputPin(StringBuilder code, Pin pin)
        {
            var mode = pin.Settings.Pull switch
            {
                IoPull.Up => "INPUT_PULLUP",
                IoPull.Down => "INPUT_PULLDOWN",
                _ => "INPUT"
            };
            Emit(code, 1, $"pinMode({pin.Number}, {mode});");
        }

        private void WriteWatches(StringBuilder code)
        {
            code.AppendLine().AppendLine("static bool plcMonitorValue(uint16_t slot, uint8_t& kind, uint64_t& raw) {");
            Emit(code, 1, "switch (slot) {");
            foreach (var slot in _slots.Concat(SystemSlots))
            {
                var (kind, value) = MonitorScalar(slot.Watch.Type, slot.Variable);
                Emit(code, 2, $"case {slot.Watch.Id}: kind = {kind}; raw = {value}; return true;");
            }
            foreach (var watch in _bitWatches)
            {
                var slot = FindSlot(watch.Binding.TagId, watch.Binding.Steps.Take(watch.Binding.Steps.Count - 1));
                var bit = ((BitStep)watch.Binding.Steps[^1]).Bit;
                Emit(code, 2, $"case {watch.Id}: kind = 0; raw = ({new BooleanLocation(slot.Variable, bit).Read}); return true;");
            }
            WriteDynamicWatchCases(code);
            Emit(code, 2, "default: return false;");
            Emit(code, 1, "}");
            code.AppendLine("}");
        }

        private static (int Kind, string Value) MonitorScalar(ScalarType type, string value) => type.Kind switch
        {
            ValueKind.Boolean => (0, value),
            ValueKind.Real => (3, $"plcMonitorRealBits({value})"),
            _ => (1, $"static_cast<uint64_t>(static_cast<int64_t>({value}))")
        };

        private void WriteAccumulatorFlags(StringBuilder code)
        {
            code.AppendLine();
            if (_timerAccumulators.Count > 0)
                code.AppendLine($"static uint8_t plcWrittenAccumulators[{(_timerAccumulators.Count + 7) / 8}];");
            code.AppendLine("static void plcClearAccumulatorWrites() {");
            if (_timerAccumulators.Count > 0)
                Emit(code, 1, "memset(plcWrittenAccumulators, 0, sizeof(plcWrittenAccumulators));");
            code.AppendLine("}");
        }

        private static string AccumulatorFlag(int index) => $"plcWrittenAccumulators[{index / 8}]";
        private static int AccumulatorMask(int index) => 1 << (index % 8);

        private void WriteWatchSetters(StringBuilder code)
        {
            code.AppendLine().AppendLine("static uint8_t plcMonitorWriteValue(uint16_t slot, uint16_t operation, uint32_t raw, uint8_t bit) {");
            Emit(code, 1, "(void)operation; (void)raw; (void)bit;");
            Emit(code, 1, "switch (slot) {");
            foreach (var slot in _slots.Where(slot => slot.Writable))
            {
                if (slot.Watch.Type.Kind == ValueKind.Boolean)
                {
                    Emit(code, 2, $"case {slot.Watch.Id}: return plcMonitorWriteBool({slot.Variable}, operation, raw);");
                    continue;
                }
                if (slot.Watch.Type.Id == Catalog.Real)
                {
                    Emit(code, 2, $"case {slot.Watch.Id}: return plcMonitorWriteReal({slot.Variable}, operation, raw);");
                    continue;
                }

                var timerValue = slot.Watch.Binding.Steps.LastOrDefault() is MemberStep field && IsTimerValue(field.MemberId);
                var write = $"plcMonitorWriteDint({slot.Variable}, operation, raw, bit, {(timerValue ? "true" : "false")})";
                if (!_timerAccumulators.TryGetValue(slot.Watch.Id, out var index))
                {
                    Emit(code, 2, $"case {slot.Watch.Id}: return {write};");
                    continue;
                }

                Emit(code, 2, $"case {slot.Watch.Id}: {{");
                Emit(code, 3, $"const uint8_t status = {write};");
                Emit(code, 3, $"if (status == {NativeMonitorAdapter.WriteAccepted}) {AccumulatorFlag(index)} |= {AccumulatorMask(index)};");
                Emit(code, 3, "return status;");
                Emit(code, 2, "}");
            }
            Emit(code, 2, $"default: return {NativeMonitorAdapter.WriteUnavailable};");
            Emit(code, 1, "}");
            code.AppendLine("}");
        }
    }

    private static void Emit(StringBuilder code, int depth, string line) =>
        code.Append(' ', depth * 4).AppendLine(line);

    private const string RuntimeState = """
        static constexpr uint32_t plcScanPeriodMs = 20;
        static uint32_t plcLastScan = 0;
        static uint32_t plcScans = 0;
        static uint32_t plcPeakScanUs = 0;
        static uint32_t plcScanOverruns = 0;
        static uint32_t plcLastMonitorMs = 0;
        static uint32_t plcMaxMonitorGapMs = 0;
        static uint32_t plcPartialFrameTimeouts = 0;
        static bool plcStarted = false;
        static bool plcRunning = true;
        static bool plcFaulted = false;
        static void plcMonitorPoll();
        """;

    private static readonly string RuntimeHelpers = $$"""
        static inline int32_t plcSignedWord(uint32_t bits) {
            return bits <= INT32_MAX ? static_cast<int32_t>(bits) : -1 - static_cast<int32_t>(UINT32_MAX - bits);
        }

        static inline void plcWriteBit(int32_t& word, uint8_t bit, bool value) {
            const uint32_t mask = UINT32_C(1) << bit;
            uint32_t bits = static_cast<uint32_t>(word);
            bits = value ? bits | mask : bits & ~mask;
            word = plcSignedWord(bits);
        }

        static inline uint8_t plcMonitorWriteBool(bool& value, uint16_t operation, uint32_t raw) {
            if (operation == {{NativeMonitorAdapter.ToggleValue}} && raw == 0) value = !value;
            else if (operation == {{NativeMonitorAdapter.SetValue}} && raw <= 1) value = raw != 0;
            else return {{NativeMonitorAdapter.WriteInvalid}};
            return {{NativeMonitorAdapter.WriteAccepted}};
        }

        static inline uint8_t plcMonitorWriteDint(int32_t& value, uint16_t operation, uint32_t raw, uint8_t bit, bool nonnegative) {
            uint32_t next = raw;
            if (operation != {{NativeMonitorAdapter.SetValue}}) {
                const uint32_t current = static_cast<uint32_t>(value);
                const uint32_t mask = UINT32_C(1) << bit;
                if (operation == {{NativeMonitorAdapter.ToggleBit}} && raw == 0) next = current ^ mask;
                else if (operation == {{NativeMonitorAdapter.SetBit}} && raw <= 1) next = raw ? current | mask : current & ~mask;
                else return {{NativeMonitorAdapter.WriteInvalid}};
            }
            if (nonnegative && next > INT32_MAX) return {{NativeMonitorAdapter.WriteInvalid}};
            value = plcSignedWord(next);
            return {{NativeMonitorAdapter.WriteAccepted}};
        }

        static int32_t plcElapsed(int32_t preset, int32_t accumulated, uint32_t elapsed) {
            if (accumulated >= preset) return preset;
            const uint32_t remaining = static_cast<uint32_t>(preset - accumulated);
            return elapsed >= remaining ? preset : accumulated + static_cast<int32_t>(elapsed);
        }

        static inline bool plcTimer(bool onDelay, bool power, uint32_t elapsed, const int32_t& pre, int32_t& acc,
                bool& en, bool& tt, bool& dn, bool accumulatorWritten) {
            if (pre < 0 || acc < 0) {
                plcFaulted = true;
                return false;
            }
            // A write between scans already sets ACC for the upcoming scan.
            if (accumulatorWritten) elapsed = 0;
            if (onDelay) {
                acc = power ? plcElapsed(pre, acc, en ? elapsed : 0) : 0;
                dn = power && acc >= pre;
                en = power;
                tt = power && !dn;
            } else if (power) {
                acc = 0;
                en = dn = true;
                tt = false;
            } else {
                if (en || tt) {
                    acc = en && !accumulatorWritten ? 0 : plcElapsed(pre, acc, elapsed);
                    tt = acc < pre;
                }
                dn = tt;
                en = false;
            }
            return true;
        }
        """;

    private static string ScanLoop(bool shiftRegisters, bool buttons, bool isAvr, bool dynamicOneShot, bool enableWifi) => $$"""
        void setup() {
            {{(shiftRegisters ? "plcInitializeShiftRegisters();" : "")}}
            plcConfigurePins();
            {{(buttons ? "plcCancelButtons();" : "")}}
            Serial.begin(115200);{{(enableWifi ? "\n#ifdef ARDUINO_ARCH_ESP32\n    plcNetworkSetup();\n#endif" : "")}}
            plcLastMonitorMs = millis();
        }

        void loop() {
            const uint32_t now = millis();
            const uint32_t elapsed = now - plcLastScan;
            {{(buttons ? "plcExpireButtons(now);" : "")}}
            const bool scanning = plcRunning && !plcFaulted;
            uint32_t monitorAt = now;
            if ((scanning && !plcStarted) || elapsed >= plcScanPeriodMs) {
                const uint32_t scanStartedAt = scanning ? micros() : 0;
                plcLastScan = now;
                plcSampleInputs(now);
                if (scanning) {
                    const bool first = !plcStarted;
                    plcStarted = true;
                    if (first) plcInitializeOneShots();
                    plcUpdateSystem(first, first ? 0 : elapsed);
                    {{(dynamicOneShot ? "if (!plcFaulted) " : "")}}plcScan(first ? 0 : elapsed);
                    plcClearAccumulatorWrites();
                    {{(buttons ? "plcFinishButtonScan();" : "")}}
                    if (plcFaulted) {
                        plcClearSystemFlags();
                        plcApplyFaultOutputs();
                        {{(shiftRegisters ? "plcFaultShiftRegisters();" : "")}}
                    }
                    else {
                        plcPublishOutputs();
                        {{(shiftRegisters ? "plcPublishShiftRegisters();" : "")}}
                    }
                    const uint32_t duration = static_cast<uint32_t>(micros()) - scanStartedAt;
                    if (duration > plcPeakScanUs) plcPeakScanUs = duration;
                    if (duration > plcScanPeriodMs * UINT32_C(1000) && plcScanOverruns < UINT32_MAX) ++plcScanOverruns;
                    if (!plcFaulted) {
                        plcScanTime = duration > static_cast<uint32_t>(INT32_MAX) ? INT32_MAX : static_cast<int32_t>(duration);
                        ++plcScans;
                    }
                }
                monitorAt = millis();
            }
            if (monitorAt != plcLastMonitorMs) {
                const uint32_t monitorGap = monitorAt - plcLastMonitorMs;
                if (monitorGap > plcMaxMonitorGapMs) plcMaxMonitorGapMs = monitorGap;
                plcLastMonitorMs = monitorAt;
            }
            plcMonitorPoll();{{(isAvr ? "" : "\n    delay(1);")}}
        }
        """;
}
