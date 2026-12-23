using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Sheet_Music_App.Storage;
using Windows.Foundation;

namespace Sheet_Music_App.Ink
{
    /// <summary>A line of a text box's text, as it wrapped: where it starts, its baseline and its width, in the box.</summary>
    internal sealed record TextBoxLine(string Text, double X, double Baseline, double Width);

    /// <summary>
    /// How a text box comes out: its size, and where its text is in it. Worked out with the same TextBlock that shows it, so
    /// the screen, the present view and an exported PDF all agree. Only on the UI thread.
    /// </summary>
    internal sealed class TextBoxLayout
    {
        // The room between the text and the box's edge (inside its border).
        private const double SideRoom = 4;
        private const double TopRoom = 1;

        /// <summary>The narrowest a box can be dragged.</summary>
        public const double MinWidth = 24;

        private static readonly ConditionalWeakTable<TextBoxItem, TextBoxLayout> Layouts = new();

        private readonly TextBoxItem _item;
        private IReadOnlyList<TextBoxLine>? _lines;

        private TextBoxLayout(TextBoxItem item)
        {
            _item = item;
            var look = item.Look;
            var border = look.Border == TextBoxBorder.None ? 0 : look.BorderWidth;
            var line = Measure(look, " ", null).Height;
            var side = SideRoom + border;
            // (Its round ends take a little more at the sides.)
            if (look.Border == TextBoxBorder.Circle) side = Math.Max(side, border + line * 0.15);

            double width;
            if (item.Width is double fixedWidth)
            {
                width = Math.Max(fixedWidth, MinWidth);
                TextWidth = Math.Max(1, width - 2 * side);
                TextHeight = Measure(look, item.Text, TextWidth).Height;
            }
            else
            {
                var text = Measure(look, item.Text, null);
                TextWidth = Math.Max(Math.Ceiling(text.Width), 4);
                TextHeight = text.Height;
                width = TextWidth + 2 * side;
            }
            var height = Math.Max(line, TextHeight) + 2 * (TopRoom + border);
            // A circle, rather than an oval, round a letter or two.
            if (look.Border == TextBoxBorder.Circle && item.Width == null) width = Math.Max(width, height);
            Size = new Size(width, height);
            TextLeft = (width - TextWidth) / 2;
            TextTop = TopRoom + border;
            Radius = look.Border switch
            {
                TextBoxBorder.Rounded => Math.Min(5, height / 2),
                TextBoxBorder.Circle => Math.Min(height, line * 1.4) / 2,
                _ => 0,
            };
        }

        public static TextBoxLayout Of(TextBoxItem item) => Layouts.GetValue(item, i => new TextBoxLayout(i));

        /// <summary>Where the box is on its page.</summary>
        public static Rect BoundsOf(TextBoxItem item)
        {
            var size = Of(item).Size;
            return new Rect(item.X, item.Y, size.Width, size.Height);
        }

        public Size Size { get; }
        public double TextLeft { get; }
        public double TextTop { get; }
        public double TextWidth { get; }
        public double TextHeight { get; }

        /// <summary>How round the border's (and the background's) corners are.</summary>
        public double Radius { get; }

        /// <summary>The text, line by line, as it wrapped.</summary>
        public IReadOnlyList<TextBoxLine> Lines => _lines ??= FindLines();

