namespace LadderEditor.Core;

public sealed record BoardSignalRange(double MinMv, double MaxMv);

// Application flash excludes the bootloader, matching Arduino AVR Boards' upload limits.
public sealed record AvrBoard(int FlashBytes, int SramBytes);

public enum Esp32Family { Classic, C3, S3 }

public sealed record BoardPin(int Number, string Label, IReadOnlyList<IoPinFunction> Functions, bool SupportsPull,
    string? Note = null, BoardSignalRange? AnalogInputRange = null, BoardSignalRange? AnalogOutputRange = null)
{
    public bool SupportsPullDown { get; init; } = true;
}

public sealed record BoardProfile(string Id, int Revision, string Name, string Chip, IReadOnlyList<BoardPin> Pins)
{
    public BoardPinout? Pinout { get; init; }
    public AvrBoard? Avr { get; init; }
    public Esp32Family? Esp32 { get; init; }
    public bool IsClassicEsp32 => Esp32 == Esp32Family.Classic;
    public ControllerTarget Target => new(Id, Revision);
}

public static class BoardProfiles
{
    private static readonly IReadOnlyList<IoPinFunction> Digital =
        Array.AsReadOnly(new[] { IoPinFunction.DigitalInput, IoPinFunction.DigitalOutput });
    private static readonly IReadOnlyList<IoPinFunction> OutputOnly =
        Array.AsReadOnly(new[] { IoPinFunction.DigitalOutput });
    private static readonly IReadOnlyList<IoPinFunction> Adc1 =
        Array.AsReadOnly(new[] { IoPinFunction.DigitalInput, IoPinFunction.DigitalOutput, IoPinFunction.AnalogInput });
    private static readonly IReadOnlyList<IoPinFunction> Dac =
        Array.AsReadOnly(new[] { IoPinFunction.DigitalInput, IoPinFunction.DigitalOutput, IoPinFunction.AnalogOutput });
    private static readonly IReadOnlyList<IoPinFunction> InputOnly =
        Array.AsReadOnly(new[] { IoPinFunction.DigitalInput, IoPinFunction.AnalogInput });

    // Datasheet calibrated ADC ranges at the highest attenuation setting. The DAC range uses nominal Vref.
    private static readonly BoardSignalRange Esp32Adc = new(150, 2450);
    private static readonly BoardSignalRange Esp32C3Adc = new(0, 2500);
    private static readonly BoardSignalRange Esp32Dac = new(0, 3300);

    private const string Boot = "Reserved by this profile for boot strapping.";
    private const string Flash = "Reserved for module flash.";
    private const string Serial = "Reserved for USB serial and flashing.";
    private const string Usb = "Reserved for USB Serial/JTAG.";
    private const string Adc2 = "ADC2 is unavailable for analog input in this Wi-Fi profile.";
    private const string Input = "Input only. Internal pull-up and pull-down are unavailable.";

    // https://dl.espressif.com/dl/schematics/esp32_devkitc_v4_dimensions.pdf
    // The antenna extends 6.04 mm beyond the top edge of the carrier.
    private static readonly BoardPinout DevKitcPinout = new(
        [new(0, 6.04), new(5, 6.04), new(5, 0), new(23, 0), new(23, 6.04),
            new(27.94, 6.04), new(27.94, 54.30), new(0, 54.30)],
    [
        new(new(1.245, 7.29), 1,
        [
            new("3V3"), new("EN"), new("VP", 36), new("VN", 39), new("IO34", 34), new("IO35", 35),
            new("IO32", 32), new("IO33", 33), new("IO25", 25), new("IO26", 26), new("IO27", 27),
            new("IO14", 14), new("IO12", 12), new("GND"), new("IO13", 13), new("D2", 9), new("D3", 10),
            new("CMD", 11), new("5V")
        ], PinLabelPosition.Right),
        new(new(26.645, 7.29), 1,
        [
            new("GND"), new("IO23", 23), new("IO22", 22), new("TX", 1), new("RX", 3), new("IO21", 21), new("GND"),
            new("IO19", 19), new("IO18", 18), new("IO5", 5), new("IO17", 17), new("IO16", 16), new("IO4", 4),
            new("IO0", 0), new("IO2", 2), new("IO15", 15), new("D1", 8), new("D0", 7), new("CLK", 6)
        ], PinLabelPosition.Left)
    ], [new("USB", new(13.97, 53.05))]);

