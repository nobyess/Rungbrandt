namespace LadderEditor.Core;

internal enum ScanOp : byte
{
    Rung = 1, Split, ParallelPath, Join, ExamineClosed, ExamineOpen, Energize, OnDelay, OffDelay, Latch, Unlatch,
    OneShot, Add, Subtract, Multiply, Divide, Equal, NotEqual, Greater, Less, GreaterOrEqual, LessOrEqual, Move,
    ShiftRegisterOutput, Toggle, MomentaryButton, ShiftRegisterInput,
    CountUp, CountDown, Reset, RetentiveOnDelay, Limit, Pid, PopCount, ShiftLeft, ShiftRight,
    BitAnd, BitOr, BitXor, BitNot, OneShotFalling, Modulo, Absolute, Scale, Sequencer, LeadLag,
    Minimum, Maximum, Clamp, Hysteresis
}

internal sealed record ScanInstruction(Routine Routine, Rung Rung, Instruction Instruction,
    SimulatedShiftRegister? ShiftRegister, SimulatedShiftRegisterInput? ShiftInput, SimulatedSequencer? Sequence,
    SimulatedLeadLag? LeadLag);

internal sealed class SimulatorProgram
{
    private SimulatorProgram(LadderProject project, byte[] code, ScanInstruction[] instructions)
    {
        Project = project;
        Signature = ProjectFile.ProgramSignature(project);
        Code = code;
        Instructions = instructions;
        ShiftRegisters = instructions.Where(source => source.ShiftRegister is not null)
            .ToDictionary(source => source.Instruction.Id, source => source.ShiftRegister!);
        ShiftInputs = instructions.Select(source => source.ShiftInput).OfType<SimulatedShiftRegisterInput>().ToArray();
        Sequencers = instructions.Select(source => source.Sequence).OfType<SimulatedSequencer>()
            .ToDictionary(sequence => sequence.InstanceId);
        LeadLags = instructions.Select(source => source.LeadLag).OfType<SimulatedLeadLag>()
            .ToDictionary(controller => controller.Ownership);
        ShiftSignalTags = ShiftRegisters.Values.SelectMany(register => register.SignalTags)
            .Concat(ShiftInputs.SelectMany(register => register.OutputTags)).ToHashSet();
        MomentaryButtons = instructions.Where(source => MomentaryButton.Target(source.Instruction).HasValue)
            .ToDictionary(source => source.Instruction.Id, source =>
            {
                var id = MomentaryButton.Target(source.Instruction)!.Value;
                var tag = source.Routine.PrivateTags.Concat(project.GlobalTags).First(tag => tag.Id == id);
                return new SimulatedMomentaryButton(tag);
            });
        ButtonTags = MomentaryButtons.Values.Select(button => button.Target.Id).ToHashSet();
    }

    public LadderProject Project { get; }
    public string Signature { get; }
    public byte[] Code { get; }
    public ScanInstruction[] Instructions { get; }
    public IReadOnlyDictionary<Guid, SimulatedShiftRegister> ShiftRegisters { get; }
    public IReadOnlyList<SimulatedShiftRegisterInput> ShiftInputs { get; }
    public IReadOnlyDictionary<Guid, SimulatedSequencer> Sequencers { get; }
    public IReadOnlyDictionary<(Guid Controller, Guid Units), SimulatedLeadLag> LeadLags { get; }
    public IReadOnlySet<Guid> ShiftSignalTags { get; }
    public IReadOnlyDictionary<Guid, SimulatedMomentaryButton> MomentaryButtons { get; }
    public IReadOnlySet<Guid> ButtonTags { get; }

