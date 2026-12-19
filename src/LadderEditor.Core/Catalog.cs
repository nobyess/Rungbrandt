namespace LadderEditor.Core;

public enum ValueKind { Boolean, SignedInteger, UnsignedInteger, Real, Structure }
public enum OperandAccess { Read, Write, Instance }
public sealed record ScalarType(Guid Id, string Name, ValueKind Kind, int Bits);
public sealed record OperandDefinition(string Name, Guid TypeId, OperandAccess Access, bool Numeric = false,
    bool LiteralOnly = false, bool Optional = false, bool DirectTag = false, bool UnmappedTag = false,
    Guid? AlternateTypeId = null, bool IntegerOnly = false, int MaxArrayLength = 0, bool DintLiteral = false,
    bool AllowDirectBit = false)
{
    public bool WholeArray => MaxArrayLength > 0;
    public bool AllowsLiteral => (Numeric || LiteralOnly || DintLiteral) && Access == OperandAccess.Read;
}
public sealed record InstructionDefinition(string Name, string Description, bool Output, params OperandDefinition[] Operands)
{
    public bool HasInstance => Operands.Any(operand => operand.Access == OperandAccess.Instance);
    public bool HasOperandRows => Operands.Length > 1 || Operands.Any(operand => operand.Numeric);
    public OperandDefinition? BooleanOperand => Operands.Length == 1 && Operands[0].TypeId == Catalog.Bool ? Operands[0] : null;
    public bool IsCoil => Output && BooleanOperand is not null;
    public bool IsMomentaryButton => Name == MomentaryButton.Name;
    public bool IsMaintainedSwitch => Name == MaintainedSwitch.Name;
    public bool IsLadderControl => IsMomentaryButton || IsMaintainedSwitch;
    public OperandDefinition? TimerOperand => Operands.FirstOrDefault(operand =>
        operand.Access == OperandAccess.Instance && operand.TypeId == Catalog.TimerId && operand.AlternateTypeId is null);
    public OperandDefinition? CounterOperand => Operands.FirstOrDefault(operand =>
        operand.Access == OperandAccess.Instance && operand.TypeId == Catalog.CounterId);
}