    // https://docs.arduino.cc/resources/pinouts/A000005-full-pinout.pdf
    // Board outline and J4 locations from NanoV3.3.brd (Arduino Nano CAD files).
    private static readonly BoardPinout NanoPinout = new(BoardPinout.Rectangle(17.78, 43.18),
    [
        new(new(1.27, 3.81), 1,
        [
            new("D13", 13), new("3V3"), new("AREF"), new("A0", 14), new("A1", 15), new("A2", 16), new("A3", 17),
            new("A4", 18), new("A5", 19), new("A6", 20), new("A7", 21), new("5V"), new("RST"), new("GND"), new("VIN")
        ], PinLabelPosition.Right),
        new(new(16.51, 3.81), 1,
        [
            new("D12", 12), new("D11", 11), new("D10", 10), new("D9", 9), new("D8", 8), new("D7", 7), new("D6", 6),
            new("D5", 5), new("D4", 4), new("D3", 3), new("D2", 2), new("GND"), new("RST"), new("D0", 0), new("D1", 1)
        ], PinLabelPosition.Left),
        new(new(6.35, 39.2684), 3,
        [
            new("5V"), new("MOSI", 11), new("GND"),
            new("MISO", 12), new("SCK", 13), new("RST")
        ])
    ], [new("USB", new(8.89, 1.65)), new("ICSP", new(8.89, 36.5))]);

    // The carrier determines which signals exist. Shared ESP32 rules still apply to each pad.
    // https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32/esp32-devkitc/user_guide.html
    private static readonly BoardPin[] Esp32Pins =
        [
            Pin(ShiftRegisterInput.LoadPin, OutputOnly, "ESP32 boot strap. Available as SRI Load only."), Pin(1, [], Serial, label: "TX"),
            Pin(ShiftRegisterInput.ClockPin, OutputOnly, "ESP32 boot strap. Available as SRI Clock only."), Pin(3, [], Serial, label: "RX"),
            Pin(4, Digital, Adc2), Pin(5, [], Boot),
            Pin(6, [], Flash, label: "CLK"), Pin(7, [], Flash, label: "D0"), Pin(8, [], Flash, label: "D1"),
            Pin(9, [], Flash, label: "D2"), Pin(10, [], Flash, label: "D3"), Pin(11, [], Flash, label: "CMD"),
            Pin(12, OutputOnly, "ESP32 boot strap. Available as SRO Serial Data only."),
            Pin(13, Digital, Adc2), Pin(14, Digital, Adc2),
            Pin(ShiftRegisterInput.DataPin, [IoPinFunction.DigitalInput], "ESP32 boot strap. Available as SRI Serial Data only.", false),
            Pin(16, [], "Reserved by this profile for module variants that use these pins internally."),
            Pin(17, [], "Reserved by this profile for module variants that use these pins internally."),
            Pin(18, Digital), Pin(19, Digital), Pin(21, Digital), Pin(22, Digital), Pin(23, Digital),
            Pin(25, Dac, Adc2, dac: Esp32Dac), Pin(26, Dac, Adc2, dac: Esp32Dac), Pin(27, Digital, Adc2),
            Pin(32, Adc1, adc: Esp32Adc), Pin(33, Adc1, adc: Esp32Adc),
            Pin(34, InputOnly, Input, false, adc: Esp32Adc), Pin(35, InputOnly, Input, false, adc: Esp32Adc),
            Pin(36, InputOnly, Input, false, "VP", adc: Esp32Adc), Pin(39, InputOnly, Input, false, "VN", adc: Esp32Adc)
        ];

    private static BoardProfile Esp32(string id, string name, BoardPinout pinout, int? led = null)
    {
        var exposed = pinout.Headers.SelectMany(h => h.Pins).Select(p => p.Number).OfType<int>().ToHashSet();
        var pins = Esp32Pins.Where(pin => exposed.Contains(pin.Number)).Select(pin =>
            pin.Number == led ? pin with { Note = (pin.Note + " Onboard LED" + (led == 22 ? " (active low)." : ".")).Trim() } : pin);
        return Board(id, name, "ESP32", pins.ToArray()) with { Pinout = pinout, Esp32 = Esp32Family.Classic };
    }

