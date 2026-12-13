namespace LadderEditor.Core;

// Component side with the antenna at the top and USB at the bottom.
internal static class Esp32MiniPinouts
{
    // The 40-contact D1 Mini ESP32 and MH-ET LIVE MiniKit use the same two
    // double headers. The inner rows are 22.86 mm apart for D1 Mini shields.
    // https://galopago.github.io/assets/pdf/esp32-d1-mini.pdf
    // https://docs.riot-os.org/boards/esp32-mh-et-live-minikit/
    public static BoardPinout D1Mini { get; } = new(
    [
        new(2, 0), new(29.36, 0), new(31.36, 2), new(31.36, 39),
        new(2.54, 39), new(2.54, 32.5), new(0, 32.5), new(0, 2)
    ],
    [
        new(new(1.71, 7.62), 1,
        [
            new("GND"), new("NC"), new("VN", 39), new("IO35", 35), new("IO33", 33),
            new("IO34", 34), new("TMS", 14), new("NC"), new("SD2", 9), new("CMD", 11)
        ], PinLabelPosition.Left),
        new(new(4.25, 7.62), 1,
        [
            new("RST"), new("VP", 36), new("IO26", 26), new("IO18", 18), new("IO19", 19),
            new("IO23", 23), new("IO5", 5), new("3V3"), new("TCK", 13), new("SD3", 10)
        ], PinLabelPosition.Right),
        new(new(27.11, 7.62), 1,
        [
            new("TX", 1), new("RX", 3), new("IO22", 22), new("IO21", 21), new("IO17", 17),
            new("IO16", 16), new("GND"), new("5V"), new("TDO", 15), new("SD0", 7)
        ], PinLabelPosition.Left),
        new(new(29.65, 7.62), 1,
        [
            new("GND"), new("IO27", 27), new("IO25", 25), new("IO32", 32), new("TDI", 12),
            new("IO4", 4), new("IO0", 0), new("IO2", 2), new("SD1", 8), new("CLK", 6)
        ], PinLabelPosition.Right)
    ], [new("USB", new(15.68, 37))]);

    // WEMOS LOLIN32 Lite V1.0.0, JP1 and JP2. The CH340C has the UART to itself.
    // https://done.land/assets/files/lolin32_lite.pdf
    // https://templates.blakadder.com/wemos_LOLIN32_Lite_v1.html
    public static BoardPinout LolinLite { get; } = new(BoardPinout.Rectangle(25.4, 49.5),
    [
        new(new(1.27, 7.5), 1,
        [
            new("VP", 36), new("VN", 39), new("EN"), new("IO34", 34), new("IO35", 35),
            new("IO32", 32), new("IO33", 33), new("IO25", 25), new("IO26", 26),
            new("IO27", 27), new("IO14", 14), new("IO12", 12), new("GND")
        ], PinLabelPosition.Right),
        new(new(24.13, 7.5), 1,
        [
            new("3V3"), new("IO22", 22), new("IO19", 19), new("IO23", 23), new("IO18", 18),
            new("IO5", 5), new("IO17", 17), new("IO16", 16), new("IO4", 4),
            new("IO0", 0), new("IO2", 2), new("IO15", 15), new("IO13", 13)
        ], PinLabelPosition.Left)
    ], [new("BAT", new(4.5, 46)), new("USB", new(20, 46))]);
}
