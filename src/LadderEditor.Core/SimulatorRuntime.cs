using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;

namespace LadderEditor.Core;

public enum SimulatorMode { Stop, Run, Fault }
public sealed record SimulatorFault(Guid RoutineId, Guid RungId, Guid InstructionId, string Message);
public sealed record SimulatorTag(int Handle, string Name, ScalarType Type, string? Channel, bool Writable,
    LiveReference? Reference = null);
public sealed record SimulatorInstructionState(bool Active, string? Preset, string? Accumulated, bool? OperandValue = null,
    IReadOnlyList<string?>? NumericValues = null);
public sealed record SimulatorSnapshot(Guid Revision, SimulatorMode Mode, long Scans, SimulatorFault? Fault,
    IReadOnlyList<string> Values, IReadOnlyDictionary<Guid, SimulatorInstructionState> Instructions, string? ProgramSignature = null);

public sealed class SimulatorRuntime
{
    public const string RuntimeVersion = "0.8.0";
    public const int BytecodeVersion = 10;
    public static bool SupportsOnlineProgramChanges { get; } = false;
    public const string OnlineProgramChangesDisabledMessage =
        "Online edits are disabled. Edit offline, then download while the simulator is in Stop.";

    private const int MaximumPendingLiveWrites = 1024;
    private static readonly ReferenceStep[] ScanTimePath = [new MemberStep(Catalog.ScanTimeId)];
    private static readonly ReferenceStep[] OnTimePath = [new MemberStep(Catalog.OnTimeId)];
    private static readonly Routine GlobalScope = new() { Id = Guid.Empty, Name = "Global" };

    private sealed record Watch(SimulatorTag Info, Tag Tag, IReadOnlyList<ReferenceStep> Path);
    private readonly record struct WriteTarget(Tag Root, OperandBinding Reference, ScalarType Type, ScalarType? BitStorage);
    private readonly record struct ReadTarget(Tag Root, IReadOnlyList<ReferenceStep> Path, ScalarType Type, int? Bit)
    {
        private string? Text => Root.Value.AtPath(Path)?.Scalar;

        public LiveScalar? Read() => Parse(Text);

        public Func<LiveScalar?> Cache()
        {
            var target = this;
            string? previous = null;
            var value = Parse(previous);
            return () =>
            {
                var text = target.Text;
                if (text != previous)
                {
                    value = target.Parse(text);
                    previous = text;
                }
                return value;
            };
        }

        private LiveScalar? Parse(string? text)
        {
            if (!LiveScalar.TryParse(Type, text, out var value)) return null;
            return Bit is int bit ? LiveScalar.FromBoolean((value.Unsigned & (1UL << bit)) != 0) : value;
        }
    }

    internal sealed record LiveReadPlan(SimulatorProgram Program, Func<LiveScalar?>? Read);

    public sealed class LiveReader(LiveReference reference)
    {
        internal LiveReference Reference { get; } = reference;
        internal LiveReadPlan? Plan;
    }

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly long _started;
    private uint _peakScanUs;
    private uint _scanOverruns;
    private volatile SimulatorProgram? _program;
    private readonly Action<string>? _persist;
    private readonly bool _onlineProgramChangesEnabled;
    private readonly Tag _system;
    private readonly List<Watch> _watches = [];
    private volatile IReadOnlyList<SimulatorTag> _tags = [];
    private readonly Queue<Action> _pending = new();
    private int _pendingLiveWrites;
    private readonly HashSet<TagValue> _writtenAccumulators = [];
    private readonly HashSet<Guid> _oneShotsToInitialize = [];
    private readonly HashSet<Guid> _trueToggleRungs = [];
    private readonly Dictionary<Guid, PidLoopState> _pidLoops = [];
    private readonly Dictionary<Guid, bool> _activity = [];
    private readonly Stack<(bool Incoming, bool Prior)> _parallel = new();
    private SimulatorMode _mode;
    private SimulatorFault? _fault;
    private bool _firstScan;
    private long _scans;
    private TimeSpan _runTime;

    public SimulatorRuntime(LadderProject? project, Action<string>? persist = null, bool? enableOnlineProgramChanges = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _program = project is null ? null : SimulatorProgram.Compile(project);
        _persist = persist;
        _onlineProgramChangesEnabled = enableOnlineProgramChanges ?? SupportsOnlineProgramChanges;
        _system = new Tag { Id = Catalog.SystemTag.Id, Type = Catalog.SystemTag.Type, Name = Catalog.SystemTag.Name };
        if (_program is not null)
        {
            ClearButtons(_program);
            ApplyStoppedOutputs(_program);
            AddWatches();
        }
    }

    public Guid Revision => _program?.Project.Revision ?? Guid.Empty;
    public ControllerTarget? Target => _program?.Project.Target;
    public IReadOnlyList<SimulatorTag> Tags => _tags;
    public static readonly TimeSpan ScanPeriod = TimeSpan.FromMilliseconds(20);
    public uint UptimeMs => unchecked((uint)(_clock.GetElapsedTime(_started).Ticks / TimeSpan.TicksPerMillisecond));

    public (uint PeakScanUs, uint Overruns) ScanDiagnostics()
    {
        lock (_gate) return (_peakScanUs, _scanOverruns);
    }

    // A download always replaces the compiled program, even if its revision is unchanged.
    // Definitions stay fixed for that instance, so building the directory need not stall a scan.
    public SimulatorPublication CreatePublication(Func<string, bool> include) => new(this, _program, include);

    internal bool IsActive(SimulatorProgram? program) => ReferenceEquals(_program, program);

