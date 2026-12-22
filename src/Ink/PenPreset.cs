using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>
    /// What a pen draws like. Saved by name in the settings (so "Highlighter", and the order can change). The Draw tab has
    /// pens and highlighters; <see cref="Pencil"/> is only still here for ink and settings saved while it was offered.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<PenKind>))]
    public enum PenKind
    {
        Pen,
        Pencil,
        Highlighter,
    }

    /// <summary>
    /// One of the user's pens or highlighters on the Draw tab: its color, opacity and size. Kept in the settings, so
    /// the pens are the same in every project and from one run to the next, as Office keeps its pens.
    /// </summary>
    public sealed class PenPreset
    {
        /// <summary>A new highlighter's opacity (the most it can be is <see cref="MaxHighlighterOpacity"/>).</summary>
        public const double HighlighterOpacity = 0.4;

        /// <summary>A highlighter is always see-through, or the music under it would be hidden.</summary>
        public const double MaxHighlighterOpacity = 0.8;

        /// <summary>The least opacity offered: fainter than this, ink is hard to see at all.</summary>
        public const double MinOpacity = 0.1;

        /// <summary>A pencil's opacity, for pencil strokes drawn while the Draw tab offered one.</summary>
        public const double PencilOpacity = 0.8;

        public Guid Id { get; set; } = Guid.NewGuid();
        public PenKind Kind { get; set; } = PenKind.Pen;

        /// <summary>"#RRGGBB" (an "#AARRGGBB" alpha is ignored: how see-through it is is <see cref="Opacity"/>).</summary>
        public string Color { get; set; } = "#000000";

        /// <summary>
        /// How solid it draws, from <see cref="MinOpacity"/> to 1 (to <see cref="MaxHighlighterOpacity"/> for the
        /// highlighter); 0 (as in settings saved before there was a choice) for the kind's usual: a pen solid, a
        /// highlighter <see cref="HighlighterOpacity"/>. Saved with each stroke as its color's alpha, so the ink file
        /// keeps it.
        /// </summary>
        public double Opacity { get; set; }

        /// <summary>The opacity it draws at: <see cref="Opacity"/>, or the kind's usual, within what's offered.</summary>
        [JsonIgnore]
        public double EffectiveOpacity
        {
            get
            {
                var usual = Kind == PenKind.Highlighter ? HighlighterOpacity : 1;
                var max = Kind == PenKind.Highlighter ? MaxHighlighterOpacity : 1;
                return double.IsNaN(Opacity) || Opacity <= 0 ? usual : Math.Clamp(Opacity, MinOpacity, max);
            }
        }

        /// <summary>
        /// The tip's size in page DIPs: a pen's width at normal pressure, or the highlighter's height (its tip is a third
        /// as wide as it is tall, as a chisel highlighter's).
        /// </summary>
        public double Size { get; set; } = 1.5;

        [JsonIgnore]
        public bool IsHighlighter => Kind == PenKind.Highlighter;

        /// <summary>The sizes offered, in page DIPs (a letter page is 816 wide).</summary>
        public static IReadOnlyList<double> SizesFor(PenKind kind) => kind == PenKind.Highlighter
            ? new[] { 6.0, 9, 12, 16, 20, 26 }
            : new[] { 0.5, 1, 1.5, 2, 3, 4.5, 6 };

        /// <summary>The colors offered (the pen menu's swatches).</summary>
        public static IReadOnlyList<string> SwatchesFor(PenKind kind) => kind == PenKind.Highlighter
            ? new[] { "#FFE600", "#7CE04A", "#FF7EC7", "#59C8FF", "#FFA33A", "#B98CFF" }
            : new[] { "#000000", "#5C5C5C", "#D13438", "#E3008C", "#0063B1", "#00A2E8", "#107C10", "#8E562E", "#FF8C00", "#6B2FBF" };

        /// <summary>
        /// The Draw tab's Colors, for the pen or highlighter in use: a row of strong colors, and a row of light ones under
        /// it, a lighter one below each. All the pen menu's colors and the highlighter's are among them.
        /// </summary>
        public static IReadOnlyList<(string Color, string Name)> Palette { get; } = new[]
        {
            ("#000000", "Black"), ("#5C5C5C", "Gray"), ("#880015", "Dark red"), ("#D13438", "Red"), ("#FF8C00", "Orange"),
            ("#FFE600", "Yellow"), ("#107C10", "Green"), ("#00A2E8", "Light blue"), ("#0063B1", "Blue"), ("#6B2FBF", "Purple"),
            ("#FFFFFF", "White"), ("#C3C3C3", "Light gray"), ("#8E562E", "Brown"), ("#FF7EC7", "Light pink"), ("#FFA33A", "Light orange"),
            ("#EFE4B0", "Cream"), ("#7CE04A", "Light green"), ("#59C8FF", "Sky blue"), ("#B98CFF", "Lavender"), ("#E3008C", "Pink"),
        };

        /// <summary>The colors in each row of <see cref="Palette"/> (and how many custom colors are kept: one row).</summary>
        public const int PaletteColumns = 10;

        /// <summary>The pens a new user starts with.</summary>
        public static List<PenPreset> Defaults() => new()
        {
            new PenPreset { Color = "#000000", Size = 1.5 },
            new PenPreset { Color = "#D13438", Size = 1.5 },
            new PenPreset { Color = "#0063B1", Size = 1.5 },
        };

        /// <summary>A yellow highlighter.</summary>
        public static PenPreset DefaultHighlighter() =>
            new() { Kind = PenKind.Highlighter, Color = "#FFE600", Size = 12 };

        /// <summary>The highlighters a new user starts with: yellow and green.</summary>
        public static List<PenPreset> DefaultHighlighters()
        {
            var green = DefaultHighlighter();
            green.Color = "#7CE04A";
            return new List<PenPreset> { DefaultHighlighter(), green };
        }

        public PenPreset Clone() => new() { Id = Guid.NewGuid(), Kind = Kind, Color = Color, Opacity = Opacity, Size = Size };

        /// <summary>
        /// Puts what was read from the settings within what's offered (a pencil saved by an earlier version becomes a pen).
        /// </summary>
        public PenPreset Normalized(PenKind kind)
        {
            Kind = kind;
            Color = Normalize(Color);
            var sizes = SizesFor(kind);
            if (double.IsNaN(Size) || Size < sizes[0] || Size > sizes[sizes.Count - 1]) Size = kind == PenKind.Highlighter ? 12 : 1.5;
            Opacity = EffectiveOpacity;
            return this;
        }

        [JsonIgnore]
        public Color ColorValue => ParseColor(Color);

        /// <summary>How the pen's strokes are made: what's saved with each stroke in the ink (ISF).</summary>
        public InkDrawingAttributes ToDrawingAttributes()
        {
            var size = Math.Max(0.25, Size);
            var rgb = ColorValue;
            // The opacity goes in the color's alpha, which the ink file keeps.
            var alpha = (byte)Math.Round(255 * EffectiveOpacity);
            var color = Windows.UI.Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B);
            return Kind == PenKind.Highlighter
                ? new InkDrawingAttributes
                {
                    Color = color,
                    Size = new Size(Math.Max(1, size / 3), size),
                    PenTip = PenTipShape.Rectangle,
                    DrawAsHighlighter = true,
                    IgnorePressure = true,
                    FitToCurve = true,
                }
                : new InkDrawingAttributes
                {
                    Color = color,
                    Size = new Size(size, size),
                    PenTip = PenTipShape.Circle,
                    FitToCurve = true,
                };
        }

        /// <summary>A display name, for tooltips and screen readers: "Red pen, 1.5", "Yellow highlighter, 40%".</summary>
        public string Describe()
        {
            var text = $"{ColorName(Color)} {KindName(Kind).ToLowerInvariant()}, {Size.ToString("0.#", CultureInfo.CurrentCulture)}";
            var usual = Kind == PenKind.Highlighter ? HighlighterOpacity : 1;
            return Math.Abs(EffectiveOpacity - usual) < 0.005 ? text : $"{text}, {EffectiveOpacity.ToString("P0", CultureInfo.CurrentCulture)} opacity";
        }

        public static string KindName(PenKind kind) => kind switch
        {
            PenKind.Pencil => "Pencil",
            PenKind.Highlighter => "Highlighter",
            _ => "Pen",
        };

        /// <summary>A name for a color: the swatch's own if it's one of them, or the nearest plain color word.</summary>
        public static string ColorName(string color)
        {
            switch (Normalize(color))
            {
                case "#000000": return "Black";
                case "#5C5C5C": return "Gray";
                case "#D13438": return "Red";
                case "#E3008C": return "Pink";
                case "#0063B1": return "Blue";
                case "#00A2E8": return "Light blue";
                case "#107C10": return "Green";
                case "#8E562E": return "Brown";
                case "#FF8C00": return "Orange";
                case "#6B2FBF": return "Purple";
                case "#FFE600": return "Yellow";
                case "#7CE04A": return "Green";
                case "#FF7EC7": return "Pink";
                case "#59C8FF": return "Blue";
                case "#FFA33A": return "Orange";
                case "#B98CFF": return "Purple";
                case "#880015": return "Dark red";
                case "#C3C3C3": return "Light gray";
                case "#EFE4B0": return "Cream";
            }
            // By hue, for a color picked from More colors.
            var c = ParseColor(color);
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            if (max - min < 0.12) return max < 0.25 ? "Black" : max > 0.85 ? "White" : "Gray";
            double hue = max == r ? 60 * (((g - b) / (max - min)) % 6) : max == g ? 60 * ((b - r) / (max - min) + 2) : 60 * ((r - g) / (max - min) + 4);
            if (hue < 0) hue += 360;
            return hue switch
            {
                < 15 or >= 340 => "Red",
                < 45 => "Orange",
                < 70 => "Yellow",
                < 165 => "Green",
                < 200 => "Teal",
                < 255 => "Blue",
                < 290 => "Purple",
                _ => "Pink",
            };
        }

        /// <summary>"#RRGGBB" in capitals, alpha dropped.</summary>
        public static string Normalize(string color)
        {
            var c = ParseColor(color);
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }

        public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>"#RRGGBB" or "#AARRGGBB" as an opaque color; black if it can't be read.</summary>
        public static Color ParseColor(string? text)
        {
            var hex = (text ?? string.Empty).Trim().TrimStart('#');
            if (hex.Length == 8) hex = hex.Substring(2);
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                return Windows.UI.Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
            }
            return Windows.UI.Color.FromArgb(255, 0, 0, 0);
        }
    }
}
