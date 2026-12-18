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
    /// A page's ink, over the picture of the page in the document: drawn there, and drawn on, erased, lassoed and moved
    /// there with the Draw tab's tools. It's the page's size in page DIPs, so the document's zoom scales it with the page.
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
        private const double EraserRadius = 7;

        private enum Gesture { None, Drawing, Erasing, Lassoing, Moving }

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
        private Point _last;
        private Point _moveStart;
        private Canvas? _movePreview;

        private List<InkStroke> _selection = new();
        private Rectangle? _selectionBox;
        // A soft shadow under the selected strokes, so they're seen to be lifted off the page.
        private Canvas? _selectionShadow;

        public PageInkLayer(InkEditor editor, PageInk ink, Size pageSize)
        {
            _editor = editor;
            Ink = ink;
            PageSize = pageSize;
            Width = pageSize.Width;
            Height = pageSize.Height;
            // Takes clicks and pen and mouse drags anywhere on the page (a finger's scroll goes on to the document).
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, pageSize.Width, pageSize.Height) };
            Children.Add(_highlights);
            Children.Add(_strokes);
            Children.Add(_overlay);

            Ink.Changed += Ink_Changed;
            _editor.ToolChanged += (_, _) => UpdateCursor(null);
            _editor.ZoomChanged += (_, _) => UpdateSelectionBox();

            Loaded += (_, _) => _editor.Register(this);
            Unloaded += (_, _) => _editor.Unregister(this);
            PointerEntered += OnPointerEntered;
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
            // Strokes selected here that have gone (undone, or erased) aren't selected any more.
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

        /// <summary>Adds the stroke under a point to the selection, or takes it out if it's in it (Ctrl+click).</summary>
        private void ToggleSelected(Point position)
        {
            var hit = Ink.HitPoint(position, SelectRadius / _editor.Zoom).LastOrDefault();
            if (hit == null) return;
            var strokes = _selection.ToList();
            if (!strokes.Remove(hit)) strokes.Add(hit);
            _editor.Select(this, strokes);
        }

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
            var zoom = _editor.Zoom;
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
            if (penOverride == null && tool is InkTool.Select or InkTool.Lasso && _selection.Count > 0 && SelectionBounds().Contains(position))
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
                    case InkTool.Select:
                        // The topmost stroke under the click, selected and ready to drag.
                        var hit = Ink.HitPoint(position, SelectRadius / zoom).LastOrDefault();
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

            if (!CapturePointer(e.Pointer)) return;
            e.Handled = true;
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
                    EraseAlong(position, position);
                    break;
                case Gesture.Lassoing:
                    StartLasso(position, barrel);
                    break;
                case Gesture.Moving:
                    StartMove(position);
                    break;
            }
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_gesture == Gesture.None || e.Pointer.PointerId != _pointerId)
            {
                if (_gesture == Gesture.None) UpdateCursor(e.GetCurrentPoint(this).Position);
                return;
            }
            e.Handled = true;
            // Every point the pointer passed through since the last event (a pen reports many more than are delivered).
            var points = e.GetIntermediatePoints(this).OrderBy(p => p.Timestamp).ToList();
            if (points.Count == 0) points.Add(e.GetCurrentPoint(this));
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
                }
                _last = position;
            }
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
                    if (_erased.Count > 0)
                    {
                        _editor.History.Record(new InkChange("erase", Ink, Array.Empty<InkStroke>(), _erased.ToList()));
                        _erased.Clear();
                    }
                    break;
                case Gesture.Lassoing:
                    FinishLasso(commit);
                    break;
                case Gesture.Moving:
                    FinishMove(commit ? _last : _moveStart);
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
            var runs = OnPage(_points, PageSize);
            _points.Clear();
            if (runs.Count == 0) return;
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(pen.ToDrawingAttributes());
            var strokes = new List<InkStroke>();
            foreach (var run in runs)
            {
                // A click: a dot, as wide as the pen.
                if (run.Count == 1) run.Add(new InkPoint(new Point(run[0].Position.X + 0.01, run[0].Position.Y), run[0].Pressure));
                strokes.Add(builder.CreateStrokeFromInkPoints(run, Matrix3x2.Identity));
            }
            var added = Ink.Add(strokes);
            _editor.History.Record(new InkChange(pen.Kind == PenKind.Highlighter ? "highlight" : "draw", Ink, added, Array.Empty<InkStroke>()));
        }

        /// <summary>
        /// The parts of a stroke's points on the page, each a stroke of its own: cut where the stroke crosses the page's
        /// edge, with a point on the edge there. (None if it's all off the page.)
        /// </summary>
        internal static List<List<InkPoint>> OnPage(IReadOnlyList<InkPoint> points, Size page)
        {
            bool On(Point p) => p.X >= 0 && p.Y >= 0 && p.X <= page.Width && p.Y <= page.Height;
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
                                run?.Add(Between(previous, point, leave));
                            }
                            else if (!wasOn && on)
                            {
                                run = new List<InkPoint> { Between(previous, point, enter) };
                                runs.Add(run);
                            }
                            else if (leave > enter)
                            {
                                // Across a corner of the page, from off it to off it.
                                runs.Add(new List<InkPoint> { Between(previous, point, enter), Between(previous, point, leave) });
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

        // The point a fraction t of the way from a to b (its pressure too).
        private static InkPoint Between(InkPoint a, InkPoint b, double t) => new(
            new Point(a.Position.X + (b.Position.X - a.Position.X) * t, a.Position.Y + (b.Position.Y - a.Position.Y) * t),
            (float)(a.Pressure + (b.Pressure - a.Pressure) * t));

        /// <summary>
        /// Where the line from a to b is on the page (Liang–Barsky): from a fraction <paramref name="enter"/> of the way
        /// along it to <paramref name="leave"/>. False if it misses the page.
        /// </summary>
        private static bool ClipToPage(Point a, Point b, Size page, out double enter, out double leave)
        {
            enter = 0;
            leave = 1;
            double dx = b.X - a.X, dy = b.Y - a.Y;
            var p = new[] { -dx, dx, -dy, dy };
            var q = new[] { a.X, page.Width - a.X, a.Y, page.Height - a.Y };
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
            var hits = Ink.HitLoop(loop, crossing);
            if (hits.Count > 0) _editor.Select(this, hits);
        }

        /// <summary>Shows these strokes selected (the editor keeps the selection to one page at a time).</summary>
        internal void SetSelection(IReadOnlyList<InkStroke> strokes)
        {
            _selection = strokes.ToList();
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
            return new Rect(bounds.X - margin, bounds.Y - margin, bounds.Width + 2 * margin, bounds.Height + 2 * margin);
        }

        private void UpdateSelectionBox()
        {
            UpdateSelectionShadow();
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

            double dx = end.X - _moveStart.X, dy = end.Y - _moveStart.Y;
            RenderAll();
            // (Less than a hair's breadth on screen: a click, not a move.)
            if (Math.Abs(dx) * _editor.Zoom < 1 && Math.Abs(dy) * _editor.Zoom < 1)
            {
                UpdateSelectionBox();
                return;
            }
            var old = _selection.ToList();
            // Where it's dropped: the page its middle is over (or nearest), and all of it on that page.
            var bounds = BoundsOf(old);
            var target = _editor.PageAt(this, new Point(bounds.X + bounds.Width / 2 + dx, bounds.Y + bounds.Height / 2 + dy), out var middle);
            var left = Fit(middle.X - bounds.Width / 2, bounds.Width, target.PageSize.Width);
            var top = Fit(middle.Y - bounds.Height / 2, bounds.Height, target.PageSize.Height);
            var moved = PageInk.Moved(old, left - bounds.X, top - bounds.Y);
            // (Taking the old strokes off drops the selection; the moved ones are selected again after.)
            Ink.Remove(old);
            if (ReferenceEquals(target, this))
            {
                var added = Ink.Add(moved);
                _editor.History.Record(new InkChange("move ink", Ink, added, old));
                _editor.Select(this, added);
                return;
            }
            // To another page: off this one, onto that one, as one change.
            target.EnsureRendered();
            var addedThere = target.Ink.Add(moved);
            _editor.History.Record(new CombinedChange("move ink",
                new InkChange("move ink", Ink, Array.Empty<InkStroke>(), old),
                new InkChange("move ink", target.Ink, addedThere, Array.Empty<InkStroke>())));
            _editor.Select(target, addedThere);
        }

        private static Rect BoundsOf(IEnumerable<InkStroke> strokes)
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

        // Where something this long starts, nearest where it was wanted, to be all on a page this long (its start, if it's
        // longer than the page).
        private static double Fit(double start, double length, double page) =>
            length >= page ? 0 : Math.Clamp(start, 0, page - length);

        private static Brush SelectionBrush() =>
            Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brush) && brush is Brush b
                ? b
                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 99, 177));

        #endregion

        /// <summary>The pointer's look over the page: a cross to draw, erase or lasso; arrows to move the selection.</summary>
        private void UpdateCursor(Point? position)
        {
            InputSystemCursorShape shape;
            if (position is Point p && _editor.Tool is InkTool.Select or InkTool.Lasso && _selection.Count > 0 && SelectionBounds().Contains(p))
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
