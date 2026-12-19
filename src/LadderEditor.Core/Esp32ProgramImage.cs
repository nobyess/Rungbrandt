using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace LadderEditor.Core;

public static class Esp32ProgramImage
{
    public const string Capability = "esp32-plc-image/1";
    public const int HeaderSize = 60;
    public const int MaximumSize = 32 * 1024;
    public const int ShiftRegisterBytecodeVersion = 2;
    public const int MomentaryButtonBytecodeVersion = 3;
    public const int ScanTimeBytecodeVersion = 4;
    public const int NumericAndOneShotBytecodeVersion = 5;
    public const int MomentaryButtonGatingBytecodeVersion = 6;
    public const int NearestEvenBytecodeVersion = 7;
    public const int SystemTagsBytecodeVersion = 8;
    public const int ShiftRegisterInputBytecodeVersion = 10;
    public const int CounterAndLimitBytecodeVersion = 11;
    public const int PidBytecodeVersion = 12;
    public const int CurrentBytecodeVersion = PidBytecodeVersion;
    public static ControllerTarget Target { get; } = new("esp32-devkitc-32", 1);

    internal const int MaximumSlots = 128;
    internal const int MaximumReferences = 256;
    internal const int MaximumCode = 256;
    private const int MaximumMappings = 24;
    private const int MaximumShiftRegisters = 8;
    private const int MaximumSteps = 6;
    private const int MaximumBranchDepth = 16;
    private const ushort NoIndex = ushort.MaxValue;
    private const ushort NumericNearestEven = 0x8000;
    private const byte WholeValue = byte.MaxValue;

    public static string? CompatibilityError(LadderProject project, int bytecodeVersion)
    {
        if (IoConfiguration.Instructions(project).FirstOrDefault(instruction =>
            BitInstructions.IsInstruction(instruction.Definition) ||
            instruction.Definition is "OSF" or "MOD" or "ABS" or "SCP" or "MIN" or "MAX" or "CLAMP" or "HYS" or
                Sequencer.Name or LeadLag.Name) is { } unsupported)
            return $"{unsupported.Definition} requires the simulator or an ESP32 Native Code build.";
        if (UsesStorage(project, Catalog.Udint) || Catalog.UsesOnTime(project))
            return "UDINT and System.OnTime require the simulator or an ESP32 Native Code build.";
        return BytecodeVersionError(project, bytecodeVersion);
    }

    private static string? BytecodeVersionError(LadderProject project, int bytecodeVersion) => RequiredBytecodeVersion(project) switch
    {
        PidBytecodeVersion when bytecodeVersion < PidBytecodeVersion =>
            "Flash firmware 0.15.0 or later to use PID or REAL tags on this controller.",
        CounterAndLimitBytecodeVersion when bytecodeVersion < CounterAndLimitBytecodeVersion =>
            "Flash firmware 0.14.0 or later to use CTU, CTD, RES, RTO, or LIM on this controller.",
        ShiftRegisterInputBytecodeVersion when bytecodeVersion < ShiftRegisterInputBytecodeVersion =>
            "Flash firmware 0.13.0 or later to use SRI on this controller.",
        SystemTagsBytecodeVersion when bytecodeVersion < SystemTagsBytecodeVersion =>
            "Flash firmware 0.11.0 or later to use System.FirstScan or System.Timers on this controller.",
        NearestEvenBytecodeVersion when bytecodeVersion < NearestEvenBytecodeVersion =>
            "Flash firmware 0.10.0 or later to use nearest-even arithmetic on this controller.",
        MomentaryButtonGatingBytecodeVersion when bytecodeVersion < MomentaryButtonGatingBytecodeVersion =>
            "Flash firmware 0.8.0 or later for BTN to control rung continuity on this controller.",
        NumericAndOneShotBytecodeVersion when bytecodeVersion < NumericAndOneShotBytecodeVersion =>
            "Flash firmware 0.6.0 or later to use ONS, MOV, CLR, math, or comparisons on this controller.",
        ScanTimeBytecodeVersion when bytecodeVersion < ScanTimeBytecodeVersion =>
            "Flash firmware 0.5.0 or later to read System.ScanTime on this controller.",
        MomentaryButtonBytecodeVersion when bytecodeVersion < MomentaryButtonBytecodeVersion =>
            "Flash firmware 0.4.0 or later to use TOG, OTL, or OTU on this controller.",
        ShiftRegisterBytecodeVersion when bytecodeVersion < ShiftRegisterBytecodeVersion =>
            "Flash firmware 0.3.0 or later to use SRO on this controller.",
        _ => null
    };

