using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sheet_Music_App.Ink
{
    /// <summary>Which side of its box text lines up on.</summary>
    [JsonConverter(typeof(NamedEnumConverter<TextBoxAlign>))]
    public enum TextBoxAlign
    {
        Left,
        Center,
        Right,
    }

    /// <summary>The line round a text box.</summary>
    [JsonConverter(typeof(NamedEnumConverter<TextBoxBorder>))]
    public enum TextBoxBorder
    {
        None,
        Box,
        Rounded,
        /// <summary>A circle round a number or a letter, as a rehearsal mark's; round-ended, for longer text.</summary>
        Circle,
    }

    /// <summary>
    /// An enum saved by name, where a name this version doesn't know (saved by a later one) reads as the first value,
    /// rather than making the whole file unreadable.
    /// </summary>
    public sealed class NamedEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var value) && Enum.IsDefined(value) ? value : default;
            }
            reader.Skip();
            return default;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }

    /// <summary>
    /// How a text box looks: its font, colors, border and background. One look for the whole box. Never changed once made
    /// (a change makes another), so looks can be shared and compared.
    /// </summary>
    public sealed record TextLook
    {
        public const string DefaultFont = "Segoe UI";

        /// <summary>
        /// The fonts offered: ones that come with Windows, and that can go in a PDF (Storage.PdfFonts). (Not Arial: where
        /// Arial Narrow is installed too, as it is with Office, a TextBox shows that instead, so the text would change as it's
        /// typed in.)
        /// </summary>
        public static IReadOnlyList<string> Fonts { get; } = new[]
        {
            "Calibri", "Comic Sans MS", "Consolas", "Georgia", "Segoe UI", "Times New Roman", "Verdana",
        };

        /// <summary>The sizes offered, in points; the ribbon's + and - go from one to the next.</summary>
        public static IReadOnlyList<double> Sizes { get; } = new double[] { 6, 7, 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 60, 72 };

        public const double MinSize = 4;
        public const double MaxSize = 200;
        public const double MinBorderWidth = 0.5;
        public const double MaxBorderWidth = 6;

        public string Font { get; set; } = DefaultFont;

        /// <summary>In points, on the page at its own size.</summary>
        public double Size { get; set; } = 12;
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikethrough { get; set; }
        public TextBoxAlign Align { get; set; }

        /// <summary>"#RRGGBB", as the colors below.</summary>
        public string Color { get; set; } = "#000000";
        public double Opacity { get; set; } = 1;

        /// <summary>The color behind the text, covering the music under it, or null for none.</summary>
        public string? Background { get; set; }
        public double BackgroundOpacity { get; set; } = 1;

        public TextBoxBorder Border { get; set; }
        public string BorderColor { get; set; } = "#000000";

        /// <summary>In page DIPs, as a pen's size.</summary>
        public double BorderWidth { get; set; } = 1.5;
        public bool BorderDashed { get; set; }

        /// <summary>What a later version saved that this one doesn't know: kept, and saved again.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }

        /// <summary>The size in page DIPs, which is what it's drawn at.</summary>
        [JsonIgnore]
        public double SizeInDips => Size * 96 / 72;

        /// <summary>What was read from a file, within what's allowed.</summary>
        public TextLook Normalized() => this with
        {
            Font = string.IsNullOrWhiteSpace(Font) || Font.Length > 100 ? DefaultFont : Font,
            Size = Within(Size, MinSize, MaxSize, 12),
            Color = PenPreset.Normalize(Color),
            Opacity = Within(Opacity, PenPreset.MinOpacity, 1, 1),
            Background = string.IsNullOrEmpty(Background) ? null : PenPreset.Normalize(Background),
            BackgroundOpacity = Within(BackgroundOpacity, PenPreset.MinOpacity, 1, 1),
            BorderColor = PenPreset.Normalize(BorderColor),
            BorderWidth = Within(BorderWidth, MinBorderWidth, MaxBorderWidth, 1.5),
        };

        /// <summary>The next size up or down of those offered (<see cref="Sizes"/>).</summary>
        public double SizeStep(int direction)
        {
            if (direction > 0)
            {
                foreach (var size in Sizes)
                {
                    if (size > Size + 0.01) return size;
                }
                // (Past the last, in tens.)
                return Math.Min(MaxSize, (Math.Floor(Size / 10) + 1) * 10);
            }
            if (Size > Sizes[Sizes.Count - 1] + 10) return (Math.Ceiling(Size / 10) - 1) * 10;
            foreach (var size in Sizes.Reverse())
            {
                if (size < Size - 0.01) return size;
            }
            return Math.Max(MinSize, Size - 1);
        }

        internal static double Within(double value, double min, double max, double usual) =>
            double.IsNaN(value) || double.IsInfinity(value) ? usual : Math.Clamp(value, min, max);
    }

    /// <summary>A named look to give a text box with one click (the Text tab's Styles).</summary>
    public sealed class TextStyle
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = string.Empty;
        public TextLook Look { get; set; } = new();

        /// <summary>What it's shown as on its button.</summary>
        [JsonIgnore]
        public string Sample { get; init; } = "Aa";

        /// <summary>The styles everyone has, for what's usually written on music.</summary>
        public static IReadOnlyList<TextStyle> BuiltIn { get; } = new[]
        {
            new TextStyle { Name = "Expression", Sample = "dolce", Look = new TextLook { Font = "Times New Roman", Size = 14, Italic = true } },
            new TextStyle { Name = "Tempo", Sample = "Allegro", Look = new TextLook { Font = "Times New Roman", Size = 14, Bold = true } },
            new TextStyle { Name = "Note", Sample = "Solo", Look = new TextLook { Font = "Segoe UI", Size = 11 } },
            new TextStyle
            {
                Name = "Rehearsal", Sample = "A",
                Look = new TextLook { Font = "Segoe UI", Size = 14, Bold = true, Align = TextBoxAlign.Center, Border = TextBoxBorder.Box, Background = "#FFFFFF" },
            },
        };
    }

    /// <summary>
    /// A text box on a page: where it is, what it says, and how it looks, in page DIPs. Saved as it is
    /// (Storage.AnnotationFile), so it can always be edited again. Never changed once made: a change puts another, with the
    /// same <see cref="Id"/>, in its place (<see cref="PageText"/>), which is what makes undoing it simple.
    /// </summary>
    public sealed record TextBoxItem
    {
        // Far more than anyone would write on music, but a damaged or made-up file can't hold up the app.
        public const int MaxTextLength = 20000;

        public Guid Id { get; set; } = Guid.NewGuid();
        public double X { get; set; }
        public double Y { get; set; }

        /// <summary>The width the text wraps in, or null for as wide as the text (a box that was clicked, not dragged).</summary>
        public double? Width { get; set; }

        /// <summary>Lines are separated by "\n".</summary>
        public string Text { get; set; } = string.Empty;
        public TextLook Look { get; set; } = new();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }

        public TextBoxItem Normalized()
        {
            var text = (Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            return this with
            {
                Id = Id == Guid.Empty ? Guid.NewGuid() : Id,
                X = TextLook.Within(X, 0, 100000, 0),
                Y = TextLook.Within(Y, 0, 100000, 0),
                Width = Width is double width && !double.IsNaN(width) ? Math.Clamp(width, 1, 100000) : null,
                Text = text.Length > MaxTextLength ? text.Substring(0, MaxTextLength) : text,
                Look = (Look ?? new TextLook()).Normalized(),
            };
        }
    }

    /// <summary>
    /// The text boxes on one page, bottom to top. The page's layer shows them, and AnnotationStore saves them when they
    /// change.
    /// </summary>
    public sealed class PageText
    {
        private IReadOnlyList<TextBoxItem> _boxes;

        public PageText(Guid pdfId, int pageIndex, IReadOnlyList<TextBoxItem>? boxes = null)
        {
            PdfId = pdfId;
            PageIndex = pageIndex;
            _boxes = boxes ?? Array.Empty<TextBoxItem>();
        }

        public Guid PdfId { get; }

        /// <summary>From 0, in the whole PDF.</summary>
        public int PageIndex { get; }

        public IReadOnlyList<TextBoxItem> Boxes => _boxes;

        public event EventHandler? Changed;

        public TextBoxItem? Find(Guid id) => _boxes.FirstOrDefault(b => b.Id == id);

        /// <summary>Puts these on the page in place of what's there.</summary>
        public void Set(IReadOnlyList<TextBoxItem> boxes)
        {
            _boxes = boxes;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Puts a changed box in place of the one with its id.</summary>
        public void Replace(TextBoxItem box) => Set(_boxes.Select(b => b.Id == box.Id ? box : b).ToList());
    }

    /// <summary>A change to a page's text boxes: what was there before it, and after.</summary>
    public sealed class TextChange : IUndoableChange
    {
        private readonly PageText _page;
        private readonly IReadOnlyList<TextBoxItem> _before;
        private readonly IReadOnlyList<TextBoxItem> _after;

        public TextChange(string name, PageText page, IReadOnlyList<TextBoxItem> before, IReadOnlyList<TextBoxItem> after)
        {
            Name = name;
            _page = page;
            _before = before;
            _after = after;
        }

        public string Name { get; }
        public void Undo() => _page.Set(_before);
        public void Redo() => _page.Set(_after);

        /// <summary>This and the next change as one, if both are nudges of the same page with nothing between them.</summary>
        internal TextChange? MergedWith(TextChange next) =>
            Name == NudgeName && next.Name == NudgeName && ReferenceEquals(_page, next._page) && ReferenceEquals(_after, next._before)
                ? new TextChange(Name, _page, _before, next._after)
                : null;

        internal const string NudgeName = "nudge text box";
    }
}
