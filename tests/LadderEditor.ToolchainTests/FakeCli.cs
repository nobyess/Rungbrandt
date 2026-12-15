using System.Text.Json;

namespace LadderEditor.ToolchainTests;

// A fresh copy of this runner acts as the CLI. This exercises native process launch, JSON,
// argument quoting, and cancellation on both platforms without a shell or an Arduino install.
internal static class FakeCli
{
    public static string Name => OperatingSystem.IsWindows() ? "arduino-cli.exe" : "arduino-cli";

    public static ToolchainCandidate Install(DirectoryInfo root, string name, bool useConfig = false)
    {
        var directory = root.CreateSubdirectory(name).FullName;
        var assembly = typeof(FakeCli).Assembly.Location;
        var host = Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
        var executable = Path.Combine(directory, Name);
        File.Copy(host, executable);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            var file = Path.ChangeExtension(assembly, extension);
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        }
        var config = useConfig ? Path.Combine(directory, "IDE config.yaml") : null;
        if (config is not null) File.WriteAllText(config, "{}");
        return new(executable, config, name);
    }

    public static int Run(string[] args)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        var config = Path.Combine(dir.FullName, "IDE config.yaml");
        if (File.Exists(config) && args.ElementAtOrDefault(Array.IndexOf(args, "--config-file") + 1) != config)
            return Fail("Expected the explicit IDE configuration path.");
        if (args.Contains("upload"))
        {
            if (!args.Contains("fake-port") || !args.Contains("--verify") || !args.Contains("--input-file"))
                return Fail("Expected a verified upload to the fake port.");
            File.AppendAllText(Path.Combine(dir.FullName, "uploads"), "recorded\n");
            return 0;
        }
        if (!args.Contains("--json")) return Fail("Expected a request for JSON output.");
        if (dir.Name == "Slow")
        {
            File.WriteAllText(Path.Combine(dir.FullName, "started"), "");
            Thread.Sleep(TimeSpan.FromSeconds(20));
            return Fail("Probe was not canceled.");
        }
        if (dir.Name == "Broken")
        {
            Console.WriteLine("invalid JSON");
            return 0;
        }

        var missing = dir.Name == "Missing core";
        if (args.Contains("compile"))
        {
            var sketch = Path.Combine(args[^1], "LadderProgram.ino");
            if (!args.Contains(Program.Fqbn) || !File.Exists(sketch))
                return Fail("Expected the generated Nano sketch.");
            if (File.ReadAllText(sketch) == "// exceeds board limit")
            {
                Console.WriteLine("""
                    {"compiler_out":"Sketch uses 30858 bytes (100%) of program storage space. Maximum is 30720 bytes.",
                     "error":"Error during build: text section exceeds available space in board","success":false}
                    """);
                return 1;
            }
            var output = args[Array.IndexOf(args, "--output-dir") + 1];
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "LadderProgram.ino.hex"), "fake image");
            Console.WriteLine("""
                {"builder_result":{"executable_sections_size":[
                  {"name":"text","size":2700,"max_size":30720},
                  {"name":"data","size":105,"max_size":2048}
                ]}}
                """);
        }
        else if (args.Contains("version"))
            Console.WriteLine("""{"VersionString":"1.5.1"}""");
        else if (args.Contains("core") && args.Contains("list"))
            Console.WriteLine(dir.Name switch
            {
                "Missing core" => """{"platforms":[]}""",
                "Standalone" => """
                    {"platforms":[{"id":"arduino:avr","installed_version":"1.8.8","releases":{
                       "1.8.8":{"boards":[{"name":"Arduino Nano","fqbn":"arduino:avr:nano"}]},
                       "1.8.5":{"boards":[{"name":"Older","fqbn":"arduino:avr:old"}]}
                    }}]}
                    """,
                _ => """{"platforms":[{"id":"arduino:avr","installed_version":"1.8.8"}]}"""
            });
        else if (args.Contains("board") && args.Contains("listall"))
            Console.WriteLine(missing ? """{"boards":[]}""" :
                """{"boards":[{"name":"Arduino Nano","fqbn":"arduino:avr:nano"},{"name":"Uno","fqbn":"arduino:avr:uno"}]}""");
        else if (args.Contains("board") && args.Contains("details"))
        {
            if (missing) return Fail("Platform arduino:avr is not installed.");
            if (args.ElementAtOrDefault(Array.IndexOf(args, "--fqbn") + 1) is not
                (Program.Fqbn or "arduino:avr:nano:cpu=atmega328old" or "arduino:avr:uno"))
                return Fail("Expected full FQBN including any CPU option.");
            var old = dir.Name == "Standalone" && args.Contains(ArduinoCliToolchain.OldBootloaderFqbn);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                name = "Arduino Nano", fqbn = "arduino:avr:nano",
                version = File.Exists(Path.Combine(dir.FullName, "upgraded")) ? "1.8.9" : "1.8.8",
                package = new { maintainer = "Arduino" },
                config_options = new[] { new { option = "cpu", values = new[] {
                    new { value = "atmega328", selected = !old }, new { value = "atmega328old", selected = old }
                } } },
                build_properties = new[]
                {
                    $"runtime.platform.path={dir.FullName}", "build.f_cpu=16000000L", "build.mcu=atmega328p",
                    "upload.maximum_data_size=2048", "upload.maximum_size=30720"
                }
            }));
        }
        else return Fail("Unexpected CLI command.");
        return 0;
    }

    private static int Fail(string error)
    {
        Console.Error.WriteLine(error);
        return 1;
    }
}