    public static int RequiredBytecodeVersion(LadderProject project)
    {
        if (UsesStorage(project, Catalog.Real)) return PidBytecodeVersion;
        var required = 1;
        foreach (var instruction in IoConfiguration.Instructions(project))
        {
            if (instruction.Definition == PidLoop.Name) return PidBytecodeVersion;
            if (instruction.Definition is "CTU" or "CTD" or "RES" or "RTO" or "LIM")
                required = Math.Max(required, CounterAndLimitBytecodeVersion);
            if (instruction.Definition == ShiftRegisterInput.Name)
                required = Math.Max(required, ShiftRegisterInputBytecodeVersion);
            var numeric = Catalog.Instruction(instruction.Definition)?.Operands.Any(operand => operand.Numeric) == true;
            if (numeric && project.Arithmetic == ArithmeticVersion.NearestEven)
                required = Math.Max(required, NearestEvenBytecodeVersion);
            else if (instruction.Definition == MomentaryButton.Name)
                required = Math.Max(required, MomentaryButtonGatingBytecodeVersion);
            else if (instruction.Definition == "ONS" || numeric)
                required = Math.Max(required, NumericAndOneShotBytecodeVersion);
            else if (instruction.Definition is "TOG" or "OTL" or "OTU") required = Math.Max(required, MomentaryButtonBytecodeVersion);
            else if (instruction.Definition == ShiftRegisterOutput.Name) required = Math.Max(required, ShiftRegisterBytecodeVersion);

            foreach (var binding in instruction.Operands.Values)
                if (SystemReferenceVersion(binding) is int version) required = Math.Max(required, version);
        }
        return required;
    }

    private static bool UsesStorage(LadderProject project, Guid type)
    {
        var tagTypes = project.GlobalTags.Concat(project.Routines.SelectMany(routine => routine.PrivateTags))
            .Select(tag => tag.Type.TypeId);
        var pending = new Stack<Guid>(tagTypes);
        var visited = new HashSet<Guid>();
        while (pending.TryPop(out var id))
        {
            if (id == type) return true;
            if (!visited.Add(id) || Catalog.Structure(project, id) is not { } structure) continue;
            foreach (var member in structure.Members) pending.Push(member.Type.TypeId);
        }
        return false;
    }

    public static bool IsScanTimeReference(OperandBinding binding) => SystemMember(binding) == Catalog.ScanTimeId;

    public static bool SupportsSystemReference(OperandBinding binding, int bytecodeVersion) =>
        SystemReferenceVersion(binding) is int required && bytecodeVersion >= required;

    private static int? SystemReferenceVersion(OperandBinding binding)
    {
        if (SystemMember(binding) is not Guid member) return null;
        return member == Catalog.ScanTimeId ? ScanTimeBytecodeVersion : SystemTagsBytecodeVersion;
    }

    private static Guid? SystemMember(OperandBinding binding)
    {
        if (binding.TagId != Catalog.SystemTag.Id || binding.Literal is not null) return null;
        return binding.Steps switch
        {
            [MemberStep { MemberId: var member }] when member == Catalog.FirstScanId || member == Catalog.ScanTimeId => member,
            [MemberStep { MemberId: var member }, BitStep { Bit: >= 0 and <= 31 }] when member == Catalog.ScanTimeId => member,
            [MemberStep { MemberId: var group }, MemberStep { MemberId: var timer }]
                when group == Catalog.SystemTimersId && (timer == Catalog.OneSecondId || timer == Catalog.OneMinuteId) => timer,
            _ => null
        };
    }

    public static byte[] Compile(LadderProject project, int maximumBytes = MaximumSize,
        int bytecodeVersion = CurrentBytecodeVersion) => CompileWithMetrics(project, maximumBytes, bytecodeVersion).Image;