    public static SimulatorProgram Compile(LadderProject source)
    {
        var project = ProjectFile.CopyForController(source);
        if (ProjectRules.Diagnostics(project).FirstOrDefault(issue => issue.Level == DiagnosticLevel.Error) is { } issue)
            throw new InvalidDataException(issue.BuildMessage);
        foreach (var tag in project.GlobalTags.Concat(project.Routines.SelectMany(routine => routine.PrivateTags)))
            if (TimerValues.HasNegativeTime(tag.Value))
                throw new InvalidDataException($"Timer PRE and ACC in {TagReferences.DisplayName(tag)} must start at zero or greater.");

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var instructions = new List<ScanInstruction>();
        foreach (var routine in project.Routines)
        foreach (var rung in routine.Rungs)
        {
            Emit(ScanOp.Rung);
            CompilePath(routine, rung, rung.Body);
        }
        return new(project, stream.ToArray(), instructions.ToArray());

        void Emit(ScanOp op) => writer.Write((byte)op);

        void CompilePath(Routine routine, Rung rung, LadderPath path)
        {
            foreach (var element in path.Elements)
            {
                if (element is Branch branch)
                {
                    Emit(ScanOp.Split);
                    CompilePath(routine, rung, branch.Paths[0]);
                    foreach (var sibling in branch.Paths.Skip(1))
                    {
                        Emit(ScanOp.ParallelPath);
                        CompilePath(routine, rung, sibling);
                    }
                    Emit(ScanOp.Join);
                }
                else if (element is Instruction instruction)
                {
                    Emit(instruction.Definition switch
                    {
                        "XIC" or MaintainedSwitch.Name => ScanOp.ExamineClosed,
                        "XIO" => ScanOp.ExamineOpen,
                        "ONS" => ScanOp.OneShot,
                        "OSF" => ScanOp.OneShotFalling,
                        "OTE" => ScanOp.Energize,
                        "OTL" => ScanOp.Latch,
                        "OTU" => ScanOp.Unlatch,
                        "TOG" => ScanOp.Toggle,
                        MomentaryButton.Name => ScanOp.MomentaryButton,
                        "TON" => ScanOp.OnDelay,
                        "TOFF" => ScanOp.OffDelay,
                        "RTO" => ScanOp.RetentiveOnDelay,
                        "CTU" => ScanOp.CountUp,
                        "CTD" => ScanOp.CountDown,
                        "RES" => ScanOp.Reset,
                        PidLoop.Name => ScanOp.Pid,
                        Sequencer.Name => ScanOp.Sequencer,
                        LeadLag.Name => ScanOp.LeadLag,
                        "ADD" => ScanOp.Add,
                        "SUB" => ScanOp.Subtract,
                        "MUL" => ScanOp.Multiply,
                        "DIV" => ScanOp.Divide,
                        "MOD" => ScanOp.Modulo,
                        "ABS" => ScanOp.Absolute,
                        "SCP" => ScanOp.Scale,
                        "MIN" => ScanOp.Minimum,
                        "MAX" => ScanOp.Maximum,
                        "CLAMP" => ScanOp.Clamp,
                        "HYS" => ScanOp.Hysteresis,
                        "EQU" => ScanOp.Equal,
                        "NEQ" => ScanOp.NotEqual,
                        "GRT" => ScanOp.Greater,
                        "LES" => ScanOp.Less,
                        "GEQ" => ScanOp.GreaterOrEqual,
                        "LEQ" => ScanOp.LessOrEqual,
                        "LIM" => ScanOp.Limit,
                        "MOV" or "CLR" => ScanOp.Move,
                        BitInstructions.PopCount => ScanOp.PopCount,
                        BitInstructions.ShiftLeft => ScanOp.ShiftLeft,
                        BitInstructions.ShiftRight => ScanOp.ShiftRight,
                        BitInstructions.And => ScanOp.BitAnd,
                        BitInstructions.Or => ScanOp.BitOr,
                        BitInstructions.Xor => ScanOp.BitXor,
                        BitInstructions.Not => ScanOp.BitNot,
                        ShiftRegisterOutput.Name => ScanOp.ShiftRegisterOutput,
                        ShiftRegisterInput.Name => ScanOp.ShiftRegisterInput,
                        _ => throw new InvalidDataException($"Unsupported simulation instruction {instruction.Definition}.")
                    });
                    writer.Write(instructions.Count);
                    var shiftRegister = instruction.Definition == ShiftRegisterOutput.Name
                        ? new SimulatedShiftRegister(project, routine, instruction) : null;
                    var shiftInput = instruction.Definition == ShiftRegisterInput.Name
                        ? new SimulatedShiftRegisterInput(project, routine, instruction) : null;
                    var sequence = instruction.Definition == Sequencer.Name
                        ? new SimulatedSequencer(project, routine, instruction) : null;
                    var leadLag = instruction.Definition == LeadLag.Name
                        ? new SimulatedLeadLag(project, routine, instruction) : null;
                    instructions.Add(new(routine, rung, instruction, shiftRegister, shiftInput, sequence, leadLag));
                }
            }
        }
    }
}
