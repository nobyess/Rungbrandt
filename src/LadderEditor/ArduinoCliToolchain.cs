using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using static LadderEditor.ArduinoCliToolchain;

namespace LadderEditor;

internal sealed record ArduinoProgramFile(string Path, string Sha256);
internal sealed record ArduinoCoreRelease(string Directory, string Version);

internal sealed record NativeBuildArtifact(ToolchainCheck Tools, string Fqbn, IReadOnlyList<ArduinoProgramFile> Files, ArduinoCoreRelease? Esp32Core,
    int FlashBytes, int MaximumFlashBytes, int StaticRamBytes, int MaximumStaticRamBytes)
{
    public bool IsAvailable => Files.Count != 0 && Files.All(file => File.Exists(file.Path));

    public void ReportMemory(IProgress<string> progress, int projectArchiveBytes)
    {
        progress.Report($"Program storage: {FlashBytes:N0} of {MaximumFlashBytes:N0} bytes.");
        if (projectArchiveBytes > 0)
        {
            // Use the actual linked size, including alignment and the archive reader.
            progress.Report($"Program and runtime (including recovery): {FlashBytes - projectArchiveBytes:N0} bytes.");
            progress.Report($"Editable project: {projectArchiveBytes:N0} bytes.");
        }
        progress.Report($"Flash available: {MaximumFlashBytes - FlashBytes:N0} bytes.");
        progress.Report($"Static RAM: {StaticRamBytes:N0} of {MaximumStaticRamBytes:N0} bytes.");
    }
}

internal static class ArduinoCliToolchain
{
    public const string StandardFqbn = "arduino:avr:nano:cpu=atmega328";
    public const string OldBootloaderFqbn = "arduino:avr:nano:cpu=atmega328old";
    public const string UnoFqbn = "arduino:avr:uno";
    public const string MegaFqbn = "arduino:avr:mega:cpu=atmega2560";
    public const string ProMiniFqbn = "arduino:avr:pro:cpu=16MHzatmega328";
    public const string Esp32DevKitCFqbn = "esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default";
    public const string Esp32DoitFqbn = "esp32:esp32:esp32doit-devkit-v1";
    public const string Esp32D1MiniFqbn = "esp32:esp32:d1_mini32:PartitionScheme=default";
    public const string Esp32D1R32Fqbn = "esp32:esp32:d1_uno32:PartitionScheme=default";
    public const string Esp32LolinLiteFqbn = "esp32:esp32:lolin32-lite";
    // In Arduino-ESP32 the generic Dev Modules default to UART0. The four
    // board-specific definitions use the same "default" menu key for USB CDC.
    public const string Esp32C3DevKitMFqbn = "esp32:esp32:esp32c3:CDCOnBoot=default,FlashSize=4M,PartitionScheme=default";
    public const string Esp32C3SuperMiniFqbn = "esp32:esp32:makergo_c3_supermini:CDCOnBoot=default,PartitionScheme=default";
    public const string XiaoEsp32C3Fqbn = "esp32:esp32:XIAO_ESP32C3:CDCOnBoot=default,FlashSize=4M,PartitionScheme=default";
    private const string S3Serial = ":USBMode=hwcdc,CDCOnBoot=default,UploadMode=default,";
    public const string Esp32S3DevKitCFqbn = "esp32:esp32:esp32s3" + S3Serial + "FlashSize=16M,PSRAM=opi,PartitionScheme=app3M_fat9M_16MB";
    public const string Esp32S3SuperMiniFqbn = "esp32:esp32:esp32s3:USBMode=hwcdc,CDCOnBoot=cdc,UploadMode=default,FlashSize=4M,PSRAM=enabled,PartitionScheme=default";
    public const string XiaoEsp32S3Fqbn = "esp32:esp32:XIAO_ESP32S3" + S3Serial + "FlashSize=8M,PSRAM=opi,PartitionScheme=default_8MB";
    public const string Esp32S3ZeroFqbn = "esp32:esp32:waveshare_esp32_s3_zero" + S3Serial + "PSRAM=enabled,PartitionScheme=default";

