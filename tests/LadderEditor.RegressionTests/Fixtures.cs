using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class Fixtures
{
    internal sealed record DigitalProject(LadderProject Project, Tag Input, Tag Output, Tag Result);

    internal static Branch Bypass(LadderElement element) => new()
    {
        Paths = [new() { Elements = [element] }, new()]
    };

    internal static DigitalProject Digital()
    {
        var project = LadderProject.Create();
        project.Arithmetic = ArithmeticVersion.Legacy;
        project.Target = Esp32ProgramImage.Target;
        var input = AddTag(project, "Enable", Catalog.Bool, io: IoDirection.Input);
        var output = AddTag(project, "Mirror", Catalog.Bool, io: IoDirection.Output);
        // Stable ID shared with the host decoder check.
        var result = new Tag { Id = new("00000000-0000-0000-0000-000000000012"), Name = "Result", Type = new(Catalog.Dint) };
        project.GlobalTags.Add(result);
        var routine = project.Routines.Single();
        routine.Rungs[0].Body.Elements.AddRange([
            WithOperands(project, routine, "XIC", "Input.Enable"),
            WithOperands(project, routine, "OTE", "Output.Mirror")
        ]);
        var numeric = new Rung { Comment = "Truncate a fractional literal when moving it into a DINT." };
        numeric.Body.Elements.Add(WithOperands(project, routine, "MOV", "12.75", "Result"));
        routine.Rungs.Add(numeric);
        Assign(project, input, 36, IoPinFunction.DigitalInput);
        Assign(project, output, 18, IoPinFunction.DigitalOutput);
        return new(project, input, output, result);
    }

    internal static Tag AddTag(LadderProject project, string name, Guid type, string? value = null, IoDirection? io = null)
    {
        var tag = new Tag { Name = name, Type = new(type), IoScope = io, Value = new() { Scalar = value } };
        project.GlobalTags.Add(tag);
        return tag;
    }

    internal static Instruction WithOperands(LadderProject project, Routine routine, string name, params string[] references)
    {
        var instruction = new Instruction { Definition = name };
        foreach (var (operand, reference) in Catalog.Instruction(name)!.Operands.Zip(references))
        {
            Check(TagReferences.TryBind(project, routine, reference, operand, out var binding, out var error), error);
            instruction.Operands.Add(operand.Name, binding!);
        }
        return instruction;
    }

    internal static void Assign(LadderProject project, Tag tag, int number, IoPinFunction function)
    {
        var pin = BoardProfiles.Find(project.Target)!.Pins.Single(item => item.Number == number);
        IoConfiguration.Assign(project, pin, function, tag, IoConfiguration.Defaults(pin, function));
    }

    internal static int? Pin(LadderProject project, Tag tag) => project.IoBindings.Single(item => item.GlobalTagId == tag.Id).Pin;
}
