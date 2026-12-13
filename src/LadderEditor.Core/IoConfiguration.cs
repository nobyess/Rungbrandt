namespace LadderEditor.Core;

public sealed record IoMigration(IoBinding Binding, string? Reason);

public static class IoConfiguration
{
    public static IoDirection Direction(IoPinFunction function) =>
        function is IoPinFunction.DigitalInput or IoPinFunction.AnalogInput ? IoDirection.Input : IoDirection.Output;

    public static TypeUse DefaultType(IoPinFunction function) =>
        new(IsAnalog(function) ? Catalog.Real : Catalog.Bool);

    public static bool MatchesType(IoPinFunction function, TypeUse type) => !type.IsArray &&
        (IsAnalog(function) ? Catalog.IsNumeric(Catalog.Scalar(type.TypeId)) : type.TypeId == Catalog.Bool);

    public static bool MatchesTag(IoPinFunction function, Tag tag) =>
        tag.IoScope == Direction(function) && MatchesType(function, tag.Type);

    internal static bool MatchesTag(IoBinding binding, Tag tag) => binding.Function is { } function &&
        Enum.IsDefined(function) && binding.Direction == Direction(function) && MatchesTag(function, tag);

    public static string FunctionName(IoPinFunction function) => function switch
    {
        IoPinFunction.DigitalInput => "Digital Input",
        IoPinFunction.DigitalOutput => "Digital Output",
        IoPinFunction.AnalogInput => "Analog Input",
        IoPinFunction.AnalogOutput => "Analog Output",
        _ => throw new ArgumentOutOfRangeException(nameof(function))
    };

    public static BoardSignalRange? SignalRange(BoardPin pin, IoPinFunction function) => function switch
    {
        IoPinFunction.AnalogInput => pin.AnalogInputRange,
        IoPinFunction.AnalogOutput => pin.AnalogOutputRange,
        _ => null
    };

    public static IoPinSettings Defaults(BoardPin pin, IoPinFunction function) =>
        SignalRange(pin, function) is { } range ? new() { SignalMin = range.MinMv, SignalMax = range.MaxMv } : new();

    public static string? MappingError(LadderProject project, BoardPin pin, IoPinFunction function, Tag tag,
        IoPinSettings settings, Guid? replacingTagId = null)
    {
        tag = project.GlobalTags.Find(item => item.Id == tag.Id) ?? tag;
        var available = BoardProfiles.Find(project.Target)?.Pins.FirstOrDefault(candidate => candidate.Number == pin.Number);
        if (available is null) return "Choose a pin on the project's controller profile.";
        if (PinError(available, function, settings) is { } pinError) return pinError;
        if (tag.Id == Guid.Empty || !TagReferences.IsTagName(tag.Name))
            return "Enter a valid I/O tag name.";
        var direction = Direction(function);
        if (tag.IoScope != direction)
            return $"Choose an {direction}.* tag for this pin.";
        if (!MatchesType(function, tag.Type))
            return IsAnalog(function) ? "Choose a scalar integer or real tag." : "Choose a BOOL tag.";
        if (project.Routines.Any(routine => routine.PrivateTags.Any(item => item.Id == tag.Id)))
            return "Choose a project-wide tag.";
        if (MomentaryButton.OwnsTag(project, tag.Id))
            return "A momentary button needs an internal BOOL tag. Choose a different tag for physical I/O.";
        if (project.GlobalTags.Any(item => item.Id != tag.Id && item.IoScope == direction &&
            item.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase)))
            return $"A tag named {direction}.{tag.Name} already exists.";

