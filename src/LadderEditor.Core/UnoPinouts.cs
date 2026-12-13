namespace LadderEditor.Core;

internal static class UnoPinouts
{
    // UNO-TH_Rev3e.brd, component side with USB at the top (EAGLE Y, X).
    // https://docs.arduino.cc/hardware/uno-rev3/
    // https://docs.arduino.cc/resources/pinouts/A000066-full-pinout.pdf
    public static BoardPinout Rev3 { get; } = new(
    [
        new(1, 0), new(52.34, 0), new(53.34, 1), new(53.34, 64.516),
        new(51.816, 66.04), new(40.386, 66.04), new(37.846, 68.58), new(5.08, 68.58),
        new(2.54, 66.04), new(1, 66.04), new(0, 65.04), new(0, 1)
    ],
    [
        new(new(2.54, 27.94), 1,
        [
            new("NC"), new("IOREF"), new("RST"), new("3V3"), new("5V"), new("GND"), new("GND"), new("VIN")
        ], PinLabelPosition.Right),
        new(new(2.54, 50.8), 1,
        [
            new("A0", 14), new("A1", 15), new("A2", 16), new("A3", 17), new("A4", 18), new("A5", 19)
        ], PinLabelPosition.Right),
        // Point the duplicate I2C labels outwards to clear the USB interface header.
        new(new(50.8, 18.796), 1, [new("SCL", 19), new("SDA", 18)], PinLabelPosition.Right),
        new(new(50.8, 23.876), 1,
        [
            new("AREF"), new("GND"), new("D13", 13), new("D12", 12), new("D11", 11),
            new("D10", 10), new("D9", 9), new("D8", 8)
        ], PinLabelPosition.Left),
        new(new(50.8, 45.72), 1,
        [
            new("D7", 7), new("D6", 6), new("D5", 5), new("D4", 4),
            new("D3", 3), new("D2", 2), new("D1", 1), new("D0", 0)
        ], PinLabelPosition.Left),
        new(new(25.4, 63.627), 3,
        [
            new("RST"), new("SCK", 13), new("MISO", 12),
            new("GND"), new("MOSI", 11), new("5V")
        ]),
        // The ATmega16U2 USB interface has its own, electrically separate, ICSP header.
        new(new(44.958, 15.748), 2,
        [
            new("GND"), new("USB RST"),
            new("USB MOSI"), new("USB SCK"),
            new("5V"), new("USB MISO")
        ])
    ],
    [
        new("DC", new(8.382, 3.81)), new("USB", new(38.1, 3.81)),
        new("USB ICSP", new(46.228, 12.7)), new("ICSP", new(27.94, 60.5))
    ]);
}
