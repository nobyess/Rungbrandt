using System.Text.Json;
using Avalonia.Input;
using Avalonia.Input.Platform;
using LadderEditor.Core;

namespace LadderEditor;

internal static class LadderClipboard
{
    private sealed record InstructionPayload(Guid ProjectId, Instruction Instruction);
    private sealed record RungPayload(Guid ProjectId, Rung Rung);

    private static readonly DataFormat<string> LegacyInstructionFormat = DataFormat.CreateStringApplicationFormat("org.laddereditor.instruction.v1");
    private static readonly DataFormat<string> RungFormat = DataFormat.CreateStringApplicationFormat("org.laddereditor.rung.v1");
    private static readonly JsonSerializerOptions JsonOptions = new() { RespectNullableAnnotations = true, MaxDepth = 4096 };

    public static Task CopyRungAsync(IClipboard clipboard, LadderProject project, Routine routine, Rung rung)
    {
        var logic = FormatPath(rung.Body);
        var text = string.IsNullOrWhiteSpace(rung.Comment) ? logic : $"{rung.Comment}{Environment.NewLine}{logic}";
        var data = new DataTransfer();
        var item = DataTransferItem.Create(RungFormat, JsonSerializer.Serialize(new RungPayload(project.Id, rung), JsonOptions));
        if (text.Length > 0) item.SetText(text);
        data.Add(item);
        return clipboard.SetDataAsync(data);

        string FormatPath(LadderPath path) => string.Join(" ", path.Elements.Select(element => element switch
        {
            Instruction instruction => FormatInstruction(project, routine, instruction),
            Branch branch => $"[{string.Join(" | ", branch.Paths.Select(FormatPath))}]",
            _ => ""
        }));
    }

    public static async Task<bool> HasRungAsync(IClipboard clipboard) => await ReadRungPayloadAsync(clipboard) is not null;

    public static async Task<(Rung? Rung, bool NeedsBinding)> ReadRungAsync(IClipboard clipboard, LadderProject project, Routine routine)
    {
        if (await ReadRungPayloadAsync(clipboard) is not { } payload) return (null, false);
        var sameProject = payload.ProjectId == project.Id;
        var needsBinding = false;
        var rung = new Rung { Comment = payload.Rung.Comment, Body = ClonePath(payload.Rung.Body) };
        return (rung, needsBinding);

        LadderPath ClonePath(LadderPath source)
        {
            var path = new LadderPath();
            foreach (var element in source.Elements)
            {
                if (element is Branch branch)
                    path.Elements.Add(new Branch { Paths = branch.Paths.Select(ClonePath).ToList() });
                else if (element is Instruction instruction)
                {
                    var copy = CloneInstruction(project, routine, instruction, sameProject);
                    path.Elements.Add(copy);
                    needsBinding |= copy.Operands.Count < instruction.Operands.Count;
                }
            }
            return path;
        }
    }

    private static async Task<RungPayload?> ReadRungPayloadAsync(IClipboard clipboard)
    {
        try
        {
            var json = await clipboard.TryGetValueAsync(RungFormat);
            if (json is not null)
                return JsonSerializer.Deserialize<RungPayload>(json, JsonOptions) is { Rung: { } rung } payload &&
                    payload.ProjectId != Guid.Empty && ProjectRules.HasRungShape(rung) ? payload : null;

            // Promote single instructions copied by earlier editor builds into a rung.
            var legacy = await clipboard.TryGetValueAsync(LegacyInstructionFormat);
            if (legacy is null ||
                JsonSerializer.Deserialize<InstructionPayload>(legacy, JsonOptions) is not { Instruction: { } instruction } source ||
                Catalog.Instruction(instruction.Definition) is null) return null;
            var promoted = new Rung { Body = new LadderPath { Elements = [instruction] } };
            return source.ProjectId != Guid.Empty && ProjectRules.HasRungShape(promoted) ? new(source.ProjectId, promoted) : null;
        }
        catch (JsonException) { return null; }
    }

    private static Instruction CloneInstruction(LadderProject project, Routine routine, Instruction source, bool sameProject)
    {
        var instruction = new Instruction
        {
            Definition = source.Definition,
            Sequencer = source.Sequencer,
            LeadLag = source.LeadLag,
            Hysteresis = source.Hysteresis,
            ShiftRegisterOutput = source.ShiftRegisterOutput,
            ShiftRegisterInput = source.ShiftRegisterInput
        };
        if (Catalog.Instruction(source.Definition) is not { } definition) return instruction;
        foreach (var operand in definition.Operands)
        {
            if (source.Operands.GetValueOrDefault(operand.Name) is { } binding && (sameProject || binding.Literal is not null) &&
                TagReferences.Validate(project, routine, binding, operand) is null)
                instruction.Operands.Add(operand.Name, binding);
        }
        return instruction;
    }

    private static string FormatInstruction(LadderProject project, Routine routine, Instruction instruction)
    {
        var operands = instruction.Operands.Values.Select(binding => TagReferences.Display(project, routine, binding));
        return string.Join(" ", operands.Prepend(instruction.Definition));
    }
}