    internal sealed record CompiledImage(byte[] Image, int CodeBytes, int Instructions, int Operations,
        int ScalarSlots, int OperandReferences, int MappedPins);

    internal static CompiledImage CompileWithMetrics(LadderProject project, int maximumBytes = MaximumSize,
        int bytecodeVersion = CurrentBytecodeVersion)
    {
        if (project.Target != Target)
            throw new InvalidDataException("Select the ESP32-DevKitC-32 board profile before compiling an ESP32 program image.");
        if (CompatibilityError(project, bytecodeVersion) is { } compatibilityError)
            throw new InvalidDataException(compatibilityError);
        var program = SimulatorProgram.Compile(project);
        if (program.Code.Length == 0)
            throw new InvalidDataException("Add at least one rung before building an ESP32 program image.");
        if (IoConfiguration.HardwareError(program.Project) is { } hardwareError)
            throw new InvalidDataException(hardwareError);
        return new Builder(program).Build(Math.Min(maximumBytes, MaximumSize));
    }

    private enum SlotType : byte { Boolean = 1, Dint = 2, Real = 3 }
    private enum NumberKind : byte { Tag, Nonnegative, Negative, Real, Decimal, Absent = byte.MaxValue }

    private readonly record struct Slot(SlotType Type, int Initial, Guid Scope, Guid TagId, ReferenceStep[] Steps);
    private readonly record struct Address(ushort Base, ushort Index, ushort Stride, ushort Count, byte Bit);
    private readonly record struct Operation(ScanOp Code, ushort Reference, Guid RoutineId, Guid RungId, Guid InstructionId);
    private readonly record struct ShiftRegister(ushort Data, byte BitCount, byte SerialData, byte Clock, byte Latch, byte Enable,
        ShiftRegisterOutputSettings Settings);
    private readonly record struct InputShiftRegister(ushort Destination, byte BitCount, byte SerialData, byte Clock, byte Load, bool ActiveLow);
    private readonly record struct Number(NumberKind Kind, ulong Payload);
    private readonly record struct NumericOperation(ushort Destination, Number First, Number Second);
    private readonly record struct PidOperation(ushort Loop, ushort PV, ushort SP, ushort CV);

    private sealed class Builder(SimulatorProgram program)
    {
        private readonly List<Slot> _slots = [];
        private readonly List<Address> _references = [];
        private readonly List<Operation> _code = [];
        private readonly List<ShiftRegister> _shifts = [];
        private readonly List<InputShiftRegister> _inputShifts = [];
        private readonly List<NumericOperation> _numbers = [];
        private readonly List<PidOperation> _pids = [];
        private readonly Dictionary<Guid, (Guid Scope, Tag Tag)> _tags = [];
        private readonly Dictionary<Guid, ushort> _systemSlots = [];

        public CompiledImage Build(int maximumBytes)
        {
            var mappings = program.Project.IoBindings.Where(binding => binding.Pin.HasValue).ToArray();
            if (mappings.Length > MaximumMappings)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumMappings} mapped pins.");
            foreach (var mapping in mappings)
                if (mapping.Function is not (IoPinFunction.DigitalInput or IoPinFunction.DigitalOutput))
                    throw new InvalidDataException($"The ESP32 firmware supports digital I/O only. Review the assignment for {mapping.Channel}.");

