using System.Globalization;

namespace LadderEditor.Core;

internal sealed class SimulatedLeadLag
{
    private static readonly ScalarType Bool = Catalog.Scalar(Catalog.Bool)!;
    private readonly Tag _controller;
    private readonly Tag _units;
    private readonly OperandBinding? _demand;
    private readonly LeadLagSettings _settings;
    private State _state;

    private sealed class State(int count)
    {
        public readonly Unit[] Units = new Unit[count];
        // Keep the actual order in every mode so switching to Cyclic online preserves it.
        public readonly List<int> StartOrder = new(count);
        public int Cursor, NextStart;
        public bool Rotate, Reset;
        public long? LastScan, LastStart, LastStop;
    }

    private struct Unit
    {
        public bool Eligible, Feedback, Command;
        public int Runtime, FractionMs;
        public long MissingMs;
    }

    public SimulatedLeadLag(LadderProject project, Routine routine, Instruction instruction)
    {
        _controller = TagFor(LeadLag.Controller);
        _units = TagFor(LeadLag.Units);
        _demand = instruction.Operands.GetValueOrDefault(LeadLag.Demand);
        _settings = LeadLag.Settings(instruction);
        _state = new(_units.Type.Length!.Value);

        Tag TagFor(string operand) => routine.PrivateTags.Concat(project.GlobalTags)
            .First(tag => tag.Id == instruction.Operands[operand].TagId);
    }

    public (Guid Controller, Guid Units) Ownership => (_controller.Id, _units.Id);

    public void InheritState(SimulatedLeadLag previous)
    {
        _state = previous._state;
        if (_settings.Rotation == LeadLagRotation.Cyclic && previous._settings.Rotation != LeadLagRotation.Cyclic &&
            _state.StartOrder.Count > 0)
            _state.Cursor = _state.StartOrder[0];
    }

    public void ClearOutputs(List<(TagValue Value, string? Before)>? changed = null)
    {
        Clear(_controller.Value, Catalog.LlRunningId, "0");
        Clear(_controller.Value, Catalog.LlAvailableId, "0");
        Clear(_controller.Value, Catalog.LlLeadIndexId, "-1");
        Clear(_controller.Value, Catalog.LlInsufficientId, "false");
        Clear(_controller.Value, Catalog.LlSatisfiedId, "false");
        for (var i = 0; i < _state.Units.Length; i++)
        {
            var unit = UnitValue(i);
            Clear(unit, Catalog.LlCommandId, "false");
            Clear(unit, Catalog.LlLeadId, "false");
        }

        void Clear(TagValue root, Guid id, string idle)
        {
            var field = Member(root, id);
            if (field.Scalar == idle) return;
            changed?.Add((field, field.Scalar));
            field.Scalar = idle;
        }
    }

    public string? Scan(LadderProject project, Routine routine, Tag system, bool enabled, bool firstScan, long now)
    {
        var controller = _controller.Value;
        var demand = 0;
        if (enabled)
        {
            if (_demand is null) demand = Number(controller, Catalog.LlDemandId);
            else if (_demand.Literal is { } literal) demand = int.Parse(literal, CultureInfo.InvariantCulture);
            else
            {
                var target = TagReferences.ResolveValueTarget(project, routine, _demand, system, out var error);
                if (target is not { } value) return error ?? "LLC could not read Demand.";
                int.TryParse(value.Root.Value.AtPath(value.Reference.Steps)?.Scalar, CultureInfo.InvariantCulture, out demand);
            }
            demand = Math.Max(0, demand);
        }

        var state = _state;
        firstScan |= state.LastScan is null;
        var elapsed = firstScan ? 0 : now - state.LastScan!.Value;
        state.LastScan = now;
        if (firstScan)
        {
            state.StartOrder.Clear();
            state.LastStart = state.LastStop = null;
        }

        var rotate = Read(controller, Catalog.LlRotateId);
        var reset = Read(controller, Catalog.LlResetId);
        var rotateEdge = !firstScan && rotate && !state.Rotate;
        var resetEdge = !firstScan && reset && !state.Reset;
        state.Rotate = rotate;
        state.Reset = reset;

        var available = 0;
        var running = 0;
        var previousCount = state.StartOrder.Count;
        for (var i = 0; i < state.Units.Length; i++)
        {
            ref var unit = ref state.Units[i];
            var value = UnitValue(i);
            var ready = Read(value, Catalog.LlReadyId);
            var feedback = Read(value, Catalog.LlFeedbackId);
            var failed = !resetEdge && Read(value, Catalog.LlFailedId);
            unit.Runtime = Math.Max(0, Number(value, Catalog.LlRuntimeId));
            if (feedback)
            {
                running++;
                var total = unit.FractionMs + elapsed;
                unit.Runtime = (int)Math.Min(int.MaxValue, unit.Runtime + total / 1000);
                unit.FractionMs = (int)(total % 1000);
            }
            Write(value, Catalog.LlRuntimeId, unit.Runtime);

            // A lost proof starts its own interval, independent of the original start.
            if (firstScan || !enabled || resetEdge || !unit.Command || !ready || failed ||
                feedback || unit.Feedback || _settings.ProofTimeMs == 0)
                unit.MissingMs = 0;
            else if ((unit.MissingMs += elapsed) >= _settings.ProofTimeMs)
                failed = true;
            unit.Feedback = feedback;
            unit.Eligible = ready && !failed;
            if (unit.Eligible) available++;
            if (unit.Command && (firstScan || !enabled || !unit.Eligible))
            {
                unit.Command = false;
                state.StartOrder.Remove(i);
            }
            Write(value, Catalog.LlFailedId, failed);
        }

        var lead = Stage(now, demand, previousCount, rotateEdge);
        var proven = true;
        for (var i = 0; i < state.Units.Length; i++)
        {
            ref var unit = ref state.Units[i];
            var value = UnitValue(i);
            if (!unit.Command) unit.MissingMs = 0;
            if (unit.Command && !unit.Feedback) proven = false;
            Write(value, Catalog.LlCommandId, unit.Command);
            Write(value, Catalog.LlLeadId, i == lead);
        }
        Write(controller, Catalog.LlRunningId, running);
        Write(controller, Catalog.LlAvailableId, available);
        Write(controller, Catalog.LlLeadIndexId, lead);
        Write(controller, Catalog.LlInsufficientId, demand > available);
        Write(controller, Catalog.LlSatisfiedId, proven && running == demand && state.StartOrder.Count == demand);
        return null;
    }

