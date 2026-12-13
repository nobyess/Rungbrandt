namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private bool _usesSequencer;

        private void EmitSequencer(Instruction instruction, int depth)
        {
            _usesSequencer = true;
            var settings = Sequencer.Settings(instruction);
            var (members, _) = BindInstanceMembers(instruction.Operands[Sequencer.Instance],
                [Catalog.SeqStepId, Catalog.SeqBackId, Catalog.SeqResetId, Catalog.SeqPositionId,
                    Catalog.SeqOutputId, Catalog.SeqEnabledId, Catalog.SeqDoneId, Catalog.SeqHomeId], depth);
            Emit(_scan, depth, "{");
            Emit(_scan, depth + 1, "static PlcSequencerState sequence = {};");
            Emit(_scan, depth + 1, $"sequence.scan(power, {settings.Length}, {(settings.Loop ? "true" : "false")}, {string.Join(", ", members)});");
            Emit(_scan, depth, "}");
        }
    }

    private const string SequencerHelper = """
        struct PlcSequencerState {
            bool previousStep;
            bool previousBack;

            void scan(bool power, uint8_t length, bool wrap, bool step, bool back, bool reset,
                      int32_t& position, int32_t& output, bool& enabled, bool& done, bool& home) {
                // Track both inputs during reset and while disabled so a held command cannot retrigger.
                const bool forward = step && !previousStep;
                const bool reverse = back && !previousBack;
                previousStep = step;
                previousBack = back;
                if (plcSystemFirstScan || reset || position < 1 || position > length) position = 1;
                else if (power && forward != reverse) {
                    position += forward ? 1 : -1;
                    if (position > length) position = wrap ? 1 : length;
                    if (position < 1) position = wrap ? length : 1;
                }
                enabled = power;
                done = position == length;
                home = position == 1;
                output = plcSignedWord(UINT32_C(1) << (position - 1));
            }
        };
        """;
}
