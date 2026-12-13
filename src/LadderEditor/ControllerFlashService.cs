using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LadderEditor.Core;
using Microsoft.Win32;

namespace LadderEditor;

internal static class ControllerFlashService
{
    private const string ImageName = "esp32-devkitc-32-flash-setup.bin";
    private const int ApplicationOffset = 0x10000;
    private const int ApplicationEnd = 0x290000;
    private static readonly SemaphoreSlim FlashGate = new(1);
    private static string FirmwareDirectory => Path.Combine(AppContext.BaseDirectory, "Firmware");

    public static IReadOnlyList<string> AvailablePorts()
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        if (key is null) return [];
        var ports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in key.GetValueNames())
            if (key.GetValue(name) is string port && IsPort(port)) ports.Add(port);
        return ports
            .OrderBy(port => port.Length).ThenBy(port => port, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task<IPEndPoint> FlashAsync(string port, ControllerNetworkSettings settings,
        string? wifiPassword, bool alreadyInDownloadMode, IProgress<string>? progress = null, CancellationToken token = default,
        Func<Task>? checkpoint = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("USB flashing requires Windows.");
        if (!IsPort(port)) throw new ArgumentException("Select the controller's USB COM port.", nameof(port));
        if (settings.ValidationError(wifiPassword) is { } error) throw new ArgumentException(error, nameof(settings));

        await FlashGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var firmware = LocateFirmware();
            var tool = LocateEsptool();
            var credentials = new[] { wifiPassword, settings.ProtectedWifiPassword }
                .Concat(settings.WifiSsid.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                .OfType<string>().Where(value => value.Length != 0).OrderByDescending(value => value.Length).ToArray();
            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            progress?.Report("Checking the USB flash tool…");
            var version = await RunToolAsync(tool, ["version"], TimeSpan.FromSeconds(20), progress, credentials, token).ConfigureAwait(false);
            var match = Regex.Match(version, @"\b([45])\.\d+\.\d+\b");
            if (!match.Success) throw new IOException("Flash & Set Up requires Espressif esptool 4.x or 5.x.");
            var legacy = match.Groups[1].Value == "4";
            string Command(string name) => legacy ? name.Replace('-', '_') : name;

            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            // Identifying the board can reset it into the bootloader. Complete the flash as part of that step.
            progress?.Report($"Identifying the ESP32 on {port}…");
            string board;
            try
            {
                board = await RunToolAsync(tool,
                    ["--chip", "esp32", "--port", port, "--no-stub", "--before",
                        Command(alreadyInDownloadMode ? "no-reset" : "default-reset"), "--after", Command("no-reset"), Command("read-mac")],
                    TimeSpan.FromSeconds(30), progress, credentials, token).ConfigureAwait(false);
            }
            catch (IOException exception)
            {
                throw new IOException($"Could not enter download mode on {port}. Hold BOOT, tap EN, release BOOT, and retry with “Board is already in download mode” checked. {exception.Message}", exception);
            }

            if (!Regex.IsMatch(board, @"\bMAC:\s*(?:[0-9a-f]{2}:){5}[0-9a-f]{2}\b", RegexOptions.IgnoreCase))
                throw new IOException("The USB flash tool did not report an ESP32 MAC address.");

            progress?.Report($"Writing firmware and network settings to {port}…");
            var provisioningPath = CreateProvisioningFile(settings, wifiPassword!);
            try
            {
                await RunToolAsync(tool,
                    ["--chip", "esp32", "--port", port, "--before", Command("no-reset"), Command("write-flash"),
                        "0x0", firmware, ControllerProvisioningPartition.FlashOffset, provisioningPath],
                    TimeSpan.FromMinutes(3), progress, [provisioningPath, .. credentials], token).ConfigureAwait(false);
            }
            finally { File.Delete(provisioningPath); }

            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            progress?.Report("Firmware written. Waiting for the controller to join Wi-Fi…");
            var endpoint = await ControllerSetupSerial.WaitForNetworkAsync(port, progress, token).ConfigureAwait(false);
            if (settings.AddressMode == ControllerAddressMode.Manual && endpoint.Address.ToString() != settings.IpAddress)
                throw new IOException($"The board reported {endpoint.Address}. Check the manual address before connecting.");
            if (endpoint.Port != settings.TcpPort)
                throw new IOException($"The board reported TCP port {endpoint.Port}. The configured port is {settings.TcpPort}.");
            return endpoint;
        }
        finally { FlashGate.Release(); }
    }

    private static string CreateProvisioningFile(ControllerNetworkSettings settings, string wifiPassword)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LadderEditor", "Provisioning");
        Directory.CreateDirectory(directory);
        var partition = new ControllerProvisioningPartition();
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            partition.WriteString("ssid", settings.WifiSsid);
            partition.WriteString("password", wifiPassword);
            partition.WriteString("port", settings.TcpPort.ToString(CultureInfo.InvariantCulture));
            if (settings.AddressMode == ControllerAddressMode.Manual)
            {
                partition.WriteString("ip", settings.IpAddress!);
                partition.WriteString("mask", settings.SubnetMask!);
                // Explicit zeros distinguish omitted settings from legacy NVS records that inherit DNS from the gateway.
                partition.WriteString("gateway", string.IsNullOrWhiteSpace(settings.Gateway) ? "0.0.0.0" : settings.Gateway);
                partition.WriteString("dns", string.IsNullOrWhiteSpace(settings.Dns) ? "0.0.0.0" : settings.Dns);
            }
            File.WriteAllBytes(path, partition.Image);
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(partition.Image); }
    }

    private static string LocateFirmware()
    {
        var path = Path.Combine(FirmwareDirectory, ImageName);
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The DevKitC-32 firmware package is missing. Install the editor release with the Flash & Set Up firmware.", path);
        if (file.Length <= ApplicationOffset || file.Length > ApplicationEnd)
            throw new InvalidDataException("The bundled DevKitC-32 firmware image has an invalid size.");

        using var stream = file.OpenRead();
        stream.Position = ApplicationOffset;
        if (stream.ReadByte() != 0xE9) throw new InvalidDataException("The bundled image has no ESP32 application at the expected offset.");
        return path;
    }

    private static string LocateEsptool()
    {
        var overridden = Environment.GetEnvironmentVariable("LADDEREDITOR_ESPTOOL");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            if (Path.IsPathFullyQualified(overridden) && File.Exists(overridden) &&
                Path.GetExtension(overridden).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return overridden;
            throw new FileNotFoundException("LADDEREDITOR_ESPTOOL must point to an existing esptool executable.");
        }

        const string executable = "esptool.exe";
        var bundled = Path.Combine(FirmwareDirectory, executable);
        if (File.Exists(bundled)) return bundled;

        var idfEnvironment = Environment.GetEnvironmentVariable("IDF_PYTHON_ENV_PATH");
        if (!string.IsNullOrEmpty(idfEnvironment))
        {
            var installed = Path.Combine(idfEnvironment, "Scripts", executable);
            if (File.Exists(installed)) return installed;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder)) continue;
            var candidate = Path.Combine(folder, executable);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException("The Espressif USB flash tool is missing. Install the editor release that includes esptool, or set LADDEREDITOR_ESPTOOL to its executable.");
    }

    private static async Task<string> RunToolAsync(string tool, string[] arguments, TimeSpan timeout, IProgress<string>? progress,
        IReadOnlyList<string> credentials, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(tool)
            {
                WorkingDirectory = FirmwareDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        try { process.Start(); }
        catch (Win32Exception exception)
        {
            throw new IOException($"Could not start esptool. {RedactToolOutput(exception.Message, credentials)}", exception);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        Action<string>? report = progress is null ? null : line =>
        {
            var clean = RedactToolOutput(StripToolFormatting(line), credentials).Trim();
            if (clean.Length > 0) progress.Report(clean);
        };
        var output = FlashToolOutput.ReadAsync(process.StandardOutput, report, deadline.Token);
        var errors = FlashToolOutput.ReadAsync(process.StandardError, report, deadline.Token);
        var streams = Task.WhenAll(output, errors);
        string[] results;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            results = await streams.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            try { await streams.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            throw new IOException($"esptool timed out after {timeout.TotalSeconds:0} seconds.");
        }

        var text = StripToolFormatting(results[0] + "\n" + results[1]);
        if (process.ExitCode != 0)
        {
            var detail = string.Join(" ", RedactToolOutput(text, credentials)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(4));
            throw new IOException(string.IsNullOrEmpty(detail) ? $"esptool exited with code {process.ExitCode}." : detail);
        }
        return text;
    }

    private static string StripToolFormatting(string text) => Regex.Replace(text, "\u001b\\[[0-?]*[ -/]*[@-~]", "");

    private static string RedactToolOutput(string text, IReadOnlyList<string> credentials)
    {
        foreach (var credential in credentials) text = text.Replace(credential, "[redacted]", StringComparison.Ordinal);
        return text;
    }

    private static bool IsPort(string value) => Regex.IsMatch(value, @"\ACOM[1-9][0-9]{0,5}\z", RegexOptions.IgnoreCase);
}