    internal SimulatorSnapshot? ReadPublished(SimulatorProgram? program, LiveReader[] readers, out LiveScalar?[] values)
    {
        lock (_gate)
        {
            if (!IsActive(program))
            {
                values = [];
                return null;
            }
            var snapshot = ReadWatches(readers);
            values = snapshot.Values;
            return snapshot.Status;
        }
    }

    public string? ChangeProgram(OnlineProjectChange change, bool apply)
    {
        if (!_onlineProgramChangesEnabled) return OnlineProgramChangesDisabledMessage;

        string baseline;
        lock (_gate)
        {
            if (_program is null || Revision != change.BaseRevision)
                return "The controller project changed. Reconnect to check the active revision.";
            baseline = ProjectFile.Serialize(_program.Project);
        }

        var project = ProjectFile.Deserialize(baseline);
        var rungChange = change as OnlineRungChange;
        change.ApplyTo(project);
        var candidate = SimulatorProgram.Compile(project);
        if (!apply) return null;

        lock (_gate)
        {
            if (_program is null || Revision != change.BaseRevision)
                return "The controller project changed while the edit was being checked.";

            var values = ProgramTags(_program.Project).ToDictionary(tag => tag.Id, tag => tag.Value);
            foreach (var tag in ProgramTags(candidate.Project))
                if (values.TryGetValue(tag.Id, out var value)) tag.Value = value;
            Persist(candidate, _program);
            ClearButtons(_program);
            ClearButtons(candidate);

            // The scan and all tag writes share this lock. Existing value storage remains attached
            // to pending writes and watches as the new program takes over between scans.
            if (rungChange is not null)
            {
                bool EditedOneShot(ScanInstruction source) => source.Rung.Id == rungChange.RungId &&
                    source.Instruction.Definition is "ONS" or "OSF";
                var previousOneShots = _program.Instructions.Where(EditedOneShot).ToDictionary(source => source.Instruction.Id);
                foreach (var source in candidate.Instructions.Where(EditedOneShot))
                {
                    var instruction = source.Instruction;
                    if (!previousOneShots.TryGetValue(instruction.Id, out var previous) ||
                        previous.Instruction.Definition != instruction.Definition ||
                        !SameBinding(previous.Instruction.Operands["Storage"], instruction.Operands["Storage"]) ||
                        instruction.Definition == "OSF" && !SameBinding(previous.Instruction.Operands["Output"], instruction.Operands["Output"]))
                        _oneShotsToInitialize.Add(instruction.Id);
                }
                var newToggles = candidate.Instructions.Where(source => source.Rung.Id == rungChange.RungId &&
                    source.Instruction.Definition == "TOG").ToDictionary(source => source.Instruction.Id);
                var newPidLoops = candidate.Instructions.Where(source => source.Rung.Id == rungChange.RungId &&
                    source.Instruction.Definition == PidLoop.Name).ToDictionary(source => source.Instruction.Id);
                foreach (var source in _program.Instructions.Where(source => source.Rung.Id == rungChange.RungId))
                {
                    var id = source.Instruction.Id;
                    _activity.Remove(id);
                    if (_trueToggleRungs.Contains(id) && (!newToggles.TryGetValue(id, out var replacement) ||
                        !SameBinding(source.Instruction.Operands["Tag"], replacement.Instruction.Operands["Tag"])))
                        _trueToggleRungs.Remove(id);
                    if (_pidLoops.ContainsKey(id) && (!newPidLoops.TryGetValue(id, out var pidReplacement) ||
                        source.Instruction.Operands.Any(operand =>
                            !pidReplacement.Instruction.Operands.TryGetValue(operand.Key, out var binding) ||
                            !SameBinding(operand.Value, binding))))
                        _pidLoops.Remove(id);
                }
            }
            foreach (var (id, register) in candidate.ShiftRegisters)
                if (_program.ShiftRegisters.TryGetValue(id, out var previous))
                    register.InheritLatchedWord(previous);
            foreach (var (id, sequence) in candidate.Sequencers)
                if (_program.Sequencers.TryGetValue(id, out var previous))
                    sequence.InheritState(previous);
            // A running group belongs to one controller/array pair. Rebinding either side
            // releases the old commands before another rung can observe them.
            foreach (var (pair, previous) in _program.LeadLags)
                if (candidate.LeadLags.TryGetValue(pair, out var controller))
                    controller.InheritState(previous);
                else previous.ClearOutputs();
            foreach (var (pair, controller) in candidate.LeadLags)
                if (!_program.LeadLags.ContainsKey(pair)) controller.ClearOutputs();
            var ownedTagsChanged = !_program.ShiftSignalTags.SetEquals(candidate.ShiftSignalTags) ||
                !_program.ButtonTags.SetEquals(candidate.ButtonTags);
            _program = candidate;
            if (_mode == SimulatorMode.Run)
            {
                foreach (var register in candidate.ShiftInputs) register.SetIdle();
            }
            else ApplyStoppedOutputs(candidate);
            if (change is OnlineTagCreation newTag) AddWatches(newTag.TagId);
            if (ownedTagsChanged) UpdateWatchPermissions(candidate);
            return null;
        }
    }

    private static bool SameBinding(OperandBinding first, OperandBinding second) =>
        first.TagId == second.TagId && first.Steps.SequenceEqual(second.Steps);

    private static IEnumerable<Tag> ProgramTags(LadderProject project) =>
        project.GlobalTags.Concat(project.Routines.SelectMany(routine => routine.PrivateTags));

