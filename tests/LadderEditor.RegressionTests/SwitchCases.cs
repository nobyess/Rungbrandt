using System.Buffers.Binary;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class SwitchCases
{
    internal static void MaintainedSwitch()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var enable = Fixtures.AddTag(project, "Enable", Catalog.Bool);
        var result = Fixtures.AddTag(project, "Result", Catalog.Bool);
        Fixtures.AddTag(project, "OutputPin", Catalog.Bool, io: IoDirection.Output);
        Fixtures.AddTag(project, "Word", Catalog.Dint);
        var routine = project.Routines.Single();
        var state = new Tag { Name = "SwitchState", Type = new(Catalog.Bool) };
        routine.PrivateTags.Add(state);
        var control = Fixtures.WithOperands(project, routine, "SW", "SwitchState");
        var rung = routine.Rungs.Single();
        rung.Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Enable"), control,
            Fixtures.WithOperands(project, routine, "OTE", "Result")
        ]);

        var operand = Catalog.Instruction("SW")!.Operands.Single();
        Check(TagReferences.TryBind(project, routine, "Enable", operand, out _, out _) &&
            !TagReferences.TryBind(project, routine, "Output.OutputPin", operand, out _, out _) &&
            !TagReferences.TryBind(project, routine, "Word.0", operand, out _, out _),
            "SW should accept both private and global BOOL tags and reject I/O tags and indirect bits.");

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

        var image = Esp32ProgramImage.Compile(project, bytecodeVersion: 1);
        var package = BuildCenter.PrepareEsp32Download(project, Esp32ProgramImage.MaximumSize, bytecodeVersion: 1, includeProject: true);
        var imageSize = BinaryPrimitives.ReadInt32LittleEndian(package.Payload.AsSpan(4));
        var uploaded = ProjectFile.Deserialize(Esp32ProjectArchive.UnpackProject(package.Payload[(8 + imageSize)..]));
        Check(uploaded.Routines[0].Rungs[0].Body.Elements[1] is Instruction { Definition: "SW" },
            "The editable controller archive must retain the SW instruction.");

        var contact = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var xic = Fixtures.WithOperands(contact, contact.Routines[0], "XIC", "SwitchState");
        contact.Routines[0].Rungs[0].Body.Elements[1] = new Instruction { Id = control.Id, Definition = xic.Definition, Operands = xic.Operands };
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
                maintained.ButtonSlots.Count == 0 && maintained.BuildId != plain.BuildId &&
                WithoutBuildHash(maintained) == WithoutBuildHash(plain),
                "SW should use a regular native BOOL watch and generate the same logic and live writes as XIC.");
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
}
