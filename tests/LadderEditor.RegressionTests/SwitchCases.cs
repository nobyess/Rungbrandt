using System.Buffers.Binary;
using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class SwitchCases
{
    internal static void MaintainedSwitch()
    {
        CheckSwitchOperands();
        foreach (var type in Catalog.Scalars.Where(Catalog.IsInteger)) CheckBitSwitches(type);

        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var enable = Fixtures.AddTag(project, "Enable", Catalog.Bool);
        var result = Fixtures.AddTag(project, "Result", Catalog.Bool);
        var word = Fixtures.AddTag(project, "Word", Catalog.Dint);
        var routine = project.Routines.Single();
        var state = new Tag { Name = "SwitchState", Type = new(Catalog.Bool) };
        routine.PrivateTags.Add(state);
        var control = Fixtures.WithOperands(project, routine, "SW", "SwitchState");
        var rung = routine.Rungs.Single();
        rung.Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Enable"), control,
            Fixtures.WithOperands(project, routine, "OTE", "Result")
        ]);

        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(ProjectFile.Serialize(project)));
        var stateReference = new OperandBinding(state.Id, []);
        var resultReference = new OperandBinding(result.Id, []);
        Check(runtime.Run(), "The switch fixture should enter Run.");
        Scan();
        Check(Read() is ["false", "false"], "The switch and downstream coil should begin off.");
        Toggle();
        Check(Read() is ["false", "false"], "A switch click should queue its ordinary BOOL toggle for the next scan.");
        Scan();
        Check(Read() is ["true", "false"] && runtime.Snapshot().Instructions[control.Id] is { OperandValue: true, Active: false },
            "SW should show the on tag state independently of upstream rung power.");

        Check(runtime.TryWriteValue(new(runtime.Revision, routine.Id, new(enable.Id, []), "true"), out var writeError), writeError);
        Scan();
        Check(Read() is ["true", "true"], "An on switch should pass upstream rung power.");
        runtime.Stop();
        Check(runtime.Run(), "The switch fixture should return to Run.");
        Scan();
        Check(Read() is ["true", "true"], "An on switch should remain on through Stop and Run.");
        Toggle();
        Scan();
        Check(Read() is ["false", "false"], "The next click should open the contact and turn off the coil.");

        rung.Body.Elements.Insert(2, Fixtures.WithOperands(project, routine, "SW", "Word.31"));
        var image = Esp32ProgramImage.Compile(project, bytecodeVersion: 1);
        var package = BuildCenter.PrepareEsp32Download(project, Esp32ProgramImage.MaximumSize, bytecodeVersion: 1, includeProject: true);
        var imageSize = BinaryPrimitives.ReadInt32LittleEndian(package.Payload.AsSpan(4));
        var uploaded = ProjectFile.Deserialize(Esp32ProjectArchive.UnpackProject(package.Payload[(8 + imageSize)..]));
        Check(uploaded.Routines[0].Rungs[0].Body.Elements[1] is Instruction { Definition: "SW" } &&
            uploaded.Routines[0].Rungs[0].Body.Elements[2] is Instruction { Definition: "SW" } bitSwitch &&
            bitSwitch.Operands["Tag"].Steps is [BitStep { Bit: 31 }],
            "The editable controller archive must retain both the BOOL and bit switches.");

        var contact = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var elements = contact.Routines[0].Rungs[0].Body.Elements;
        for (var i = 0; i < elements.Count; i++)
            if (elements[i] is Instruction { Definition: "SW" } sw)
                elements[i] = new Instruction { Id = sw.Id, Definition = "XIC", Operands = sw.Operands };
        var contactImage = Esp32ProgramImage.Compile(contact, bytecodeVersion: 1);
        Check(image.AsSpan(Esp32ProgramImage.HeaderSize).SequenceEqual(contactImage.AsSpan(Esp32ProgramImage.HeaderSize)) &&
            ProjectFile.ProgramSignature(project) != ProjectFile.ProgramSignature(contact),
            "SW should use the same legacy VM code as XIC and keep its own project identity.");

        foreach (var target in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
        {
            project.Target = contact.Target = target;
            var maintained = NativeLadderCompiler.Compile(project);
            var plain = NativeLadderCompiler.Compile(contact);
            Check(maintained.RbpEngineeringWatches.Any(watch => watch.Binding.TagId == state.Id && watch.RoutineId == routine.Id) &&
                maintained.Watches.Single(watch => watch.Binding.TagId == word.Id).Type.Id == Catalog.Dint &&
                maintained.ButtonSlots.Count == 0 && maintained.BuildId != plain.BuildId &&
                WithoutBuildHash(maintained) == WithoutBuildHash(plain),
                "SW should reuse the BOOL and DINT watches and generate the same logic and live writes as XIC.");
        }

        static string WithoutBuildHash(NativeLadderBuild build)
        {
            const string declaration = "static const uint8_t rbpBuildId[] PROGMEM = {";
            int start = build.SketchSource.IndexOf(declaration, StringComparison.Ordinal);
            Check(start >= 0, "Missing RBP build identity.");
            int end = build.SketchSource.IndexOf("};", start, StringComparison.Ordinal);
            return build.SketchSource.Remove(start, end - start);
        }

        string?[]? Read() => runtime.ReadValues(new(routine.Id, [stateReference, resultReference]));
        void Scan() => runtime.Scan(TimeSpan.FromMilliseconds(20));
        void Toggle() => Check(runtime.TryWriteValues(runtime.Revision,
            [new(new(routine.Id, stateReference), null, Toggle: true)], out _, out var error), error);
    }

    private static void CheckSwitchOperands()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        Fixtures.AddTag(project, "Enable", Catalog.Bool);
        Fixtures.AddTag(project, "Word", Catalog.Dint);
        Fixtures.AddTag(project, "OutputPin", Catalog.Bool, io: IoDirection.Output);
        Fixtures.AddTag(project, "Analog", Catalog.Dint, io: IoDirection.Input);
        Fixtures.AddTag(project, "Level", Catalog.Real);
        Fixtures.AddTag(project, "Timer", Catalog.TimerId);
        project.GlobalTags.Add(new() { Name = "Words", Type = new(Catalog.Dint, 2) });
        var operand = Catalog.Instruction("SW")!.Operands.Single();
        var button = Catalog.Instruction("BTN")!.Operands.Single();
        Check(TagReferences.TryBind(project, routine, "Enable", operand, out _, out _) &&
            TagReferences.TryBind(project, routine, "Global.Word.0", operand, out _, out _) &&
            !TagReferences.TryBind(project, routine, "Word.0", button, out _, out _) &&
            TagReferences.PickerChoices(project, routine, "Word.", button).Count == 0,
            "SW should accept an internal BOOL or a fixed bit. BTN still requires a whole BOOL.");
        foreach (var path in new[] { "Output.OutputPin", "Input.Analog.0", "Word", "Word.32", "Level.0",
                     "Words[0].0", "Words[Word].0", "Timer.DN", "Timer.PRE.0", "System.ScanTime.0" })
            Check(!TagReferences.TryBind(project, routine, path, operand, out _, out _), $"SW must reject {path}.");
        foreach (var prefix in new[] { "Input.Analog.", "Words[", "Words[0].", "Timer.", "Timer.PRE." })
            Check(TagReferences.PickerChoices(project, routine, prefix, operand).Count == 0,
                $"The SW picker must not offer values under {prefix}");
    }

    private static void CheckBitSwitches(ScalarType type)
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        var signed = type.Kind == ValueKind.SignedInteger;
        var word = new Tag { Name = "Flags", Type = new(type.Id), Value = new() { Scalar = "2" } };
        (signed ? project.GlobalTags : routine.PrivateTags).Add(word);
        var result = Fixtures.AddTag(project, "Result", Catalog.Bool);
        var operand = Catalog.Instruction("SW")!.Operands.Single();
        var prefix = signed ? "Global.Flags" : "Private.Flags";
        var choices = TagReferences.PickerChoices(project, routine, prefix + ".", operand);
        Check(TagReferences.PickerChoices(project, routine, "Flags", operand).Any(c => c.BrowseSuffix == ".") &&
            choices.Count == type.Bits && choices.Any(c => c.Reference == $"{prefix}.{type.Bits - 1}") &&
            !TagReferences.TryBind(project, routine, $"{prefix}.{type.Bits}", operand, out _, out _),
            $"SW should offer exactly the valid {type.Name} bit range.");

        var low = Fixtures.WithOperands(project, routine, "SW", "Flags.0");
        var high = Fixtures.WithOperands(project, routine, "SW", $"{prefix}.{type.Bits - 1}");
        routine.Rungs.Single().Body.Elements.AddRange([low, high, Fixtures.WithOperands(project, routine, "OTE", "Result")]);
        BooleanOperandValue.For(project, routine, low)!.Toggle();
        Check(word.Value.Scalar == "3", $"An offline {type.Name} SW toggle should preserve the adjacent initial bit.");

        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(ProjectFile.Serialize(project)));
        Check(runtime.Run(), $"The {type.Name} switch fixture should enter Run.");
        Check(runtime.TryWriteValues(runtime.Revision, [
            new(new(routine.Id, low.Operands["Tag"]), null, Toggle: true),
            new(new(routine.Id, high.Operands["Tag"]), null, Toggle: true)
        ], out _, out var error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        var top = (decimal)(1UL << (type.Bits - 1)) * (signed ? -1 : 1);
        Check(Read() is [var value, "false"] && value == (top + 2).ToString(CultureInfo.InvariantCulture) &&
            runtime.Snapshot().Instructions[high.Id] is { OperandValue: true, Active: false },
            $"Two queued {type.Name} switches must preserve adjacent bits and show state independently of rung power.");
        Check(runtime.TryToggle(low.Id, out error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read() is [_, "true"], $"Both {type.Name} switches should pass power.");
        Check(runtime.TryToggle(high.Id, out error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read() is ["3", "false"], $"Opening the high {type.Name} switch must clear only that bit.");

        string?[]? Read() => runtime.ReadValues(new(routine.Id, [new(word.Id, []), new(result.Id, [])]));
    }
}