        var occupant = project.IoBindings.FirstOrDefault(binding => binding.Pin == pin.Number);
        if (replacingTagId is Guid replaced && replaced != tag.Id && occupant?.GlobalTagId != replaced)
            return "The pin assignment changed. Select the pin again.";
        if (occupant is not null && occupant.GlobalTagId != tag.Id && occupant.GlobalTagId != replacingTagId)
            return $"{available.Label} is already assigned.";
        return null;
    }

    public static void Assign(LadderProject project, BoardPin pin, IoPinFunction function, Tag tag, IoPinSettings settings,
        Guid? replacingTagId = null)
    {
        tag = project.GlobalTags.Find(item => item.Id == tag.Id) ?? tag;
        if (MappingError(project, pin, function, tag, settings, replacingTagId) is { } error)
            throw new InvalidOperationException(error);

        if (replacingTagId is Guid replaced && replaced != tag.Id) Unmap(project, replaced);
        if (!project.GlobalTags.Contains(tag)) project.GlobalTags.Add(tag);
        var mapping = new IoBinding(tag.Id, Direction(function), $"GPIO{pin.Number}")
        {
            Function = function,
            Pin = pin.Number,
            Settings = settings
        };
        var index = project.IoBindings.FindIndex(binding => binding.GlobalTagId == tag.Id);
        if (index < 0) project.IoBindings.Add(mapping);
        else project.IoBindings[index] = mapping;
    }

    public static void Unmap(LadderProject project, Guid tagId)
    {
        var index = project.IoBindings.FindIndex(binding => binding.GlobalTagId == tagId);
        if (index >= 0 && project.IoBindings[index] is { Pin: not null } binding)
            project.IoBindings[index] = binding with { Pin = null };
    }

    public static IReadOnlyList<IoMigration> Review(LadderProject project, BoardProfile target) =>
        project.IoBindings.Select(binding => new IoMigration(binding, Incompatibility(binding, target))).ToArray();

    public static void ChangeTarget(LadderProject project, BoardProfile target)
    {
        for (var index = 0; index < project.IoBindings.Count; index++)
        {
            var binding = project.IoBindings[index];
            if (binding.Pin is not int number) continue;
            project.IoBindings[index] = Incompatibility(binding, target) is null
                ? binding with { Channel = $"GPIO{number}" } : binding with { Pin = null };
        }
        project.Target = target.Target;
    }

    public static string? HardwareError(LadderProject project)
    {
        if (BoardProfiles.Find(project.Target) is not { } target)
            return "Choose a supported controller profile before downloading to hardware.";
        foreach (var binding in project.IoBindings.Where(binding => binding.Pin.HasValue))
        {
            var tag = project.GlobalTags.Find(item => item.Id == binding.GlobalTagId);
            if (tag is null || !MatchesTag(binding, tag))
                return $"{binding.Channel}: An I/O tag's scope and type must match its pin function.";
            if (Incompatibility(binding, target) is { } reason)
                return $"{TagReferences.DisplayName(tag)}: {reason}";
        }

        var shifts = Instructions(project).Where(instruction => instruction.Definition == ShiftRegisterOutput.Name).ToArray();
        var shiftPins = new HashSet<int>();
        foreach (var shift in shifts)
        foreach (var signal in ShiftRegisterOutput.PinOperands)
        {
            if (!shift.Operands.TryGetValue(signal, out var operand) && signal == ShiftRegisterOutput.OutputEnable) continue;
            var mapping = operand is { Steps.Count: 0 } ? project.IoBindings.Find(binding => binding.GlobalTagId == operand.TagId) : null;
            if (mapping is not { Function: IoPinFunction.DigitalOutput, Pin: int pin })
                return $"SRO {signal} needs a BOOL assigned to a physical digital output.";
            if (mapping.Settings?.ActiveLow == true)
                return $"SRO {signal} ({mapping.Channel}) needs an Active High pin. Set relay polarity on the SRO block.";
            if (target.IsClassicEsp32 && pin == 12 && signal != ShiftRegisterOutput.SerialData)
                return "GPIO12 is reserved for SRO Serial Data on this ESP32 board.";
            shiftPins.Add(pin);
        }

        if (target.IsClassicEsp32 && project.IoBindings.Find(binding => binding.Pin == 12) is { } dataPin &&
            !shifts.Any(shift => shift.Operands.GetValueOrDefault(ShiftRegisterOutput.SerialData)?.TagId == dataPin.GlobalTagId))
            return "Assign GPIO12 to SRO Serial Data or choose a different pin. GPIO12 is a boot strapping pin.";

        var inputPins = new HashSet<int>();
        foreach (var shift in Instructions(project).Where(instruction => instruction.Definition == ShiftRegisterInput.Name))
        foreach (var signal in ShiftRegisterInput.PinOperands)
        {
            var input = signal == ShiftRegisterInput.SerialData;
            var required = input ? IoPinFunction.DigitalInput : IoPinFunction.DigitalOutput;
            var operand = shift.Operands.GetValueOrDefault(signal);
            var mapping = operand is { Literal: null, Steps.Count: 0 }
                ? project.IoBindings.Find(binding => binding.GlobalTagId == operand.TagId) : null;
            if (mapping is not { Pin: int pin } || mapping.Function != required)
                return $"SRI {signal} needs a BOOL assigned to a physical {FunctionName(required).ToLowerInvariant()}.";
            if (mapping.Settings?.ActiveLow == true)
                return $"SRI {signal} ({mapping.Channel}) needs an Active High pin. Set input polarity on the SRI block.";
            if (input && mapping.Settings is { } settings &&
                (settings.Pull != IoPull.None || settings.OnDebounceMs != 0 || settings.OffDebounceMs != 0))
                return $"SRI Serial Data ({mapping.Channel}) needs no pull resistor and zero debounce.";
            if (target.IsClassicEsp32 && ShiftRegisterInput.ReservedRole(pin) is { } reserved && reserved != signal)
                return $"GPIO{pin} is reserved for SRI {reserved} on this ESP32 board.";
            if (shiftPins.Contains(pin) || !inputPins.Add(pin))
                return $"SRI {signal} ({mapping.Channel}) needs exclusive control of the pin.";
        }
        if (target.IsClassicEsp32)
            foreach (var mapping in project.IoBindings)
                if (mapping.Pin is int pin && ShiftRegisterInput.ReservedRole(pin) is { } role && !inputPins.Contains(pin))
                    return $"Assign GPIO{pin} to SRI {role} or choose a different pin. GPIO{pin} is a boot strapping pin.";
        return null;
    }

    internal static IReadOnlyList<string> HardwareWarnings(LadderProject project)
    {
        var assigned = project.IoBindings.Where(binding => binding.Pin.HasValue).Select(binding => binding.GlobalTagId).ToHashSet();
        var legacy = project.IoBindings.Where(binding => binding.Pin is null).Select(binding => binding.GlobalTagId).ToHashSet();
        if (legacy.Count > 0) legacy.IntersectWith(UsedTags(project));
        return project.GlobalTags.Where(tag => !assigned.Contains(tag.Id) && (tag.IoScope.HasValue || legacy.Contains(tag.Id)))
            .OrderBy(tag => tag.IoScope).ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tag => $"{TagReferences.DisplayName(tag)} has no assigned pin.")
            .ToArray();
    }

    internal static string? ShapeError(LadderProject project)
    {
        if (project.Target is { } target && (string.IsNullOrWhiteSpace(target.ProfileId) || target.Revision <= 0))
            return "The project contains an invalid controller profile.";
        if (project.GlobalTags.Any(tag => tag.IoScope.HasValue && (tag.Type.IsArray ||
            Catalog.Scalar(tag.Type.TypeId) is null)))
            return "Input and Output tags need a scalar BOOL, integer, or real type.";

        var tags = new HashSet<Guid>();
        var pins = new HashSet<int>();
        foreach (var binding in project.IoBindings)
        {
            var tag = project.GlobalTags.Find(item => item.Id == binding.GlobalTagId);
            if (tag is null || tag.Type.IsArray || Catalog.Scalar(tag.Type.TypeId) is null ||
                string.IsNullOrWhiteSpace(binding.Channel) || !tags.Add(binding.GlobalTagId))
                return "Each I/O binding needs a distinct scalar global tag and a channel.";
            if (binding.Function is not { } function)
            {
                if (binding.Pin.HasValue || binding.Settings is not null)
                    return "A pin mapping needs an I/O function.";
                continue;
            }
            if (!MatchesTag(binding, tag))
                return "An I/O tag's scope and type must match its pin function.";
            if (binding.Pin is int number && (number < 0 || !pins.Add(number)))
                return "Each physical pin can be assigned to only one I/O tag.";
            if (binding.Settings is { } settings && SettingsError(function, settings) is { } error) return error;
        }
        return null;
    }

    private static string? Incompatibility(IoBinding binding, BoardProfile target)
    {
        if (binding.Pin is not int number || binding.Function is not { } function)
            return "Assign a pin in Build Center → I/O Mapping.";
        var pin = target.Pins.FirstOrDefault(item => item.Number == number);
        return pin is null ? $"{binding.Channel} is unavailable on {target.Name}." :
            PinError(pin, function, binding.Settings ?? Defaults(pin, function));
    }

    private static string? PinError(BoardPin pin, IoPinFunction function, IoPinSettings settings)
    {
        if (!pin.Functions.Contains(function)) return $"{pin.Label} does not support this I/O function.";
        if (function == IoPinFunction.DigitalInput && settings.Pull != IoPull.None && !pin.SupportsPull)
            return $"{pin.Label} does not support an internal pull resistor.";
        if (function == IoPinFunction.DigitalInput && settings.Pull == IoPull.Down && !pin.SupportsPullDown)
            return $"{pin.Label} supports internal pull-up only.";
        if (SignalRange(pin, function) is { } range &&
            (settings.SignalMin < range.MinMv || settings.SignalMax > range.MaxMv))
            return $"Enter signal endpoints within the {range.MinMv:0} to {range.MaxMv:0} mV profile range.";
        return SettingsError(function, settings);
    }

    private static string? SettingsError(IoPinFunction function, IoPinSettings settings)
    {
        if (function == IoPinFunction.DigitalInput &&
            (!Enum.IsDefined(settings.Pull) || settings.OnDebounceMs < 0 || settings.OffDebounceMs < 0))
            return "Choose a valid pull resistor and nonnegative debounce times.";
        if (IsAnalog(function) &&
            (!double.IsFinite(settings.SignalMin) || !double.IsFinite(settings.SignalMax) ||
             settings.SignalMin < 0 || settings.SignalMax <= settings.SignalMin ||
             !double.IsFinite(settings.EngineeringMin) || !double.IsFinite(settings.EngineeringMax) ||
             settings.EngineeringMin == settings.EngineeringMax))
            return "Enter increasing signal endpoints and distinct engineering endpoints.";
        if (function == IoPinFunction.AnalogInput && settings.DampingMs < 0)
            return "Enter a nonnegative damping time.";
        if (function == IoPinFunction.AnalogOutput &&
            (!double.IsFinite(settings.RampPerSecond) || settings.RampPerSecond < 0))
            return "Enter a nonnegative ramp rate.";
        if (Direction(function) == IoDirection.Output &&
            (!ValidOutput(settings.Stop, function) || !ValidOutput(settings.Fault, function)))
            return function == IoPinFunction.DigitalOutput ? "Choose Off, On, or Hold Last output behavior." :
                "Enter a finite Stop and Fault value or choose Hold Last.";
        return null;
    }

    private static bool IsAnalog(IoPinFunction function) =>
        function is IoPinFunction.AnalogInput or IoPinFunction.AnalogOutput;

    private static bool ValidOutput(IoOutputBehavior behavior, IoPinFunction function) =>
        behavior.HoldLast || (function == IoPinFunction.DigitalOutput ? behavior.Value is 0 or 1 : double.IsFinite(behavior.Value));

    internal static IEnumerable<Instruction> Instructions(LadderProject project) =>
        project.Routines.SelectMany(routine => routine.Rungs)
            .SelectMany(rung => ProjectRules.Paths(rung.Body))
            .SelectMany(path => path.Elements.OfType<Instruction>());

    private static HashSet<Guid> UsedTags(LadderProject project)
    {
        var used = new HashSet<Guid>();
        foreach (var binding in Instructions(project).SelectMany(instruction => instruction.Operands.Values))
        {
            used.Add(binding.TagId);
            foreach (var index in binding.Steps.OfType<IndexStep>())
                if (index.IndexTagId is Guid tagId) used.Add(tagId);
        }
        return used;
    }
}