    // Check the actual values resolved by the installed core. Menu keys such as
    // CDCOnBoot=default alone cannot tell us which port the firmware will use.
    internal static void CheckEsp32Settings(string fqbn, IReadOnlyDictionary<string, string> properties)
    {
        var (chip, flash, cdc, psram) = fqbn switch
        {
            Esp32C3DevKitMFqbn => ("esp32c3", "4MB", "0", null),
            Esp32C3SuperMiniFqbn or XiaoEsp32C3Fqbn => ("esp32c3", "4MB", "1", null),
            Esp32S3DevKitCFqbn => ("esp32s3", "16MB", "0", "opi"),
            XiaoEsp32S3Fqbn => ("esp32s3", "8MB", "1", "opi"),
            Esp32S3ZeroFqbn or Esp32S3SuperMiniFqbn => ("esp32s3", "4MB", "1", "qspi"),
            _ => (null, null, null, null)
        };
        if (chip is null) return;
        if (properties.GetValueOrDefault("build.mcu") != chip ||
            properties.GetValueOrDefault("build.flash_size") != flash ||
            properties.GetValueOrDefault("build.cdc_on_boot") != cdc ||
            psram is not null && (properties.GetValueOrDefault("build.psram_type") != psram ||
                properties.GetValueOrDefault("build.usb_mode") != "1"))
            throw new InvalidOperationException($"Arduino could not confirm the processor, memory or serial mode for {BaseId(fqbn)}. Check the esp32 package in Boards Manager.");
    }

    internal static bool UsesEsp32Core(string fqbn) => fqbn.StartsWith("esp32:esp32:", StringComparison.Ordinal);

    internal static string BaseId(string fqbn) => string.Join(':', fqbn.Split(':').Take(3));
}

internal sealed partial class ArduinoCliProvider
{
    private const string SketchName = "LadderProgram";
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(90);

    private sealed record ToolResult(int ExitCode, string Output, string Error);
    private readonly record struct MemoryUse(int Used, int Maximum);