    public string? Download(Guid expectedRevision, LadderProject project)
    {
        var candidate = SimulatorProgram.Compile(project);
        lock (_gate)
        {
            if (_mode != SimulatorMode.Stop) return "Stop the controller before downloading.";
            if (Revision != expectedRevision) return "The loaded controller program changed. Review the current state and try again.";
            ApplyStoppedOutputs(candidate);
            ClearButtons(candidate);
            Persist(candidate);
            _program = candidate;
            _pending.Clear();
            _pendingLiveWrites = 0;
            _writtenAccumulators.Clear();
            _oneShotsToInitialize.Clear();
            _trueToggleRungs.Clear();
            _pidLoops.Clear();
            _activity.Clear();
            _system.Value = new TagValue();
            _scans = 0;
            _watches.Clear();
            AddWatches();
            return null;
        }
    }

    public void Checkpoint()
    {
        lock (_gate)
        {
            if (_program is { } program) Persist(program);
        }
    }

    public string? Upload()
    {
        lock (_gate)
            return _program is { } program ? PersistedDocument(program) : null;
    }

    private void Persist(SimulatorProgram program, SimulatorProgram? previous = null)
    {
        if (_persist is not null) _persist(PersistedDocument(program, previous));
    }

    private static string PersistedDocument(SimulatorProgram program, SimulatorProgram? previous = null)
    {
        if (program.ButtonTags.Count == 0 && previous?.ButtonTags.Count is null or 0 &&
            program.LeadLags.Count == 0 && previous?.LeadLags.Count is null or 0)
            return ProjectFile.Serialize(program.Project);

        // Mask transient commands under the scan lock, including an owner removed by
        // this edit. Restore live values even if persisting the new program fails.
        var changed = ProgramTags(program.Project).Where(tag => tag.Value.Scalar != "false" &&
            (program.ButtonTags.Contains(tag.Id) || previous?.ButtonTags.Contains(tag.Id) == true))
            .Select(tag => (Value: tag.Value, Before: tag.Value.Scalar)).ToList();
        try
        {
            foreach (var (value, _) in changed) value.Scalar = "false";
            foreach (var controller in program.LeadLags.Values) controller.ClearOutputs(changed);
            if (previous is not null)
                foreach (var (pair, controller) in previous.LeadLags)
                    if (!program.LeadLags.ContainsKey(pair)) controller.ClearOutputs(changed);
            return ProjectFile.Serialize(program.Project);
        }
        finally
        {
            foreach (var (value, before) in changed) value.Scalar = before;
        }
    }

    public string? SetMomentaryButton(Guid revision, Guid instructionId, Guid leaseId, bool held)
    {
        lock (_gate)
        {
            if (_program is not { } program || Revision != revision)
                return "The loaded program changed. Refresh the controller before pressing the button.";
            if (leaseId == Guid.Empty || !program.MomentaryButtons.TryGetValue(instructionId, out var button))
                return "Choose a momentary button in the loaded program.";
            if (held && _mode != SimulatorMode.Run) return "Run the controller to press the button.";
            return button.Set(leaseId, held, Environment.TickCount64);
        }
    }

