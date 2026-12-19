using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace LadderEditor;

internal static class InstructionRibbonIcons
{
    private const string Contact = "M1 11 H7 M7 4 V18 M15 4 V18 M15 11 H21";
    private const string Coil = "M1 11 H5 M8 4 Q2 11 8 18 M14 4 Q20 11 14 18 M17 11 H21";
    private const string RungList = "M2.5 6 H12 M2.5 11 H10 M2.5 16 H10";
    private const string TimerOutline = "M8.5 1.5 H13.5 M11 1.5 V5.5 M11 5.5 A7.5 7.5 0 1 1 11 20.5 A7.5 7.5 0 1 1 11 5.5 Z";
    private const string ShiftRegisterChip = "M5 5 H17 V17 H5 Z M2 8 H5 M2 14 H5 M17 8 H20 M17 14 H20 M8 2 V5 M14 2 V5 M8 17 V20 M14 17 V20";
    private const string OrGate = "M6 5 Q14 5 18 11 Q14 17 6 17 Q11 11 6 5 Z M18 11 H21";
    private static readonly ImmutablePen LightInk = new(0xff2370a2, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly ImmutablePen DarkInk = new(0xff84c9fa, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly IReadOnlyDictionary<string, Geometry> Icons = new Dictionary<string, string>
    {
        ["Favorites"] = "M7 1.3 L8.8 5.2 L13 5.7 L9.8 8.6 L10.6 12.8 L7 10.7 L3.4 12.8 L4.2 8.6 L1 5.7 L5.2 5.2 Z",
        ["Add Rung"] = RungList + " M13 13.5 H21 M17 9.5 V17.5",
        ["Delete Rung"] = RungList + " M14 10.5 L20 16.5 M20 10.5 L14 16.5",
        ["Add Branch"] = "M2 6 H20 M6 6 V16 H12 M17 6 V12 M13 16 H21 M17 12 V20",
        ["Insert Path"] = "M3 4 H19 V18 H3 Z M6 11 H16 M11 8 V14",
        ["Extend Path"] = "M2 4 H20 M6 4 V12 H15 M6 12 V18 H11 M13.5 16.5 H20.5 M17 13 V20",
        ["Delete Path"] = "M5 11 H17",

        ["XIC"] = Contact,
        ["XIO"] = Contact + " M7 17 L15 5",
        ["OTE"] = Coil,
        ["OTL"] = Coil + " M9 8 V14 H13",
        ["OTU"] = Coil + " M8.6 8 V11.8 Q8.6 14 11 14 Q13.4 14 13.4 11.8 V8",
        ["TOG"] = "M6 6.5 H16 A4.5 4.5 0 0 1 16 15.5 H6 A4.5 4.5 0 0 1 6 6.5 Z " +
            "M6.3 8.8 A2.2 2.2 0 1 1 6.3 13.2 A2.2 2.2 0 1 1 6.3 8.8 Z",
        ["ONS"] = "M1 12 H5 L8.5 5 L13 17 L16 11 H21",
        ["OSF"] = "M2 5 H10 V17 H20 M14 10 L17 13 L20 10 M17 4 V13",
        ["BTN"] = "M11 2.5 A8.5 8.5 0 1 1 11 19.5 A8.5 8.5 0 1 1 11 2.5 Z " +
            "M11 9.5 A1.5 1.5 0 1 1 11 12.5 A1.5 1.5 0 1 1 11 9.5 Z",
        ["SW"] = "M6 5.5 H16 A5.5 5.5 0 0 1 16 16.5 H6 A5.5 5.5 0 0 1 6 5.5 Z " +
            "M15.5 8 A3 3 0 1 1 15.5 14 A3 3 0 1 1 15.5 8 Z",

        ["EQU"] = "M4 8 H18 M4 14 H18",
        ["NEQ"] = "M4 8 H18 M4 14 H18 M15.5 4.5 L6.5 17.5",
        ["LES"] = "M16 5 L6 11 L16 17",
        ["LEQ"] = "M16 4 L6 9 L16 14 M6 18 H16",
        ["GRT"] = "M6 5 L16 11 L6 17",
        ["GEQ"] = "M6 4 L16 9 L6 14 M6 18 H16",
        ["LIM"] = "M7 5 H4 V17 H7 M15 5 H18 V17 H15 M9 11 H13",
        ["ADD"] = "M4 11 H18 M11 4 V18",
        ["SUB"] = "M4 11 H18",
        ["MUL"] = "M6 6 L16 16 M16 6 L6 16",
        ["DIV"] = "M4 11 H18 M10.8 6 H11.2 M10.8 16 H11.2",
        ["MOD"] = "M5 18 L17 4 M6 4 A2.5 2.5 0 1 1 6 9 A2.5 2.5 0 1 1 6 4 Z " +
            "M16 13 A2.5 2.5 0 1 1 16 18 A2.5 2.5 0 1 1 16 13 Z",
        ["ABS"] = "M3 3 V19 M19 3 V19 M7 7 L15 15 M15 7 L7 15",
        ["MIN"] = "M4 5 L11 14 L18 5 M4 18 H18",
        ["MAX"] = "M4 17 L11 8 L18 17 M4 4 H18",
        ["CLAMP"] = "M2 17 H7 L15 5 H20 M3 5 H9 M13 17 H19",
        ["SCP"] = "M3 3 V19 H20 M6 15 L18 5 M3 5 H5 M18 17 V19",
        ["MOV"] = "M2.5 11 H19 M13.5 5.5 L19 11 L13.5 16.5",
        ["CLR"] = "M6 4.5 C3.8 4.5 3 7 3 11 C3 15 3.8 17.5 6 17.5 C8.2 17.5 9 15 9 11 C9 7 8.2 4.5 6 4.5 Z " +
            "M12 11 H20 M16 7 L20 11 L16 15",
        ["POPCNT"] = "M4 8 L7 5 V16 M12 8 L15 5 V16 M3 19 H19",
        ["SHL"] = "M17 11 H3 M7 7 L3 11 L7 15 M20 7 V15",
        ["SHR"] = "M5 11 H19 M15 7 L19 11 L15 15 M2 7 V15",
        ["AND"] = "M5 5 H11 A6 6 0 0 1 11 17 H5 Z M1 8 H5 M1 14 H5 M17 11 H21",
        ["OR"] = OrGate + " M1 8 H7.5 M1 14 H7.5",
        ["XOR"] = OrGate + " M3 5 Q8 11 3 17 M1 8 H4.5 M1 14 H4.5",
        ["NOT"] = "M5 5 L15 11 L5 17 Z M1 11 H5 M15 11 A1.5 1.5 0 1 0 18 11 A1.5 1.5 0 1 0 15 11 M18 11 H21",

        ["TON"] = TimerOutline + " M11 9 V13 L14 15",
        ["TOFF"] = TimerOutline + " M3 4 L19 20",
        ["RTO"] = TimerOutline + " M11 9 V13 L14 12",
        ["CTU"] = "M11 17 V5 M6 10 L11 5 L16 10 M5 20 H17",
        ["CTD"] = "M11 5 V17 M6 12 L11 17 L16 12 M5 2 H17",
        ["RES"] = "M4 5 V10 H9 M4.5 10 A7 7 0 1 1 6 17",
        ["PID"] = "M3 3 V18 H20 M6 15 H9 L12 8 L15 11 H20 M6 6 H20",
        ["SEQ"] = "M2 13 H6 V17 H2 Z M9 13 H13 V17 H9 Z M16 13 H20 V17 H16 Z M3 7 H18 M15 4 L18 7 L15 10",
        ["LLC"] = "M2 12 V18 H6 V12 Z M9 12 V18 H13 V12 Z M16 12 V18 H20 V12 Z M4 9 V7 Q4 4 7 4 H15 Q18 4 18 7 V9 M15 6 L18 9 L21 6",
        ["HYS"] = "M2 17 H16 V5 H6 V17 M16 5 H20 M3 10 L6 13 L9 10 M13 12 L16 9 L19 12",
        ["SRO"] = ShiftRegisterChip + " M8.5 8.5 H13.5 V13.5 H8.5 Z",
        ["SRI"] = ShiftRegisterChip + " M8 11 H14 M11 8 L14 11 L11 14"
    }.ToDictionary(entry => entry.Key, entry => Geometry.Parse(entry.Value));

    public static Control Create(string command)
    {
        var size = command == "Favorites" ? 14 : 22;
        var icon = new Glyph(Icons.GetValueOrDefault(command))
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Focusable = false
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        return icon;
    }

    private sealed class Glyph : Control
    {
        private readonly Geometry? _geometry;

        public Glyph(Geometry? geometry)
        {
            _geometry = geometry;
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (_geometry is not null)
                context.DrawGeometry(null, ActualThemeVariant == ThemeVariant.Dark ? DarkInk : LightInk, _geometry);
        }
    }
}
