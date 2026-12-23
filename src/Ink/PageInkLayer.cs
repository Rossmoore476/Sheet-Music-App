using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;

namespace Sheet_Music_App.Ink
{
    /// <summary>
    /// A page's ink and text boxes, over the picture of the page in the document: drawn there, and drawn on, erased,
    /// lassoed and moved there with the Draw tab's tools (and, for text boxes, PageInkLayer.Text.cs). It's the page's size
    /// in page DIPs, so the document's zoom scales it with the page.
    /// </summary>
    /// <remarks>
    /// Pen and mouse draw with the tool chosen. A finger scrolls and zooms the document as usual, unless Draw with touch
    /// is on. The pen's eraser end (or eraser button) always erases. Its strokes are only made into shapes once the page
    /// is near the view (<see cref="EnsureRendered"/>), so a long project opens quickly.
    /// </remarks>
    internal sealed partial class PageInkLayer : Grid
    {
        // On screen (so divided by the zoom): how near a click must be to a stroke to select it, and the eraser's size.
        private const double SelectRadius = 8;
        // (Erasing whole strokes; erasing with a brush, it's the size chosen: InkEditor.BrushSize.)
        private const double EraserRadius = 7;

        private enum Gesture { None, Drawing, Erasing, Lassoing, Moving, Placing, Resizing }

        private readonly InkEditor _editor;
        private readonly Canvas _highlights = new() { IsHitTestVisible = false };
        private readonly Canvas _strokes = new() { IsHitTestVisible = false };
        private readonly Canvas _overlay = new() { IsHitTestVisible = false };
        private readonly Dictionary<InkStroke, Path> _paths = new();
        private bool _rendered;

        // The gesture under way, and the pointer making it.
        private Gesture _gesture;
        private uint _pointerId;
        private readonly List<InkPoint> _points = new();
        private Polyline? _wet;
        // The lasso's loop as it's drawn, and which way it selects: crossing (green, what it touches) or window (blue,
        // what's wholly inside). Null until the way it sets off says which; then fixed for the rest of the loop.
        private Polygon? _lasso;
        private bool? _lassoCrossing;
        // The lasso is a pen's barrel button held down (whatever the tool): a tap rather than a loop adds a stroke to the
        // selection, or takes it out, as a Ctrl+click does.
        private bool _lassoByBarrel;
        private readonly List<InkStroke> _erased = new();
        // What the brush has left of the strokes it has cut in this gesture: the pieces now on the page, each with its
        // points (so a piece cut again is cut from the same points, not from ones worked out from it).
        private readonly Dictionary<InkStroke, List<InkPoint>> _pieces = new();
        // The eraser's brush, shown where it is.
        private Ellipse? _brush;
        private Point _last;
        private Point _moveStart;
        private Canvas? _movePreview;

        private List<InkStroke> _selection = new();
        private Rectangle? _selectionBox;
        // A soft shadow under the selected strokes, so they're seen to be lifted off the page.
        private Canvas? _selectionShadow;

        public PageInkLayer(InkEditor editor, PageInk ink, PageText texts, Size pageSize)
        {
            _editor = editor;
            Ink = ink;
            Texts = texts;
            PageSize = pageSize;
            Width = pageSize.Width;
            Height = pageSize.Height;
            // Takes clicks and pen and mouse drags anywhere on the page (a finger's scroll goes on to the document).
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, pageSize.Width, pageSize.Height) };
            Children.Add(_highlights);
            Children.Add(_strokes);
            Children.Add(_texts);
            Children.Add(_overlay);
            Children.Add(_typing);

            Ink.Changed += Ink_Changed;
            InitializeText();
            _editor.ToolChanged += (_, _) =>
            {
                UpdateCursor(null);
                ShowBrush(null);
            };
            _editor.ZoomChanged += (_, _) => UpdateSelectionBox();
            _editor.ShownChanged += (_, _) => ShowOrHide();
            ShowOrHide();

