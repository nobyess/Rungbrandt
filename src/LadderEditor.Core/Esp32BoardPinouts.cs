namespace LadderEditor.Core;

internal static class Esp32BoardPinouts
{
    // DOIT DevKit V1, component side with USB at the bottom. GPIO0 goes to
    // the boot button and is absent from these two 15-position headers.
    // https://mischianti.org/wp-content/uploads/2024/11/DOIT-ESP32-DevKit-V1-schematics.pdf
    // https://olerast.com/en/tools/pinout/esp32-doit-devkit-v1
    public static BoardPinout Doit { get; } = new(BoardPinout.Rectangle(28.2, 51.8),
    [
        new(new(1.4, 5.8), 1,
        [
            new("EN"), new("VP", 36), new("VN", 39), new("D34", 34), new("D35", 35),
            new("D32", 32), new("D33", 33), new("D25", 25), new("D26", 26), new("D27", 27),
            new("D14", 14), new("D12", 12), new("D13", 13), new("GND"), new("VIN")
        ], PinLabelPosition.Right),
        new(new(26.8, 5.8), 1,
        [
            new("D23", 23), new("D22", 22), new("TX0", 1), new("RX0", 3), new("D21", 21),
            new("D19", 19), new("D18", 18), new("D5", 5), new("TX2", 17), new("RX2", 16),
            new("D4", 4), new("D2", 2), new("D15", 15), new("GND"), new("3V3")
        ], PinLabelPosition.Left)
    ], [new("USB", new(14.1, 49.8))]);

    // D1 R32 / ESPDuino-32, component side with USB at the top. The Uno
    // outline and shield spacing are shared, but the signals use ESP32 GPIOs.
    // https://www.kio4.com/arduino/imagenes/sch-Wemos-D1-R32.pdf
    // https://designtech.blogs.auckland.ac.nz/d1-r32-esp32/
    public static BoardPinout D1R32 { get; } = new(UnoPinouts.Rev3.Outline,
    [
        new(new(2.54, 27.94), 1,
        [
            new("IO0", 0), new("5V"), new("RST"), new("3V3"), new("5V"), new("GND"), new("GND"), new("VIN")
        ], PinLabelPosition.Left),
        new(new(2.54, 50.8), 1,
        [
            new("IO2", 2), new("IO4", 4), new("IO35", 35), new("IO34", 34), new("IO36", 36), new("IO39", 39)
        ], PinLabelPosition.Left),
        new(new(50.8, 18.796), 1,
        [
            new("SCL", 22), new("SDA", 21), new("RST"), new("GND"), new("IO18", 18),
            new("IO19", 19), new("IO23", 23), new("IO5", 5), new("IO13", 13), new("IO12", 12)
        ], PinLabelPosition.Left),
        new(new(50.8, 45.72), 1,
        [
            new("IO14", 14), new("IO27", 27), new("IO16", 16), new("IO17", 17),
            new("IO25", 25), new("IO26", 26), new("TX0", 1), new("RX0", 3)
        ], PinLabelPosition.Left),
        new(new(7.62, 35.56), 1, [new("IO15", 15), new("IO33", 33), new("IO32", 32)], PinLabelPosition.Right),
        // This internal row carries the module's flash bus. Keep all six pads reserved.
        new(new(43.18, 38.1), 1,
        [
            new("SD2", 9), new("SD3", 10), new("CMD", 11), new("CLK", 6), new("SD0", 7), new("SD1", 8)
        ], PinLabelPosition.Left)
    ], [new("DC", new(8.382, 3.81)), new("USB", new(38.1, 3.81))]);
}