    // Use the numbers printed in the headers as the single source of exposed GPIOs.
    // Reserve UART0 even on boards using native USB so boot messages cannot drive a mapped output.
    private static BoardPin[] DigitalHeaderPins(BoardPinout pinout, Func<int, string?> reservation) =>
        pinout.Headers.SelectMany(header => header.Pins)
            .Where(contact => contact.Number.HasValue).DistinctBy(contact => contact.Number).OrderBy(contact => contact.Number)
            .Select(contact =>
            {
                var number = contact.Number!.Value;
                var note = reservation(number);
                var alias = contact.Label == $"IO{number}" ? null : contact.Label;
                return Pin(number, note is null ? Digital : [], note, label: alias);
            }).ToArray();

    private static BoardProfile C3(string id, string name, BoardPinout pinout) =>
        Board(id, name, "ESP32-C3", DigitalHeaderPins(pinout, number => number switch
        {
            0 or 1 or 3 or 4 or 5 or 6 or 7 or 10 => null,
            8 when pinout == Esp32C3Pinouts.SuperMini => "Reserved for boot strapping and the onboard LED.",
            2 or 8 => Boot,
            9 => "Reserved for boot strapping and the BOOT button.",
            18 or 19 => Usb,
            20 or 21 => "Reserved by this profile for UART0.",
            _ => Flash
        })) with { Pinout = pinout, Esp32 = Esp32Family.C3 };

    private static BoardProfile S3(string id, string name, BoardPinout pinout) =>
        Board(id, name, "ESP32-S3", DigitalHeaderPins(pinout, number => number switch
        {
            0 or 3 or 45 or 46 => Boot,
            19 or 20 => Usb,
            35 or 36 or 37 => "Reserved for octal flash or PSRAM.",
            38 or 48 when pinout == Esp32S3Pinouts.DevKitC => "Reserved for the onboard RGB LED across DevKitC-1 revisions.",
            43 or 44 => "Reserved by this profile for UART0.",
            1 or 2 or (>= 4 and <= 18) or 21 or (>= 39 and <= 42) or 47 => null,
            _ => "Reserved by this profile."
        })) with { Pinout = pinout, Esp32 = Esp32Family.S3 };

