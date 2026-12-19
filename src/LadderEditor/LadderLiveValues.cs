using LadderEditor.Core;

namespace LadderEditor;

internal sealed class LadderLiveValues
{
    private readonly List<(Guid Instruction, int Index, bool Instance)> _fields = [];
    private readonly List<(Guid Instruction, int[] Indices)> _numericFields = [];
    public IReadOnlyList<LiveReference> References { get; }

    public LadderLiveValues(LadderProject project, Guid routineId, IEnumerable<Rung> rungs)
    {
        var references = new List<LiveReference>();
        foreach (var rung in rungs)
        foreach (var instruction in ProjectRules.Paths(rung.Body).SelectMany(path => path.Elements).OfType<Instruction>())
        {
            var definition = Catalog.Instruction(instruction.Definition);
            if (definition?.Name == Sequencer.Name)
            {
                if (instruction.Operands.GetValueOrDefault(Sequencer.Instance) is { Literal: null, Steps.Count: 0 } instance)
                {
                    _numericFields.Add((instruction.Id, [references.Count]));
                    Add(instance.WithMember(Catalog.SeqPositionId));
                }
                continue;
            }
            if (definition is { HasOperandRows: true })
            {
                var rows = InstanceRows.For(definition.Name);
                var indices = Enumerable.Repeat(-1, definition.Operands.Length + (rows?.Members.Count ?? 0)).ToArray();
                for (var index = 0; index < definition.Operands.Length; index++)
                {
                    var field = definition.Operands[index];
                    if (field.Name == rows?.Header || field.WholeArray) continue;
                    if (definition.Name == ShiftRegisterOutput.Name && field.Name != ShiftRegisterOutput.Data) continue;
                    if (definition.Name == ShiftRegisterInput.Name && field.Name != ShiftRegisterInput.Destination) continue;
                    if (OperandReadout.Binding(instruction, field.Name) is not { Literal: null } address) continue;
                    indices[index] = references.Count;
                    Add(address);
                }
                if (rows is not null && instruction.Operands.GetValueOrDefault(rows.Header) is { } instance)
                    foreach (var (member, index) in rows.Members.Select((id, index) => (id, index)))
                    {
                        indices[definition.Operands.Length + index] = references.Count;
                        Add(instance.WithMember(member));
                    }
                _numericFields.Add((instruction.Id, indices));
                continue;
            }
            var fields = InstanceValueFields.For(definition);
            var operand = fields?.Operand ?? definition?.BooleanOperand;
            if (operand is null || !instruction.Operands.TryGetValue(operand.Name, out var binding)) continue;
            _fields.Add((instruction.Id, references.Count, fields is not null));
            if (fields is null) Add(binding);
            else
            {
                Add(fields.Member(binding, InstructionField.Preset));
                Add(fields.Member(binding, InstructionField.Accumulated));
            }
        }
        References = references;

        void Add(OperandBinding binding) => references.Add(LiveReferenceComparer.Scoped(project, routineId, binding));
    }

    public IReadOnlyDictionary<Guid, SimulatorInstructionState> Readouts(Func<LiveReference, string?> getValue)
    {
        var values = References.Select(getValue).ToArray();
        var readouts = _fields.ToDictionary(field => field.Instruction, field => field.Instance
            ? new SimulatorInstructionState(false, values[field.Index], values[field.Index + 1])
            : new SimulatorInstructionState(false, null, null,
                bool.TryParse(values[field.Index], out var boolean) ? boolean : null));
        foreach (var field in _numericFields)
            readouts.Add(field.Instruction, new(false, null, null,
                NumericValues: field.Indices.Select(index => index < 0 ? null : values[index]).ToArray()));
        return readouts;
    }
}
