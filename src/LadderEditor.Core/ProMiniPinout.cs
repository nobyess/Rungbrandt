namespace LadderEditor.Core;

internal static class ProMiniPinout
{
    // SparkFun Pro Mini 328 v14, component side with the FTDI header at the top.
    // https://github.com/sparkfun/Arduino_Pro_Mini_328/blob/master/Hardware/Arduino-Pro-Mini.brd
    public static BoardPinout SparkFun { get; } = new(BoardPinout.Rectangle(17.78, 33.02),
    [
        new(new(1.27, 3.81), 1,
        [
            new("TXO", 1), new("RXI", 0), new("RST"), new("GND"), new("D2", 2), new("D3", 3),
            new("D4", 4), new("D5", 5), new("D6", 6), new("D7", 7), new("D8", 8), new("D9", 9)
        ], PinLabelPosition.Right),
        // The two interior headers sit just inside this row. Keep the outside labels clear of them.
        new(new(16.51, 3.81), 1,
        [
            new("RAW"), new("GND"), new("RST"), new("VCC"), new("A3", 17), new("A2", 16),
            new("A1", 15), new("A0", 14), new("D13", 13), new("D12", 12), new("D11", 11), new("D10", 10)
        ], PinLabelPosition.Right),
        new(new(13.589, 12.573), 1, [new("A5", 19), new("A4", 18)], PinLabelPosition.Left),
        new(new(13.589, 22.987), 1, [new("A7", 21), new("A6", 20)], PinLabelPosition.Left),
        new(new(2.54, 1.27), 6,
        [
            new("GND (BLK)"), new("GND"), new("VCC"), new("RXI", 0), new("TXO", 1), new("DTR (GRN)")
        ])
    ], [new("FTDI", new(8.89, 3.81))]);
}