    // https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32c3/esp32-c3-devkitm-1/user_guide.html
    public static IReadOnlyList<BoardProfile> All { get; } = Array.AsReadOnly(new[]
    {
        Esp32("esp32-devkitc-32", "ESP32 DevKitC (38 Pin)", DevKitcPinout),
        Esp32("esp32-doit-devkit-v1", "ESP32 DevKit V1 (30 Pin)", Esp32BoardPinouts.Doit, 2),
        Esp32("esp32-d1-mini", "ESP32 D1 Mini", Esp32MiniPinouts.D1Mini, 2),
        Esp32("esp32-d1-r32", "ESP32 D1 R32", Esp32BoardPinouts.D1R32, 2),
        Esp32("esp32-lolin32-lite", "ESP32 LOLIN32 Lite", Esp32MiniPinouts.LolinLite, 22),
        Board("esp32-c3-devkitm-1", "ESP32-C3-DevKitM-1", "ESP32-C3",
            Pin(0, Adc1, adc: Esp32C3Adc), Pin(1, Adc1, adc: Esp32C3Adc), Pin(2, [], Boot),
            Pin(3, Adc1, adc: Esp32C3Adc), Pin(4, Adc1, adc: Esp32C3Adc), Pin(5, Digital, Adc2),
            Pin(6, Digital), Pin(7, Digital), Pin(8, [], "Reserved for boot strapping and the onboard RGB LED."),
            Pin(9, [], Boot), Pin(10, Digital), Pin(18, [], Usb), Pin(19, [], Usb),
            Pin(20, [], Serial, label: "RX"), Pin(21, [], Serial, label: "TX"))
            with { Pinout = Esp32C3Pinouts.DevKitM, Esp32 = Esp32Family.C3 },
        C3("esp32-c3-supermini", "ESP32-C3 SuperMini", Esp32C3Pinouts.SuperMini),
        C3("seeed-xiao-esp32c3", "Seeed Studio XIAO ESP32C3", Esp32C3Pinouts.Xiao),
        S3("esp32-s3-devkitc-1-n16r8", "ESP32-S3-DevKitC-1 (N16R8)", Esp32S3Pinouts.DevKitC),
        S3("esp32-s3-supermini-fh4r2", "ESP32-S3 SuperMini (FH4R2)", Esp32S3Pinouts.SuperMini),
        S3("seeed-xiao-esp32s3", "Seeed Studio XIAO ESP32S3", Esp32S3Pinouts.Xiao),
        S3("waveshare-esp32-s3-zero", "Waveshare ESP32-S3-Zero", Esp32S3Pinouts.Zero),
        Atmega328("arduino-uno", "Arduino Uno R3 (ATmega328P)", UnoPinouts.Rev3, 32256),
        Atmega328("arduino-nano", "Arduino Nano V3 (ATmega328P)", NanoPinout, 30720, extraAdc: true),
        Mega("arduino-mega-2560", "Arduino Mega 2560 R3", MegaPinouts.Rev3),
        Mega("keyestudio-ks0502", "Mega 2560 Pro Embed", MegaPinouts.KeyestudioPro),
        Atmega328("arduino-pro-mini-328-16mhz", "Arduino Pro Mini (5 V, 16 MHz)", ProMiniPinout.SparkFun, 30720, extraAdc: true),
        // Keep the original ID and geometry for saved projects, downloads and monitor identities.
        Mega("robotdyn-mega-2560-pro-embed", "RobotDyn Mega 2560 Pro Embed", MegaPinouts.ProEmbed)
    });

    public static BoardProfile? Find(ControllerTarget? target) =>
        target is null ? null : All.FirstOrDefault(profile => profile.Id == target.ProfileId && profile.Revision == target.Revision);

    private static BoardProfile Board(string id, string name, string chip, params BoardPin[] pins) =>
        new(id, 1, name, chip, Array.AsReadOnly(pins));

    private static BoardProfile Atmega328(string id, string name, BoardPinout pinout, int flash, bool extraAdc = false) =>
        Board(id, name, "ATmega328P", AvrPins(14, 6, extraAdc)) with { Pinout = pinout, Avr = new(flash, 2048) };

    private static BoardProfile Mega(string id, string name, BoardPinout pinout) =>
        Board(id, name, "ATmega2560", AvrPins(54, 16)) with { Pinout = pinout, Avr = new(253952, 8192) };

    // Arduino numbers the digital-capable analog pins immediately after the D pins.
    // D0/D1 carry the serial monitor. Other UART pins on the Mega are ordinary GPIO here.
    private static BoardPin[] AvrPins(int digitalCount, int analogCount, bool extraAdc = false)
    {
        var pins = new List<BoardPin>
        {
            new(0, "D0 (RX)", [], false, Serial), new(1, "D1 (TX)", [], false, Serial)
        };
        for (var number = 2; number < digitalCount + analogCount; number++)
        {
            var label = number < digitalCount ? $"D{number}" : $"A{number - digitalCount}";
            pins.Add(new(number, label, Digital, true, number == 13 ? "Onboard LED." : null) { SupportsPullDown = false });
        }
        if (extraAdc)
        {
            pins.Add(new(20, "A6", [], false, "Analog input only. Native Code supports digital I/O."));
            pins.Add(new(21, "A7", [], false, "Analog input only. Native Code supports digital I/O."));
        }
        return pins.ToArray();
    }

    private static BoardPin Pin(int number, IReadOnlyList<IoPinFunction> functions, string? note = null,
        bool pulls = true, string? label = null, BoardSignalRange? adc = null, BoardSignalRange? dac = null) =>
        new(number, label is null ? $"GPIO{number}" : $"GPIO{number} ({label})", functions,
            pulls && functions.Contains(IoPinFunction.DigitalInput), note, adc, dac);
}
