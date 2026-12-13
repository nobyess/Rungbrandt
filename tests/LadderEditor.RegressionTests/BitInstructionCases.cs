using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class BitInstructionCases
{
    internal static void IntegerWidths()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var enable = Fixtures.AddTag(project, "Enable", Catalog.Bool);
        var count = Fixtures.AddTag(project, "Count", Catalog.Dint, "-1");
        var expected = new List<(OperandBinding Destination, string Shifted, string Oversized)>();
        foreach (var type in Catalog.Scalars.Where(Catalog.IsInteger))
        {
            var width = type.Bits;
            var mask = ulong.MaxValue >> (64 - width);
            var signed = type.Kind == ValueKind.SignedInteger;
            var source = Fixtures.AddTag(project, "Source" + type.Name, type.Id, signed ? "-1" : Format(mask));
            Add("POPCNT", Catalog.Dint, "Population" + type.Name, Format((ulong)width), Format((ulong)width), source.Name);
            Add("SHL", type.Id, "Left" + type.Name, signed ? "-2" : Format(mask - 1), "0", source.Name, count.Name);
            Add("SHR", type.Id, "Right" + type.Name, Format(mask >> 1), "0", source.Name, count.Name);
        }

        Add("POPCNT", Catalog.Dint, "LiteralCount", "32", "32", "-1");
        Add("SHL", Catalog.Dint, "LiteralLeft", "-2147483648", "-2147483648", "1", "31");
        Add("SHR", Catalog.Dint, "LiteralRight", "2147483647", "2147483647", "-1", "1");

        var sint = Catalog.Scalars.Single(type => type.Name == "SINT").Id;
        var ulint = Catalog.Scalars.Single(type => type.Name == "ULINT").Id;
        var masks = new TypeMember { Name = "Masks", Type = new(sint, 2) };
        var entry = new DataType { Name = "BIT_ENTRY", Members = [masks] };
        var bank = new Tag { Name = "Bank", Type = new(entry.Id, 2) };
        bank.Value.AtPath([new IndexStep(1), new MemberStep(masks.Id), new IndexStep(0)], create: true)!.Scalar = "-1";
        routine.PrivateTags.Add(new() { Name = "Selector", Type = new(Catalog.Dint), Value = new() { Scalar = "1" } });
        project.CustomTypes.Add(entry);
        project.GlobalTags.Add(bank);
        Add("SHR", ulint, "Widened", "255", "255", "Bank[Selector].Masks[0]", "0");
        Add("SHL", ulint, "WidenedAfterShift", "254", "254", "Bank[Selector].Masks[0]", "1");
        Add("SHR", sint, "Narrowed", "-1", "-1", "SourceULINT", "0");
        var huge = Fixtures.AddTag(project, "HugeCount", ulint, Format(ulong.MaxValue));
        Add("SHR", Catalog.Dint, "HugeShift", "0", "0", "SourceDINT", huge.Name);

        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The bit instruction fixture should enter Run.");
        Scan();
        Check(Read().All(value => value == "7"), "Unpowered bit instructions must skip negative counts and leave all outputs unchanged.");
        Write(count, "1");
        Write(enable, "1");
        Scan();
        Check(Read().SequenceEqual(expected.Select(value => value.Shifted)),
            "Bit counts and zero-fill shifts must operate at each source width and fit the output width.");
        Write(count, "64");
        Scan();
        Check(Read().SequenceEqual(expected.Select(value => value.Oversized)),
            "A count equal to or greater than the source width must yield zero.");
        Write(count, "-1");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(runtime.Status().Mode == SimulatorMode.Fault &&
            runtime.Status().Fault?.Message.Contains("negative", StringComparison.OrdinalIgnoreCase) == true,
            "A powered shift with a negative count must fault.");

        project.Target = Esp32ProgramImage.Target;
        var compatibility = Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion);
        Check(compatibility?.Contains("Native Code", StringComparison.Ordinal) == true,
            "Legacy hardware VM must direct these instructions to Native Code.");

        void Add(string name, Guid type, string destination, string shifted, string oversized, params string[] operands)
        {
            var tag = Fixtures.AddTag(project, destination, type, "7");
            var instruction = Fixtures.WithOperands(project, routine, name, [.. operands, tag.Name]);
            routine.Rungs.Add(new() { Body = new() { Elements =
                [Fixtures.WithOperands(project, routine, "XIC", enable.Name), instruction] } });
            expected.Add((new(tag.Id, []), shifted, oversized));
        }

        void Scan()
        {
            runtime.Scan(TimeSpan.FromMilliseconds(20));
            Check(runtime.Status().Mode == SimulatorMode.Run, runtime.Status().Fault?.Message ?? "The bit instructions must stay in Run.");
        }

        void Write(Tag tag, string value) =>
            Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(tag.Id, []), value), out var error), error);

        string?[] Read() => runtime.ReadValues(new(routine.Id, expected.Select(value => value.Destination).ToArray()))!;
    }

    internal static void IntegerLogic()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var enable = Fixtures.AddTag(project, "Enable", Catalog.Bool);
        var sint = Catalog.Scalars.Single(type => type.Name == "SINT").Id;
        var udint = Catalog.Scalars.Single(type => type.Name == "UDINT").Id;
        var lint = Catalog.Scalars.Single(type => type.Name == "LINT").Id;
        var ulint = Catalog.Scalars.Single(type => type.Name == "ULINT").Id;
        Fixtures.AddTag(project, "Narrow", sint, "-128");
        Fixtures.AddTag(project, "Wide", udint, "384");
        Fixtures.AddTag(project, "NarrowZero", sint, "0");
        Fixtures.AddTag(project, "WideZero", ulint, "0");
        var expected = new List<(OperandBinding Destination, string Value)>();
        Add("AND", ulint, "Intersection", "128", "Narrow", "Wide");
        Add("OR", sint, "Truncated", "-128", "Wide", "Narrow");
        Add("OR", ulint, "Union", "2147483776", "-2147483648", "Narrow");
        Add("XOR", ulint, "Difference", "256", "Narrow", "Wide");
        Add("NOT", ulint, "NarrowComplement", "255", "NarrowZero");
        Add("NOT", ulint, "LiteralComplement", "4294967295", "0");
        Add("NOT", lint, "SignedComplement", "-1", "WideZero");

        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The bitwise logic fixture should enter Run.");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read().All(value => value == "7"), "Unpowered bitwise instructions must leave their destinations unchanged.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(enable.Id, []), "1"), out var error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(runtime.Status().Mode == SimulatorMode.Run, runtime.Status().Fault?.Message ?? "Bitwise logic must stay in Run.");
        Check(Read().SequenceEqual(expected.Select(result => result.Value)),
            "Bitwise logic must zero-extend raw sources, complement the source width, and fit the destination width.");

        project.Target = Esp32ProgramImage.Target;
        var compatibility = Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion);
        Check(compatibility?.Contains("Native Code", StringComparison.Ordinal) == true,
            "Legacy hardware VM must direct bitwise logic to Native Code.");

        void Add(string name, Guid type, string destination, string value, params string[] operands)
        {
            var tag = Fixtures.AddTag(project, destination, type, "7");
            var instruction = Fixtures.WithOperands(project, routine, name, [.. operands, tag.Name]);
            routine.Rungs.Add(new() { Body = new() { Elements =
                [Fixtures.WithOperands(project, routine, "XIC", enable.Name), instruction] } });
            expected.Add((new(tag.Id, []), value));
        }

        string?[] Read() => runtime.ReadValues(new(routine.Id, expected.Select(value => value.Destination).ToArray()))!;
    }

    internal static void IntegerOperands()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        Fixtures.AddTag(project, "Reading", Catalog.Real);
        Fixtures.AddTag(project, "Enabled", Catalog.Bool);
        Fixtures.AddTag(project, "Word", Catalog.Dint);
        foreach (var name in new[] { "POPCNT", "SHL", "SHR", "AND", "OR", "XOR", "NOT" })
        {
            var operands = Catalog.Instruction(name)!.Operands;
            foreach (var source in operands.Take(operands.Length - 1))
            {
                foreach (var value in new[] { "Reading", "Enabled", "Word.0", "1.5", "2147483648", "-2147483649" })
                    RejectReference(value, source);
                Check(TagReferences.TryBind(project, routine, "-2147483648", source, out _, out var sourceError), sourceError);
            }
            foreach (var value in new[] { "Reading", "Enabled", "Word.0", "0", "System.ScanTime" })
                RejectReference(value, operands[^1]);
            Check(TagReferences.TryBind(project, routine, "Word", operands[^1], out _, out var error), error);
        }

        void RejectReference(string reference, OperandDefinition operand) =>
            Check(!TagReferences.TryBind(project, routine, reference, operand, out _, out _),
                $"{operand.Name} must reject {reference}.");
    }

    private static string Format(ulong number) => number.ToString(CultureInfo.InvariantCulture);
}