    private int Stage(long now, int demand, int previousCount, bool rotate)
    {
        var state = _state;
        var units = state.Units;
        var order = state.StartOrder;
        var mode = _settings.Rotation;
        var cyclic = mode == LeadLagRotation.Cyclic;
        var lead = state.Cursor;
        if (!units[lead].Command)
            lead = cyclic ? (order.Count > 0 ? order[0] : Select(state.NextStart, commanded: false))
                : Select(lead, commanded: order.Count > 0);

        if (rotate && lead >= 0 && (demand > 0 || previousCount == 0) &&
            mode is LeadLagRotation.Cyclic or LeadLagRotation.Manual)
        {
            var next = Select(lead + 1, commanded: order.Count > 1);
            if (next >= 0 && next != lead)
            {
                if (order.Count == 1)
                {
                    units[lead].Command = false;
                    order.Clear();
                }
                // A lead override among running units does not rewrite their start order.
                if (cyclic && order.Count == 0) state.NextStart = next;
                lead = next;
            }
        }

        while (order.Count > demand &&
            (state.LastStop is null || now - state.LastStop >= _settings.StopDelayMs))
        {
            var stop = cyclic ? order[0] : order.Count == 1 ? lead : Select(lead, commanded: true, reverse: true);
            units[stop].Command = false;
            order.Remove(stop);
            if (cyclic)
                lead = order.Count > 0 ? order[0] : Select(state.NextStart, commanded: false);
            else if (stop == lead && order.Count > 0)
                lead = Select(lead, commanded: true);
            state.LastStop = now;
        }
        while (order.Count < demand && lead >= 0 &&
            (state.LastStart is null || now - state.LastStart >= _settings.StartDelayMs))
        {
            var start = order.Count == 0 ? lead : Select(cyclic ? state.NextStart : lead, commanded: false);
            if (start < 0) break;
            units[start].Command = true;
            order.Add(start);
            state.NextStart = (start + 1) % units.Length;
            state.LastStart = now;
        }

        if (demand == 0 && order.Count == 0)
        {
            state.LastStart = state.LastStop = null;
            if (previousCount > 0 && mode is LeadLagRotation.Fixed or LeadLagRotation.Runtime)
                lead = Select(state.Cursor, commanded: false);
        }
        if (lead >= 0) state.Cursor = lead;
        return lead;
    }

    // Only Fixed and Manual protect the lead on a normal demand reduction.
    private int Select(int from, bool commanded, bool reverse = false)
    {
        var units = _state.Units;
        var selected = -1;
        long best = 0;
        for (var i = 0; i < units.Length; i++)
        {
            ref var unit = ref units[i];
            if (!unit.Eligible || unit.Command != commanded ||
                reverse && i == from && _settings.Rotation != LeadLagRotation.Runtime) continue;
            var rank = _settings.Rotation switch
            {
                LeadLagRotation.Fixed => i,
                LeadLagRotation.Runtime => (long)unit.Runtime * units.Length + i,
                _ => (i - from + units.Length) % units.Length
            };
            if (selected < 0 || (reverse ? rank > best : rank < best))
            {
                best = rank;
                selected = i;
            }
        }
        return selected;
    }

    private TagValue UnitValue(int index)
    {
        var elements = _units.Value.Elements ??= [];
        if (!elements.TryGetValue(index, out var value)) elements[index] = value = new();
        return value;
    }

    private static TagValue Member(TagValue root, Guid id)
    {
        var members = root.Members ??= [];
        if (!members.TryGetValue(id, out var value)) members[id] = value = new();
        return value;
    }

    private static bool Read(TagValue root, Guid id) =>
        LiveScalar.TryParse(Bool, root.Members?.GetValueOrDefault(id)?.Scalar, out var value) && value.Boolean;

    private static int Number(TagValue root, Guid id) =>
        int.TryParse(root.Members?.GetValueOrDefault(id)?.Scalar, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static void Write(TagValue root, Guid id, bool value) =>
        Member(root, id).Scalar = value ? "true" : "false";

    private static void Write(TagValue root, Guid id, int value) =>
        Member(root, id).Scalar = value.ToString(CultureInfo.InvariantCulture);
}
