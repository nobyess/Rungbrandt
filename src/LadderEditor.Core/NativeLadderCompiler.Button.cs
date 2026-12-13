using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private readonly List<Slot> _buttons = [];
        private readonly Dictionary<Guid, ushort> _buttonSlots = [];

        public bool HasButtons => _buttons.Count > 0;

        private void EmitButton(Instruction instruction, int depth)
        {
            if (MomentaryButton.Target(instruction) is not Guid tagId)
                throw new InvalidDataException(TagReferences.UnmappedControlTagError);
            var target = FindSlot(tagId, []);
            if (target.Watch.Type.Id != Catalog.Bool || instruction.Id == Guid.Empty ||
                !_buttonSlots.TryAdd(instruction.Id, target.Watch.Id))
                throw new InvalidDataException("The momentary button needs a unique instruction ID and a scalar BOOL.");

            _buttons.Add(target);
            Emit(_scan, depth, $"power &= {target.Variable};");
        }

        private void WriteButtonHelpers(StringBuilder code)
        {
            if (!HasButtons) return;

            // Keep the pointer table in flash and retain only the lease and phase in RAM.
            code.AppendLine().AppendLine($$"""
                struct PlcButtonHold {
                    uint32_t lease;
                    uint32_t renewedAt;
                    uint8_t phase;
                };
                enum : uint8_t { PlcButtonIdle, PlcButtonFresh, PlcButtonHeld, PlcButtonReleased };
                static PlcButtonHold plcButtonHolds[{{_buttons.Count}}];
                static bool* const plcButtonTargets[] PROGMEM = { {{string.Join(", ", _buttons.Select(slot => $"&{slot.Variable}"))}} };

                static void plcClearButton(uint16_t index) {
                    *static_cast<bool*>(pgm_read_ptr(&plcButtonTargets[index])) = false;
                    plcButtonHolds[index].phase = PlcButtonIdle;
                    // Keep the last lease ID so a delayed refresh cannot re-latch the button.
                }

                static void plcCancelButtons() {
                    for (uint16_t index = 0; index < {{_buttons.Count}}; ++index) plcClearButton(index);
                }

                static void plcExpireButton(uint16_t index, uint32_t now) {
                    const PlcButtonHold& hold = plcButtonHolds[index];
                    if (hold.phase != PlcButtonIdle && now - hold.renewedAt >= {{MomentaryButton.LeaseMilliseconds}}UL)
                        plcClearButton(index);
                }

                static void plcExpireButtons(uint32_t now) {
                    for (uint16_t index = 0; index < {{_buttons.Count}}; ++index) plcExpireButton(index, now);
                }

                static void plcFinishButtonScan() {
                    if (plcFaulted) {
                        plcCancelButtons();
                        return;
                    }
                    for (uint16_t index = 0; index < {{_buttons.Count}}; ++index) {
                        PlcButtonHold& hold = plcButtonHolds[index];
                        if (hold.phase == PlcButtonReleased) plcClearButton(index);
                        else if (hold.phase == PlcButtonFresh) hold.phase = PlcButtonHeld;
                    }
                }

                static uint8_t plcRefreshButton(uint16_t index, bool held, uint32_t lease) {
                    const uint32_t now = millis();
                    plcExpireButton(index, now);
                    PlcButtonHold& hold = plcButtonHolds[index];
                    if (!held) {
                        if (hold.lease == lease) {
                            // Let a quick press pass power for one scan before clearing it.
                            if (hold.phase == PlcButtonFresh) hold.phase = PlcButtonReleased;
                            else if (hold.phase == PlcButtonHeld) plcClearButton(index);
                        }
                        return {{NativeMonitorAdapter.WriteAccepted}};
                    }
                    if (plcFaulted) return {{NativeMonitorAdapter.WriteFaulted}};
                    if (!plcRunning) return {{NativeMonitorAdapter.WriteInvalid}};
                    if (hold.lease == lease) {
                        if (hold.phase == PlcButtonIdle || hold.phase == PlcButtonReleased)
                            return {{NativeMonitorAdapter.WriteInvalid}};
                        hold.renewedAt = now;
                        return {{NativeMonitorAdapter.WriteAccepted}};
                    }
                    if (hold.phase != PlcButtonIdle) return {{NativeMonitorAdapter.WriteInvalid}};
                    hold = PlcButtonHold{ lease, now, PlcButtonFresh };
                    *static_cast<bool*>(pgm_read_ptr(&plcButtonTargets[index])) = true;
                    return {{NativeMonitorAdapter.WriteAccepted}};
                }

                static uint8_t plcSetButtonLease(uint16_t slot, bool held, uint32_t lease) {
                    switch (slot) {
                """);
            for (var index = 0; index < _buttons.Count; index++)
                Emit(code, 2, $"case {_buttons[index].Watch.Id}: return plcRefreshButton({index}, held, lease);");
            Emit(code, 2, $"default: return {NativeMonitorAdapter.WriteUnavailable};");
            Emit(code, 1, "}");
            code.AppendLine("}");
        }
    }
}
