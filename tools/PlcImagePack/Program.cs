using LadderEditor.Core;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: PlcImagePack <project.ladder.json> <program.plc>");
    return 2;
}

try
{
    var source = Path.GetFullPath(args[0]);
    var output = Path.GetFullPath(args[1]);
    if (string.Equals(source, output, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        throw new InvalidDataException("Choose a different path for the firmware image.");

    var project = ProjectFile.Deserialize(File.ReadAllText(source));
    var image = Esp32ProgramImage.Compile(project);
    var directory = Path.GetDirectoryName(output)!;
    Directory.CreateDirectory(directory);
    var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
    try
    {
        File.WriteAllBytes(temporary, image);
        File.Move(temporary, output, overwrite: true);
    }
    finally
    {
        File.Delete(temporary);
    }
    Console.WriteLine($"Packed {project.Name} into {image.Length} bytes.");
    return 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
    or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
