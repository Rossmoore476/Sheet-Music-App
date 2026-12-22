using System;
using System.Collections.Generic;
using System.Linq;
using Sheet_Music_App.Storage;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>What a click or drag on a page does (the Draw tab's tools).</summary>
    public enum InkTool
    {
        /// <summary>The usual: a click on a stroke selects it (to move or delete); a drag elsewhere does nothing.</summary>
        Select,
        /// <summary>Drawing a loop selects the strokes inside it.</summary>
        Lasso,
        /// <summary>Strokes touched are erased: whole, or only where touched (<see cref="InkEditor.EraseWithBrush"/>).</summary>
        Eraser,
        /// <summary>Draws with the chosen pen (<see cref="InkEditor.ActivePen"/>).</summary>
        Pen,
    }

    /// <summary>
    /// The open project's drawing state, shared by every page's <see cref="PageInkLayer"/>: the tool and pen chosen, the
    /// strokes selected (on one page at a time), and the undo history.
    /// </summary>
    internal sealed class InkEditor
    {
        private InkTool _tool = InkTool.Select;
        private PenPreset? _activePen;
        private bool _drawWithTouch;
        private double _zoom = 1;
        private PageInkLayer? _selectionLayer;

        public InkEditor(AnnotationStore store)
        {
            Store = store;
        }

        public AnnotationStore Store { get; }
        public AnnotationHistory History { get; } = new();

        public InkTool Tool
        {
            get => _tool;
            set
            {
                if (value == _tool) return;
                _tool = value;
                // A selection only means something to the tools that move it.
                if (value is InkTool.Pen or InkTool.Eraser) ClearSelection();
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>The pen drawn with when <see cref="Tool"/> is <see cref="InkTool.Pen"/>.</summary>
        public PenPreset? ActivePen
        {
            get => _activePen;
            set
            {
                _activePen = value;
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>A finger draws (and erases and lassos) rather than scrolling. Two fingers still scroll and zoom.</summary>
        public bool DrawWithTouch
        {
            get => _drawWithTouch;
            set
            {
                if (value == _drawWithTouch) return;
                _drawWithTouch = value;
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>The sizes of the eraser's brush offered: how wide it is on screen, whatever the zoom.</summary>
        public static IReadOnlyList<double> BrushSizes { get; } = new[] { 6.0, 10, 16, 24, 36, 52 };
        public const double DefaultBrushSize = 16;

        private bool _eraseWithBrush;
        private double _brushSize = DefaultBrushSize;

        /// <summary>The eraser rubs out only the ink under it, as a brush, rather than each whole stroke it touches.</summary>
        public bool EraseWithBrush
        {
            get => _eraseWithBrush;
            set
            {
                if (value == _eraseWithBrush) return;
                _eraseWithBrush = value;
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>How wide the eraser's brush is, on screen (<see cref="BrushSizes"/>).</summary>
        public double BrushSize
        {
            get => _brushSize;
            set
            {
                if (value == _brushSize || double.IsNaN(value)) return;
                _brushSize = Math.Clamp(value, BrushSizes[0], BrushSizes[BrushSizes.Count - 1]);
                ToolChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>The document's zoom: what's sized on screen (the eraser, the selection's outline) is divided by it.</summary>
        public double Zoom
        {
            get => _zoom;
            set
            {
                if (Math.Abs(value - _zoom) < 0.0001 || value <= 0) return;
                _zoom = value;
                ZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>The tool, the pen or Draw with touch changed.</summary>
        public event EventHandler? ToolChanged;
        public event EventHandler? ZoomChanged;
        /// <summary>Strokes were selected, or the selection was cleared.</summary>
        public event EventHandler? SelectionChanged;

        public bool HasSelection => _selectionLayer?.Selection.Count > 0;

        // The pages' ink layers on screen: where ink dragged off its page can go.
        private readonly List<PageInkLayer> _layers = new();

        internal void Register(PageInkLayer layer)
        {
            if (!_layers.Contains(layer)) _layers.Add(layer);
        }

        internal void Unregister(PageInkLayer layer) => _layers.Remove(layer);

        /// <summary>
        /// The page a point on <paramref name="from"/> (in its coordinates) is over, or nearest: the page ink dropped there
        /// goes to. <paramref name="from"/> itself unless another page is nearer; <paramref name="there"/> is the point in
        /// the chosen page's coordinates.
        /// </summary>
        internal PageInkLayer PageAt(PageInkLayer from, Point point, out Point there)
        {
            var best = from;
            var bestDistance = double.MaxValue;
            there = point;
            foreach (var (layer, offset) in PagesFrom(from))
            {
                var onLayer = new Point(point.X + offset.X, point.Y + offset.Y);
                var distance = DistanceTo(onLayer, layer.PageSize);
                if (distance < bestDistance)
                {
                    best = layer;
                    bestDistance = distance;
                    there = onLayer;
                }
            }
            return best;
        }

        /// <summary>
        /// The pages on screen with <paramref name="from"/>, itself first, each with where <paramref name="from"/>'s corner is
        /// on it: what to add to a point on <paramref name="from"/> for the same place on that page.
        /// </summary>
        internal IReadOnlyList<(PageInkLayer Layer, Point Offset)> PagesFrom(PageInkLayer from)
        {
            var pages = new List<(PageInkLayer, Point)> { (from, new Point(0, 0)) };
            foreach (var layer in _layers)
            {
                if (ReferenceEquals(layer, from) || layer.XamlRoot != from.XamlRoot) continue;
                try
                {
                    // (All at the document's one zoom, so a page's coordinates differ from another's only by an offset.)
                    pages.Add((layer, from.TransformToVisual(layer).TransformPoint(new Point(0, 0))));
                }
                catch (ArgumentException)
                {
                    // (Not in the same tree any more.)
                }
            }
            return pages;
        }

        // How far a point is outside a page (0 on it).
        private static double DistanceTo(Point point, Size page)
        {
            var dx = Math.Max(0, Math.Max(-point.X, point.X - page.Width));
            var dy = Math.Max(0, Math.Max(-point.Y, point.Y - page.Height));
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Selects strokes on a page (clearing any selection on another page).</summary>
        public void Select(PageInkLayer layer, IReadOnlyList<InkStroke> strokes)
        {
            if (_selectionLayer != null && !ReferenceEquals(_selectionLayer, layer)) _selectionLayer.SetSelection(Array.Empty<InkStroke>());
            _selectionLayer = strokes.Count > 0 ? layer : null;
            layer.SetSelection(strokes);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ClearSelection()
        {
            if (_selectionLayer == null) return;
            var layer = _selectionLayer;
            _selectionLayer = null;
            layer.SetSelection(Array.Empty<InkStroke>());
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The selection was dropped by its page (its strokes were undone, say).</summary>
        internal void SelectionDropped(PageInkLayer layer)
        {
            if (!ReferenceEquals(_selectionLayer, layer)) return;
            _selectionLayer = null;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Deletes the selected strokes (Delete key). False if nothing was selected.</summary>
        public bool DeleteSelection()
        {
            if (_selectionLayer is not { } layer || layer.Selection.Count == 0) return false;
            var strokes = layer.Selection.ToList();
            ClearSelection();
            layer.Ink.Remove(strokes);
            History.Record(new InkChange("delete ink", layer.Ink, Array.Empty<InkStroke>(), strokes));
            return true;
        }

        #region Clipboard

        // How far a duplicate, or each paste onto the page copied from, lands from what it copies: down and to the right,
        // so it's seen to be a copy (as Office pastes).
        private const double CopyOffset = 12;

        // Where the ink last copied (or cut) was, so a paste puts it back there (each further paste on that page a step
        // further on); and the clipboard's sequence number once it was copied, to tell whether it still holds it.
        private Rect _copiedBounds;
        private PageInk? _copiedFrom;
        private int _pastes;
        private uint _copiedSequence;

        // Windows' count of clipboard changes: the same as when the ink was copied, and nothing else has been copied since.
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        /// <summary>The page with the selection, if any.</summary>
        public PageInkLayer? SelectionLayer => HasSelection ? _selectionLayer : null;

        /// <summary>Whether the clipboard has ink to paste (from this app, or another that copies ink, such as OneNote).</summary>
        public static bool CanPaste()
        {
            try
            {
                return new InkStrokeContainer().CanPasteFromClipboard();
            }
            catch (Exception)
            {
                // (The clipboard can be busy with another app.)
                return false;
            }
        }

        /// <summary>Copies the selected strokes to the clipboard, as ink (ISF). False if nothing was selected.</summary>
        public bool CopySelection()
        {
            if (SelectionLayer is not { } layer) return false;
            var container = new InkStrokeContainer();
            foreach (var stroke in layer.Selection)
            {
                var copy = stroke.Clone();
                container.AddStroke(copy);
                copy.Selected = true;
            }
            try
            {
                container.CopySelectedToClipboard();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't copy the ink: " + ex);
                return false;
            }
            _copiedBounds = container.BoundingRect;
            _copiedFrom = layer.Ink;
            _pastes = 0;
            _copiedSequence = GetClipboardSequenceNumber();
            return true;
        }

        /// <summary>Cuts the selected strokes: copies them, then deletes them (undone as one).</summary>
        public bool CutSelection()
        {
            if (SelectionLayer is not { } layer || !CopySelection()) return false;
            var strokes = layer.Selection.ToList();
            ClearSelection();
            layer.Ink.Remove(strokes);
            History.Record(new InkChange("cut ink", layer.Ink, Array.Empty<InkStroke>(), strokes));
            // Pasted back on the same page, it goes where it was cut from.
            _pastes = -1;
            return true;
        }

        /// <summary>
        /// Pastes ink from the clipboard onto a page, and selects it. Ink copied here goes back where it was (a step on
        /// from there, on the page it came from); ink from elsewhere goes in the middle of <paramref name="visible"/>, the
        /// part of the page in view. False if there was no ink to paste.
        /// </summary>
        public bool Paste(PageInkLayer layer, Rect visible)
        {
            var container = new InkStrokeContainer();
            try
            {
                if (!container.CanPasteFromClipboard()) return false;
                container.PasteFromClipboard(new Point(0, 0));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't paste the ink: " + ex);
                return false;
            }
            var strokes = container.GetStrokes();
            if (strokes.Count == 0) return false;
            var bounds = container.BoundingRect;

            Point at;
            if (_copiedFrom != null && GetClipboardSequenceNumber() == _copiedSequence)
            {
                var steps = ReferenceEquals(layer.Ink, _copiedFrom) ? ++_pastes : 0;
                at = new Point(_copiedBounds.X + steps * CopyOffset, _copiedBounds.Y + steps * CopyOffset);
            }
            else
            {
                at = new Point(visible.X + (visible.Width - bounds.Width) / 2, visible.Y + (visible.Height - bounds.Height) / 2);
            }
            // On the page, as far as it goes.
            at = new Point(
                Math.Max(0, Math.Min(at.X, layer.Width - bounds.Width)),
                Math.Max(0, Math.Min(at.Y, layer.Height - bounds.Height)));

            var placed = PageInk.Moved(strokes, at.X - bounds.X, at.Y - bounds.Y);
            Place(layer, placed, "paste ink");
            return true;
        }

        /// <summary>Copies the selected strokes on their page, a step down and right, and selects the copies.</summary>
        public bool DuplicateSelection()
        {
            if (SelectionLayer is not { } layer) return false;
            // (Back the other way by the page's right or bottom edge, so the copy isn't put off the page.)
            var bounds = PageInkLayer.BoundsOf(layer.Selection);
            var dx = bounds.Right + CopyOffset > layer.PageSize.Width && bounds.Left >= CopyOffset ? -CopyOffset : CopyOffset;
            var dy = bounds.Bottom + CopyOffset > layer.PageSize.Height && bounds.Top >= CopyOffset ? -CopyOffset : CopyOffset;
            Place(layer, PageInk.Moved(layer.Selection, dx, dy), "duplicate ink");
            return true;
        }

        /// <summary>New strokes onto a page, selected (with the Select tool, to move them on), undone as one.</summary>
        private void Place(PageInkLayer layer, IReadOnlyList<InkStroke> strokes, string name)
        {
            ClearSelection();
            var added = layer.Ink.Add(strokes);
            History.Record(new InkChange(name, layer.Ink, added, Array.Empty<InkStroke>()));
            if (Tool is not (InkTool.Select or InkTool.Lasso)) Tool = InkTool.Select;
            Select(layer, added);
        }

        #endregion

        /// <summary>Erases every stroke on these pages (Erase all), undone as one.</summary>
        public void EraseAll(IEnumerable<PageInk> pages)
        {
            ClearSelection();
            var changes = new List<IUndoableChange>();
            foreach (var ink in pages)
            {
                var strokes = ink.Strokes.ToList();
                if (strokes.Count == 0) continue;
                ink.Remove(strokes);
                changes.Add(new InkChange("erase all", ink, Array.Empty<InkStroke>(), strokes));
            }
            if (changes.Count > 0) History.Record(new CombinedChange("erase all", changes.ToArray()));
        }
    }
}