    private string BuildRoot => buildRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolderOption.DoNotVerify), "LadderEditor", "Arduino");

    public async Task<NativeBuildArtifact> BuildAsync(ToolchainCheck tools, string sketchSource, string fqbn,
        CancellationToken cancellationToken = default, IProgress<string>? progress = null, Func<Task>? checkpoint = null,
        int projectArchiveBytes = 0)
    {
        if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(sketchSource);
        CheckBoard(fqbn);
        if (!tools.Ready || tools.Installation is not { } toolchain || tools.Board?.Fqbn != fqbn)
            throw new InvalidOperationException(tools.Error ?? "Check your installation in Edit → Arduino Setup.");
        var root = BuildRoot;
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(root, id);
        var sketch = Path.Combine(staging, SketchName);
        var scratch = Path.Combine(staging, "build");
        var output = Path.Combine(staging, "output");
        var esp32 = UsesEsp32Core(fqbn);
        var saved = Path.Combine(root, $"{SketchName}-{id}");
        var retained = false;
        try
        {
            progress?.Report($"Preparing the sketch for {tools.Board.Name}.");
            Directory.CreateDirectory(sketch);
            await File.WriteAllTextAsync(Path.Combine(sketch, $"{SketchName}.ino"), sketchSource, cancellationToken).ConfigureAwait(false);
            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            var result = await RunToolAsync(toolchain, ["compile", "--fqbn", fqbn, "--json", "--no-color", "--build-path", scratch,
                "--output-dir", output, sketch], BuildTimeout, "compile the sketch", cancellationToken, progress,
                structuredOutput: true).ConfigureAwait(false);
            if (progress is not null) ReportCompilerOutput(result, progress);
            if (result.ExitCode != 0) CheckFlashFailure(result, projectArchiveBytes);
            CheckResult(result, "compile the sketch", fqbn);
            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            var (flash, ram, esp32Core) = ReadBuildMetadata(result.Output, esp32);
            if (flash.Used > flash.Maximum) throw FlashOverflow(flash.Used - flash.Maximum, projectArchiveBytes);
            if (ram.Used > ram.Maximum)
                throw new InvalidDataException($"The program exceeds available RAM by {ram.Used - ram.Maximum:N0} bytes. Reduce the number or size of tags.");
            if (projectArchiveBytes < 0 || projectArchiveBytes > flash.Used)
                throw new InvalidDataException("The measured program size is inconsistent with the stored project. Rebuild before downloading.");
            IReadOnlyList<ArduinoProgramFile> files;
            if (esp32Core is { } core)
            {
                if (!SameCore(core, tools.Board)) throw new InvalidDataException("The ESP32 board package changed during the build. Rebuild before downloading.");
                Directory.CreateDirectory(saved);
                var binaries = new List<ArduinoProgramFile>();
                foreach (var suffix in new[] { ".bin", ".bootloader.bin", ".partitions.bin" })
                {
                    var name = $"{SketchName}.ino{suffix}";
                    binaries.Add(await SaveProgramFileAsync(Path.Combine(output, name), Path.Combine(saved, name), cancellationToken)
                        .ConfigureAwait(false));
                }
                // The Arduino ESP32 upload recipe takes its OTA data initializer from the board platform.
                binaries.Add(await SaveProgramFileAsync(Path.Combine(core.Directory, "tools", "partitions", "boot_app0.bin"),
                    destination: null, cancellationToken).ConfigureAwait(false));
                files = binaries.AsReadOnly();
            }
            else
            {
                files = [await SaveProgramFileAsync(Path.Combine(output, $"{SketchName}.ino.hex"), $"{saved}.hex", cancellationToken)
                    .ConfigureAwait(false)];
            }
            var artifact = new NativeBuildArtifact(tools, fqbn, files, esp32Core, flash.Used, flash.Maximum, ram.Used, ram.Maximum);
            if (progress is not null) artifact.ReportMemory(progress, projectArchiveBytes);
            retained = true;
            return artifact;
        }
        finally
        {
            DeleteBuildDirectory(root, staging);
            if (!retained && esp32) DeleteBuildDirectory(root, saved);
        }
    }

    public async Task UploadAsync(NativeBuildArtifact artifact, string port,
        CancellationToken cancellationToken = default, IProgress<string>? progress = null, Func<Task>? checkpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(port);
        CheckBoard(artifact.Fqbn);
        if (!artifact.IsAvailable) throw new FileNotFoundException("A compiled Arduino image file is missing. Rebuild before uploading.");
        // Revalidate the same installation after the confirmation, even if automatic discovery
        // would now choose another CLI. Never mix a cached image with a different uploader.
        if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
        var toolchain = artifact.Tools.Installation!;
        var current = await CheckAsync(artifact.Fqbn, new(toolchain.Executable, toolchain.ConfigFile), cancellationToken)
            .ConfigureAwait(false);
        if (!current.Ready || current.Identity != artifact.Tools.Identity)
            throw new InvalidDataException(current.Error ?? "Arduino CLI or the board package changed. Rebuild before downloading.");
        if (artifact.Esp32Core is { } core && !SameCore(core, current.Board!))
            throw new InvalidDataException("The ESP32 board package changed. Rebuild before downloading.");

        if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
        var locked = new List<FileStream>();
        try
        {
            // Prevent changes to the verified files until the upload process finishes reading them.
            foreach (var file in artifact.Files)
            {
                var image = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                locked.Add(image);
                var checksum = Convert.ToHexString(await SHA256.HashDataAsync(image, cancellationToken).ConfigureAwait(false));
                if (!checksum.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{Path.GetFileName(file.Path)} changed. Rebuild before uploading.");
            }

            var program = artifact.Files[0].Path;
            List<string> arguments = ["upload", "--fqbn", artifact.Fqbn, "--port", port, "--protocol", "serial", "--verify", "--no-color"];
            if (progress is not null) arguments.Add("--verbose");
            if (artifact.Esp32Core is not null)
            {
                var folder = Path.GetDirectoryName(program)!;
                // The sketch argument supplies the filename stem. --input-dir uses the already compiled binaries.
                arguments.AddRange(["--input-dir", folder, Path.Combine(folder, SketchName)]);
            }
            else arguments.AddRange(["--input-file", program]);

            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            progress?.Report($"Writing firmware to {port}…");
            var result = await RunToolAsync(toolchain, arguments, UploadTimeout, "upload the built sketch", cancellationToken, progress)
                .ConfigureAwait(false);
            CheckResult(result, "upload the built sketch", artifact.Fqbn);
        }
        finally
        {
            foreach (var image in locked) image.Dispose();
        }
    }

    private static async Task<ArduinoProgramFile> SaveProgramFileAsync(string path, string? destination, CancellationToken token)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"The Arduino build is missing {Path.GetFileName(path)}.", path);
        var image = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        if (image.Length == 0) throw new InvalidDataException($"Arduino CLI produced an empty {Path.GetFileName(path)} file.");
        if (destination is not null) await File.WriteAllBytesAsync(destination, image, token).ConfigureAwait(false);
        return new(destination ?? path, Convert.ToHexString(SHA256.HashData(image)));
    }

    private static void DeleteBuildDirectory(string root, string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        if (!string.Equals(Path.GetDirectoryName(fullPath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase)) return;
        try { Directory.Delete(fullPath, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void CheckBoard(string fqbn)
    {
        if (!ArduinoTargets.IsSupported(fqbn))
            throw new ArgumentException("Choose a supported Arduino build profile.", nameof(fqbn));
    }

    private static (MemoryUse Flash, MemoryUse Ram, ArduinoCoreRelease? Esp32Core) ReadBuildMetadata(string output, bool esp32)
    {
        try
        {
            using var response = JsonDocument.Parse(output);
            var builder = response.RootElement.GetProperty("builder_result");
            var sections = builder.GetProperty("executable_sections_size");
            var flash = Section(sections, "text");
            var ram = Section(sections, "data");
            if (flash is { } flashUse && ram is { } ramUse)
            {
                ArduinoCoreRelease? core = null;
                if (esp32)
                {
                    if (!builder.TryGetProperty("build_platform", out var platform) ||
                        !platform.TryGetProperty("version", out var version) || version.GetString() is not { Length: > 0 } installed ||
                        !platform.TryGetProperty("install_dir", out var folder) || folder.GetString() is not { Length: > 0 } directory ||
                        !Path.IsPathFullyQualified(directory))
                        throw new InvalidDataException("Arduino CLI did not report the ESP32 core used to build the sketch.");
                    core = new(directory, installed);
                }
                return (flashUse, ramUse, core);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { }
        var platformName = esp32 ? "esp32 by Espressif Systems" : "Arduino AVR Boards";
        throw new InvalidDataException($"Arduino CLI did not report measured flash and static RAM usage. Use a current Arduino IDE or CLI with {platformName} installed.");

        static MemoryUse? Section(JsonElement sections, string name)
        {
            foreach (var section in sections.EnumerateArray())
            {
                if (!section.TryGetProperty("name", out var label) || label.GetString() != name ||
                    !section.TryGetProperty("size", out var size) || !size.TryGetInt32(out var used)) continue;
                if ((section.TryGetProperty("max_size", out var max) || section.TryGetProperty("maxSize", out max)) &&
                    max.TryGetInt32(out var limit) && limit > 0 && used >= 0)
                    return new(used, limit);
            }
            return null;
        }
    }

    private static InvalidDataException FlashOverflow(int? excess, int projectArchiveBytes)
    {
        var amount = excess switch { null => "", 1 => " by 1 byte", _ => $" by {excess:N0} bytes" };
        var advice = projectArchiveBytes > 0
            ? "Clear Store Project In Download or reduce the program size."
            : "Reduce the program size or choose a larger board.";
        return new($"The program exceeds available flash{amount}. {advice}");
    }

    private static void CheckFlashFailure(ToolResult result, int projectArchiveBytes)
    {
        // Arduino CLI omits executable_sections_size on a failed size check.
        // Use its compiler output for the diagnostic only, never to accept an image.
        var error = ToolError(result);
        var size = Regex.Match(result.Output, @"Sketch uses (\d+) bytes [^\r\n""]*?program storage space\. Maximum is (\d+) bytes");
        if (size.Success && int.TryParse(size.Groups[1].Value, out var used) &&
            int.TryParse(size.Groups[2].Value, out var maximum) && maximum > 0 && used > maximum)
            throw FlashOverflow(used - maximum, projectArchiveBytes);
        if (error.Contains("text section exceeds available space", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("region `text' overflowed", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("region 'text' overflowed", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("app partition is too small", StringComparison.OrdinalIgnoreCase))
            throw FlashOverflow(null, projectArchiveBytes);
    }

    private static bool SameCore(ArduinoCoreRelease core, ToolchainBoardDetails board) =>
        core.Version == board.Version && Path.IsPathFullyQualified(board.PlatformPath) &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(board.PlatformPath)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(core.Directory)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void CheckResult(ToolResult result, string operation, string fqbn)
    {
        if (result.ExitCode == 0) return;
        var details = ToolError(result);
        var esp32 = UsesEsp32Core(fqbn);
        if (details.Contains(esp32 ? "esp32:esp32" : "arduino:avr", StringComparison.OrdinalIgnoreCase) &&
            (details.Contains("not installed", StringComparison.OrdinalIgnoreCase) ||
             details.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException((esp32 ? "Install esp32 by Espressif Systems in Arduino IDE's Boards Manager, then try again. " :
                "Install Arduino AVR Boards in Arduino IDE's Boards Manager, then try again. ") + details);
        throw new InvalidOperationException($"Arduino CLI could not {operation}. {details}");
    }

    private static string ToolError(ToolResult result)
    {
        try
        {
            using var response = JsonDocument.Parse(result.Output);
            var notes = new[] { Text("compiler_err"), Text("error"), result.Error.Trim() }.Where(note => note.Length > 0).Distinct();
            var details = string.Join("\n", notes);
            if (details.Length > 0) return details;

            string Text(string property) => response.RootElement.ValueKind == JsonValueKind.Object &&
                response.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!.Trim() : "";
        }
        catch (JsonException) { }
        var console = string.Join("\n", new[] { result.Error.Trim(), result.Output.Trim() }.Where(line => line.Length > 0).Distinct());
        return console.Length > 0 ? console : $"Exit code {result.ExitCode}.";
    }

    private static void ReportCompilerOutput(ToolResult result, IProgress<string> progress)
    {
        var streamedLines = result.Error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        try
        {
            using var response = JsonDocument.Parse(result.Output);
            if (response.RootElement.ValueKind != JsonValueKind.Object) return;
            var details = response.RootElement;
            foreach (var name in new[] { "compiler_out", "compiler_err", "warnings" })
            {
                if (!details.TryGetProperty(name, out var value)) continue;
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in value.EnumerateArray()) ReportText(entry);
                }
                else ReportText(value);
            }
        }
        catch (JsonException)
        {
            if (!result.Output.TrimStart().StartsWith('{')) ReportLines(result.Output);
        }

        void ReportText(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String) ReportLines(value.GetString()!);
        }

        void ReportLines(string output)
        {
            using var lines = new StringReader(output);
            while (lines.ReadLine() is { } line)
                if (!streamedLines.Contains(line)) progress.Report(line);
        }
    }

    private static async Task<ToolResult> RunToolAsync(ToolchainInstallation toolchain, IReadOnlyList<string> arguments, TimeSpan timeout,
        string operation, CancellationToken cancellationToken, IProgress<string>? progress = null, bool structuredOutput = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = Command(toolchain, arguments) };

        if (progress is not null)
            progress.Report("> " + string.Join(' ', process.StartInfo.ArgumentList.Prepend(toolchain.Executable).Select(QuoteArgument)));
        try { process.Start(); }
        catch (Win32Exception error) { throw new InvalidOperationException($"Could not start Arduino CLI. {error.Message}", error); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        Action<string>? report = progress is null ? null : progress.Report;
        var output = FlashToolOutput.ReadAsync(process.StandardOutput, structuredOutput ? null : report, deadline.Token);
        var errorOutput = FlashToolOutput.ReadAsync(process.StandardError, report, deadline.Token);
        var streams = Task.WhenAll(output, errorOutput);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var results = await streams.ConfigureAwait(false);
            return new(process.ExitCode, results[0], results[1]);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            try { await streams.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Arduino CLI timed out while trying to {operation}.");
        }
    }

    private static string QuoteArgument(string argument) =>
        argument.Length == 0 || argument.Any(char.IsWhiteSpace) || argument.Contains('"')
            ? "\"" + argument.Replace("\"", "\\\"") + "\"" : argument;
}
