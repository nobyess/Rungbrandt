using System.Globalization;

namespace LadderEditor.Core;

public static class PidLoop
{
    public const string Name = "PID";
    public const string TypeName = "PID_LOOP";
    public const string Loop = "Loop", PV = "PV", SP = "SP", CV = "CV";

    public static IReadOnlyList<Guid> TuningMemberIds { get; } =
    [
        Catalog.PidKpId, Catalog.PidKiId, Catalog.PidKdId, Catalog.PidOutputMinId, Catalog.PidOutputMaxId,
        Catalog.PidReverseActingId
    ];

    public static IReadOnlyList<Guid> MemberIds { get; } =
    [
        ..TuningMemberIds, Catalog.PidAutoId, Catalog.PidManualOutputId, Catalog.PidErrorId, Catalog.PidIntegralId
    ];
}

internal sealed class PidLoopState
{
    private const string RealRangeError = "PID calculation is outside the REAL range.";
    private static readonly ScalarType Real = Catalog.Scalar(Catalog.Real)!;
    private static readonly ScalarType Bool = Catalog.Scalar(Catalog.Bool)!;
    private bool _previousPower;
    private bool _previousAuto;
    private long? _previousSample;
    private float _previousPv;
    private float _integral;

    public string? Scan(LadderProject project, ScanInstruction source, bool power, long milliseconds)
    {
        var rising = power && !_previousPower;
        _previousPower = power;
        if (!rising) return null;

        var operands = source.Instruction.Operands;
        if (TagReferences.ResolveValueTarget(project, source.Routine, operands[PidLoop.Loop], null, out var error)
            is not { } loop)
            return error ?? "The PID loop tag could not be resolved.";
        if (TagReferences.ResolveValueTarget(project, source.Routine, operands[PidLoop.PV], null, out error) is not { } pvTarget)
            return error ?? "The PID PV could not be resolved.";
        if (TagReferences.ResolveValueTarget(project, source.Routine, operands[PidLoop.SP], null, out error) is not { } spTarget)
            return error ?? "The PID SP could not be resolved.";
        if (TagReferences.ResolveValueTarget(project, source.Routine, operands[PidLoop.CV], null, out error) is not { } cvTarget)
            return error ?? "The PID CV could not be resolved.";

        var instance = loop.Root.Value;
        var pv = ReadReal(pvTarget.Root.Value.AtPath(pvTarget.Reference.Steps));
        var sp = ReadReal(spTarget.Root.Value.AtPath(spTarget.Reference.Steps));
        var kp = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidKpId));
        var ki = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidKiId));
        var kd = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidKdId));
        var min = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidOutputMinId));
        var max = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidOutputMaxId));
        var manual = ReadReal(instance.Members?.GetValueOrDefault(Catalog.PidManualOutputId));
        if (!float.IsFinite(pv) || !float.IsFinite(sp) || !float.IsFinite(kp) || !float.IsFinite(ki) ||
            !float.IsFinite(kd) || !float.IsFinite(min) || !float.IsFinite(max) || !float.IsFinite(manual))
            return RealRangeError;
        if (min > max) return "PID OutputMin must be less than or equal to OutputMax.";

        var auto = ReadFlag(instance, Catalog.PidAutoId);
        var direction = ReadFlag(instance, Catalog.PidReverseActingId) ? 1f : -1f;
        var rawError = sp - pv;
        var signedError = direction * rawError;
        var proportional = kp * signedError;
        var dt = _previousSample is long previous ? (milliseconds - previous) / 1000f : 0f;
        // Differentiate the measurement so a setpoint change does not produce a derivative kick.
        var derivative = kd == 0f || dt <= 0f ? 0f : kd * (direction * (_previousPv - pv)) / dt;
        if (!float.IsFinite(rawError) || !float.IsFinite(proportional) || !float.IsFinite(derivative))
            return RealRangeError;

        var integral = _integral;
        float output;
        if (!auto || _previousSample.HasValue && !_previousAuto)
        {
            var command = auto ? ReadReal(cvTarget.Root.Value.AtPath(cvTarget.Reference.Steps)) : manual;
            if (!float.IsFinite(command)) return RealRangeError;
            output = Math.Clamp(command, min, max);
            integral = output - proportional - derivative;
        }
        else
        {
            var baseOutput = proportional + integral + derivative;
            var change = ki == 0f || dt <= 0f ? 0f : ki * signedError * dt;
            if (!float.IsFinite(baseOutput) || !float.IsFinite(change)) return RealRangeError;
            // Integrate toward a limit, then stop until the error would move back from the limit.
            if (change > 0f && baseOutput + change > max)
                change = Math.Min(change, Math.Max(0f, max - baseOutput));
            else if (change < 0f && baseOutput + change < min)
                change = Math.Max(change, Math.Min(0f, min - baseOutput));
            integral += change;
            output = proportional + integral + derivative;
            if (!float.IsFinite(output)) return RealRangeError;
            output = Math.Clamp(output, min, max);
        }
        if (!float.IsFinite(output) || !float.IsFinite(integral)) return RealRangeError;

        cvTarget.Root.Value.AtPath(cvTarget.Reference.Steps, create: true)!.Scalar = output.ToString("R", CultureInfo.InvariantCulture);
        WriteMember(instance, Catalog.PidErrorId, rawError);
        WriteMember(instance, Catalog.PidIntegralId, integral);
        _integral = integral;
        _previousPv = pv;
        _previousSample = milliseconds;
        _previousAuto = auto;
        return null;
    }

    private static float ReadReal(TagValue? value) =>
        LiveScalar.TryParse(Real, value?.Scalar, out var scalar) ? scalar.Single : float.NaN;

    private static bool ReadFlag(TagValue value, Guid id) =>
        LiveScalar.TryParse(Bool, value.Members?.GetValueOrDefault(id)?.Scalar, out var scalar) && scalar.Boolean;

    private static void WriteMember(TagValue value, Guid id, float number) =>
        value.AtPath([new MemberStep(id)], create: true)!.Scalar = number.ToString("R", CultureInfo.InvariantCulture);
}
