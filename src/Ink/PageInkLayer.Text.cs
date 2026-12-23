using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Input.Inking;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;

namespace Sheet_Music_App.Ink
{
    /// <summary>
    /// A page's text boxes, over its ink: shown, added, typed in, selected and resized there. (Moving, copying and deleting
    /// them is done with the ink's, as the two can be selected together.)
    /// </summary>
    internal sealed partial class PageInkLayer
    {
        // On screen: the handles at a selected box's sides, and how near one a click must be to take hold of it.
        private const double HandleSize = 11;
        private const double HandleReach = 10;
        // On screen: a drag shorter than this, adding a text box, is a click.
        private const double DragToSize = 10;

        private readonly Canvas _texts = new() { IsHitTestVisible = false };
        // Over everything: the TextBox being typed in, which takes clicks (there's nothing else here to).
        private readonly Canvas _typing = new();
        private readonly Dictionary<Guid, TextBoxView> _views = new();
        private List<Guid> _selectedBoxes = new();
        // The selected boxes' outlines, and the handles.
        private readonly List<UIElement> _boxMarks = new();
        private Rectangle? _placing;
        private bool _resizingLeft;
        private TextBoxItem? _resizing;

        // For a double-click: the box last clicked, and when (in microseconds).
        private Guid _clickedBox;
        private ulong _clickedAt;
        private static readonly ulong DoubleClickTime = new Windows.UI.ViewManagement.UISettings().DoubleClickTime * 1000UL;

        public PageText Texts { get; }

        /// <summary>The text boxes selected on this page, bottom to top.</summary>
        public IReadOnlyList<TextBoxItem> SelectedBoxes =>
            _selectedBoxes.Count == 0 ? Array.Empty<TextBoxItem>() : Texts.Boxes.Where(b => _selectedBoxes.Contains(b.Id)).ToList();

        private void InitializeText()
        {
            Texts.Changed += Texts_Changed;
            Tapped += OnTapped;
            DoubleTapped += OnDoubleTapped;
            RightTapped += OnRightTapped;
            // (Its page has gone: a piece hidden or deleted, say.)
            Unloaded += (_, _) => FinishTyping();
        }

        #region Showing them

        private void RenderTexts()
        {
            var boxes = Texts.Boxes;
            foreach (var gone in _views.Keys.Except(boxes.Select(b => b.Id)).ToList())
            {
                _texts.Children.Remove(_views[gone]);
                _views.Remove(gone);
            }
            for (var i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                if (!_views.TryGetValue(box.Id, out var view))
                {
                    view = new TextBoxView();
                    // Reached with Tab: selected, as a click would. (The keyboard's Enter then types in it.)
                    view.GotFocus += (sender, _) =>
                    {
                        if (sender is TextBoxView { FocusState: FocusState.Keyboard, Item: { } item }) _editor.Select(this, Array.Empty<InkStroke>(), new[] { item.Id });
                    };
                    _views[box.Id] = view;
                    _texts.Children.Add(view);
                }
                Canvas.SetZIndex(view, i);
                if (!ReferenceEquals(view.Item, box) || _typingId == box.Id) view.Show(box, _typingId == box.Id);
            }
        }

        private void Texts_Changed(object? sender, EventArgs e)
        {
            // (As for ink.)
            _editor.ShowText = true;
            if (_rendered) RenderTexts();
            // The one being typed in has gone: so has the typing.
            if (_typingId is Guid typing && Texts.Find(typing) == null)
            {
                EndTyping();
                _editor.EndChange();
            }
            else PlaceTypingBox();

            var here = _selectedBoxes.RemoveAll(id => Texts.Find(id) == null);
            UpdateSelectionBox();
            if (here > 0 && _selectedBoxes.Count == 0 && _selection.Count == 0) _editor.SelectionDropped(this);
            else if (_selectedBoxes.Count > 0) _editor.NotifyBoxesChanged(this);
        }

        #endregion

        #region Selecting them

        /// <summary>The topmost text box at a point (none while they're hidden).</summary>
        private TextBoxItem? BoxAt(Point point)
        {
            if (!_editor.ShowText) return null;
            // (A little beyond it counts, on screen, as for ink.)
            var margin = 2 / _editor.Zoom;
            return Texts.Boxes.LastOrDefault(b => Grown(TextBoxLayout.BoundsOf(b), margin).Contains(point));
        }

        private static Rect Grown(Rect rect, double by) => new(rect.X - by, rect.Y - by, rect.Width + 2 * by, rect.Height + 2 * by);