            foreach (var tag in program.Project.GlobalTags) AddTag(Guid.Empty, tag);
            foreach (var routine in program.Project.Routines)
            foreach (var tag in routine.PrivateTags)
                AddTag(routine.Id, tag);
            BuildCode(mappings);

            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("PLC1"u8);
            WriteGuid(writer, program.Project.Revision);
            writer.Write(Convert.FromHexString(program.Signature));
            writer.Write((ushort)_slots.Count);
            writer.Write((ushort)_references.Count);
            writer.Write((ushort)_code.Count);
            writer.Write((ushort)mappings.Length);
            foreach (var slot in _slots) WriteSlot(writer, slot);
            foreach (var reference in _references)
            {
                writer.Write(reference.Base);
                writer.Write(reference.Index);
                writer.Write(reference.Stride);
                writer.Write(reference.Count);
                writer.Write(reference.Bit);
            }
            var codeStart = stream.Position;
            foreach (var operation in _code)
            {
                writer.Write((byte)operation.Code);
                writer.Write(operation.Reference);
                WriteGuid(writer, operation.RoutineId);
                WriteGuid(writer, operation.RungId);
                WriteGuid(writer, operation.InstructionId);
            }
            var codeBytes = (int)(stream.Position - codeStart);
            foreach (var mapping in mappings) WriteMapping(writer, mapping);
            if (_shifts.Count != 0 || _numbers.Count != 0 || _inputShifts.Count != 0 || _pids.Count != 0)
            {
                writer.Write((ushort)_shifts.Count);
                foreach (var shift in _shifts) WriteShiftRegister(writer, shift);
            }
            if (_numbers.Count != 0 || _inputShifts.Count != 0 || _pids.Count != 0)
            {
                var arithmeticFlag = _numbers.Count != 0 && program.Project.Arithmetic == ArithmeticVersion.NearestEven ? NumericNearestEven : 0;
                writer.Write((ushort)(_numbers.Count | arithmeticFlag));
                foreach (var operation in _numbers)
                {
                    writer.Write(operation.Destination);
                    writer.Write((byte)operation.First.Kind);
                    writer.Write(operation.First.Payload);
                    writer.Write((byte)operation.Second.Kind);
                    writer.Write(operation.Second.Payload);
                }
            }
            if (_inputShifts.Count != 0 || _pids.Count != 0)
            {
                writer.Write((ushort)_inputShifts.Count);
                foreach (var shift in _inputShifts)
                {
                    writer.Write(shift.Destination);
                    writer.Write(shift.BitCount);
                    writer.Write(shift.SerialData);
                    writer.Write(shift.Clock);
                    writer.Write(shift.Load);
                    writer.Write(shift.ActiveLow ? (byte)1 : (byte)0);
                    writer.Write((byte)0);
                }
            }
            if (_pids.Count != 0)
            {
                writer.Write((ushort)_pids.Count);
                foreach (var operation in _pids)
                {
                    writer.Write(operation.Loop);
                    writer.Write(operation.PV);
                    writer.Write(operation.SP);
                    writer.Write(operation.CV);
                }
            }
            if (stream.Length > maximumBytes)
                throw new InvalidDataException($"The ESP32 program image is {stream.Length} bytes. The controller allows {maximumBytes}.");
            return new(stream.ToArray(), codeBytes, program.Instructions.Length, _code.Count, _slots.Count, _references.Count, mappings.Length);
        }

        private void AddTag(Guid scope, Tag tag)
        {
            _tags.Add(tag.Id, (scope, tag));
            Flatten(scope, tag, tag.Type, []);
        }

