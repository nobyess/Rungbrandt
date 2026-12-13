namespace LadderEditor.Core;

internal static class Esp32S3Pinouts
{
    // ESP32-S3-DevKitC-1, component side with the antenna overhang at the top.
    // J1 and J3 have the same order on v1.0 and v1.1. The RGB LED moved from IO48 to IO38.
    // https://docs.espressif.com/projects/esp-idf/en/v5.2/esp32s3/hw-reference/esp32s3/user-guide-devkitc-1.html
    // https://dl.espressif.com/dl/schematics/PCB_ESP32-S3-DevKitC-1_V1.1_20220429.pdf
    public static BoardPinout DevKitC { get; } = new(
    [
        new(0, 5.6), new(3.7, 5.6), new(3.7, 0), new(21.7, 0),
        new(21.7, 5.6), new(25.4, 5.6), new(25.4, 68.34), new(0, 68.34)
    ],
    [
        new(new(1.27, 7), 1,
        [
            new("3V3"), new("3V3"), new("RST"), new("IO4", 4), new("IO5", 5),
            new("IO6", 6), new("IO7", 7), new("IO15", 15), new("IO16", 16), new("IO17", 17),
            new("IO18", 18), new("IO8", 8), new("IO3", 3), new("IO46", 46), new("IO9", 9),
            new("IO10", 10), new("IO11", 11), new("IO12", 12), new("IO13", 13), new("IO14", 14),
            new("5V"), new("GND")
        ], PinLabelPosition.Right),
        new(new(24.13, 7), 1,
        [
            new("GND"), new("TX", 43), new("RX", 44), new("IO1", 1), new("IO2", 2),
            new("IO42", 42), new("IO41", 41), new("IO40", 40), new("IO39", 39), new("IO38", 38),
            new("IO37", 37), new("IO36", 36), new("IO35", 35), new("IO0", 0), new("IO45", 45),
            new("IO48", 48), new("IO47", 47), new("IO21", 21), new("IO20", 20), new("IO19", 19),
            new("GND"), new("GND")
        ], PinLabelPosition.Left)
    ], [new("UART", new(6.35, 65.8)), new("USB", new(19.05, 65.8))]);

    // Standard XIAO ESP32S3, USB-C at the top. The D numbers are silkscreen
    // aliases. The compiler and monitor both use the underlying GPIO number.
    // https://wiki.seeedstudio.com/xiao_esp32s3_getting_started/
    public static BoardPinout Xiao { get; } = new(BoardPinout.Rectangle(17.8, 21),
    [
        new(new(1.28, 2.88), 1,
        [
            new("D0", 1), new("D1", 2), new("D2", 3), new("D3", 4),
            new("D4", 5), new("D5", 6), new("D6", 43)
        ], PinLabelPosition.Right),
        new(new(16.52, 2.88), 1,
        [
            new("5V"), new("GND"), new("3V3"), new("D10", 9),
            new("D9", 8), new("D8", 7), new("D7", 44)
        ], PinLabelPosition.Left)
    ], [new("USB", new(8.9, 1.5))]);

    // 18-contact S3FH4R2 SuperMini. The TX and 5V positions are reversed
    // relative to the Waveshare Zero and GPIO7 is on the left.
    // https://deepbluembedded.com/esp32-s3-super-mini-pinout-datasheet-schematic/
    // https://qualityrcparts.com/esp32-s3-supermini-pinout/
    public static BoardPinout SuperMini { get; } = new(BoardPinout.Rectangle(18, 23.5),
    [
        new(new(1.38, 1.59), 1,
        [
            new("TX", 43), new("RX", 44), new("IO1", 1), new("IO2", 2), new("IO3", 3),
            new("IO4", 4), new("IO5", 5), new("IO6", 6), new("IO7", 7)
        ], PinLabelPosition.Right),
        new(new(16.62, 1.59), 1,
        [
            new("5V"), new("GND"), new("3V3"), new("IO13", 13), new("IO12", 12),
            new("IO11", 11), new("IO10", 10), new("IO9", 9), new("IO8", 8)
        ], PinLabelPosition.Left)
    ], [new("USB", new(9, 1.59))]);

    // Waveshare ESP32-S3-Zero and Zero-M, USB-C at the top. Only the two
    // through-hole headers are shown, excluding the solder pads on the back.
    // https://docs.waveshare.com/ESP32-S3-Zero
    // https://github.com/jtomka/kicad-esp32-s3-zero
    public static BoardPinout Zero { get; } = new(BoardPinout.Rectangle(18, 23.5),
    [
        new(new(1.38, 1.59), 1,
        [
            new("5V"), new("GND"), new("3V3"), new("IO1", 1), new("IO2", 2),
            new("IO3", 3), new("IO4", 4), new("IO5", 5), new("IO6", 6)
        ], PinLabelPosition.Right),
        new(new(16.62, 1.59), 1,
        [
            new("TX", 43), new("RX", 44), new("IO13", 13), new("IO12", 12), new("IO11", 11),
            new("IO10", 10), new("IO9", 9), new("IO8", 8), new("IO7", 7)
        ], PinLabelPosition.Left)
    ], [new("USB", new(9, 1.59))]);
}