    public bool Run()
    {
        lock (_gate)
        {
            if (_mode != SimulatorMode.Stop || _program is null) return false;
            _firstScan = true;
            _runTime = TimeSpan.Zero;
            _trueToggleRungs.Clear();
            _pidLoops.Clear();
            _mode = SimulatorMode.Run;
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_mode != SimulatorMode.Run) return;
            _mode = SimulatorMode.Stop;
            ApplyWrites();
            UpdateSystem(TimeSpan.Zero, firstScan: false);
            if (_program is { } program)
            {
                ClearButtons(program);
                ApplyStoppedOutputs(program);
            }
            _activity.Clear();
        }
    }

    public bool ClearFault()
    {
        lock (_gate)
        {
            if (_mode != SimulatorMode.Fault) return false;
            _fault = null;
            _mode = SimulatorMode.Stop;
            if (_program is { } program)
            {
                ClearButtons(program);
                ApplyStoppedOutputs(program);
            }
            _activity.Clear();
            return true;
        }
    }

    public bool TryWrite(int handle, string text, out string error)
    {
        lock (_gate)
        {
            if (handle < 0 || handle >= _watches.Count || !_watches[handle].Info.Writable)
            {
                error = "Select a writable live tag.";
                return false;
            }
            var watch = _watches[handle];
            return ScheduleScalarWrite(watch.Tag, watch.Path, watch.Info.Type, text, out error);
        }
    }

    public string?[]? ReadValues(LiveValueRead request)
    {
        lock (_gate)
        {
            if (_program is not { } program || ValueScope(program.Project, request.RoutineId) is not { } scope ||
                request.References is null) return null;
            PrepareRead(program);
            return request.References.Select(binding => TagReferences.ReadScalarValue(program.Project, scope, binding, _system)).ToArray();
        }
    }

    public SimulatorSnapshot Status()
    {
        lock (_gate) return CurrentStatus();
    }

    public (SimulatorSnapshot Status, LiveScalar?[] Values) ReadLive(IReadOnlyList<LiveReference> references,
        Guid? expectedRevision = null)
    {
        lock (_gate)
        {
            if (_program is { } active) PrepareRead(active);
            var status = CurrentStatus();
            if (expectedRevision is Guid revision && revision != status.Revision) return (status, []);
            var values = new LiveScalar?[references.Count];
            if (_program is { } program)
                for (var index = 0; index < values.Length; index++)
                {
                    var reference = references[index];
                    if (ValueScope(program.Project, reference.RoutineId) is { } scope)
                        values[index] = ResolveLiveRead(program.Project, scope, reference.Binding)?.Read();
                }
            return (status, values);
        }
    }

    public (SimulatorSnapshot Status, LiveScalar?[] Values) ReadWatches(IReadOnlyList<LiveReader> references,
        Guid? expectedRevision = null)
    {
        lock (_gate)
        {
            if (_program is { } active) PrepareRead(active);
            var status = CurrentStatus();
            if (expectedRevision is Guid revision && revision != status.Revision) return (status, []);
            var values = new LiveScalar?[references.Count];
            if (_program is { } program)
                for (var index = 0; index < values.Length; index++)
                {
                    var reader = references[index];
                    var plan = reader.Plan;
                    if (plan?.Program != program)
                    {
                        plan = new(program, PrepareLiveRead(program.Project, reader.Reference));
                        reader.Plan = plan;
                    }
                    values[index] = plan.Read?.Invoke();
                }
            return (status, values);
        }
    }

    private SimulatorSnapshot CurrentStatus() => new(Revision, _mode, _scans, _fault, [],
        FrozenDictionary<Guid, SimulatorInstructionState>.Empty, _program?.Signature);

    private Func<LiveScalar?>? PrepareLiveRead(LadderProject project, LiveReference reference)
    {
        if (reference.Binding is not { Literal: null, Steps: not null } binding ||
            ValueScope(project, reference.RoutineId) is not { } scope) return null;
        if (binding.Steps.Any(step => step is IndexStep { IndexTagId: not null }))
            return () => ResolveLiveRead(project, scope, binding)?.Read();
        return ResolveLiveRead(project, scope, binding)?.Cache();
    }

    private ReadTarget? ResolveLiveRead(LadderProject project, Routine scope, OperandBinding binding)
    {
        if (binding is not { Literal: null, Steps: not null } ||
            TagReferences.ResolveValueTarget(project, scope, binding, _system, out _) is not { } target ||
            target.Resolved.Type.IsArray || Catalog.Scalar(target.Resolved.Type.TypeId) is not { } scalar)
            return null;
        var path = target.Reference.Steps;
        return target.BitStorage is { } storage && path.LastOrDefault() is BitStep bit
            ? new(target.Root, path.GetRange(0, path.Count - 1), storage, bit.Bit)
            : new(target.Root, path, scalar, null);
    }

    public bool TryWriteValue(LiveValueWrite request, out string error)
    {
        lock (_gate)
        {
            if (_program is not { } program || Revision != request.Revision)
            {
                error = "The loaded program changed. Refresh the controller before writing live values.";
                return false;
            }
            if (ValueScope(program.Project, request.RoutineId) is not { } scope || request.Reference?.Steps is null)
            {
                error = "Choose a live tag in a loaded routine.";
                return false;
            }
            return TryWriteReference(program.Project, scope, request.Reference, request.Value, request.Toggle, out error);
        }
    }

    public bool TryWriteValues(Guid revision, IReadOnlyList<LiveWrite> writes, out int failedIndex, out string error)
    {
        lock (_gate)
        {
            failedIndex = -1;
            if (_program is not { } program || Revision != revision)
            {
                error = "The loaded program changed. Refresh the controller before writing live values.";
                return false;
            }
            if (writes.Count == 0 || writes.Count > MaximumPendingLiveWrites)
            {
                error = "The live write batch size is out of range.";
                return false;
            }
            if (_mode == SimulatorMode.Run && writes.Count > MaximumPendingLiveWrites - _pendingLiveWrites)
            {
                error = "The live write queue is full. Try again after the next scan.";
                return false;
            }

            var prepared = new (Guid Tag, Action Write)[writes.Count];
            for (var index = 0; index < prepared.Length; index++)
            {
                failedIndex = index;
                var item = writes[index];
                if (item?.Reference is not { Binding: { Literal: null, Steps: not null } binding } reference ||
                    ValueScope(program.Project, reference.RoutineId) is not { } scope)
                {
                    error = "Choose a live tag in a loaded routine.";
                    return false;
                }
                if (!TryResolveWrite(program.Project, scope, binding, out var target, out error)) return false;

                string? text = null;
                if (item.Toggle)
                {
                    if (item.Value is not null)
                    {
                        error = "A toggle does not take a value.";
                        return false;
                    }
                }
                else if (item.Value is not { } value || !value.TryConvert(target.Type, out var converted))
                {
                    error = $"Enter a valid {target.Type.Name} value.";
                    return false;
                }
                else text = converted.ToString();

                if (!TryPrepareWrite(target, text, item.Toggle, out var write, out error)) return false;
                prepared[index] = (binding.TagId, write);
            }

            if (_mode == SimulatorMode.Run) _pendingLiveWrites += prepared.Length;
            ScheduleWrite(() =>
            {
                // A simulator rung edit may claim a tag after an older revision queued this batch.
                if (_program is { } active && prepared.Any(item => InstructionOwnsTag(active, item.Tag)))
                    return;
                foreach (var (_, write) in prepared) write();
            });
            failedIndex = -1;
            error = "";
            return true;
        }
    }

    private static Routine? ValueScope(LadderProject project, Guid routineId) =>
        routineId == Guid.Empty ? GlobalScope : project.Routines.Find(routine => routine.Id == routineId);

    public bool TryToggle(Guid instructionId, out string error)
    {
        lock (_gate)
        {
            if (_program is not { } program ||
                program.Instructions.FirstOrDefault(item => item.Instruction.Id == instructionId) is not { } source ||
                Catalog.Instruction(source.Instruction.Definition)?.BooleanOperand is not { } operand ||
                source.Instruction.Operands.GetValueOrDefault(operand.Name) is not { } binding)
            {
                error = "Choose an instruction with a Boolean tag.";
                return false;
            }
            return TryWriteReference(program.Project, source.Routine, binding, null, toggle: true, out error);
        }
    }

    public bool TryWriteTimer(Guid instructionId, bool preset, string text, out string error)
    {
        lock (_gate)
        {
            if (_program is not { } program ||
                program.Instructions.FirstOrDefault(item => item.Instruction.Id == instructionId) is not { } source ||
                Catalog.Instruction(source.Instruction.Definition)?.TimerOperand is not { } operand ||
                source.Instruction.Operands.GetValueOrDefault(operand.Name) is not { } binding)
            {
                error = "Choose a timer from the controller's loaded program.";
                return false;
            }
            var member = preset ? Catalog.TimerPresetId : Catalog.TimerAccumulatedId;
            return TryWriteReference(program.Project, source.Routine, binding.WithMember(member), text, toggle: false, out error);
        }
    }

    private bool TryWriteReference(LadderProject project, Routine routine, OperandBinding binding, string? text, bool toggle, out string error)
    {
        if (!TryResolveWrite(project, routine, binding, out var target, out error) ||
            !TryPrepareWrite(target, text, toggle, out var write, out error)) return false;
        ScheduleTagWrite(binding.TagId, write);
        return true;
    }

    private bool TryResolveWrite(LadderProject project, Routine routine, OperandBinding binding, out WriteTarget target, out string error)
    {
        target = default;
        if (TagReferences.ValueWriteError(binding) is { } restriction)
        {
            error = restriction;
            return false;
        }
        if (_program?.ShiftSignalTags.Contains(binding.TagId) == true)
        {
            error = ShiftRegisterOutput.SignalWriteError;
            return false;
        }
        if (_program?.ButtonTags.Contains(binding.TagId) == true)
        {
            error = MomentaryButton.TagWriteError;
            return false;
        }
        var resolution = TagReferences.ResolveValueTarget(project, routine, binding, _system, out var resolutionError);
        if (resolution is not { } resolved || resolved.Resolved.Type.IsArray || Catalog.Scalar(resolved.Resolved.Type.TypeId) is not { } type)
        {
            error = resolutionError ?? "Choose a scalar live tag value.";
            return false;
        }
        target = new(resolved.Root, resolved.Reference, type, resolved.BitStorage);
        error = "";
        return true;
    }

    private bool TryPrepareWrite(WriteTarget target, string? text, bool toggle, out Action write, out string error)
    {
        if (!toggle && target.BitStorage is null)
            return TryPrepareScalarWrite(target.Root, target.Reference.Steps, target.Type, text, out write, out error);

        write = null!;
        if (target.Type.Kind != ValueKind.Boolean ||
            BooleanOperandValue.Read(target.Root, target.Reference, target.BitStorage) is not { } boolean)
        {
            error = "Choose a Boolean tag or bit.";
            return false;
        }
        string? normalized = null;
        if (!toggle && !Catalog.TryNormalizeValue(target.Type, text?.Trim() ?? "", out normalized))
        {
            error = "Enter a valid BOOL value.";
            return false;
        }
        var steps = target.Reference.Steps;
        if (TimerValues.WriteError(steps, normalized, toggle) is { } restriction)
        {
            error = restriction;
            return false;
        }
        write = () =>
        {
            // Resolve the current word at the scan boundary so queued bit writes compose.
            if (toggle) boolean.ToggleCurrent();
            else boolean.SetCurrent(normalized == "true");
            if (_mode == SimulatorMode.Run && steps is [.., MemberStep field, BitStep] && field.MemberId == Catalog.TimerAccumulatedId)
                _writtenAccumulators.Add(target.Root.Value.AtPath(steps.GetRange(0, steps.Count - 1), create: true)!);
        };
        error = "";
        return true;
    }

    private bool ScheduleScalarWrite(Tag tag, IReadOnlyList<ReferenceStep> path, ScalarType type, string? text, out string error)
    {
        if (!TryPrepareScalarWrite(tag, path, type, text, out var write, out error)) return false;
        ScheduleTagWrite(tag.Id, write);
        return true;
    }

    private bool TryPrepareScalarWrite(Tag tag, IReadOnlyList<ReferenceStep> path, ScalarType type, string? text,
        out Action write, out string error)
    {
        write = null!;
        if (TimerValues.WriteError(path, text) is { } restriction)
        {
            error = restriction;
            return false;
        }
        if (!Catalog.TryNormalizeValue(type, text?.Trim() ?? "", out var normalized))
        {
            error = $"Enter a valid {type.Name} value.";
            return false;
        }
        write = () =>
        {
            var value = tag.Value.AtPath(path, create: true)!;
            value.Scalar = normalized;
            if (_mode == SimulatorMode.Run && path.LastOrDefault() is MemberStep field && field.MemberId == Catalog.TimerAccumulatedId)
                _writtenAccumulators.Add(value);
        };
        error = "";
        return true;
    }

    private void ScheduleWrite(Action write)
    {
        if (_mode == SimulatorMode.Run) _pending.Enqueue(write);
        else write();
    }

    private void ScheduleTagWrite(Guid tagId, Action write) => ScheduleWrite(() =>
    {
        if (_program is not { } active || !InstructionOwnsTag(active, tagId)) write();
    });

    public void Scan(TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (_mode != SimulatorMode.Run || _program is not { } program) return;
            var scanStartedAt = Stopwatch.GetTimestamp();
            SampleOnTime();
            ExpireButtons(program);
            _writtenAccumulators.Clear();
            ApplyWrites();
            elapsed = _firstScan || elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
            if ((_firstScan || _oneShotsToInitialize.Count > 0) && !InitializeOneShots(program)) return;
            var firstScan = _firstScan;
            UpdateSystem(elapsed, firstScan);
            _firstScan = false;
            _activity.Clear();
            _parallel.Clear();
            var instructions = program.Instructions;
            var code = program.Code.AsSpan();
            var power = true;
            for (var pc = 0; pc < code.Length;)
            {
                var op = (ScanOp)code[pc++];
                switch (op)
                {
                    case ScanOp.Rung:
                        power = true;
                        break;
                    case ScanOp.Split:
                        _parallel.Push((power, false));
                        break;
                    case ScanOp.ParallelPath:
                        var branch = _parallel.Pop();
                        _parallel.Push((branch.Incoming, branch.Prior || power));
                        power = branch.Incoming;
                        break;
                    case ScanOp.Join:
                        power |= _parallel.Pop().Prior;
                        break;
                    default:
                        var source = instructions[BinaryPrimitives.ReadInt32LittleEndian(code[pc..])];
                        pc += sizeof(int);
                        if (Execute(program.Project, op, source, ref power, elapsed, firstScan) is { } error)
                        {
                            RecordFault(source, error);
                            return;
                        }
                        _activity[source.Instruction.Id] = power;
                        break;
                }
            }
            foreach (var register in program.ShiftRegisters.Values) register.Publish();
            foreach (var button in program.MomentaryButtons.Values) button.FinishScan();
            ExpireButtons(program);
            _scans++;
            var duration = Stopwatch.GetElapsedTime(scanStartedAt);
            var elapsedUs = duration.Ticks / TimeSpan.TicksPerMicrosecond;
            _peakScanUs = Math.Max(_peakScanUs, (uint)Math.Min(elapsedUs, uint.MaxValue));
            if (duration > ScanPeriod && _scanOverruns < uint.MaxValue) ++_scanOverruns;
            _system.Value.AtPath(ScanTimePath, create: true)!.Scalar =
                Math.Min(elapsedUs, int.MaxValue).ToString(CultureInfo.InvariantCulture);
        }
    }

    private bool InitializeOneShots(SimulatorProgram program)
    {
        foreach (var source in program.Instructions)
        {
            if (!_firstScan && !_oneShotsToInitialize.Contains(source.Instruction.Id)) continue;
            if (source.Instruction.Definition == "OSF")
            {
                if (ScanFallingOneShot(program.Project, source, power: false, initialize: true) is not { } failure) continue;
                RecordFault(source, failure);
                return false;
            }
            if (source.Instruction.Definition != "ONS") continue;
            var storage = BooleanOperandValue.For(program.Project, source.Routine, source.Instruction, _system, out var error);
            if (storage is null)
            {
                RecordFault(source, error ?? "The one-shot storage bit could not be resolved.");
                return false;
            }
            if (!storage.Value) storage.Toggle();
        }
        _oneShotsToInitialize.Clear();
        return true;
    }

    private string? ScanFallingOneShot(LadderProject project, ScanInstruction source, bool power, bool initialize)
    {
        var instruction = source.Instruction;
        var operands = Catalog.Instruction(instruction.Definition)!.Operands;
        var storage = BooleanOperandValue.For(project, source.Routine, instruction, _system, out var error, operands[0]);
        if (storage is null) return error ?? "OSF storage could not be resolved.";
        var output = BooleanOperandValue.For(project, source.Routine, instruction, _system, out error, operands[1]);
        if (output is null) return error ?? "OSF output could not be resolved.";
        if (SameBinding(storage.Reference, output.Reference)) return "OSF requires distinct storage and output bits.";

        // Resolve both addresses before writing. The bits may share an integer word.
        var pulse = !initialize && !power && storage.Value;
        storage.SetCurrent(power);
        output.SetCurrent(pulse);
        return null;
    }

    private void RecordFault(ScanInstruction source, string error)
    {
        _fault = new(source.Routine.Id, source.Rung.Id, source.Instruction.Id, error);
        _mode = SimulatorMode.Fault;
        UpdateSystem(TimeSpan.Zero, firstScan: false);
        if (_program is { } program)
        {
            ClearButtons(program);
            ApplyStoppedOutputs(program);
        }
    }

    public SimulatorSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_program is { } active) PrepareRead(active);
            var values = _watches.Select(watch =>
                Catalog.ScalarValue(watch.Info.Type, watch.Tag.Value.AtPath(watch.Path))).ToArray();
            var program = _program;
            var sources = program?.Instructions ?? [];
            var instructions = new Dictionary<Guid, SimulatorInstructionState>(sources.Length);
            foreach (var source in sources)
            {
                var instruction = source.Instruction;
                var definition = Catalog.Instruction(instruction.Definition);
                var timer = definition?.TimerOperand is { } operand
                    ? TimerValues.For(program!.Project, source.Routine, instruction, operand) : null;
                var counter = definition?.CounterOperand is { } countOperand
                    ? CounterValues.For(program!.Project, source.Routine, instruction, countOperand, out _) : null;
                var boolean = BooleanOperandValue.For(program!.Project, source.Routine, instruction, _system, out _)?.Value;
                var numbers = definition?.HasOperandRows == true
                    ? definition.Operands.Select(operand => instruction.Operands.GetValueOrDefault(operand.Name) is { Literal: null } binding
                        ? TagReferences.ReadScalarValue(program!.Project, source.Routine, binding, _system) : null).ToArray()
                    : null;
                instructions.Add(instruction.Id, new(_activity.GetValueOrDefault(instruction.Id),
                    timer?.Preset ?? counter?.Preset, timer?.Accumulated ?? counter?.Accumulated, boolean, numbers));
            }
            return new(Revision, _mode, _scans, _fault, values, instructions, program?.Signature);
        }
    }

    private string? Execute(LadderProject project, ScanOp op, ScanInstruction source, ref bool power, TimeSpan elapsed,
        bool firstScan)
    {
        var instruction = source.Instruction;
        if (source.ShiftRegister is { } register) return register.Stage(power, _system);
        if (source.ShiftInput is { } input) return input.Capture(power);
        if (source.LeadLag is { } controller)
            return controller.Scan(project, source.Routine, _system, power, firstScan, _runTime.Ticks / TimeSpan.TicksPerMillisecond);
        if (source.Sequence is { } sequence)
        {
            sequence.Scan(power, firstScan);
            return null;
        }
        if (op == ScanOp.Pid)
        {
            if (!_pidLoops.TryGetValue(instruction.Id, out var loop))
                _pidLoops.Add(instruction.Id, loop = new());
            return loop.Scan(project, source, power, _runTime.Ticks / TimeSpan.TicksPerMillisecond);
        }
        if (op == ScanOp.Toggle)
        {
            if (!power)
            {
                _trueToggleRungs.Remove(instruction.Id);
                return null;
            }
            if (!_trueToggleRungs.Add(instruction.Id)) return null;
            var bit = BooleanOperandValue.For(project, source.Routine, instruction, _system, out var error);
            if (bit is null) return error ?? "The toggle target could not be resolved.";
            bit.Toggle();
            return null;
        }
        if (op == ScanOp.OneShotFalling)
            return ScanFallingOneShot(project, source, power, initialize: firstScan);
        if (op is >= ScanOp.Add and <= ScanOp.Move or ScanOp.Limit or ScanOp.Absolute or ScanOp.Modulo or ScanOp.Scale
            or ScanOp.Minimum or ScanOp.Maximum or ScanOp.Clamp or ScanOp.Hysteresis)
            return NumericInstructions.Execute(project, source, op, _system, ref power);
        if (op is ScanOp.PopCount or ScanOp.ShiftLeft or ScanOp.ShiftRight or ScanOp.BitAnd or ScanOp.BitOr or ScanOp.BitXor or ScanOp.BitNot)
            return BitInstructions.Execute(project, source, op, _system, power);
        if (op is ScanOp.ExamineClosed or ScanOp.ExamineOpen or ScanOp.MomentaryButton or ScanOp.Energize or
            ScanOp.Latch or ScanOp.Unlatch or ScanOp.OneShot)
        {
            if (!power && (op is ScanOp.Latch or ScanOp.Unlatch)) return null;
            var value = BooleanOperandValue.For(project, source.Routine, instruction, _system, out var error);
            if (value is null) return error ?? "The Boolean operand could not be resolved.";
            switch (op)
            {
                case ScanOp.ExamineClosed:
                case ScanOp.MomentaryButton:
                    power &= value.Value;
                    break;
                case ScanOp.ExamineOpen:
                    power &= !value.Value;
                    break;
                case ScanOp.OneShot:
                    if (value.Value != power) value.Toggle();
                    power &= !value.Value;
                    break;
                case ScanOp.Energize when value.Value != power:
                case ScanOp.Latch when !value.Value:
                case ScanOp.Unlatch when value.Value:
                    value.Toggle();
                    break;
            }
            return null;
        }

        if (op is ScanOp.CountUp or ScanOp.CountDown)
        {
            var countOperand = Catalog.Instruction(instruction.Definition)!.CounterOperand!;
            if (CounterValues.For(project, source.Routine, instruction, countOperand, out var error) is not { } counter)
                return error ?? "The counter operand could not be resolved.";
            counter.Scan(op == ScanOp.CountUp, power, firstScan);
            return null;
        }
        if (op == ScanOp.Reset)
        {
            if (!power) return null;
            var instance = instruction.Operands["Instance"];
            if (TagReferences.ResolveValueTarget(project, source.Routine, instance, null, out var error) is not { } target)
                return error ?? "The reset operand could not be resolved.";
            if (target.Resolved.Type.TypeId == Catalog.CounterId)
                new CounterValues(target.Root, target.Reference).Reset();
            else
                new TimerValues(target.Root, target.Reference).SetScanState(0, enabled: false, timing: false, done: false);
            return null;
        }

        var operand = Catalog.Instruction(instruction.Definition)!.TimerOperand!;
        var timer = TimerValues.For(project, source.Routine, instruction, operand, out var timerError);
        if (timer is null) return timerError ?? "The timer operand could not be resolved.";
        var preset = int.Parse(timer.Preset, CultureInfo.InvariantCulture);
        var acc = int.Parse(timer.Accumulated, CultureInfo.InvariantCulture);
        if (preset < 0 || acc < 0) return "Timer PRE and ACC must be nonnegative.";

        // A write at the scan boundary already sets ACC for this instant.
        var accumulatorWritten = timer.Accumulator is { } accumulator && _writtenAccumulators.Contains(accumulator);
        var milliseconds = accumulatorWritten ? 0L : (long)elapsed.TotalMilliseconds;
        if (op == ScanOp.RetentiveOnDelay)
        {
            if (power && timer.Enabled && acc < preset) acc = (int)Math.Min(preset, acc + milliseconds);
            var done = power ? acc >= preset : timer.Done;
            timer.SetScanState(acc, power, power && !done, done);
        }
        else if (op == ScanOp.OnDelay)
        {
            acc = power ? (int)Math.Min(preset, acc + (timer.Enabled ? milliseconds : 0)) : 0;
            var done = power && acc >= preset;
            timer.SetScanState(acc, power, power && !done, done);
        }
        else if (power)
            timer.SetScanState(0, enabled: true, timing: false, done: true);
        else if (timer.Enabled || timer.Timing)
        {
            acc = timer.Enabled && !accumulatorWritten ? 0 : (int)Math.Min(preset, acc + milliseconds);
            var timing = acc < preset;
            timer.SetScanState(acc, enabled: false, timing, done: timing);
        }
        else
            timer.SetScanState(acc, enabled: false, timing: false, done: false);
        return null;
    }

    private void ApplyStoppedOutputs(SimulatorProgram program)
    {
        foreach (var register in program.ShiftRegisters.Values) register.ApplySafeState(_mode);
        foreach (var register in program.ShiftInputs) register.SetIdle();
        foreach (var controller in program.LeadLags.Values) controller.ClearOutputs();
    }

    private static void ClearButtons(SimulatorProgram program)
    {
        foreach (var button in program.MomentaryButtons.Values) button.Clear();
    }

    private static void ExpireButtons(SimulatorProgram program)
    {
        if (program.MomentaryButtons.Count == 0) return;
        var now = Environment.TickCount64;
        foreach (var button in program.MomentaryButtons.Values) button.Expire(now);
    }

    private void UpdateWatchPermissions(SimulatorProgram program)
    {
        for (var index = 0; index < _watches.Count; index++)
        {
            var watch = _watches[index];
            var writable = IsWritableWatch(program, watch.Info.Reference!.Binding);
            if (writable != watch.Info.Writable)
                _watches[index] = watch with { Info = watch.Info with { Writable = writable } };
        }
        _tags = Array.AsReadOnly(_watches.Select(watch => watch.Info).ToArray());
    }

    private static bool IsWritableWatch(SimulatorProgram program, OperandBinding binding) =>
        TagReferences.ValueWriteError(binding) is null && !InstructionOwnsTag(program, binding.TagId);

    private static bool InstructionOwnsTag(SimulatorProgram program, Guid tagId) =>
        program.ShiftSignalTags.Contains(tagId) || program.ButtonTags.Contains(tagId);

    private void ApplyWrites()
    {
        while (_pending.TryDequeue(out var write)) write();
        _pendingLiveWrites = 0;
    }

    private void SampleOnTime() =>
        _system.Value.AtPath(OnTimePath, create: true)!.Scalar = UptimeMs.ToString(CultureInfo.InvariantCulture);

    private void PrepareRead(SimulatorProgram program)
    {
        ExpireButtons(program);
        // While running, all readers and rungs share the scan's sample. Stop and Fault have no scans.
        if (_mode != SimulatorMode.Run) SampleOnTime();
    }

    private void UpdateSystem(TimeSpan elapsed, bool firstScan)
    {
        var before = _runTime.Ticks;
        _runTime += elapsed;
        WriteFlag(firstScan, new MemberStep(Catalog.FirstScanId));
        var timers = new MemberStep(Catalog.SystemTimersId);
        WriteFlag(before / TimeSpan.TicksPerSecond != _runTime.Ticks / TimeSpan.TicksPerSecond,
            timers, new MemberStep(Catalog.OneSecondId));
        WriteFlag(before / TimeSpan.TicksPerMinute != _runTime.Ticks / TimeSpan.TicksPerMinute,
            timers, new MemberStep(Catalog.OneMinuteId));

        void WriteFlag(bool value, params ReferenceStep[] path) =>
            _system.Value.AtPath(path, create: true)!.Scalar = value ? "true" : "false";
    }

    private void AddWatches(Guid? addedTag = null)
    {
        var project = _program!.Project;
        var channels = project.IoBindings.ToDictionary(binding => binding.GlobalTagId);
        foreach (var tag in project.GlobalTags)
        {
            if (addedTag.HasValue && tag.Id != addedTag) continue;
            var io = channels.GetValueOrDefault(tag.Id);
            var channel = io is { Function: not null, Pin: null } ? $"{io.Direction} · Unmapped" :
                io is null ? null : $"{io.Direction} · {io.Channel}";
            Add(tag, tag.Type, TagReferences.DisplayName(tag), [], channel, Guid.Empty);
        }
        foreach (var routine in project.Routines)
        foreach (var tag in routine.PrivateTags)
            if (!addedTag.HasValue || tag.Id == addedTag)
                Add(tag, tag.Type, $"{routine.Name}.{tag.Name}", [], null, routine.Id);
        if (!addedTag.HasValue) Add(_system, _system.Type, _system.Name, [], null, Guid.Empty);
        _tags = Array.AsReadOnly(_watches.Select(watch => watch.Info).ToArray());

        void Add(Tag tag, TypeUse type, string name, IReadOnlyList<ReferenceStep> path, string? channel, Guid routineId)
        {
            if (type.IsArray) return;
            if (Catalog.Scalar(type.TypeId) is { } scalar)
            {
                var binding = new OperandBinding(tag.Id, [.. path]);
                _watches.Add(new(new(_watches.Count, name, scalar, channel, IsWritableWatch(_program, binding),
                    new(routineId, binding)), tag, path));
            }
            else if (Catalog.Structure(project, type.TypeId) is { } structure)
                foreach (var member in structure.Members)
                    Add(tag, member.Type, $"{name}.{member.Name}", [.. path, new MemberStep(member.Id)], channel, routineId);
        }
    }
}
