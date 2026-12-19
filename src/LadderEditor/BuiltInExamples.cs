using LadderEditor.Core;

namespace LadderEditor;

internal static class BuiltInExamples
{
    internal sealed record Example(string Name, string Instructions);

    internal static readonly Example[] All =
    [
        new("Traffic Light Sequencer", "Watch the lights cycle through green for 4 seconds, amber for 2 and red for 4."),
        new("Car Wash Sequencer", "Press Next or Back to move through six wash stages. Watch the green dot on SEQ. Press Reset to return to Ready."),
        new("Lead Lag Pumps", "Change Demand to 2 on LLC. Switch off Proof_0 and watch pump 2 take over after two seconds."),
        new("Room Controls", "Set RoomB to 74, then 72, then 74 again. Watch Cooling on HYS. Change Request to see CLAMP limit FanSpeed."),
        new("Batch Counter", "Switch Part_Sensor on and off three times. When Batch_Complete lights up, press Reset_Batch."),
        new("Supply Fan", "Right-click Fan_Request and choose Toggle. Wait five seconds for the alarm, then toggle Input.Fan_Proven to clear it.")
    ];

    internal static LadderProject Load(string name)
    {
        using var stream = typeof(BuiltInExamples).Assembly.GetManifestResourceStream($"LadderEditor.Examples.{name}.ladder.json")
            ?? throw new InvalidDataException($"The {name} example is missing.");
        using var reader = new StreamReader(stream);
        var project = ProjectFile.Deserialize(reader.ReadToEnd());
        // Multi-target examples can be saved with a hardware target active.
        var simulator = project.BuildTargets.FirstOrDefault(target => target.Board is null && target.System == BuildSystem.VmAdvanced)
            ?? throw new InvalidDataException($"The {name} example has no simulator target.");
        if (project.ActiveBuildTargetId != simulator.Id) BuildCenter.Activate(project, simulator.Id);
        return project;
    }
}
