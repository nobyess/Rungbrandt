namespace LadderEditor.Core;

internal static class Esp32C3Pinouts
{
    // Espressif J1 and J3, component side with Micro-USB at the bottom.
    // https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32c3/esp32-c3-devkitm-1/user_guide.html
    // https://dl.espressif.com/dl/schematics/DIMENSION_ESP32-C3-DEVKITM-1_V1_20200915AA.pdf
    public static BoardPinout DevKitM { get; } = new(BoardPinout.Rectangle(25.4, 38.91),
    [
        new(new(1.27, 1.675), 1,
        [
            new("GND"), new("3V3"), new("3V3"), new("IO2", 2), new("IO3", 3),
            new("GND"), new("RST"), new("GND"), new("IO0", 0), new("IO1", 1),
            new("IO10", 10), new("GND"), new("5V"), new("5V"), new("GND")
        ], PinLabelPosition.Right),
        new(new(24.13, 1.675), 1,
        [
            new("GND"), new("TX", 21), new("RX", 20), new("GND"), new("IO9", 9),
            new("IO8", 8), new("GND"), new("IO7", 7), new("IO6", 6), new("IO5", 5),
            new("IO4", 4), new("GND"), new("IO18", 18), new("IO19", 19), new("GND")
        ], PinLabelPosition.Left)
    ], [new("USB", new(12.7, 37.235))]);

    // 16-contact SuperMini, component side with USB-C at the top and 5V at upper right.
    // https://lab-allen.fr/files/2025/09/ESP32-C3-Super-Mini-top-pinout.jpg
    // https://dl.artronshop.co.th/ESP32-C3%20SuperMini%20datasheet.pdf
    public static BoardPinout SuperMini { get; } = new(BoardPinout.Rectangle(18, 22.52),
    [
        new(new(1.38, 2.37), 1,
        [
            new("IO5", 5), new("IO6", 6), new("IO7", 7), new("IO8", 8),
            new("IO9", 9), new("IO10", 10), new("IO20", 20), new("IO21", 21)
        ], PinLabelPosition.Right),
        new(new(16.62, 2.37), 1,
        [
            new("5V"), new("GND"), new("3V3"), new("IO4", 4),
            new("IO3", 3), new("IO2", 2), new("IO1", 1), new("IO0", 0)
        ], PinLabelPosition.Left)
    ], [new("USB", new(9, 1.6))]);

    // XIAO ESP32C3, USB-C at the top. D labels identify the pads, GPIO numbers drive I/O.
    // https://wiki.seeedstudio.com/XIAO_ESP32C3_Getting_Started/
    public static BoardPinout Xiao { get; } = new(BoardPinout.Rectangle(17.8, 21),
    [
        new(new(1.28, 2.88), 1,
        [
            new("D0", 2), new("D1", 3), new("D2", 4), new("D3", 5),
            new("D4", 6), new("D5", 7), new("D6", 21)
        ], PinLabelPosition.Right),
        new(new(16.52, 2.88), 1,
        [
            new("5V"), new("GND"), new("3V3"), new("D10", 10),
            new("D9", 9), new("D8", 8), new("D7", 20)
        ], PinLabelPosition.Left)
    ], [new("USB", new(8.9, 1.6))]);
}