        /// <summary>Whether a point is on what's selected, to drag it by.</summary>
        private bool IsOnSelection(Point point) =>
            (_selection.Count > 0 && SelectionBounds().Contains(point)) || SelectedBoxes.Any(b => TextBoxLayout.BoundsOf(b).Contains(point));

        /// <summary>How far what's selected is being dragged from where it is (0 if it isn't).</summary>
        internal Point SelectionDrag => _movePreview?.RenderTransform is TranslateTransform to ? new Point(to.X, to.Y) : new Point(0, 0);

        /// <summary>The page's area the selected ink and text boxes take up.</summary>
        internal Rect SelectedArea()
        {
            var areas = SelectedBoxes.Select(TextBoxLayout.BoundsOf).ToList();
            if (_selection.Count > 0) areas.Add(BoundsOf(_selection));
            if (areas.Count == 0) return new Rect();
            var area = areas[0];
            foreach (var other in areas.Skip(1)) area.Union(other);
            return area;
        }

        /// <summary>The text boxes a lasso selects: those it touches (crossing), or only those wholly inside.</summary>
        private List<Guid> BoxesInLoop(IReadOnlyList<Point> loop, bool crossing)
        {
            if (loop.Count < 3 || !_editor.ShowText) return new List<Guid>();
            return Texts.Boxes.Where(box =>
            {
                var area = TextBoxLayout.BoundsOf(box);
                var corners = new[]
                {
                    new Point(area.Left, area.Top), new Point(area.Right, area.Top),
                    new Point(area.Right, area.Bottom), new Point(area.Left, area.Bottom), new Point(area.Left, area.Top),
                };
                // (Inside only if no side of it goes out through the loop and back.)
                return PageInk.Crosses(corners, loop) ? crossing : PageInk.Inside(corners[0], loop) || (crossing && area.Contains(loop[0]));
            }).Select(b => b.Id).ToList();
        }

        /// <summary>Outlines each selected text box: dashed, with a handle at each side if it's the only thing selected; solid while typing.</summary>
        private void UpdateBoxMarks()
        {
            foreach (var mark in _boxMarks) _overlay.Children.Remove(mark);
            _boxMarks.Clear();
            var zoom = _editor.Zoom;
            foreach (var box in SelectedBoxes)
            {
                var bounds = TextBoxLayout.BoundsOf(box);
                var typing = _typingId == box.Id;
                var outline = new Rectangle
                {
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Stroke = SelectionBrush(),
                    StrokeThickness = 1.5 / zoom,
                    StrokeDashArray = typing ? null : new DoubleCollection { 4, 3 },
                };
                AddMark(outline, bounds.X, bounds.Y);
            }
            if (HandledBox() is not { } only) return;
            foreach (var at in HandlesOf(only))
            {
                var size = HandleSize / zoom;
                AddMark(new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
                    Stroke = SelectionBrush(),
                    StrokeThickness = 1.5 / zoom,
                }, at.X - size / 2, at.Y - size / 2);
            }
        }

        private void AddMark(FrameworkElement mark, double x, double y)
        {
            mark.IsHitTestVisible = false;
            Canvas.SetLeft(mark, x);
            Canvas.SetTop(mark, y);
            _boxMarks.Add(mark);
            _overlay.Children.Add(mark);
        }

        /// <summary>The box with handles: the only thing selected, and not being typed in.</summary>
        private TextBoxItem? HandledBox() =>
            _selection.Count == 0 && _selectedBoxes.Count == 1 && _typingId == null && _gesture != Gesture.Moving ? SelectedBoxes.FirstOrDefault() : null;

        private static Point[] HandlesOf(TextBoxItem box)
        {
            var bounds = TextBoxLayout.BoundsOf(box);
            var middle = bounds.Y + bounds.Height / 2;
            return new[] { new Point(bounds.Left, middle), new Point(bounds.Right, middle) };
        }

        /// <summary>Which handle is at a point: 0, the left; 1, the right; or null.</summary>
        private int? HandleAt(Point point)
        {
            if (HandledBox() is not { } box) return null;
            var handles = HandlesOf(box);
            var reach = HandleReach / _editor.Zoom;
            // (The right one first: on a tiny box they're close, and that's the one usually wanted.)
            for (var i = 1; i >= 0; i--)
            {
                double dx = point.X - handles[i].X, dy = point.Y - handles[i].Y;
                if (dx * dx + dy * dy <= reach * reach) return i;
            }
            return null;
        }

