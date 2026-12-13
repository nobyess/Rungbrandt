using LadderEditor.Core;

namespace LadderEditor;

// Keep Arduino package names and build options together. Discovery can return
// hundreds of boards, but only a known hardware profile can select a build.
internal static class ArduinoTargets
{
    internal const string EnvironmentName = "Arduino";
    internal const string SetupTitle = "Arduino Setup";

    // Names and alternate CLI IDs are lookup keys only. One profile owns the actual
    // pin map, build options and monitor identity for new targets.
    private sealed record Profile(string Fqbn, string Hint, string[] Models, string[]? AlternateIds = null);

    private static readonly Dictionary<ControllerTarget, Profile> Profiles = new()
    {
        [BuildCenter.ArduinoUno] = new(ArduinoCliToolchain.UnoFqbn,
            "Uno R3 or a matching 16 MHz ATmega328P board.",
            ["ELEGOO Uno R3", "LAFVIN Uno R3", "Keyestudio KS0001", "Uno R3 SMD", "CH340G Uno R3"]),
        [BuildCenter.ArduinoNano] = new(ArduinoCliToolchain.StandardFqbn,
            "Classic 16 MHz Nano. Select Old Bootloader on the target page if required.",
            ["Classic Nano", "ELEGOO Nano V3.0", "LAFVIN Nano 3.0", "AZDelivery Nano V3", "Keyestudio KS0173",
             "Nano V3 CH340G", "Nano V3 FT232"]),
        [BuildCenter.ArduinoMega2560] = new(ArduinoCliToolchain.MegaFqbn,
            "Full-size Mega with a double header across the end.",
            ["Arduino Mega 2560 Rev3", "ELEGOO Mega 2560 R3", "Keyestudio KS0002", "Mega 2560 CH340G"]),
        [BuildCenter.Mega2560Pro] = new(ArduinoCliToolchain.MegaFqbn,
            "Compact ATmega2560 with paired side headers and a two-row corner block.",
            ["Keyestudio Mega 2560 Pro (KS0502)", "RobotDyn Mega 2560 Pro Embed", "Mega 2560 Pro Embed CH340G"]),
        [BuildCenter.ArduinoProMini] = new(ArduinoCliToolchain.ProMiniFqbn,
            "ATmega328P with interior A4–A7 pads. Requires a USB-to-serial adapter.",
            ["SparkFun Pro Mini 328", "Pro Mini FTDI"]),
        [Esp32ProgramImage.Target] = new(ArduinoCliToolchain.Esp32DevKitCFqbn,
            "Classic ESP32 with 4 MB flash and 19 pins per side. Match the header order.",
            ["Espressif ESP32-DevKitC-32E", "Espressif ESP32-DevKitC-32UE", "ESP32 Dev Module",
             "Ai-Thinker NodeMCU-32S", "AZDelivery Dev Kit C V4", "HiLetgo 38 pin ESP-32S",
             "ELEGOO ESP-WROOM-32 (38 pin)", "ESP32-WROOM-32 (38 pin)"],
            ["esp32:esp32:nodemcu-32s"]),
        [BuildCenter.Esp32Doit] = new(ArduinoCliToolchain.Esp32DoitFqbn,
            "Classic ESP32 with 4 MB flash and 15 pins per side. GPIO0 is absent from the headers.",
            ["DOIT ESP32 DevKit V1", "ESP-WROOM-32 (30 pin)", "ESP32-WROOM-32 (30 pin)"]),
        [BuildCenter.Esp32D1Mini] = new(ArduinoCliToolchain.Esp32D1MiniFqbn,
            "Classic ESP32 with 4 MB flash and four rows of ten contacts.",
            ["WEMOS D1 Mini ESP32", "MH-ET LIVE ESP32 MiniKit", "D1 Mini32"],
            ["esp32:esp32:mhetesp32minikit"]),
        [BuildCenter.Esp32D1R32] = new(ArduinoCliToolchain.Esp32D1R32Fqbn,
            "Classic ESP32 with 4 MB flash and Uno-style headers. Match the GPIO numbers.",
            ["WEMOS D1 R32", "DOIT ESPduino-32"],
            ["esp32:esp32:esp32doit-espduino"]),
        [BuildCenter.Esp32LolinLite] = new(ArduinoCliToolchain.Esp32LolinLiteFqbn,
            "Classic ESP32 with 4 MB flash and 13 pins per side. GPIO22 drives the active-low LED.",
            ["WEMOS LOLIN32 Lite V1.0.0"]),
        [BuildCenter.Esp32C3DevKitM] = new(ArduinoCliToolchain.Esp32C3DevKitMFqbn,
            "4 MB flash and 15 pins per side. Use the onboard USB-to-UART port.",
            ["Espressif ESP32-C3-DevKitM-1", "ESP32-C3-MINI-1 DevKitM"]),
        [BuildCenter.Esp32C3SuperMini] = new(ArduinoCliToolchain.Esp32C3SuperMiniFqbn,
            "4 MB flash and 8 pins per side. Match the pin labels with USB-C at the top and 5V at upper right.",
            ["MakerGO ESP32 C3 SuperMini", "NoLogo ESP32-C3 Super Mini", "ESP32-C3 SuperMini 16 pin"],
            ["esp32:esp32:nologo_esp32c3_super_mini"]),
        [BuildCenter.XiaoEsp32C3] = new(ArduinoCliToolchain.XiaoEsp32C3Fqbn,
            "14-pin XIAO with 4 MB flash. Use the native USB-C port.",
            ["Seeed XIAO ESP32-C3"]),
        [BuildCenter.Esp32S3DevKitC] = new(ArduinoCliToolchain.Esp32S3DevKitCFqbn,
            "N16R8 only, with 16 MB flash and 8 MB octal PSRAM. Use the USB-to-UART port for download and monitoring.",
            ["Espressif ESP32-S3-DevKitC-1 N16R8", "ESP32-S3-WROOM-1-N16R8 44 pin"]),
        [BuildCenter.Esp32S3SuperMini] = new(ArduinoCliToolchain.Esp32S3SuperMiniFqbn,
            "4 MB flash and 2 MB PSRAM. With USB-C at the top, check for TX at upper left and 5V at upper right.",
            ["ESP32-S3FH4R2 Super Mini", "ESP32 S3 SuperMini 18 pin"]),
        [BuildCenter.XiaoEsp32S3] = new(ArduinoCliToolchain.XiaoEsp32S3Fqbn,
            "14-pin XIAO with 8 MB flash and 8 MB PSRAM. Use the native USB-C port.",
            ["Seeed XIAO ESP32-S3"]),
        [BuildCenter.Esp32S3Zero] = new(ArduinoCliToolchain.Esp32S3ZeroFqbn,
            "4 MB flash and 2 MB PSRAM. Use the native USB-C port. The map shows the two rows of nine pins.",
            ["Waveshare ESP32-S3-Zero-M", "Waveshare S3 Zero-M"])
    };