        private void Flatten(Guid scope, Tag tag, TypeUse type, List<ReferenceStep> path)
        {
            if (path.Count > MaximumSteps)
                throw new InvalidDataException($"{TagReferences.DisplayName(tag)} exceeds the ESP32 limit of {MaximumSteps} reference steps.");
            if (type.Length is int length)
            {
                if (length > MaximumSlots)
                    throw new InvalidDataException($"{TagReferences.DisplayName(tag)} exceeds the ESP32 array size limit of {MaximumSlots}.");
                for (var index = 0; index < length; index++)
                    Flatten(scope, tag, type.Element, [.. path, new IndexStep(index)]);
                return;
            }
            if (Catalog.Structure(program.Project, type.TypeId) is { } structure)
            {
                foreach (var field in structure.Members)
                    Flatten(scope, tag, field.Type, [.. path, new MemberStep(field.Id)]);
                return;
            }

            var scalar = Catalog.Scalar(type.TypeId)!;
            if (scalar.Id != Catalog.Bool && scalar.Id != Catalog.Dint && scalar.Id != Catalog.Real)
                throw new InvalidDataException($"The ESP32 does not support {scalar.Name} values in {TagReferences.DisplayName(tag)} yet.");
            if (_slots.Count >= MaximumSlots)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumSlots} scalar values, including array and structure members.");
            if (!LiveScalar.TryParse(scalar, tag.Value.AtPath(path)?.Scalar, out var initial))
                throw new InvalidDataException($"Invalid starting value for {TagReferences.DisplayName(tag)}.");
            var slotType = scalar.Id == Catalog.Bool ? SlotType.Boolean : scalar.Id == Catalog.Real ? SlotType.Real : SlotType.Dint;
            var value = slotType switch
            {
                SlotType.Boolean => initial.Boolean ? 1 : 0,
                SlotType.Real => BitConverter.SingleToInt32Bits(initial.Single),
                _ => (int)initial.Signed
            };
            if (tag.IoScope == IoDirection.Input && !program.Project.IoBindings.Any(binding => binding.GlobalTagId == tag.Id && binding.Pin.HasValue))
                value = 0;
            if (path.LastOrDefault() is MemberStep fieldStep && value < 0 && IsTimerTime(fieldStep.MemberId))
                throw new InvalidDataException($"Timer preset and accumulated values in {TagReferences.DisplayName(tag)} must be nonnegative.");
            _slots.Add(new(slotType, value, scope, tag.Id, [.. path]));
        }

        private void BuildCode(IoBinding[] mappings)
        {
            var branchDepth = 0;
            for (var offset = 0; offset < program.Code.Length;)
            {
                var op = (ScanOp)program.Code[offset++];
                if (_code.Count >= MaximumCode)
                    throw new InvalidDataException($"The ESP32 supports up to {MaximumCode} operations, including rung and branch boundaries.");
                if (op <= ScanOp.Join)
                {
                    if (op == ScanOp.Split && ++branchDepth > MaximumBranchDepth)
                        throw new InvalidDataException($"The ESP32 supports up to {MaximumBranchDepth} nested branches.");
                    if (op == ScanOp.Join) branchDepth--;
                    _code.Add(new(op, NoIndex, Guid.Empty, Guid.Empty, Guid.Empty));
                    continue;
                }

                var source = program.Instructions[BinaryPrimitives.ReadInt32LittleEndian(program.Code.AsSpan(offset))];
                offset += sizeof(int);
                try
                {
                    ushort reference;
                    if (op == ScanOp.ShiftRegisterOutput) reference = BuildShiftRegister(source.Instruction, mappings);
                    else if (op == ScanOp.ShiftRegisterInput) reference = BuildInputShiftRegister(source.Instruction, mappings);
                    else if (op == ScanOp.Pid) reference = BuildPid(source.Instruction);
                    else if (op is >= ScanOp.Add and <= ScanOp.Move or ScanOp.Limit)
                        reference = BuildNumber(op, NumericInstructions.Lower(source.Instruction));
                    else
                    {
                        var operand = Catalog.Instruction(source.Instruction.Definition)!.Operands[0];
                        var binding = source.Instruction.Operands[operand.Name];
                        if (operand.Access == OperandAccess.Instance)
                        {
                            var counter = op is ScanOp.CountUp or ScanOp.CountDown ||
                                op == ScanOp.Reset && TagReferences.Validate(program.Project, source.Routine, binding,
                                    new OperandDefinition(operand.Name, Catalog.CounterId, OperandAccess.Instance)) is null;
                            binding = binding.WithMember(counter ? Catalog.CounterPresetId : Catalog.TimerPresetId);
                        }
                        reference = AddReference(binding);
                    }
                    _code.Add(new(op, reference, source.Routine.Id, source.Rung.Id, source.Instruction.Id));
                }
                catch (InvalidDataException exception)
                {
                    throw new InvalidDataException($"{source.Routine.Name}, rung {source.Routine.Rungs.IndexOf(source.Rung) + 1}. {exception.Message}",
                        exception);
                }
            }
        }

        private ushort BuildPid(Instruction instruction)
        {
            var index = (ushort)_pids.Count;
            _pids.Add(new(AddReference(instruction.Operands[PidLoop.Loop].WithMember(Catalog.PidKpId)),
                AddReference(instruction.Operands[PidLoop.PV]), AddReference(instruction.Operands[PidLoop.SP]),
                AddReference(instruction.Operands[PidLoop.CV])));
            return index;
        }

        private ushort AddDintReference(OperandBinding binding)
        {
            var index = AddReference(binding);
            if (_slots[_references[index].Base].Type != SlotType.Dint)
                throw new InvalidDataException("ESP32 VM math and compare instructions require DINT tag operands.");
            return index;
        }

        private ushort BuildNumber(ScanOp op, Instruction instruction)
        {
            var operands = Catalog.Instruction(instruction.Definition)!.Operands;
            var destination = op is >= ScanOp.Equal and <= ScanOp.LessOrEqual or ScanOp.Limit
                ? NoIndex : AddDintReference(instruction.Operands[operands[^1].Name]);
            var firstBinding = instruction.Operands[operands[0].Name];
            var secondBinding = op == ScanOp.Move ? null : instruction.Operands[operands[1].Name];
            var first = BuildNumberOperand(firstBinding);
            var second = secondBinding is null ? new Number(NumberKind.Absent, 0) : BuildNumberOperand(secondBinding);
            if (destination != NoIndex && (first.Kind == NumberKind.Decimal && IsWideInteger(second) ||
                second.Kind == NumberKind.Decimal && IsWideInteger(first)))
                (first, second) = FoldWideFraction(op, firstBinding.Literal!, secondBinding!.Literal!);
            if (_numbers.Count + (op == ScanOp.Limit ? 2 : 1) > MaximumCode)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumCode} numeric operand records. LIM uses two.");
            var index = (ushort)_numbers.Count;
            _numbers.Add(new(destination, first, second));
            // LIM uses the next record for its third source to preserve the existing numeric table format.
            if (op == ScanOp.Limit)
                _numbers.Add(new(NoIndex, BuildNumberOperand(instruction.Operands[operands[2].Name]), new(NumberKind.Absent, 0)));
            return index;
        }

        private Number BuildNumberOperand(OperandBinding binding)
        {
            if (binding.Literal is not { } literal) return new(NumberKind.Tag, AddDintReference(binding));
            var number = NumericValue.FromLiteral(literal, program.Project.Arithmetic);
            if (number.Decimal is { } fraction)
                return new(NumberKind.Decimal, ((ulong)(uint)fraction.Denominator << 32) | unchecked((uint)(int)fraction.Numerator));
            return number.Real is double real ? new(NumberKind.Real, BitConverter.DoubleToUInt64Bits(real)) :
                EncodeInteger(number.Integer);
        }

        private static bool IsWideInteger(Number number) => number.Kind switch
        {
            NumberKind.Nonnegative => number.Payload > int.MaxValue,
            NumberKind.Negative => number.Payload > (ulong)int.MaxValue + 1,
            _ => false
        };

        private static Number EncodeInteger(BigInteger integer) =>
            new(integer.Sign < 0 ? NumberKind.Negative : NumberKind.Nonnegative, (ulong)BigInteger.Abs(integer));

        private static (Number First, Number Second) FoldWideFraction(ScanOp op, string left, string right)
        {
            const ArithmeticVersion arithmetic = ArithmeticVersion.NearestEven;
            var first = NumericValue.FromLiteral(left, arithmetic);
            var second = NumericValue.FromLiteral(right, arithmetic);
            var zero = new Number(NumberKind.Nonnegative, 0);
            if (op == ScanOp.Divide && second.IsZero) return (zero, zero);

            // These constant-only expressions can exceed the firmware's signed 64-bit intermediates.
            // Keep the original opcode, with neutral operands that reproduce its result or range fault.
            var dint = Catalog.Scalar(Catalog.Dint)!;
            var value = NumericInstructions.Calculate(op, first, second, dint).FormatFor(dint, arithmetic);
            var result = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                ? EncodeInteger(integer) : new Number(NumberKind.Nonnegative, (ulong)int.MaxValue + 1);
            return (result, op is ScanOp.Multiply or ScanOp.Divide ? new Number(NumberKind.Nonnegative, 1) : zero);
        }

        private ushort AddReference(OperandBinding binding)
        {
            var address = BuildAddress(binding);
            var index = _references.IndexOf(address);
            if (index >= 0) return (ushort)index;
            if (_references.Count >= MaximumReferences)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumReferences} distinct operand references.");
            index = _references.Count;
            _references.Add(address);
            return (ushort)index;
        }

        private ushort BuildShiftRegister(Instruction instruction, IoBinding[] mappings)
        {
            if (_shifts.Count >= MaximumShiftRegisters)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumShiftRegisters} shift registers.");
            if (!ShiftRegisterOutput.TryGetBitCount(instruction, out var count))
                throw new InvalidDataException("SRO needs a whole-number bit count from 1 to 32.");

            var data = AddReference(instruction.Operands[ShiftRegisterOutput.Data]);
            var index = (ushort)_shifts.Count;
            _shifts.Add(new(data, (byte)count, Signal(ShiftRegisterOutput.SerialData), Signal(ShiftRegisterOutput.Clock),
                Signal(ShiftRegisterOutput.Latch), Signal(ShiftRegisterOutput.OutputEnable), ShiftRegisterOutput.Settings(instruction)));
            return index;

            byte Signal(string name)
            {
                if (!instruction.Operands.TryGetValue(name, out var binding)) return WholeValue;
                var mapping = Array.FindIndex(mappings, candidate => candidate.GlobalTagId == binding.TagId);
                if (mapping < 0) throw new InvalidDataException($"SRO {name} needs a mapped digital output.");
                return (byte)mapping;
            }
        }

        private static void WriteShiftRegister(BinaryWriter writer, ShiftRegister shift)
        {
            writer.Write(shift.Data);
            writer.Write(shift.BitCount);
            writer.Write(shift.SerialData);
            writer.Write(shift.Clock);
            writer.Write(shift.Latch);
            writer.Write(shift.Enable);
            var flags = (shift.Settings.ActiveLow ? 1 : 0) | (shift.Settings.HoldOnStop ? 2 : 0) | (shift.Settings.HoldOnFault ? 4 : 0);
            writer.Write((byte)flags);
            writer.Write(shift.Settings.StopValue);
            writer.Write(shift.Settings.FaultValue);
        }

        private ushort BuildInputShiftRegister(Instruction instruction, IoBinding[] mappings)
        {
            if (_inputShifts.Count >= MaximumShiftRegisters)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumShiftRegisters} SRI instructions.");
            if (!ShiftRegisterInput.TryGetBitCount(instruction, out var count))
                throw new InvalidDataException("SRI needs a whole-number bit count from 1 to 32.");

            var destination = AddReference(instruction.Operands[ShiftRegisterInput.Destination]);
            var index = (ushort)_inputShifts.Count;
            _inputShifts.Add(new(destination, (byte)count, Signal(ShiftRegisterInput.SerialData), Signal(ShiftRegisterInput.Clock),
                Signal(ShiftRegisterInput.Load), ShiftRegisterInput.ActiveLow(instruction)));
            return index;

            byte Signal(string name)
            {
                var binding = instruction.Operands[name];
                var mapping = Array.FindIndex(mappings, candidate => candidate.GlobalTagId == binding.TagId);
                if (mapping < 0) throw new InvalidDataException($"SRI {name} needs a mapped digital I/O tag.");
                return (byte)mapping;
            }
        }

        private Address BuildAddress(OperandBinding binding)
        {
            if (binding.Steps.Count > MaximumSteps)
                throw new InvalidDataException($"The ESP32 supports up to {MaximumSteps} reference steps.");
            if (SystemMember(binding) is Guid systemMember) return BuildSystemAddress(binding, systemMember);
            if (binding.TagId == Catalog.SystemTag.Id)
                throw new InvalidDataException("Select a scalar System value or a bit of System.ScanTime.");
            if (!_tags.TryGetValue(binding.TagId, out var tagged))
                throw new InvalidDataException("The operand tag could not be found in the ESP32 program.");
            var type = tagged.Tag.Type;
            var path = new List<ReferenceStep>();
            var index = NoIndex;
            var dynamicStep = -1;
            ushort count = 1;
            var bit = WholeValue;
            foreach (var step in binding.Steps)
            {
                switch (step)
                {
                    case MemberStep member:
                        type = Catalog.Structure(program.Project, type.TypeId)!.Members.Single(field => field.Id == member.MemberId).Type;
                        path.Add(member);
                        break;
                    case IndexStep arrayIndex:
                        if (arrayIndex.IndexTagId is Guid indexTagId)
                        {
                            if (dynamicStep >= 0)
                                throw new InvalidDataException("The ESP32 supports one variable index per operand.");
                            var indexTag = _tags[indexTagId];
                            index = FindSlot(indexTag.Scope, indexTagId, []);
                            count = (ushort)type.Length!.Value;
                            dynamicStep = path.Count;
                            path.Add(new IndexStep(0));
                        }
                        else path.Add(arrayIndex);
                        type = type.Element;
                        break;
                    case BitStep bitStep:
                        bit = (byte)bitStep.Bit;
                        break;
                }
            }
            var first = FindSlot(tagged.Scope, binding.TagId, path);
            ushort stride = 0;
            if (dynamicStep >= 0)
            {
                stride = 1;
                if (count > 1)
                {
                    path[dynamicStep] = new IndexStep(1);
                    stride = (ushort)(FindSlot(tagged.Scope, binding.TagId, path) - first);
                }
            }
            return new(first, index, stride, count, bit);
        }

        private Address BuildSystemAddress(OperandBinding binding, Guid member)
        {
            var bit = binding.Steps[^1] is BitStep step ? (byte)step.Bit : WholeValue;
            if (!_systemSlots.TryGetValue(member, out var slot))
            {
                if (_slots.Count >= MaximumSlots)
                    throw new InvalidDataException($"The ESP32 supports up to {MaximumSlots} scalar values, including System values used in the ladder.");
                slot = (ushort)_slots.Count;
                var type = member == Catalog.ScanTimeId ? SlotType.Dint : SlotType.Boolean;
                var path = bit == WholeValue ? binding.Steps.ToArray() : binding.Steps.SkipLast(1).ToArray();
                _slots.Add(new(type, 0, Guid.Empty, Catalog.SystemTag.Id, path));
                _systemSlots.Add(member, slot);
            }
            return new(slot, NoIndex, 0, 1, bit);
        }

        private ushort FindSlot(Guid scope, Guid tagId, IReadOnlyList<ReferenceStep> path)
        {
            var index = _slots.FindIndex(slot => slot.Scope == scope && slot.TagId == tagId && slot.Steps.SequenceEqual(path));
            return index >= 0 ? (ushort)index : throw new InvalidDataException("The reference does not select an ESP32 scalar value.");
        }

        private void WriteMapping(BinaryWriter writer, IoBinding mapping)
        {
            var settings = mapping.Settings ?? new IoPinSettings();
            var input = mapping.Function == IoPinFunction.DigitalInput;
            writer.Write(FindSlot(Guid.Empty, mapping.GlobalTagId, []));
            writer.Write((byte)mapping.Pin!.Value);
            writer.Write(input ? (byte)1 : (byte)2);
            writer.Write((byte)(settings.ActiveLow ? 1 : 0));
            writer.Write(input ? (byte)settings.Pull : (byte)0);
            writer.Write(input ? (uint)settings.OnDebounceMs : 0u);
            writer.Write(input ? (uint)settings.OffDebounceMs : 0u);
            writer.Write(input ? (byte)0 : OutputBehavior(settings.Stop));
            writer.Write(input ? (byte)0 : OutputBehavior(settings.Fault));
        }

        private static void WriteSlot(BinaryWriter writer, Slot slot)
        {
            writer.Write((byte)slot.Type);
            writer.Write((byte)slot.Steps.Length);
            writer.Write(slot.Initial);
            WriteGuid(writer, slot.Scope);
            WriteGuid(writer, slot.TagId);
            foreach (var step in slot.Steps)
            {
                if (step is MemberStep member)
                {
                    writer.Write((byte)0);
                    WriteGuid(writer, member.MemberId);
                }
                else if (step is IndexStep { Index: int index })
                {
                    writer.Write((byte)1);
                    writer.Write((uint)index);
                }
            }
        }
    }

    private static bool IsTimerTime(Guid id) => id == Catalog.TimerPresetId || id == Catalog.TimerAccumulatedId;
    private static byte OutputBehavior(IoOutputBehavior behavior) => behavior.HoldLast ? (byte)2 : (byte)behavior.Value;
    private static void WriteGuid(BinaryWriter writer, Guid id) => writer.Write(id.ToByteArray(bigEndian: true));
}
