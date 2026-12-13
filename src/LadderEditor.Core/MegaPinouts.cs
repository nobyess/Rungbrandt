namespace LadderEditor.Core;

// Component side, USB at the top. All three boards share Arduino Mega numbering.
internal static class MegaPinouts
{
    private static BoardHeaderPin D(int number) => new($"D{number}", number);
    private static BoardHeaderPin A(int number) => new($"A{number}", 54 + number);

    // The ATmega2560 ICSP connector repeats three of the digital signals.
    private static BoardHeader Icsp(BoardPoint origin) => new(origin, 3,
    [
        new("RST"), new("SCK", 52), new("MISO", 50),
        new("GND"), new("MOSI", 51), new("5V")
    ]);

    // Arduino MEGA2560_Rev3e.brd, rotated clockwise. Rounded corners simplified.
    // https://docs.arduino.cc/hardware/mega-2560/
    // https://docs.arduino.cc/resources/pinouts/A000067-full-pinout.pdf
    public static BoardPinout Rev3 { get; } = new(
    [
        new(0, 0), new(53.34, 0), new(53.34, 97.536), new(51.816, 99.06),
        new(40.386, 99.06), new(37.846, 101.6), new(5.08, 101.6), new(2.54, 99.06),
        new(0, 99.06)
    ],
    [
        new(new(2.54, 27.94), 1,
        [
            new("NC"), new("IOREF"), new("RST"), new("3V3"), new("5V"), new("GND"), new("GND"), new("VIN")
        ], PinLabelPosition.Right),
        new(new(2.54, 50.8), 1, [A(0), A(1), A(2), A(3), A(4), A(5), A(6), A(7)], PinLabelPosition.Right),
        new(new(2.54, 73.66), 1, [A(8), A(9), A(10), A(11), A(12), A(13), A(14), A(15)], PinLabelPosition.Right),

        // The duplicated I²C contacts sit beside the USB interface's programming header.
        new(new(50.8, 18.796), 1, [new("SCL", 21), new("SDA", 20)], PinLabelPosition.Right),
        new(new(50.8, 23.876), 1,
            [new("AREF"), new("GND"), D(13), D(12), D(11), D(10), D(9), D(8)], PinLabelPosition.Left),
        new(new(50.8, 45.72), 1, [D(7), D(6), D(5), D(4), D(3), D(2), D(1), D(0)], PinLabelPosition.Left),
        new(new(50.8, 68.58), 1, [D(14), D(15), D(16), D(17), D(18), D(19), D(20), D(21)], PinLabelPosition.Left),

        // XIO is a single 18 × 2 connector. Its two rows read in opposite label directions.
        new(new(7.62, 93.98), 1, [new("GND")]),
        new(new(10.16, 93.98), 17,
            [.. Enumerable.Range(0, 16).Select(i => D(52 - 2 * i)), new("5V")], PinLabelPosition.Above),
        new(new(7.62, 96.52), 18,
            [new("GND"), .. Enumerable.Range(0, 16).Select(i => D(53 - 2 * i)), new("5V")], PinLabelPosition.Below),

        Icsp(new(25.4, 63.627)),
        // ICSP1 belongs to the ATmega16U2 USB bridge, not the ladder controller.
        new(new(44.958, 15.748), 2,
        [
            new("USB GND"), new("USB RST"), new("USB MOSI"), new("USB SCK"), new("USB 5V"), new("USB MISO")
        ])
    ],
    [
        new("USB", new(38.1, 3)), new("DC", new(8.382, 3)),
        new("USB ICSP", new(38, 18.288)), new("ICSP", new(27.94, 60.5))
    ]);

    // KS0502. The pin legend on the underside is mirrored in the component-side view.
    // https://docs.keyestudio.com/projects/KS0502/en/latest/docs/KS0502.html
    // https://www.keyestudio.com/products/keyestudio-mega-2560-pro-development-boardblack-and-eco-friendly
    public static BoardPinout KeyestudioPro { get; } = Pro(38.6, 54.2, new(1.52, 1.7));

    // RobotDyn MEGA PRO (Embed) CH340G. The Pro Mini has a different layout.
    // https://robotdyn.com/mega-2560-pro-embed-ch340g-atmega2560-16au
    // https://robotdyn.com/pinout/mega-2560-pro-embed-dimensions.webp
    public static BoardPinout ProEmbed { get; } = Pro(38, 54, new(1.22, 1.8));

    // Both Pro variants use the same 0.1-inch grid. Each label faces away from its paired pad.
    private static BoardPinout Pro(double width, double height, BoardPoint origin)
    {
        BoardPoint Grid(double x, double y) => new(origin.X + x * 2.54, origin.Y + y * 2.54);

        return new(BoardPinout.Rectangle(width, height),
        [
            new(Grid(0, 0), 1,
            [
                new("VIN"), new("GND"), new("5V"), new("3V3"), new("RST"),
                .. Enumerable.Range(0, 16).Select(i => D(2 * i + 1))
            ], PinLabelPosition.Left),
            new(Grid(1, 0), 1,
            [
                new("VIN"), new("GND"), new("5V"), new("3V3"), new("AREF"),
                .. Enumerable.Range(0, 16).Select(i => D(2 * i))
            ], PinLabelPosition.Right),
            new(Grid(13, 5), 1,
            [
                A(1), A(3), A(5), A(7), A(9), A(11), A(13), A(15), D(33), D(35), D(37), D(39), D(41), D(43)
            ], PinLabelPosition.Left),
            new(Grid(14, 5), 1,
            [
                A(0), A(2), A(4), A(6), A(8), A(10), A(12), A(14),
                D(32), D(34), D(36), D(38), D(40), D(42)
            ], PinLabelPosition.Right),
            // Both connectors meet here. Number these pads directly to keep each
            // label on its own contact, including the jump from D49 to D45.
            new(Grid(10, 19), 5,
            [
                D(53), D(51), D(49), D(45), D(44),
                D(52), D(50), D(48), D(47), D(46)
            ], PinLabelPosition.OnPad),
            Icsp(Grid(5, 19))
        ], [new("USB", new(24.36, 2.5)), new("ICSP", Grid(6, 17.8))]);
    }
}