    // Existing RobotDyn projects retain their saved board ID and monitor identity.
    internal static ControllerTarget? Family(ControllerTarget? board) =>
        board == BuildCenter.Mega2560ProEmbed ? BuildCenter.Mega2560Pro : board;

    internal static string? Fqbn(ControllerTarget board, bool oldBootloader = false) =>
        oldBootloader && board == BuildCenter.ArduinoNano
            ? ArduinoCliToolchain.OldBootloaderFqbn : Profiles.GetValueOrDefault(Family(board)!)?.Fqbn;

    internal static bool IsSupported(string fqbn) =>
        fqbn == ArduinoCliToolchain.OldBootloaderFqbn || Profiles.Values.Any(profile => profile.Fqbn == fqbn);

    internal static string Hint(ControllerTarget board) => Profiles.GetValueOrDefault(Family(board)!)?.Hint ?? "";

    internal static IEnumerable<string> MappedIds => Profiles.Values.SelectMany(profile =>
        (profile.AlternateIds ?? []).Prepend(ArduinoCliToolchain.BaseId(profile.Fqbn)));

    internal static IReadOnlyList<string> Models(ControllerTarget? board) =>
        board is not null && Profiles.TryGetValue(Family(board)!, out var profile)
            ? [.. profile.Models, .. (profile.AlternateIds ?? [])] : [];

    internal static string PackageName(string fqbn)
    {
        var parts = fqbn.Split(':', 3);
        var id = parts.Length == 3 ? $"{parts[0]}:{parts[1]}" : fqbn;
        return id switch
        {
            "arduino:avr" => "Arduino AVR Boards",
            "esp32:esp32" => "esp32 by Espressif Systems",
            _ => id
        };
    }
}

// Keep the brand names out of the board list. Words may match the common
// design and one model, but never two different manufacturers at once.
internal sealed class BoardSearch
{
    private readonly string[] _common;
    private readonly (string Name, string Key)[] _models;

    internal BoardSearch(string name, string? fqbn, ControllerTarget? board)
    {
        _common = [Normalize(name), Normalize(fqbn ?? ""), Normalize(BoardProfiles.Find(board)?.Chip ?? ""),
            fqbn is null ? "" : Normalize(ArduinoTargets.PackageName(fqbn))];
        _models = ArduinoTargets.Models(board).Select(model => (model, Normalize(model))).ToArray();
    }

    internal static string[] Terms(string? search) => (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(Normalize).Where(term => term.Length != 0).ToArray();

    internal bool Matches(string[] terms, out string? model)
    {
        model = null;
        if (terms.Length == 0) return true;
        // A search for the Mega family should not match every ATmega328P board.
        if (terms.Contains("mega") && _common.Contains("atmega328p")) return false;
        var unmatched = terms.Where(term => !_common.Any(key => key.Contains(term))).ToArray();
        if (unmatched.Length == 0) return true;
        foreach (var candidate in _models)
        {
            if (!unmatched.All(term => candidate.Key.Contains(term))) continue;
            model = candidate.Name;
            return true;
        }
        return false;
    }

    private static string Normalize(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