            Loaded += (_, _) => _editor.Register(this);
            Unloaded += (_, _) => _editor.Unregister(this);
            PointerEntered += OnPointerEntered;
            PointerExited += (_, _) =>
            {
                if (_gesture == Gesture.None) ShowBrush(null);
            };
            PointerPressed += OnPointerPressed;
            PointerMoved += OnPointerMoved;
            PointerReleased += (_, e) => EndGesture(e, commit: true);
            PointerCaptureLost += (_, e) => EndGesture(e, commit: true);
            // (A finger's drag taken over by the document's scrolling.)
            PointerCanceled += (_, e) => EndGesture(e, commit: false);
            UpdateCursor(null);
        }

        public PageInk Ink { get; }
        public Size PageSize { get; }

        /// <summary>The strokes selected on this page (to move with a drag, or delete).</summary>
        public IReadOnlyList<InkStroke> Selection => _selection;

        #region Drawing the ink

        /// <summary>Draws the page's strokes, if it hasn't yet (it's coming into view).</summary>
        public void EnsureRendered()
        {
            if (_rendered) return;
            _rendered = true;
            RenderAll();
            RenderTexts();
        }

        /// <summary>Shows the ink and the text boxes, or not (View > Show).</summary>
        private void ShowOrHide()
        {
            _highlights.Visibility = _strokes.Visibility = _editor.ShowInk ? Visibility.Visible : Visibility.Collapsed;
            _texts.Visibility = _editor.ShowText ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RenderAll(ICollection<InkStroke>? leaveOut = null)
        {
            _strokes.Children.Clear();
            _paths.Clear();
            var strokes = Ink.Strokes.Where(s => leaveOut == null || !leaveOut.Contains(s)).ToList();
            foreach (var stroke in strokes)
            {
                if (InkGeometry.IsHighlighter(stroke)) continue;
                var path = InkRendering.StrokePath(stroke);
                _paths[stroke] = path;
                _strokes.Children.Add(path);
            }
            RenderHighlights(strokes);
        }

        private void RenderHighlights(IEnumerable<InkStroke> strokes)
        {
            _highlights.Children.Clear();
            foreach (var path in InkRendering.HighlighterPaths(strokes)) _highlights.Children.Add(path);
        }

        private void Ink_Changed(object? sender, PageInkChangedEventArgs e)
        {
            // (Changed while it's hidden, by a paste or an undo, say: so it's seen.)
            _editor.ShowInk = true;
            // Strokes selected here that have gone (undone, or erased) aren't selected any more, nor is what was with them.
            if (_selection.Count > 0 && e.Removed.Any(_selection.Contains))
            {
                SetSelection(Array.Empty<InkStroke>());
                _editor.SelectionDropped(this);
            }
            if (!_rendered) return;

            var highlightsChanged = false;
            foreach (var stroke in e.Removed)
            {
                if (InkGeometry.IsHighlighter(stroke)) highlightsChanged = true;
                else if (_paths.Remove(stroke, out var path)) _strokes.Children.Remove(path);
            }
            foreach (var stroke in e.Added)
            {
                if (InkGeometry.IsHighlighter(stroke))
                {
                    highlightsChanged = true;
                    continue;
                }
                var path = InkRendering.StrokePath(stroke);
                _paths[stroke] = path;
                _strokes.Children.Add(path);
            }
            if (highlightsChanged) RenderHighlights(Ink.Strokes);
        }

        #endregion

        #region Pointer input

        private void OnPointerEntered(object sender, PointerRoutedEventArgs e) => UpdateManipulationMode(e);

        /// <summary>
        /// Whether the document may take this pointer to scroll: not a pen (or a finger with Draw with touch on) while a
        /// drawing tool is chosen, so a drag draws instead. Set as the pointer arrives, before the document decides.
        /// </summary>
        private void UpdateManipulationMode(PointerRoutedEventArgs e)
        {
            var device = e.Pointer.PointerDeviceType;
            var draws = _editor.Tool != InkTool.Select && (device == PointerDeviceType.Pen || (device == PointerDeviceType.Touch && _editor.DrawWithTouch));
            // A pen's barrel button lassos, and its back erases, whatever the tool: never a scroll.
            if (device == PointerDeviceType.Pen && PenOverride(e.GetCurrentPoint(this).Properties) != null) draws = true;
            ManipulationMode = draws ? ManipulationModes.All : ManipulationModes.System;
        }

        /// <summary>
        /// What a pen does by itself, whatever the tool (and without changing it): its back (the eraser end) erases; with
        /// its barrel (side) button held, it lassos, or a tap adds to the selection. Null for the tool's own.
        /// </summary>
        private static InkTool? PenOverride(PointerPointProperties properties) =>
            properties.IsEraser || properties.IsInverted ? InkTool.Eraser
            : properties.IsBarrelButtonPressed ? InkTool.Lasso
            : null;

        /// <summary>Adds the text box or stroke under a point to the selection, or takes it out if it's in it (Ctrl+click).</summary>
        private void ToggleSelected(Point position)
        {
            _editor.FinishTyping();
            if (BoxAt(position) is { } box)
            {
                var boxes = _selectedBoxes.ToList();
                if (!boxes.Remove(box.Id)) boxes.Add(box.Id);
                _editor.Select(this, _selection.ToList(), boxes);
                return;
            }
            var hit = StrokeAt(position);
            if (hit == null) return;
            var strokes = _selection.ToList();
            if (!strokes.Remove(hit)) strokes.Add(hit);
            _editor.Select(this, strokes, _selectedBoxes.ToList());
        }

        /// <summary>The topmost stroke at a point (none while the ink is hidden).</summary>
        private InkStroke? StrokeAt(Point point) =>
            _editor.ShowInk ? Ink.HitPoint(point, SelectRadius / _editor.Zoom).LastOrDefault() : null;

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_gesture != Gesture.None) return;
            UpdateManipulationMode(e);
            var device = e.Pointer.PointerDeviceType;
            if (device == PointerDeviceType.Touch && !_editor.DrawWithTouch) return;

            var point = e.GetCurrentPoint(this);
            var properties = point.Properties;
            if (device == PointerDeviceType.Mouse && !properties.IsLeftButtonPressed) return;

            var position = point.Position;
            var penOverride = device == PointerDeviceType.Pen ? PenOverride(properties) : null;
            var tool = penOverride ?? _editor.Tool;
            var barrel = penOverride == InkTool.Lasso;
            // Ctrl+click with Select: the stroke clicked is added to the selection (or taken out), and nothing moves.
            var adding = tool == InkTool.Select && penOverride == null && e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control);

            Gesture gesture;
            if (adding)
            {
                ToggleSelected(position);
                e.Handled = true;
                return;
            }
            var selecting = penOverride == null && tool is InkTool.Select or InkTool.Lasso;
            var box = selecting ? BoxAt(position) : null;
            if (box != null && _typingId == box.Id)
            {
                // The edge of the text box being typed in: it stays that.
                FocusTyping();
                e.Handled = true;
                return;
            }
            if (selecting && HandleAt(position) is int handle)
            {
                gesture = Gesture.Resizing;
                _moveStart = position;
                StartResize(HandledBox()!, left: handle == 0);
            }
            else if (box != null && tool == InkTool.Select && IsSecondClick(box, point.Timestamp))
            {
                StartTyping(box);
                e.Handled = true;
                return;
            }
            else if (selecting && IsOnSelection(position) && (box == null || _selectedBoxes.Contains(box.Id)))
            {
                gesture = Gesture.Moving;
            }
            else
            {
                switch (tool)
                {
                    case InkTool.Pen when _editor.ActivePen != null:
                        _editor.ClearSelection();
                        gesture = Gesture.Drawing;
                        break;
                    case InkTool.Eraser:
                        _editor.ClearSelection();
                        gesture = Gesture.Erasing;
                        break;
                    case InkTool.Lasso:
                        // (The barrel button's selection stays until it's known whether this is a tap, adding to it.)
                        if (!barrel) _editor.ClearSelection();
                        gesture = Gesture.Lassoing;
                        break;
                    case InkTool.TextBox:
                        gesture = Gesture.Placing;
                        break;
                    case InkTool.Select when box != null:
                        // A text box, which is over any ink there.
                        _editor.Select(this, Array.Empty<InkStroke>(), new[] { box.Id });
                        gesture = Gesture.Moving;
                        break;
                    case InkTool.Select:
                        // The topmost stroke under the click, selected and ready to drag.
                        var hit = StrokeAt(position);
                        if (hit == null)
                        {
                            _editor.ClearSelection();
                            return;
                        }
                        _editor.Select(this, new[] { hit });
                        gesture = Gesture.Moving;
                        break;
                    default:
                        return;
                }
            }

            if (!CapturePointer(e.Pointer))
            {
                FinishResize(commit: false);
                return;
            }
            e.Handled = true;
            if (selecting) _editor.FocusDocument();
            // (Hidden since the tool was picked, or it's a pen's eraser end.)
            else _editor.ShowWhatItWorksOn(tool);
            _gesture = gesture;
            _pointerId = e.Pointer.PointerId;
            _last = position;
            switch (gesture)
            {
                case Gesture.Drawing:
                    _points.Clear();
                    AddInkPoint(point);
                    StartWetStroke(position);
                    break;
                case Gesture.Erasing:
                    _erased.Clear();
                    _pieces.Clear();
                    if (_editor.EraseWithBrush) RubOut(new[] { position });
                    else EraseAlong(position, position);
                    break;
                case Gesture.Lassoing:
                    StartLasso(position, barrel);
                    break;
                case Gesture.Moving:
                    StartMove(position);
                    break;
                case Gesture.Placing:
                    StartPlacing(position);
                    break;
            }
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_gesture == Gesture.None || e.Pointer.PointerId != _pointerId)
            {
                if (_gesture == Gesture.None)
                {
                    var hover = e.GetCurrentPoint(this);
                    UpdateCursor(hover.Position);
                    // The brush, where it would erase (a pen's eraser end too, whatever the tool; a finger doesn't hover).
                    var device = e.Pointer.PointerDeviceType;
                    var tool = (device == PointerDeviceType.Pen ? PenOverride(hover.Properties) : null) ?? _editor.Tool;
                    ShowBrush(tool == InkTool.Eraser && _editor.EraseWithBrush && device != PointerDeviceType.Touch ? hover.Position : null);
                }
                return;
            }
            e.Handled = true;
            // Every point the pointer passed through since the last event (a pen reports many more than are delivered).
            var points = e.GetIntermediatePoints(this).OrderBy(p => p.Timestamp).ToList();
            if (points.Count == 0) points.Add(e.GetCurrentPoint(this));
            if (_gesture == Gesture.Erasing && _editor.EraseWithBrush)
            {
                // (All the way it's come since the last event at once: cutting is the slow part.)
                RubOut(points.Select(p => p.Position).Prepend(_last).ToList());
                _last = points[^1].Position;
                return;
            }
            foreach (var point in points)
            {
                var position = point.Position;
                switch (_gesture)
                {
                    case Gesture.Drawing:
                        AddInkPoint(point);
                        _wet?.Points.Add(position);
                        break;
                    case Gesture.Erasing:
                        EraseAlong(_last, position);
                        break;
                    case Gesture.Lassoing:
                        _lasso?.Points.Add(position);
                        UpdateLassoLook();
                        break;
                    case Gesture.Moving:
                        if (_movePreview != null)
                        {
                            _movePreview.RenderTransform = new TranslateTransform { X = position.X - _moveStart.X, Y = position.Y - _moveStart.Y };
                        }
                        break;
                    case Gesture.Placing:
                        UpdatePlacing(position);
                        break;
                }
                _last = position;
            }
            // (Once for all of them: it lays the text out again.)
            if (_gesture == Gesture.Resizing) Resize(_last.X - _moveStart.X);
        }

        private void EndGesture(PointerRoutedEventArgs e, bool commit)
        {
            if (_gesture == Gesture.None || e.Pointer.PointerId != _pointerId) return;
            var gesture = _gesture;
            _gesture = Gesture.None;
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;

            switch (gesture)
            {
                case Gesture.Drawing:
                    FinishStroke(commit);
                    break;
                case Gesture.Erasing:
                    // What was erased stays erased (even if the gesture was cut short), as one change to undo.
                    if (_erased.Count > 0) _editor.History.Record(new InkChange("erase", Ink, _pieces.Keys.ToList(), _erased.ToList()));
                    _erased.Clear();
                    _pieces.Clear();
                    if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) ShowBrush(null);
                    break;
                case Gesture.Lassoing:
                    FinishLasso(commit);
                    break;
                case Gesture.Moving:
                    FinishMove(commit ? _last : _moveStart);
                    break;
                case Gesture.Placing:
                    FinishPlacing(_last, commit);
                    break;
                case Gesture.Resizing:
                    FinishResize(commit);
                    break;
            }
            UpdateCursor(_last);
        }

        #endregion

        #region Drawing a stroke

        private void AddInkPoint(Microsoft.UI.Input.PointerPoint point)
        {
            var pressure = point.Properties.Pressure;
            // A mouse (and a pen that doesn't report pressure) presses at 0.5: the pen's own width.
            if (point.PointerDeviceType != PointerDeviceType.Pen || pressure <= 0) pressure = 0.5f;
            _points.Add(new InkPoint(point.Position, pressure));
        }

        private void StartWetStroke(Point start)
        {
            var pen = _editor.ActivePen!;
            var attributes = pen.ToDrawingAttributes();
            var highlighter = pen.Kind == PenKind.Highlighter;
            _wet = new Polyline
            {
                Stroke = new SolidColorBrush(pen.ColorValue),
                StrokeThickness = highlighter ? attributes.Size.Height : attributes.Size.Width,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = highlighter ? PenLineCap.Flat : PenLineCap.Round,
                StrokeEndLineCap = highlighter ? PenLineCap.Flat : PenLineCap.Round,
                Opacity = attributes.Color.A / 255.0,
                IsHitTestVisible = false,
            };
            _wet.Points.Add(start);
            // (A click, without a move, still shows its dot.)
            _wet.Points.Add(new Point(start.X + 0.01, start.Y));
            // Under the pens while it's drawn, if it's a highlighter: where it'll be.
            if (highlighter) _highlights.Children.Add(_wet);
            else _overlay.Children.Add(_wet);
        }

        private void FinishStroke(bool commit)
        {
            if (_wet != null)
            {
                _highlights.Children.Remove(_wet);
                _overlay.Children.Remove(_wet);
                _wet = null;
            }
            if (!commit || _points.Count == 0 || _editor.ActivePen is not { } pen) return;

            // Only what's on the page is kept: a stroke that goes off it is cut at the edge (in pieces, if it comes back on).
            var runs = OnPage(_points, new Rect(0, 0, PageSize.Width, PageSize.Height));
            _points.Clear();
            if (runs.Count == 0) return;
            var added = Ink.Add(StrokesOf(runs, pen.ToDrawingAttributes()));
            _editor.History.Record(new InkChange(pen.Kind == PenKind.Highlighter ? "highlight" : "draw", Ink, added, Array.Empty<InkStroke>()));
        }

        /// <summary>A stroke for each run of points, all drawn alike.</summary>
        private static List<InkStroke> StrokesOf(IEnumerable<List<InkPoint>> runs, InkDrawingAttributes attributes)
        {
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(attributes);
            var strokes = new List<InkStroke>();
            foreach (var run in runs)
            {
                // A click: a dot, as wide as the pen.
                if (run.Count == 1) run.Add(new InkPoint(new Point(run[0].Position.X + 0.01, run[0].Position.Y), run[0].Pressure));
                strokes.Add(builder.CreateStrokeFromInkPoints(run, Matrix3x2.Identity));
            }
            return strokes;
        }

        /// <summary>
        /// The parts of a stroke's points on the page (<paramref name="page"/>, its area), each a stroke of its own: cut
        /// where the stroke crosses the page's edge, with a point on the edge there. (None if it's all off the page.)
        /// </summary>
        internal static List<List<InkPoint>> OnPage(IReadOnlyList<InkPoint> points, Rect page)
        {
            bool On(Point p) => p.X >= page.Left && p.Y >= page.Top && p.X <= page.Right && p.Y <= page.Bottom;
            var runs = new List<List<InkPoint>>();
            if (points.All(p => On(p.Position)))
            {
                if (points.Count > 0) runs.Add(points.ToList());
                return runs;
            }
            List<InkPoint>? run = null;
            for (var i = 0; i < points.Count; i++)
            {
                var point = points[i];
                var on = On(point.Position);
                if (i > 0)
                {
                    var previous = points[i - 1];
                    var wasOn = On(previous.Position);
                    if (wasOn != on || !on)
                    {
                        if (ClipToPage(previous.Position, point.Position, page, out var enter, out var leave))
                        {
                            if (wasOn && !on)
                            {
                                run?.Add(InkGeometry.Between(previous, point, leave));
                            }
                            else if (!wasOn && on)
                            {
                                run = new List<InkPoint> { InkGeometry.Between(previous, point, enter) };
                                runs.Add(run);
                            }
                            else if (leave > enter)
                            {
                                // Across a corner of the page, from off it to off it.
                                runs.Add(new List<InkPoint> { InkGeometry.Between(previous, point, enter), InkGeometry.Between(previous, point, leave) });
                            }
                        }
                        if (!on) run = null;
                    }
                }
                if (!on) continue;
                if (run == null)
                {
                    run = new List<InkPoint>();
                    runs.Add(run);
                }
                run.Add(point);
            }
            return runs;
        }

        /// <summary>
        /// Where the line from a to b is on the page (Liang–Barsky): from a fraction <paramref name="enter"/> of the way
        /// along it to <paramref name="leave"/>. False if it misses the page.
        /// </summary>
        private static bool ClipToPage(Point a, Point b, Rect page, out double enter, out double leave)
        {
            enter = 0;
            leave = 1;
            double dx = b.X - a.X, dy = b.Y - a.Y;
            var p = new[] { -dx, dx, -dy, dy };
            var q = new[] { a.X - page.Left, page.Right - a.X, a.Y - page.Top, page.Bottom - a.Y };
            for (var i = 0; i < 4; i++)
            {
                if (p[i] == 0)
                {
                    if (q[i] < 0) return false;
                    continue;
                }
                var t = q[i] / p[i];
                if (p[i] < 0) enter = Math.Max(enter, t);
                else leave = Math.Min(leave, t);
                if (enter > leave) return false;
            }
            return true;
        }

        #endregion

        #region Erasing

        private void EraseAlong(Point from, Point to)
        {
            var radius = EraserRadius / _editor.Zoom;
            var hits = new HashSet<InkStroke>(Ink.HitPoint(to, radius));
            if (from != to) hits.UnionWith(Ink.HitLine(from, to));
            if (hits.Count == 0) return;
            _erased.AddRange(hits);
            Ink.Remove(hits);
        }

        /// <summary>
        /// Erases with the brush, along the way it has come: only the ink it touches, so strokes are cut in pieces. (Strokes
        /// can't be cut along their length: where the brush touches one, it goes right across.)
        /// </summary>
        private void RubOut(IReadOnlyList<Point> path)
        {
            ShowBrush(path[path.Count - 1]);
            var radius = _editor.BrushSize / 2 / _editor.Zoom;
            double left = path.Min(p => p.X) - radius, top = path.Min(p => p.Y) - radius;
            double right = path.Max(p => p.X) + radius, bottom = path.Max(p => p.Y) + radius;

            var cut = new List<InkStroke>();
            var pieces = new List<InkStroke>();
            var piecePoints = new List<List<InkPoint>>();
            foreach (var stroke in Ink.Strokes)
            {
                var bounds = InkGeometry.Bounds(stroke);
                if (bounds.Right < left || bounds.Left > right || bounds.Bottom < top || bounds.Top > bottom) continue;
                var attributes = stroke.DrawingAttributes;
                var points = _pieces.TryGetValue(stroke, out var known) ? known : InkGeometry.CenterLine(stroke);
                if (InkGeometry.Cut(points, attributes, path, radius) is not { } runs) continue;
                cut.Add(stroke);
                // (The points are already along the smoothed curve: smoothed again, the pieces would creep off it.)
                attributes.FitToCurve = false;
                pieces.AddRange(StrokesOf(runs, attributes));
                piecePoints.AddRange(runs);
            }
            if (cut.Count == 0) return;

            foreach (var stroke in cut)
            {
                // (What's undone is the strokes as they were before the gesture, not the pieces it made on the way.)
                if (!_pieces.Remove(stroke)) _erased.Add(stroke);
            }
            Ink.Remove(cut);
            var added = Ink.Add(pieces);
            for (var i = 0; i < added.Count; i++) _pieces[added[i]] = piecePoints[i];
        }

        /// <summary>Shows the eraser's brush round a point, its real size, or hides it (null).</summary>
        private void ShowBrush(Point? at)
        {
            if (at is not Point center)
            {
                if (_brush != null) _overlay.Children.Remove(_brush);
                _brush = null;
                return;
            }
            if (_brush == null)
            {
                // (On the page, which is white in both themes.)
                _brush = new Ellipse
                {
                    Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 96, 96, 96)),
                    Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(96, 255, 255, 255)),
                    IsHitTestVisible = false,
                };
                _overlay.Children.Add(_brush);
            }
            var size = _editor.BrushSize / _editor.Zoom;
            _brush.StrokeThickness = 1.25 / _editor.Zoom;
            _brush.Width = _brush.Height = size;
            Canvas.SetLeft(_brush, center.X - size / 2);
            Canvas.SetTop(_brush, center.Y - size / 2);
        }

        #endregion

        #region Lasso, selection and moving

        // AutoCAD's colors for its two kinds of selection: blue for a window, green for crossing.
        private static readonly Windows.UI.Color WindowBlue = Windows.UI.Color.FromArgb(255, 0, 120, 215);
        private static readonly Windows.UI.Color CrossingGreen = Windows.UI.Color.FromArgb(255, 16, 137, 62);

        private void StartLasso(Point start, bool byBarrel)
        {
            _lassoCrossing = null;
            _lassoByBarrel = byBarrel;
            _lasso = new Polygon { StrokeThickness = 1.5 / _editor.Zoom, IsHitTestVisible = false };
            _lasso.Points.Add(start);
            _overlay.Children.Add(_lasso);
            UpdateLassoLook();
        }

        /// <summary>
        /// Which way the lasso selects, from the way it sets off, as AutoCAD's selection does: to the right, a window,
        /// selecting only ink wholly inside, in blue; to the left, crossing, selecting any ink it touches, in green.
        /// Decided once it has gone far enough to tell, and kept for the rest of the loop.
        /// </summary>
        private void DecideLassoDirection()
        {
            if (_lassoCrossing != null || _lasso is not { Points.Count: > 1 } lasso) return;
            var start = lasso.Points[0];
            var latest = lasso.Points[lasso.Points.Count - 1];
            var dx = (latest.X - start.X) * _editor.Zoom;
            var dy = (latest.Y - start.Y) * _editor.Zoom;
            if (dx * dx + dy * dy < 8 * 8) return;
            // (Straight up or down: a window, as AutoCAD takes a click and drag that hasn't gone left.)
            _lassoCrossing = dx < -Math.Abs(dy) / 4;
        }

        private void UpdateLassoLook()
        {
            if (_lasso == null) return;
            DecideLassoDirection();
            var crossing = _lassoCrossing == true;
            var color = _lassoCrossing == null ? Windows.UI.Color.FromArgb(255, 128, 128, 128) : crossing ? CrossingGreen : WindowBlue;
            _lasso.Stroke = new SolidColorBrush(color);
            _lasso.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(48, color.R, color.G, color.B));
            // Crossing dashed, as AutoCAD draws it; a window solid.
            _lasso.StrokeDashArray = crossing ? new DoubleCollection { 4, 3 } : null;
        }

        private void FinishLasso(bool commit)
        {
            var loop = _lasso?.Points.ToList() ?? new List<Point>();
            // (Never decided: it didn't go far enough to be a loop.)
            var decided = _lassoCrossing != null;
            var crossing = _lassoCrossing == true;
            if (_lasso != null) _overlay.Children.Remove(_lasso);
            _lasso = null;
            _lassoCrossing = null;
            if (!commit) return;
            if (_lassoByBarrel && !decided)
            {
                // A tap with the barrel button: as a Ctrl+click.
                if (loop.Count > 0) ToggleSelected(loop[0]);
                return;
            }
            if (_lassoByBarrel) _editor.ClearSelection();
            var hits = _editor.ShowInk ? Ink.HitLoop(loop, crossing) : Array.Empty<InkStroke>();
            var boxes = BoxesInLoop(loop, crossing);
            if (hits.Count > 0 || boxes.Count > 0) _editor.Select(this, hits, boxes);
        }

        /// <summary>Shows these strokes and text boxes selected (the editor keeps the selection to one page at a time).</summary>
        internal void SetSelection(IReadOnlyList<InkStroke> strokes, IReadOnlyList<Guid>? boxes = null)
        {
            _selection = strokes.ToList();
            _selectedBoxes = boxes?.ToList() ?? new List<Guid>();
            UpdateSelectionBox();
            UpdateCursor(null);
        }

        private Rect SelectionBounds()
        {
            if (_selection.Count == 0) return Rect.Empty;
            var bounds = InkGeometry.Bounds(_selection[0]);
            foreach (var stroke in _selection.Skip(1)) bounds.Union(InkGeometry.Bounds(stroke));
            // A little room around it, to grab it by.
            var margin = 4 / _editor.Zoom;
            var room = new Rect(bounds.X - margin, bounds.Y - margin, bounds.Width + 2 * margin, bounds.Height + 2 * margin);
            // Within the page, so its outline shows all round ink cut at the page's edge.
            var inset = 1 / _editor.Zoom;
            var onPage = room;
            onPage.Intersect(new Rect(inset, inset, Math.Max(0, PageSize.Width - 2 * inset), Math.Max(0, PageSize.Height - 2 * inset)));
            return onPage.IsEmpty ? room : onPage;
        }

        private void UpdateSelectionBox()
        {
            UpdateSelectionShadow();
            UpdateBoxMarks();
            if (_selection.Count == 0)
            {
                if (_selectionBox != null) _overlay.Children.Remove(_selectionBox);
                _selectionBox = null;
                return;
            }
            if (_selectionBox == null)
            {
                _selectionBox = new Rectangle
                {
                    Stroke = SelectionBrush(),
                    StrokeDashArray = new DoubleCollection { 4, 3 },
                    IsHitTestVisible = false,
                };
                _overlay.Children.Add(_selectionBox);
            }
            var bounds = SelectionBounds();
            _selectionBox.StrokeThickness = 1.5 / _editor.Zoom;
            _selectionBox.Width = bounds.Width;
            _selectionBox.Height = bounds.Height;
            _selectionBox.RenderTransform = null;
            Canvas.SetLeft(_selectionBox, bounds.X);
            Canvas.SetTop(_selectionBox, bounds.Y);
        }

        /// <summary>
        /// A soft drop shadow under the selected strokes, a little below and right of them: the strokes' shapes in black,
        /// faint, outlined a few widths wider each, so it fades out from them. Sized on screen (it stays the same as the
        /// zoom changes). Under all the ink, so only its edges show past the strokes.
        /// </summary>
        private void UpdateSelectionShadow()
        {
            if (_selectionShadow != null) RemoveFromParent(_selectionShadow);
            _selectionShadow = null;
            if (_selection.Count == 0) return;
            var zoom = _editor.Zoom;
            var shadow = new Canvas
            {
                IsHitTestVisible = false,
                RenderTransform = new TranslateTransform { X = 1 / zoom, Y = 2 / zoom },
            };
            var black = new SolidColorBrush(Microsoft.UI.Colors.Black);
            foreach (var (spread, opacity) in new[] { (6.0, 0.06), (3.5, 0.08), (1.5, 0.12) })
            {
                foreach (var stroke in _selection)
                {
                    shadow.Children.Add(new Path
                    {
                        Data = InkRendering.ParseGeometry(InkGeometry.ToPathMarkup(InkGeometry.Outline(stroke))),
                        Fill = black,
                        Stroke = black,
                        StrokeThickness = spread / zoom,
                        StrokeLineJoin = PenLineJoin.Round,
                        Opacity = opacity,
                    });
                }
            }
            _selectionShadow = shadow;
            Children.Insert(0, shadow);
        }

        private static void RemoveFromParent(UIElement element)
        {
            if (VisualTreeHelper.GetParent(element) is Panel parent) parent.Children.Remove(element);
        }

        private void StartMove(Point start)
        {
            _moveStart = start;
            // The selected strokes go onto a sheet of their own that follows the pointer (with their outline), and come
            // off the page meanwhile.
            _movePreview = new Canvas { IsHitTestVisible = false };
            if (_selectionShadow != null)
            {
                RemoveFromParent(_selectionShadow);
                _movePreview.Children.Add(_selectionShadow);
            }
            foreach (var path in InkRendering.HighlighterPaths(_selection)) _movePreview.Children.Add(path);
            foreach (var stroke in _selection.Where(s => !InkGeometry.IsHighlighter(s))) _movePreview.Children.Add(InkRendering.StrokePath(stroke));
            if (_selectionBox != null)
            {
                _overlay.Children.Remove(_selectionBox);
                _movePreview.Children.Add(_selectionBox);
            }
            foreach (var box in SelectedBoxes)
            {
                var visual = TextBoxLayout.Of(box).CreateVisual();
                Canvas.SetLeft(visual, box.X);
                Canvas.SetTop(visual, box.Y);
                _movePreview.Children.Add(visual);
                if (_views.TryGetValue(box.Id, out var view)) view.Opacity = 0;
            }
            UpdateBoxMarks();
            foreach (var mark in _boxMarks)
            {
                _overlay.Children.Remove(mark);
                _movePreview.Children.Add(mark);
            }
            _overlay.Children.Add(_movePreview);
            Lift(true);
            EnsureRendered();
            RenderAll(new HashSet<InkStroke>(_selection));
        }

        // The page's place among the others before it was lifted (Lift), to put back.
        private readonly List<(UIElement Element, int ZIndex)> _lifted = new();

        /// <summary>
        /// While ink is dragged: the page is no longer cut off at its edges, and it's raised over the pages around it, so
        /// the ink shows over them as it's dragged across. Put back after.
        /// </summary>
        private void Lift(bool up)
        {
            foreach (var (element, z) in _lifted) Canvas.SetZIndex(element, z);
            _lifted.Clear();
            Clip = up ? null : new RectangleGeometry { Rect = new Rect(0, 0, PageSize.Width, PageSize.Height) };
            if (!up) return;
            // (Up to the document's scrolling: the page's card among the pages.)
            for (DependencyObject? element = this; element != null && element is not ScrollViewer; element = VisualTreeHelper.GetParent(element))
            {
                if (element is UIElement child && VisualTreeHelper.GetParent(child) is Panel)
                {
                    _lifted.Add((child, Canvas.GetZIndex(child)));
                    Canvas.SetZIndex(child, 1000);
                }
            }
        }

        private void FinishMove(Point end)
        {
            Lift(false);
            if (_movePreview != null)
            {
                _movePreview.Children.Clear();
                _overlay.Children.Remove(_movePreview);
                _movePreview = null;
            }
            if (_selectionBox != null && _selectionBox.Parent == null) _overlay.Children.Add(_selectionBox);
            if (_selectionShadow != null && _selectionShadow.Parent == null) Children.Insert(0, _selectionShadow);

            _boxMarks.Clear();
            foreach (var view in _views.Values) view.Opacity = 1;

            double dx = end.X - _moveStart.X, dy = end.Y - _moveStart.Y;
            RenderAll();
            // (Less than a hair's breadth on screen: a click, not a move.)
            if (Math.Abs(dx) * _editor.Zoom < 1 && Math.Abs(dy) * _editor.Zoom < 1)
            {
                UpdateSelectionBox();
                return;
            }
            var old = _selection.ToList();
            var oldBoxes = SelectedBoxes.ToList();
            // Cut up by page: what's over each page goes to that page, and what's over none (past the edges, or between two
            // pages) is cropped off.
            var moved = PageInk.Moved(old, dx, dy);
            var pieces = new List<(PageInkLayer Page, List<InkStroke> Strokes)>();
            foreach (var (page, offset) in _editor.PagesFrom(this))
            {
                var there = moved.SelectMany(s => PiecesOn(s, offset, page.PageSize)).ToList();
                if (there.Count > 0) pieces.Add((page, there));
            }
            if (pieces.Count == 0 && old.Count > 0)
            {
                // Dropped off every page: cropping would leave nothing, so it goes back where it was.
                UpdateSelectionBox();
                return;
            }

            // Off this page, and each piece onto its page, as one change. (Taking the old strokes off drops the selection.)
            if (old.Count > 0) Ink.Remove(old);
            var changes = new List<IUndoableChange>();
            var addedTo = new List<(PageInkLayer Page, IReadOnlyList<InkStroke> Strokes)>();
            if (old.Count > 0 && !pieces.Any(p => ReferenceEquals(p.Page, this))) changes.Add(new InkChange("move ink", Ink, Array.Empty<InkStroke>(), old));
            foreach (var (page, strokes) in pieces)
            {
                page.EnsureRendered();
                var added = page.Ink.Add(strokes);
                addedTo.Add((page, added));
                changes.Add(new InkChange("move ink", page.Ink, added, ReferenceEquals(page, this) ? old : Array.Empty<InkStroke>()));
            }
            var boxesTo = MoveBoxes(oldBoxes, dx, dy, changes);
            _editor.Record(changes, oldBoxes.Count == 0 ? "move ink" : old.Count == 0 ? "move text boxes" : "move selection");

            // Selected again: what's on the page its middle is over (only one page has a selection), or else on the page
            // with the most.
            var bounds = old.Count > 0 ? BoundsOf(moved) : TextBoxLayout.BoundsOf(oldBoxes[0] with { X = oldBoxes[0].X + dx, Y = oldBoxes[0].Y + dy });
            var middlePage = _editor.PageAt(this, new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), out _);
            IReadOnlyList<InkStroke> StrokesTo(PageInkLayer page) => addedTo.FirstOrDefault(p => ReferenceEquals(p.Page, page)).Strokes ?? Array.Empty<InkStroke>();
            IReadOnlyList<Guid> BoxesTo(PageInkLayer page) => boxesTo.Where(b => ReferenceEquals(b.Page, page)).Select(b => b.Id).ToList();
            if (StrokesTo(middlePage).Count + BoxesTo(middlePage).Count == 0)
            {
                middlePage = addedTo.Select(p => p.Page).Concat(boxesTo.Select(b => b.Page)).MaxBy(p => StrokesTo(p).Count + BoxesTo(p).Count)!;
            }
            _editor.Select(middlePage, StrokesTo(middlePage), BoxesTo(middlePage));
        }

        /// <summary>
        /// Moves text boxes, each to the page its middle is over, or nearest: a box is always whole, on one page. What was
        /// done is added to <paramref name="changes"/>.
        /// </summary>
        /// <returns>The page each is on now.</returns>
        private List<(PageInkLayer Page, Guid Id)> MoveBoxes(IReadOnlyList<TextBoxItem> boxes, double dx, double dy, List<IUndoableChange> changes)
        {
            var moved = new List<(PageInkLayer Page, TextBoxItem Box)>();
            foreach (var box in boxes)
            {
                var size = TextBoxLayout.Of(box).Size;
                var page = _editor.PageAt(this, new Point(box.X + dx + size.Width / 2, box.Y + dy + size.Height / 2), out var middle);
                moved.Add((page, page.Fit(box with { X = middle.X - size.Width / 2, Y = middle.Y - size.Height / 2 }, null)));
            }
            var name = boxes.Count == 1 ? "move text box" : "move text boxes";
            // (Off this page before onto another, so a box is never on two.)
            foreach (var page in moved.Select(m => m.Page).Prepend(this).Distinct().ToList())
            {
                if (boxes.Count == 0) break;
                page.EnsureRendered();
                var here = moved.Where(m => ReferenceEquals(m.Page, page)).ToDictionary(m => m.Box.Id, m => m.Box);
                var gone = ReferenceEquals(page, this) ? boxes.Select(b => b.Id).Where(id => !here.ContainsKey(id)).ToHashSet() : new HashSet<Guid>();
                var before = page.Texts.Boxes;
                var after = before.Where(b => !gone.Contains(b.Id)).Select(b => here.TryGetValue(b.Id, out var now) ? now : b).ToList();
                after.AddRange(here.Values.Where(b => !before.Any(o => o.Id == b.Id)));
                page.Texts.Set(after);
                changes.Add(new TextChange(name, page.Texts, before, after));
            }
            return moved.Select(m => (m.Page, m.Box.Id)).ToList();
        }

        /// <summary>
        /// The parts of a stroke that are on a page, as strokes there: <paramref name="offset"/> is where the stroke's own
        /// page's corner is on that page. Cut so that all that shows on the page is kept: a stroke's middle can be past the
        /// edge by half its width, with its side still on the page (a page shows nothing outside its edges).
        /// </summary>
        private static List<InkStroke> PiecesOn(InkStroke stroke, Point offset, Size page)
        {
            var bounds = stroke.BoundingRect;
            var attributes = stroke.DrawingAttributes;
            double overX = attributes.Size.Width / 2, overY = attributes.Size.Height / 2;
            if (bounds.Right + offset.X < -overX || bounds.Bottom + offset.Y < -overY
                || bounds.Left + offset.X > page.Width + overX || bounds.Top + offset.Y > page.Height + overY)
            {
                return new List<InkStroke>();
            }
            var points = stroke.GetInkPoints()
                .Select(p => new InkPoint(new Point(p.Position.X + offset.X, p.Position.Y + offset.Y), p.Pressure, p.TiltX, p.TiltY, p.Timestamp))
                .ToList();
            return StrokesOf(OnPage(points, new Rect(-overX, -overY, page.Width + 2 * overX, page.Height + 2 * overY)), attributes);
        }

        internal static Rect BoundsOf(IEnumerable<InkStroke> strokes)
        {
            Rect? bounds = null;
            foreach (var stroke in strokes)
            {
                var rect = stroke.BoundingRect;
                if (bounds is Rect b)
                {
                    b.Union(rect);
                    bounds = b;
                }
                else bounds = rect;
            }
            return bounds ?? new Rect();
        }

        private static Brush SelectionBrush() =>
            Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brush) && brush is Brush b
                ? b
                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 99, 177));

        #endregion

        /// <summary>The pointer's look over the page: a cross to draw, erase or lasso; arrows to move the selection.</summary>
        private void UpdateCursor(Point? position)
        {
            InputSystemCursorShape shape;
            if (position is Point at && _editor.Tool is InkTool.Select or InkTool.Lasso && HandleAt(at) != null)
            {
                shape = InputSystemCursorShape.SizeWestEast;
            }
            else if (position is Point p && _editor.Tool is InkTool.Select or InkTool.Lasso && IsOnSelection(p) && _typingId == null)
            {
                shape = InputSystemCursorShape.SizeAll;
            }
            else
            {
                shape = _editor.Tool switch
                {
                    InkTool.Select => InputSystemCursorShape.Arrow,
                    _ => InputSystemCursorShape.Cross,
                };
            }
            if (ProtectedCursor is InputSystemCursor current && current.CursorShape == shape) return;
            ProtectedCursor = InputSystemCursor.Create(shape);
        }
    }
}
