namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private List<Slot> SystemSlots => _tagSlots[Catalog.SystemTag.Id];

        private void AddSystemSlots()
        {
            var slots = new List<Slot>();
            Add("plcSystemFirstScan", Catalog.Bool, Catalog.FirstScanId);
            Add("plcSystemOneSecond", Catalog.Bool, Catalog.SystemTimersId, Catalog.OneSecondId);
            Add("plcSystemOneMinute", Catalog.Bool, Catalog.SystemTimersId, Catalog.OneMinuteId);
            Add("plcScanTime", Catalog.Dint, Catalog.ScanTimeId);
            if (UsesUdint) Add("plcOnTime", Catalog.Udint, Catalog.OnTimeId);
            _tagSlots.Add(Catalog.SystemTag.Id, slots);

            void Add(string variable, Guid type, params Guid[] path)
            {
                var binding = new OperandBinding(Catalog.SystemTag.Id, [.. path.Select(id => new MemberStep(id))]);
                var name = TagReferences.Display(project, project.Routines[0], binding);
                slots.Add(new(variable, new(0, Guid.Empty, binding, name, Catalog.Scalar(type)!),
                    type == Catalog.Bool ? "false" : "0", Writable: false));
            }
        }

        private void AssignSystemWatches()
        {
            // Allocate after scalar, bit, and dynamic watches so controllers running old sketches keep their slot IDs.
            var next = _slots.Count + _bitWatches.Count + _dynamicWatches.Count;
            for (var index = 0; index < SystemSlots.Count; index++)
            {
                if (next > ushort.MaxValue)
                    throw new InvalidDataException("The sketch exceeds the native watch ID limit.");
                var slot = SystemSlots[index];
                SystemSlots[index] = slot with { Watch = slot.Watch with { Id = (ushort)next++ } };
            }
        }
    }

    private const string SystemClockHelpers = """
        static uint16_t plcSystemMilliseconds = 0;

        static void plcUpdateSystem(bool first, uint32_t elapsed) {
            plcSystemFirstScan = first;
            if (first) plcSystemMilliseconds = 0;
            const uint32_t toMinute = UINT32_C(60000) - plcSystemMilliseconds;
            plcSystemOneMinute = elapsed >= toMinute;
            if (plcSystemOneMinute) {
                plcSystemOneSecond = true;
                plcSystemMilliseconds = (elapsed - toMinute) % UINT32_C(60000);
            } else {
                const uint16_t previous = plcSystemMilliseconds;
                plcSystemMilliseconds += static_cast<uint16_t>(elapsed);
                plcSystemOneSecond = previous / 1000U != plcSystemMilliseconds / 1000U;
            }
        }

        static void plcClearSystemFlags() {
            plcSystemFirstScan = plcSystemOneSecond = plcSystemOneMinute = false;
        }
        """;
}