public static class Catalog
{
    private static Guid Id(int number) => new(number, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public static Guid Bool => Id(1);
    public static Guid Dint => Id(4);
    public static Guid Udint => Id(8);
    public static Guid Real => Id(10);
    public static Guid TimerId => Id(20);
    public static Guid TimerPresetId => Id(30);
    public static Guid TimerAccumulatedId => Id(31);
    public static Guid TimerEnabledId => Id(32);
    public static Guid TimerTimingId => Id(33);
    public static Guid TimerDoneId => Id(34);
    public static Guid SystemId => Id(21);
    public static Guid FirstScanId => Id(35);
    public static Guid SystemTimersId => Id(36);
    public static Guid OneSecondId => Id(37);
    public static Guid OneMinuteId => Id(38);
    public static Guid ScanTimeId => Id(39);
    public static Guid OnTimeId => Id(84);
    public static Guid CounterId => Id(24);
    public static Guid CounterPresetId => Id(40);
    public static Guid CounterAccumulatedId => Id(41);
    public static Guid CounterCountUpId => Id(42);
    public static Guid CounterCountDownId => Id(43);
    public static Guid CounterDoneId => Id(44);
    public static Guid CounterOverflowId => Id(45);
    public static Guid CounterUnderflowId => Id(46);
    public static Guid PidLoopId => Id(25);
    public static Guid PidKpId => Id(50);
    public static Guid PidKiId => Id(51);
    public static Guid PidKdId => Id(52);
    public static Guid PidOutputMinId => Id(53);
    public static Guid PidOutputMaxId => Id(54);
    public static Guid PidReverseActingId => Id(55);
    public static Guid PidAutoId => Id(56);
    public static Guid PidManualOutputId => Id(57);
    public static Guid PidErrorId => Id(58);
    public static Guid PidIntegralId => Id(59);
    public static Guid SequencerId => Id(26);
    public static Guid SeqStepId => Id(60);
    public static Guid SeqBackId => Id(61);
    public static Guid SeqResetId => Id(62);
    public static Guid SeqOutputId => Id(63);
    public static Guid SeqPositionId => Id(64);
    public static Guid SeqEnabledId => Id(65);
    public static Guid SeqDoneId => Id(66);
    public static Guid SeqHomeId => Id(67);
    public static Guid LeadLagId => Id(27);
    public static Guid LeadLagUnitId => Id(28);
    public static Guid LlDemandId => Id(70);
    public static Guid LlRunningId => Id(71);
    public static Guid LlAvailableId => Id(72);
    public static Guid LlLeadIndexId => Id(73);
    public static Guid LlRotateId => Id(74);
    public static Guid LlResetId => Id(75);
    public static Guid LlInsufficientId => Id(76);
    public static Guid LlSatisfiedId => Id(77);
    public static Guid LlReadyId => Id(78);
    public static Guid LlFeedbackId => Id(79);
    public static Guid LlCommandId => Id(80);
    public static Guid LlLeadId => Id(81);
    public static Guid LlFailedId => Id(82);
    public static Guid LlRuntimeId => Id(83);

    public static IReadOnlyList<ScalarType> Scalars { get; } =
    [
        new(Bool, "BOOL", ValueKind.Boolean, 1),
        new(Id(2), "SINT", ValueKind.SignedInteger, 8),
        new(Id(3), "INT", ValueKind.SignedInteger, 16),
        new(Dint, "DINT", ValueKind.SignedInteger, 32),
        new(Id(5), "LINT", ValueKind.SignedInteger, 64),
        new(Id(6), "USINT", ValueKind.UnsignedInteger, 8),
        new(Id(7), "UINT", ValueKind.UnsignedInteger, 16),
        new(Udint, "UDINT", ValueKind.UnsignedInteger, 32),
        new(Id(9), "ULINT", ValueKind.UnsignedInteger, 64),
        new(Real, "REAL", ValueKind.Real, 32),
        new(Id(11), "LREAL", ValueKind.Real, 64)
    ];

    private static TypeMember Member(int id, string name, Guid type, string description) =>
        new() { Id = Id(id), Name = name, Type = new(type), Description = description, ReadOnly = true };

    public static IReadOnlyList<DataType> BuiltInStructures { get; } =
    [
        new()
        {
            Id = TimerId, Name = "TIMER",
            Members =
            [
                new() { Id = TimerPresetId, Name = "PRE", Type = new(Dint), Description = "Preset time in milliseconds" },
                new() { Id = TimerAccumulatedId, Name = "ACC", Type = new(Dint), Description = "Accumulated time in milliseconds", ReadOnly = true },
                Member(32, "EN", Bool, "Enabled"),
                Member(33, "TT", Bool, "Timing"),
                Member(34, "DN", Bool, "Done")
            ]
        },
        new()
        {
            Id = CounterId, Name = "COUNTER",
            Members =
            [
                new() { Id = CounterPresetId, Name = "PRE", Type = new(Dint), Description = "Preset count" },
                new() { Id = CounterAccumulatedId, Name = "ACC", Type = new(Dint), Description = "Accumulated count", ReadOnly = true },
                Member(42, "CU", Bool, "Count-up rung state"),
                Member(43, "CD", Bool, "Count-down rung state"),
                Member(44, "DN", Bool, "Count has reached the preset"),
                Member(45, "OV", Bool, "Count-up overflow"),
                Member(46, "UN", Bool, "Count-down underflow")
            ]
        },
        new()
        {
            Id = PidLoopId, Name = PidLoop.TypeName,
            Members =
            [
                new() { Id = PidKpId, Name = "Kp", Type = new(Real), Description = "Proportional gain" },
                new() { Id = PidKiId, Name = "Ki", Type = new(Real), Description = "Integral gain per second" },
                new() { Id = PidKdId, Name = "Kd", Type = new(Real), Description = "Derivative gain in seconds" },
                new() { Id = PidOutputMinId, Name = "OutputMin", Type = new(Real), Description = "Minimum CV" },
                new() { Id = PidOutputMaxId, Name = "OutputMax", Type = new(Real), Description = "Maximum CV" },
                new() { Id = PidReverseActingId, Name = "ReverseActing", Type = new(Bool), Description = "Increase the output when the process value falls" },
                new() { Id = PidAutoId, Name = "Auto", Type = new(Bool), Description = "Enable automatic control" },
                new() { Id = PidManualOutputId, Name = "ManualOutput", Type = new(Real), Description = "CV request in manual mode" },
                Member(58, "Error", Real, "Setpoint minus the measured value at the last sample"),
                Member(59, "Integral", Real, "Integral contribution at the last sample")
            ]
        },
        new()
        {
            Id = SequencerId, Name = Sequencer.TypeName,
            Members =
            [
                new() { Id = SeqStepId, Name = "Step", Type = new(Bool), Description = "Advance one step on a rising edge" },
                new() { Id = SeqBackId, Name = "Back", Type = new(Bool), Description = "Go back one step on a rising edge" },
                new() { Id = SeqResetId, Name = "Reset", Type = new(Bool), Description = "Return to step 1, even when disabled" },
                Member(63, "Output", Dint, "One active bit per step, starting at bit 0"),
                Member(64, "POS", Dint, "Current step number, starting at 1"),
                Member(65, "EN", Bool, "Sequencer rung is enabled"),
                Member(66, "DN", Bool, "Last step is active"),
                Member(67, "Home", Bool, "First step is active")
            ]
        },
        new()
        {
            Id = LeadLagId, Name = LeadLag.TypeName,
            Members =
            [
                new() { Id = LlDemandId, Name = "Demand", Type = new(Dint), Description = "Units requested when the Demand operand is empty" },
                Member(71, "Running", Dint, "Units reporting run feedback"),
                Member(72, "Available", Dint, "Ready units without a latched failure"),
                Member(73, "LeadIndex", Dint, "Zero-based index of the lead unit, or -1 if none is available"),
                new() { Id = LlRotateId, Name = "Rotate", Type = new(Bool), Description = "Advance the lead on a rising edge in Cyclic or Manual mode" },
                new() { Id = LlResetId, Name = "Reset", Type = new(Bool), Description = "Clear unit failures on a rising edge" },
                Member(76, "Insufficient", Bool, "Demand exceeds available units"),
                Member(77, "Satisfied", Bool, "Commands and feedback match demand")
            ]
        },
        new()
        {
            Id = LeadLagUnitId, Name = LeadLag.UnitTypeName,
            Members =
            [
                new() { Id = LlReadyId, Name = "Ready", Type = new(Bool), Description = "Unit is permitted to run" },
                new() { Id = LlFeedbackId, Name = "Feedback", Type = new(Bool), Description = "Unit reports that it is running" },
                Member(80, "Command", Bool, "Run request from the controller"),
                Member(81, "Lead", Bool, "This unit is the current lead"),
                Member(82, "Failed", Bool, "Run feedback timed out. Latched until reset"),
                Member(83, "Runtime", Dint, "Seconds of run feedback")
            ]
        },
        new()
        {
            Id = SystemId, Name = "SYSTEM",
            Members =
            [
                Member(35, "FirstScan", Bool, "First normal scan in Run"),
                Member(36, "Timers", Id(22), "Elapsed-time pulses"),
                Member(39, "ScanTime", Dint, "Last completed scan execution time in microseconds"),
                Member(84, "OnTime", Udint, "Milliseconds since startup, including Stop and Fault. Wraps every 49.7 days.")
            ]
        },
        new()
        {
            Id = Id(22), Name = "SYSTEM_TIMERS",
            Members =
            [
                Member(37, "OneSecond", Bool, "A one-scan pulse at each elapsed second"),
                Member(38, "OneMinute", Bool, "A one-scan pulse at each elapsed minute")
            ]
        }
    ];

    public static Tag SystemTag { get; } = new()
    {
        Id = Id(23), Name = "System", Type = new(SystemId), Description = "Read-only controller and scan values"
    };

    public static bool IsOnTime(OperandBinding binding) => binding.TagId == SystemTag.Id &&
        binding.Steps is [MemberStep field, ..] && field.MemberId == OnTimeId;

    internal static bool UsesOnTime(LadderProject project) => IoConfiguration.Instructions(project)
        .Any(instruction => instruction.Operands.Values.Any(IsOnTime));

    public static IReadOnlyList<InstructionDefinition> Instructions { get; } =
    [
        new("XIC", "Examine if closed", false, new OperandDefinition("Tag", Bool, OperandAccess.Read)),
        new("XIO", "Examine if open", false, new OperandDefinition("Tag", Bool, OperandAccess.Read)),
        new("ONS", "One shot on a rising edge", false, new OperandDefinition("Storage", Bool, OperandAccess.Write)),
        new("OSF", "One shot on a falling edge", true,
            new OperandDefinition("Storage", Bool, OperandAccess.Write),
            new OperandDefinition("Output", Bool, OperandAccess.Write)),
        new("OTE", "Output energize", true, new OperandDefinition("Tag", Bool, OperandAccess.Write)),
        new("OTL", "Output latch", true, new OperandDefinition("Tag", Bool, OperandAccess.Write)),
        new("OTU", "Output unlatch", true, new OperandDefinition("Tag", Bool, OperandAccess.Write)),
        new("TOG", "Toggle bit on a rising edge", true, new OperandDefinition("Tag", Bool, OperandAccess.Write)),
        new(MomentaryButton.Name, "Momentary button and normally open contact", false, LadderControlTag()),
        new(MaintainedSwitch.Name, "Maintained switch and normally open contact", false, LadderControlTag(allowDirectBit: true)),
        new("TON", "On-delay timer", true, new OperandDefinition("Timer", TimerId, OperandAccess.Instance)),
        new("TOFF", "Off-delay timer", true, new OperandDefinition("Timer", TimerId, OperandAccess.Instance)),
        new("RTO", "Retentive on-delay timer", true, new OperandDefinition("Timer", TimerId, OperandAccess.Instance)),
        new("CTU", "Count up on a rising edge", true, new OperandDefinition("Counter", CounterId, OperandAccess.Instance)),
        new("CTD", "Count down on a rising edge", true, new OperandDefinition("Counter", CounterId, OperandAccess.Instance)),
        new("RES", "Reset a timer or counter", true,
            new OperandDefinition("Instance", TimerId, OperandAccess.Instance, AlternateTypeId: CounterId)),
        new(Sequencer.Name, "Step sequencer with one active output bit", true,
            new OperandDefinition(Sequencer.Instance, SequencerId, OperandAccess.Instance, DirectTag: true)),
        new(LeadLag.Name, "Lead-lag controller", true,
            new OperandDefinition(LeadLag.Controller, LeadLagId, OperandAccess.Instance, DirectTag: true),
            new OperandDefinition(LeadLag.Units, LeadLagUnitId, OperandAccess.Instance, DirectTag: true, MaxArrayLength: LeadLag.MaximumUnits),
            new OperandDefinition(LeadLag.Demand, Dint, OperandAccess.Read, Optional: true, DintLiteral: true)),
        new("HYS", "Switch at two thresholds and hold the output between them", true,
            Number("Input"), Number("High"), Number("Low"), new OperandDefinition("Output", Bool, OperandAccess.Write)),
        new(PidLoop.Name, "Sampled PID control on a rising rung edge", true,
            new OperandDefinition(PidLoop.Loop, PidLoopId, OperandAccess.Instance, DirectTag: true),
            new OperandDefinition(PidLoop.PV, Real, OperandAccess.Read),
            new OperandDefinition(PidLoop.SP, Real, OperandAccess.Read),
            new OperandDefinition(PidLoop.CV, Real, OperandAccess.Write)),
        new(ShiftRegisterOutput.Name, "Shift Register Output", true,
            new OperandDefinition(ShiftRegisterOutput.Data, Dint, OperandAccess.Read),
            new OperandDefinition(ShiftRegisterOutput.BitCount, Dint, OperandAccess.Read, LiteralOnly: true),
            ShiftSignal(ShiftRegisterOutput.SerialData), ShiftSignal(ShiftRegisterOutput.Clock),
            ShiftSignal(ShiftRegisterOutput.Latch), ShiftSignal(ShiftRegisterOutput.OutputEnable, optional: true)),
        new(ShiftRegisterInput.Name, "Shift Register Input", true,
            new OperandDefinition(ShiftRegisterInput.Destination, Dint, OperandAccess.Write),
            new OperandDefinition(ShiftRegisterInput.BitCount, Dint, OperandAccess.Read, LiteralOnly: true),
            new OperandDefinition(ShiftRegisterInput.SerialData, Bool, OperandAccess.Read, DirectTag: true),
            ShiftSignal(ShiftRegisterInput.Clock), ShiftSignal(ShiftRegisterInput.Load)),
        new("MOV", "Move numeric value", true, Number("Source"), Destination()),
        new("CLR", "Clear numeric value to zero", true, Destination()),
        new(BitInstructions.PopCount, "Count the set bits in an integer", true, Integer("Source"), Integer("Destination", OperandAccess.Write)),
        new(BitInstructions.ShiftLeft, "Shift integer bits left with zero fill", true,
            Integer("Source"), Integer("Count"), Integer("Destination", OperandAccess.Write)),
        new(BitInstructions.ShiftRight, "Shift integer bits right with zero fill", true,
            Integer("Source"), Integer("Count"), Integer("Destination", OperandAccess.Write)),
        BitwiseBinary(BitInstructions.And, "Set bits that are set in both integer sources"),
        BitwiseBinary(BitInstructions.Or, "Set bits that are set in either integer source"),
        BitwiseBinary(BitInstructions.Xor, "Set bits that differ between the integer sources"),
        new(BitInstructions.Not, "Invert each bit in an integer", true,
            Integer("Source"), Integer("Destination", OperandAccess.Write)),
        Math("ADD", "Add"),
        Math("SUB", "Subtract"),
        Math("MUL", "Multiply"),
        Math("DIV", "Divide"),
        Math("MOD", "Modulo (remainder after division)"),
        new("ABS", "Absolute value", true, Number("Source"), Destination()),
        Math("MIN", "Select the smaller value"),
        Math("MAX", "Select the larger value"),
        new("CLAMP", "Keep a value within an inclusive range", true,
            Number("Input"), Number("Low Limit"), Number("High Limit"), Destination()),
        new("SCP", "Scale with parameters", true, Number("Input"), Number("Input Min"), Number("Input Max"),
            Number("Scaled Min"), Number("Scaled Max"), Destination()),
        Compare("EQU", "Equal"),
        Compare("NEQ", "Not equal"),
        Compare("GRT", "Greater than"),
        Compare("LES", "Less than"),
        Compare("GEQ", "Greater than or equal"),
        Compare("LEQ", "Less than or equal"),
        new("LIM", "Test whether a value is within limits", false, Number("Low Limit"), Number("Test"), Number("High Limit"))
    ];

    private static InstructionDefinition Math(string name, string description) =>
        new(name, description, true, Number("Source A"), Number("Source B"), Destination());

    private static InstructionDefinition Compare(string name, string description) =>
        new(name, description, false, Number("Source A"), Number("Source B"));

    private static InstructionDefinition BitwiseBinary(string name, string description) =>
        new(name, description, true, Integer("Source A"), Integer("Source B"), Integer("Destination", OperandAccess.Write));

    private static OperandDefinition Number(string name) => new(name, Dint, OperandAccess.Read, Numeric: true);
    private static OperandDefinition Destination() => new("Destination", Dint, OperandAccess.Write, Numeric: true);
    private static OperandDefinition Integer(string name, OperandAccess access = OperandAccess.Read) =>
        new(name, Dint, access, Numeric: true, IntegerOnly: true);
    private static OperandDefinition LadderControlTag(bool allowDirectBit = false) =>
        new(MomentaryButton.Tag, Bool, OperandAccess.Write, DirectTag: true, UnmappedTag: true, AllowDirectBit: allowDirectBit);
    private static OperandDefinition ShiftSignal(string name, bool optional = false) =>
        new(name, Bool, OperandAccess.Write, Optional: optional, DirectTag: true);

    public static InstructionDefinition? Instruction(string name) => Instructions.FirstOrDefault(i => i.Name == name);
    public static ScalarType? Scalar(Guid id) => Scalars.FirstOrDefault(t => t.Id == id);
    public static DataType? Structure(LadderProject project, Guid id) =>
        BuiltInStructures.Concat(project.CustomTypes).FirstOrDefault(t => t.Id == id);

    public static string TypeName(LadderProject project, TypeUse type)
    {
        var name = Scalar(type.TypeId)?.Name ?? Structure(project, type.TypeId)?.Name ?? "Missing type";
        if (type.TypeId != CounterId && name.Equals("COUNTER", StringComparison.OrdinalIgnoreCase))
            name += " (Custom)";
        else if (type.TypeId != PidLoopId && name.Equals(PidLoop.TypeName, StringComparison.OrdinalIgnoreCase))
            name += " (Custom)";
        else if (type.TypeId != SequencerId && name.Equals(Sequencer.TypeName, StringComparison.OrdinalIgnoreCase))
            name += " (Custom)";
        else if (type.TypeId != LeadLagId && name.Equals(LeadLag.TypeName, StringComparison.OrdinalIgnoreCase) ||
                 type.TypeId != LeadLagUnitId && name.Equals(LeadLag.UnitTypeName, StringComparison.OrdinalIgnoreCase))
            name += " (Custom)";
        return type.Length is int length ? $"{name}[{length}]" : name;
    }

    public static bool IsInteger(ScalarType? type) => type?.Kind is ValueKind.SignedInteger or ValueKind.UnsignedInteger;
    public static bool IsNumeric(ScalarType? type) => IsInteger(type) || type?.Kind == ValueKind.Real;

    public static (decimal Minimum, decimal Maximum)? IntegerRange(ScalarType? type)
    {
        if (type?.Kind == ValueKind.SignedInteger)
        {
            var minimum = SignedMinimum(type.Bits);
            return (minimum, ~minimum);
        }
        return type?.Kind == ValueKind.UnsignedInteger ? (0, UnsignedMaximum(type.Bits)) : null;
    }

    internal static long SignedMinimum(int bits) => bits == 64 ? long.MinValue : -(1L << (bits - 1));

    internal static ulong UnsignedMaximum(int bits) => bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;

    public static string ScalarValue(ScalarType type, TagValue? value) =>
        string.IsNullOrWhiteSpace(value?.Scalar) ? (type.Kind == ValueKind.Boolean ? "false" : "0") : value.Scalar.Trim();

    public static bool TryNormalizeValue(ScalarType type, string text, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!LiveScalar.TryParse(type, text, out var value)) return false;
        normalized = value.ToString();
        return true;
    }
}