        /// <summary>A press on a text box: whether it's the second of a double-click.</summary>
        private bool IsSecondClick(TextBoxItem box, ulong timestamp)
        {
            var second = _clickedBox == box.Id && timestamp - _clickedAt < DoubleClickTime;
            _clickedBox = second ? Guid.Empty : box.Id;
            _clickedAt = timestamp;
            return second;
        }

        // A finger, which otherwise scrolls: a tap selects a text box, or adds one, and a double tap types in it. (With Draw
        // with touch on, it does as a mouse does.)
        private void OnTapped(object sender, TappedRoutedEventArgs e)
        {
            if (e.PointerDeviceType != PointerDeviceType.Touch || _editor.DrawWithTouch) return;
            var at = e.GetPosition(this);
            if (_editor.Tool == InkTool.TextBox)
            {
                AddBox(at, at);
                e.Handled = true;
            }
            else if (_editor.Tool == InkTool.Select)
            {
                if (BoxAt(at) is { } box)
                {
                    if (_typingId != box.Id)
                    {
                        _editor.Select(this, Array.Empty<InkStroke>(), new[] { box.Id });
                        _editor.FocusDocument();
                    }
                    e.Handled = true;
                }
                else _editor.ClearSelection();
            }
        }

        private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (e.PointerDeviceType != PointerDeviceType.Touch || _editor.DrawWithTouch || _editor.Tool != InkTool.Select) return;
            if (BoxAt(e.GetPosition(this)) is not { } box || _typingId == box.Id) return;
            StartTyping(box);
            e.Handled = true;
        }

        private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (_editor.Tool is not (InkTool.Select or InkTool.Lasso)) return;
            var at = e.GetPosition(this);
            if (BoxAt(at) is not { } box || _typingId == box.Id) return;
            if (!_selectedBoxes.Contains(box.Id)) _editor.Select(this, Array.Empty<InkStroke>(), new[] { box.Id });
            else _editor.FinishTyping();
            e.Handled = true;
            _editor.RequestBoxMenu(this, at);
        }

        #endregion

        #region Adding one

        private void StartPlacing(Point start)
        {
            _placeFrom = start;
            _placing = new Rectangle { Stroke = SelectionBrush(), StrokeThickness = 1.5 / _editor.Zoom, IsHitTestVisible = false };
            _overlay.Children.Add(_placing);
            UpdatePlacing(start);
        }

        private Point _placeFrom;

        private void UpdatePlacing(Point to)
        {
            if (_placing == null) return;
            _placing.Width = Math.Abs(to.X - _placeFrom.X);
            _placing.Height = Math.Abs(to.Y - _placeFrom.Y);
            Canvas.SetLeft(_placing, Math.Min(to.X, _placeFrom.X));
            Canvas.SetTop(_placing, Math.Min(to.Y, _placeFrom.Y));
        }

        private void FinishPlacing(Point end, bool commit)
        {
            if (_placing != null) _overlay.Children.Remove(_placing);
            _placing = null;
            if (commit) AddBox(_placeFrom, end);
        }

        /// <summary>
        /// Adds a text box and starts typing in it: clicked (<paramref name="from"/> and <paramref name="to"/> as good as the
        /// same), it's as wide as what's typed; dragged, it's as wide as the drag, and the text wraps in it.
        /// </summary>
        private void AddBox(Point from, Point to)
        {
            // (Within the page: a drag can end off it.)
            double left = Math.Clamp(Math.Min(from.X, to.X), 0, PageSize.Width), right = Math.Clamp(Math.Max(from.X, to.X), 0, PageSize.Width);
            var dragged = Math.Abs(to.X - from.X) * _editor.Zoom >= DragToSize;
            var box = new TextBoxItem
            {
                X = left,
                Y = Math.Min(from.Y, to.Y),
                Width = dragged ? Math.Max(TextBoxLayout.MinWidth, right - left) : null,
                Look = _editor.NewTextLook,
            };
            if (!dragged)
            {
                // The line of text goes where the click was, starting just by it.
                var layout = TextBoxLayout.Of(box);
                box = box with { X = from.X - layout.TextLeft, Y = from.Y - layout.Size.Height / 2 };
            }
            box = Fit(box, null);
            // One click adds one box: back to Select.
            _editor.Tool = InkTool.Select;
            EnsureRendered();
            StartTyping(box);
        }

        /// <summary>
        /// A text box made to fit the page: it wraps if it's too wide for the page, and it's moved if any of it is off it.
        /// </summary>
        /// <param name="was">The box before it was changed: one that's as wide as its text stays where it starts while it's
        /// typed in.</param>
        internal TextBoxItem Fit(TextBoxItem box, TextBoxItem? was)
        {
            var typing = was != null && _typingId == box.Id;
            if (typing ? _typingGrows : box.Width == null)
            {
                box = box with { Width = null };
                var room = typing ? PageSize.Width - box.X : PageSize.Width;
                if (TextBoxLayout.Of(box).Size.Width > room) box = box with { Width = Math.Max(TextBoxLayout.MinWidth, room) };
            }
            else if (box.Width > PageSize.Width) box = box with { Width = PageSize.Width };
            var size = TextBoxLayout.Of(box).Size;
            double x = Math.Max(0, Math.Min(box.X, PageSize.Width - size.Width)), y = Math.Max(0, Math.Min(box.Y, PageSize.Height - size.Height));
            return x == box.X && y == box.Y ? box : box with { X = x, Y = y };
        }

        #endregion

        #region Resizing one

        private void StartResize(TextBoxItem box, bool left)
        {
            _resizing = box;
            _resizingLeft = left;
            _editor.BeginChange("resize text box", Texts);
        }

        private void Resize(double dx)
        {
            if (_resizing is not { } box) return;
            var bounds = TextBoxLayout.BoundsOf(box);
            double left = bounds.Left, right = bounds.Right;
            if (_resizingLeft) left = Math.Clamp(left + dx, 0, right - TextBoxLayout.MinWidth);
            else right = Math.Clamp(right + dx, left + TextBoxLayout.MinWidth, Math.Max(PageSize.Width, left + TextBoxLayout.MinWidth));
            Texts.Replace(Fit(box with { X = left, Width = right - left }, null));
        }

        private void FinishResize(bool commit)
        {
            if (_resizing is not { } box) return;
            _resizing = null;
            if (!commit) Texts.Replace(box);
            _editor.EndChange();
            UpdateBoxMarks();
        }

        #endregion

        #region Typing in one

        private TextBox? _typingBox;
        private Guid? _typingId;
        // It's as wide as its text (until that reaches the page's edge, where it wraps).
        private bool _typingGrows;
        private bool _placingTypingBox;
        // A TextBox puts its lines at whole DIPs: laid out this much larger, and shown this much smaller, it's twice as near to
        // where the text is when it isn't being typed in.
        private const double TypingScale = 2;

        /// <summary>Types in a text box: a new one is put on the page first. It's all one change to undo, once it's finished.</summary>
        internal void StartTyping(TextBoxItem box)
        {
            _editor.FinishTyping();
            _editor.BeginChange(Texts.Find(box.Id) == null ? "add text box" : "edit text", Texts);
            _typingId = box.Id;
            _typingGrows = box.Width == null;
            _editor.TypingStarted(this);
            EnsureRendered();
            if (Texts.Find(box.Id) == null) Texts.Set(Texts.Boxes.Append(box).ToList());
            else RenderTexts();

            _typingBox = new TextBox
            {
                Style = (Style)EditorResources["PageTextEditorStyle"],
                AcceptsReturn = true,
                MaxLength = TextBoxItem.MaxTextLength,
                // (Words on music are often Italian, or cut short: "dolce", "rit.".)
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                IsTextScaleFactorEnabled = false,
                // (Just where the text is, not at the nearest whole DIP.)
                UseLayoutRounding = false,
                RenderTransform = new ScaleTransform { ScaleX = 1 / TypingScale, ScaleY = 1 / TypingScale },
                Text = box.Text.Replace('\n', '\r'),
                // (Its own menus take the page's light colors, half of them, in the dark theme: the app shows one instead.)
                ContextFlyout = null,
                SelectionFlyout = null,
            };
            // (What's selected still shows while its menu, or the ribbon, has focus.)
            _typingBox.SelectionHighlightColorWhenNotFocused = _typingBox.SelectionHighlightColor;
            _typingBox.ContextRequested += TypingBox_ContextRequested;
            AutomationProperties.SetName(_typingBox, "Text box");
            _typingBox.TextChanged += TypingBox_TextChanged;
            _typingBox.SelectionChanged += (_, _) => _editor.RaiseTypingSelectionChanged();
            _typingBox.PreviewKeyDown += TypingBox_PreviewKeyDown;
            _typingBox.KeyDown += TypingBox_KeyDown;
            // (The document stays where it is as it takes focus.)
            _typingBox.BringIntoViewRequested += (_, e) => e.Handled = true;
            _typing.Children.Add(_typingBox);
            _editor.Select(this, Array.Empty<InkStroke>(), new[] { box.Id });
            PlaceTypingBox();
            _typingBox.Select(_typingBox.Text.Length, 0);
            FocusTyping();
        }

        private static ResourceDictionary? s_editorResources;
        private static ResourceDictionary EditorResources => s_editorResources ??= new() { Source = new Uri("ms-appx:///TextEditorResources.xaml") };

        /// <summary>The TextBox being typed in, if one is.</summary>
        internal TextBox? TypingBox => _typingBox;

        internal bool IsTypingIn(Guid id) => _typingId == id;

        internal void FocusTyping()
        {
            if (_typingBox is not { } box) return;
            // (It can't take focus until it's been laid out.)
            if (!box.Focus(FocusState.Programmatic)) box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        }

        /// <summary>Puts the TextBox just over the text it's for, looking the same.</summary>
        private void PlaceTypingBox()
        {
            if (_typingBox is not { } editor || _typingId is not Guid id || Texts.Find(id) is not { } box) return;
            var layout = TextBoxLayout.Of(box);
            var look = box.Look;
            _placingTypingBox = true;
            editor.FontFamily = TextBoxLayout.FamilyOf(look);
            editor.FontSize = look.SizeInDips * TypingScale;
            editor.FontWeight = look.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            editor.FontStyle = look.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            editor.TextAlignment = TextBoxLayout.AlignmentOf(look.Align);
            editor.TextWrapping = box.Width == null ? TextWrapping.NoWrap : TextWrapping.Wrap;
            editor.Foreground = new SolidColorBrush(PenPreset.ParseColor(look.Color));
            editor.Opacity = look.Opacity;
            // Room for the caret after the text (where the text doesn't wrap, so it can't change how it does).
            var room = box.Width == null ? 3.0 : 0;
            editor.Width = (layout.TextWidth + room) * TypingScale;
            editor.Height = layout.TextHeight * TypingScale;
            var share = look.Align switch { TextBoxAlign.Center => 0.5, TextBoxAlign.Right => 1, _ => 0 };
            Canvas.SetLeft(editor, box.X + layout.TextLeft - room * share);
            Canvas.SetTop(editor, box.Y + layout.TextTop);
            _placingTypingBox = false;
        }

        private void TypingBox_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
        {
            e.Handled = true;
            // (From the keyboard, it's under the text box.)
            if (!e.TryGetPosition(this, out var at) && _typingId is Guid id && Texts.Find(id) is { } box)
            {
                var bounds = TextBoxLayout.BoundsOf(box);
                at = new Point(bounds.X, bounds.Bottom);
            }
            _editor.RequestTypingMenu(this, at);
        }

        private void TypingBox_TextChanged(object sender, TextChangedEventArgs e) => TakeTypedText();

        /// <summary>What's in the TextBox goes in the text box.</summary>
        private void TakeTypedText()
        {
            if (_placingTypingBox || _typingBox == null || _typingId is not Guid id || Texts.Find(id) is not { } box) return;
            var text = _typingBox.Text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text != box.Text) Texts.Replace(Fit(box with { Text = text }, box));
        }

        /// <summary>
        /// The keys that move the caret, when it can't go further: a TextBox leaves those alone, so they'd scroll the document
        /// (End, at the end of the text: to its last page).
        /// </summary>
        private void TypingBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End
                or VirtualKey.PageUp or VirtualKey.PageDown) e.Handled = true;
        }

        private void TypingBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                FinishTyping();
                _editor.FocusDocument();
            }
        }

        /// <summary>Ends typing: the box stays selected, or goes if there's nothing in it.</summary>
        internal void FinishTyping()
        {
            if (_typingId is not Guid id) return;
            // (TextChanged comes a moment after each change: the last may still be on its way.)
            TakeTypedText();
            var box = Texts.Find(id);
            EndTyping();
            if (box != null)
            {
                var text = box.Text.TrimEnd();
                if (text.Length == 0) Texts.Set(Texts.Boxes.Where(b => b.Id != id).ToList());
                else if (text != box.Text) Texts.Replace(Fit(box with { Text = text }, null));
            }
            _editor.EndChange();
        }

        private void EndTyping()
        {
            if (_typingBox != null) _typing.Children.Remove(_typingBox);
            _typingBox = null;
            _typingId = null;
            _editor.TypingEnded(this);
            // (Its own text shows again.)
            foreach (var view in _views.Values)
            {
                if (view.Item is { } item) view.Show(item, typing: false);
            }
            UpdateSelectionBox();
        }

        #endregion
    }
}