        private IReadOnlyList<TextBoxLine> FindLines()
        {
            var look = _item.Look;
            var lines = new List<TextBoxLine>();
            var top = TextTop;
            // Every line is as tall as its own font's, even with characters from another in it.
            var single = CreateBlock(look, " ");
            single.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            single.Arrange(new Rect(new Point(0, 0), single.DesiredSize));
            var lineHeight = single.ContentStart.GetCharacterRect(LogicalDirection.Forward).Height;
            foreach (var paragraph in _item.Text.Split('\n'))
            {
                var block = CreateBlock(look, paragraph.Length == 0 ? " " : paragraph);
                block.TextWrapping = _item.Width == null ? TextWrapping.NoWrap : TextWrapping.Wrap;
                block.Width = _item.Width == null ? double.NaN : TextWidth;
                block.Measure(new Size(_item.Width == null ? double.PositiveInfinity : TextWidth, double.PositiveInfinity));
                block.Arrange(new Rect(new Point(0, 0), block.DesiredSize));

                // Where each line starts: the characters whose place is lower than the last one's. (The place after a line's
                // first character is the first that's sure to be on the line: the one before it can be the end of the last.
                // A character from another font is a little higher or lower than the rest of its line, but its middle hardly is.)
                var starts = new List<(int Index, double Middle)>();
                if (paragraph.Length > 0)
                {
                    for (var i = 1; i <= paragraph.Length; i++)
                    {
                        var at = block.ContentStart.GetPositionAtOffset(i + 1, LogicalDirection.Forward);
                        if (at == null) break;
                        var place = at.GetCharacterRect(LogicalDirection.Forward);
                        var middle = place.Y + place.Height / 2;
                        if (starts.Count == 0 || middle > starts[^1].Middle + lineHeight / 2) starts.Add((i - 1, middle));
                    }
                }
                if (starts.Count == 0) starts.Add((0, 0));
                for (var i = 0; i < starts.Count; i++)
                {
                    var end = i + 1 < starts.Count ? starts[i + 1].Index : paragraph.Length;
                    var text = paragraph.Substring(starts[i].Index, end - starts[i].Index).TrimEnd();
                    var width = text.Length == 0 ? 0 : Measure(look, text, null).Width;
                    var x = look.Align switch
                    {
                        TextBoxAlign.Center => (TextWidth - width) / 2,
                        TextBoxAlign.Right => TextWidth - width,
                        _ => 0,
                    };
                    lines.Add(new TextBoxLine(text, TextLeft + x, top + i * lineHeight + block.BaselineOffset, width));
                }
                top += starts.Count * lineHeight;
            }
            return lines;
        }

        private static Size Measure(TextLook look, string text, double? width)
        {
            // (A blank last line has its height, and spaces at the end their width, as they do while they're typed.)
            if (text.Length == 0 || text[^1] == '\n') text += "\u200B";
            else if (width == null && text[^1] == ' ') text = text.TrimEnd(' ') + new string('\u00A0', text.Length - text.TrimEnd(' ').Length);
            var block = CreateBlock(look, text);
            block.TextWrapping = width == null ? TextWrapping.NoWrap : TextWrapping.Wrap;
            block.Measure(new Size(width ?? double.PositiveInfinity, double.PositiveInfinity));
            return block.DesiredSize;
        }

        private static TextBlock CreateBlock(TextLook look, string text) => new()
        {
            Text = text,
            FontFamily = FamilyOf(look),
            FontSize = look.SizeInDips,
            FontWeight = look.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = look.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            TextAlignment = AlignmentOf(look.Align),
            // (The text's size is the page's, whatever size Windows is set to show text.)
            IsTextScaleFactorEnabled = false,
        };

        /// <summary>
        /// Its font, then the one for characters that doesn't have, which is named so it's the same as in an exported PDF
        /// (left to itself, Windows shows some of them as color emoji).
        /// </summary>
        public static FontFamily FamilyOf(TextLook look) => new($"{look.Font}, {PdfFonts.SymbolFont}");

        public static TextAlignment AlignmentOf(TextBoxAlign align) => align switch
        {
            TextBoxAlign.Center => TextAlignment.Center,
            TextBoxAlign.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };

        /// <summary>
        /// The box to show, at its size. While it's being typed in, <paramref name="typing"/>, the text itself is left to the
        /// TextBox over it, but for its underline and strikethrough, which a TextBox can't show.
        /// </summary>
        public Canvas CreateVisual(bool typing = false)
        {
            var look = _item.Look;
            var root = new Canvas { Width = Size.Width, Height = Size.Height, IsHitTestVisible = false };
            if (look.Background != null) root.Children.Add(CreateShape(look.Background, look.BackgroundOpacity));
            if (look.Border != TextBoxBorder.None) root.Children.Add(CreateShape(null, 1));
            if (!typing)
            {
                var block = CreateBlock(look, _item.Text);
                block.Foreground = new SolidColorBrush(PenPreset.ParseColor(look.Color));
                block.Opacity = look.Opacity;
                block.TextWrapping = _item.Width == null ? TextWrapping.NoWrap : TextWrapping.Wrap;
                block.Width = TextWidth;
                block.TextDecorations = DecorationsOf(look);
                Canvas.SetLeft(block, TextLeft);
                Canvas.SetTop(block, TextTop);
                root.Children.Add(block);
            }
            else if (look.Underline || look.Strikethrough)
            {
                foreach (var line in Lines)
                {
                    foreach (var (offset, thickness) in TextLines(look))
                    {
                        var drawn = new Rectangle
                        {
                            Width = line.Width,
                            Height = thickness,
                            Fill = new SolidColorBrush(PenPreset.ParseColor(look.Color)),
                            Opacity = look.Opacity,
                        };
                        Canvas.SetLeft(drawn, line.X);
                        Canvas.SetTop(drawn, line.Baseline + offset);
                        root.Children.Add(drawn);
                    }
                }
            }
            return root;
        }

        // Its background (with a fill), or its border.
        private Rectangle CreateShape(string? fill, double opacity)
        {
            var look = _item.Look;
            var shape = new Rectangle { Width = Size.Width, Height = Size.Height, RadiusX = Radius, RadiusY = Radius, Opacity = opacity };
            if (fill != null)
            {
                shape.Fill = new SolidColorBrush(PenPreset.ParseColor(fill));
                return shape;
            }
            shape.Stroke = new SolidColorBrush(PenPreset.ParseColor(look.BorderColor));
            shape.StrokeThickness = look.BorderWidth;
            if (look.BorderDashed) shape.StrokeDashArray = new DoubleCollection { DashLength, DashGap };
            return shape;
        }

        public static Windows.UI.Text.TextDecorations DecorationsOf(TextLook look) =>
            (look.Underline ? Windows.UI.Text.TextDecorations.Underline : Windows.UI.Text.TextDecorations.None)
            | (look.Strikethrough ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None);

        /// <summary>
        /// The underline and strikethrough, drawn by themselves (while typing, and in a PDF): how far under the baseline each
        /// one's top is, and how thick it is.
        /// </summary>
        public static IEnumerable<(double Offset, double Thickness)> TextLines(TextLook look)
        {
            var size = look.SizeInDips;
            if (look.Underline) yield return (size * 0.1, Math.Max(0.5, size * 0.06));
            if (!look.Strikethrough) yield break;
            // (Each font has its own place for it, which is where a TextBlock draws it.)
            var (height, thickness) = look.Font switch
            {
                "Calibri" => (0.25, 0.065),
                "Comic Sans MS" => (0.308, 0.085),
                "Consolas" => (0.25, 0.05),
                "Georgia" => (0.29, 0.049),
                "Verdana" => (0.332, 0.059),
                _ => (0.259, 0.05),
            };
            yield return (-size * height, Math.Max(0.5, size * thickness));
        }

        /// <summary>A dashed border's dashes and the gaps between them, in widths of the line.</summary>
        public const double DashLength = 3;
        public const double DashGap = 2;
    }

    /// <summary>
    /// A text box shown on its page. Clicks go through it to the page's layer, which selects and moves it; Tab stops at it,
    /// and Narrator reads its text.
    /// </summary>
    internal sealed partial class TextBoxView : ContentControl
    {
        public TextBoxView()
        {
            IsHitTestVisible = false;
            IsTabStop = true;
            UseSystemFocusVisuals = true;
            UseLayoutRounding = false;
            Padding = new Thickness(0);
            AutomationProperties.SetLocalizedControlType(this, "text box on the page");
        }

        public TextBoxItem? Item { get; private set; }

        public void Show(TextBoxItem item, bool typing)
        {
            Item = item;
            var layout = TextBoxLayout.Of(item);
            Width = layout.Size.Width;
            Height = layout.Size.Height;
            Canvas.SetLeft(this, item.X);
            Canvas.SetTop(this, item.Y);
            Content = layout.CreateVisual(typing);
            AutomationProperties.SetName(this, item.Text.Length == 0 ? "Empty" : item.Text);
        }
    }
}
