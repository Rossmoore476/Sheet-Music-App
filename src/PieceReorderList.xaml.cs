using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Sheet_Music_App
{
    /// <summary>
    /// Reorder pieces' list. The rows sit on a fixed track, each in its slot. Picking one up lifts it (a shadow and a
    /// solid fill) and it follows the pointer straight up or down, kept on the track; the rows it passes slide aside to
    /// show where it will go, and it settles into that slot when let go (Escape puts it back). With the keyboard, Up
    /// and Down move between the rows and Alt+Up and Alt+Down move the focused one.
    /// </summary>
    public sealed partial class PieceReorderList : UserControl
    {
        private const double RowHeight = 56;
        private const double RowGap = 4;
        private const double Pitch = RowHeight + RowGap;
        // How far the pointer moves with a row pressed before it's picked up, so a click doesn't lift it.
        private const double DragThreshold = 4;
        // A lifted row's depth, for its shadow: a flyout's.
        private const float LiftedDepth = 32;
        private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(250);
        // While a row is dragged near the top or bottom of the list as shown, it scrolls (when there's more), faster
        // the nearer the edge.
        private const double AutoScrollEdge = 40;
        private const double AutoScrollMaxStep = 10;

        // The rows, in order.
        private readonly List<PieceReorderRow> _rows = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private bool _ticking;

        // The row being pressed or dragged, where it was in the order, and where it would go.
        private PieceReorderRow? _dragRow;
        private int _dragFrom;
        private int _dragTo;
        private bool _lifted;
        // Where it was pressed (on the track), how far below its top, and where the pointer is in the list as shown.
        private double _pressY;
        private double _grabOffset;
        private double _pointerViewY;

        public PieceReorderList(IEnumerable<PieceCardViewModel> pieces)
        {
            InitializeComponent();
            var style = (Style)Resources["ReorderRowStyle"];
            var template = (DataTemplate)Resources["ReorderRowContentTemplate"];
            foreach (var piece in pieces)
            {
                var row = new PieceReorderRow
                {
                    Style = style,
                    Content = piece,
                    ContentTemplate = template,
                    Height = RowHeight,
                    Shadow = new ThemeShadow(),
                    // A lifted row rises and settles back rather than jumping. (Only its depth: up and down, it's
                    // placed each frame, following the pointer or sliding.)
                    TranslationTransition = new Vector3Transition
                    {
                        Duration = TimeSpan.FromMilliseconds(167),
                        Components = Vector3TransitionComponents.Z,
                    },
                };
                row.PointerEntered += Row_PointerEntered;
                row.PointerExited += Row_PointerExited;
                row.PointerPressed += Row_PointerPressed;
                row.PointerMoved += Row_PointerMoved;
                row.PointerReleased += Row_PointerReleased;
                row.PointerCanceled += Row_PointerReleased;
                row.PointerCaptureLost += Row_PointerReleased;
                row.KeyDown += Row_KeyDown;
                _rows.Add(row);
                Track.Children.Add(row);
            }
            Track.Height = Math.Max(0, _rows.Count * Pitch - RowGap);
            for (int i = 0; i < _rows.Count; i++) Place(_rows[i], i * Pitch);
            UpdateRowInfo();
        }

        /// <summary>The pieces in the order they've been put in.</summary>
        public IReadOnlyList<PieceCardViewModel> Order => _rows.Select(r => r.Piece).ToList();

        private double MaxRowTop => (_rows.Count - 1) * Pitch;

        #region Placing and sliding

        /// <summary>Draws a row this far down the track, at its depth (lifted or not).</summary>
        private static void Place(PieceReorderRow row, double top)
        {
            row.Top = top;
            row.Translation = new Vector3(0, (float)top, row.Depth);
        }

        /// <summary>Slides a row to this far down the track, from wherever it's drawn now.</summary>
        private void SlideTo(PieceReorderRow row, double top)
        {
            if (row.Sliding ? row.SlideTo == top : row.Top == top) return;
            row.SlideFrom = row.Top;
            row.SlideTo = top;
            row.SlideStart = _clock.Elapsed;
            row.Sliding = true;
            StartTicking();
        }

        /// <summary>Slides every row (but the one being dragged) to its slot in <paramref name="order"/>.</summary>
        private void SlideToSlots(IReadOnlyList<PieceReorderRow> order)
        {
            for (int i = 0; i < order.Count; i++)
            {
                if (order[i] != _dragRow || !_lifted) SlideTo(order[i], i * Pitch);
            }
        }

        private void StartTicking()
        {
            if (_ticking) return;
            _ticking = true;
            CompositionTarget.Rendering += OnRendering;
        }

        /// <summary>Each frame, while rows are sliding or one is lifted: moves them on, and scrolls if need be.</summary>
        private void OnRendering(object? sender, object e)
        {
            var now = _clock.Elapsed;
            var sliding = false;
            foreach (var row in _rows.Where(r => r.Sliding))
            {
                var t = Math.Clamp((now - row.SlideStart) / SlideDuration, 0, 1);
                // Fluent's decelerate: quick to start, easing in to its place.
                var eased = 1 - Math.Pow(1 - t, 5);
                Place(row, row.SlideFrom + (row.SlideTo - row.SlideFrom) * eased);
                row.Sliding = t < 1;
                sliding |= row.Sliding;
            }
            if (_lifted) AutoScroll();
            if (!sliding && !_lifted)
            {
                CompositionTarget.Rendering -= OnRendering;
                _ticking = false;
            }
        }

        /// <summary>While a row is dragged near the top or bottom of the list as shown, scrolls it that way.</summary>
        private void AutoScroll()
        {
            double step = 0;
            if (_pointerViewY < AutoScrollEdge && Scroller.VerticalOffset > 0)
            {
                step = -AutoScrollMaxStep * Math.Min(1, (AutoScrollEdge - _pointerViewY) / AutoScrollEdge);
            }
            else if (_pointerViewY > Scroller.ViewportHeight - AutoScrollEdge && Scroller.VerticalOffset < Scroller.ScrollableHeight)
            {
                step = AutoScrollMaxStep * Math.Min(1, (_pointerViewY - (Scroller.ViewportHeight - AutoScrollEdge)) / AutoScrollEdge);
            }
            if (step == 0) return;
            var offset = Math.Clamp(Scroller.VerticalOffset + step, 0, Scroller.ScrollableHeight);
            Scroller.ChangeView(null, offset, null, disableAnimation: true);
            // The pointer hasn't moved, but the track has under it.
            MoveDraggedRow(_pointerViewY + offset - Track.Margin.Top);
        }

        /// <summary>Scrolls the list, if need be, so the row in this slot is all shown.</summary>
        private void ScrollToSlot(int slot)
        {
            var top = slot * Pitch + Track.Margin.Top;
            var bottom = top + RowHeight;
            if (top - 4 < Scroller.VerticalOffset) Scroller.ChangeView(null, Math.Max(0, top - 4), null);
            else if (bottom + 4 > Scroller.VerticalOffset + Scroller.ViewportHeight) Scroller.ChangeView(null, bottom + 4 - Scroller.ViewportHeight, null);
        }

        #endregion

        #region Dragging

        private void Row_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            var row = (PieceReorderRow)sender;
            row.IsHovered = true;
            if (_dragRow == null) VisualStateManager.GoToState(row, "PointerOver", true);
        }

        private void Row_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            var row = (PieceReorderRow)sender;
            row.IsHovered = false;
            if (row != _dragRow) VisualStateManager.GoToState(row, "Normal", true);
        }

        private void Row_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var row = (PieceReorderRow)sender;
            var point = e.GetCurrentPoint(Track);
            if (_dragRow != null || (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)) return;

            _dragRow = row;
            _dragFrom = _dragTo = _rows.IndexOf(row);
            _lifted = false;
            _pressY = point.Position.Y;
            _grabOffset = point.Position.Y - row.Top;
            _pointerViewY = e.GetCurrentPoint(Scroller).Position.Y;
            row.CapturePointer(e.Pointer);
            row.Focus(FocusState.Pointer);
            VisualStateManager.GoToState(row, "Pressed", true);
            e.Handled = true;
        }

        private void Row_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (sender != _dragRow) return;
            var y = e.GetCurrentPoint(Track).Position.Y;
            _pointerViewY = e.GetCurrentPoint(Scroller).Position.Y;
            if (!_lifted)
            {
                if (Math.Abs(y - _pressY) < DragThreshold) return;
                Lift();
            }
            MoveDraggedRow(y);
            e.Handled = true;
        }

        private void Row_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (sender != _dragRow) return;
            LetGo(keepNewPlace: true);
            e.Handled = true;
        }

        /// <summary>Picks up the pressed row: above the others, with a shadow, and following the pointer.</summary>
        private void Lift()
        {
            var row = _dragRow!;
            _lifted = true;
            foreach (var other in _rows) Canvas.SetZIndex(other, other == row ? 1 : 0);
            row.Sliding = false;
            row.Depth = LiftedDepth;
            Place(row, row.Top);
            VisualStateManager.GoToState(row, "Lifted", true);
            StartTicking();
        }

        /// <summary>
        /// Draws the dragged row where the pointer has it (a point on the track, less where the row was grabbed), kept
        /// on the track, and makes room for it among the others in the slot nearest.
        /// </summary>
        private void MoveDraggedRow(double pointerY)
        {
            var row = _dragRow!;
            var top = Math.Clamp(pointerY - _grabOffset, 0, MaxRowTop);
            Place(row, top);
            var slot = (int)Math.Round(top / Pitch);
            if (slot == _dragTo) return;
            _dragTo = slot;
            var order = _rows.Where(r => r != row).ToList();
            order.Insert(slot, row);
            SlideToSlots(order);
        }

        /// <summary>
        /// Lets go of the pressed row: a row that was picked up settles into the slot it was over (or the one it came
        /// from), and the others into theirs.
        /// </summary>
        private void LetGo(bool keepNewPlace)
        {
            var row = _dragRow!;
            var lifted = _lifted;
            // (Before releasing the pointer, whose capture-lost comes straight back here.)
            _dragRow = null;
            _lifted = false;
            row.ReleasePointerCaptures();

            if (lifted)
            {
                _rows.Remove(row);
                _rows.Insert(keepNewPlace ? _dragTo : _dragFrom, row);
                row.Depth = 0;
                Place(row, row.Top);
                SlideToSlots(_rows);
                UpdateRowInfo();
            }
            VisualStateManager.GoToState(row, row.IsHovered ? "PointerOver" : "Normal", true);
        }

        #endregion

        #region Keyboard

        private void Row_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            var row = (PieceReorderRow)sender;
            if (_dragRow != null)
            {
                // Escape puts a dragged row back (rather than closing the dialog).
                if (e.Key == VirtualKey.Escape && _lifted)
                {
                    LetGo(keepNewPlace: false);
                    e.Handled = true;
                }
                return;
            }

            var index = _rows.IndexOf(row);
            var alt = e.KeyStatus.IsMenuKeyDown
                || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            int? focusTo = null;
            switch (e.Key)
            {
                case VirtualKey.Up when alt:
                    MoveRow(row, index - 1);
                    break;
                case VirtualKey.Down when alt:
                    MoveRow(row, index + 1);
                    break;
                case VirtualKey.Up:
                    focusTo = index - 1;
                    break;
                case VirtualKey.Down:
                    focusTo = index + 1;
                    break;
                case VirtualKey.Home:
                    focusTo = 0;
                    break;
                case VirtualKey.End:
                    focusTo = _rows.Count - 1;
                    break;
                default:
                    return;
            }
            if (focusTo is int to && to >= 0 && to < _rows.Count)
            {
                _rows[to].Focus(FocusState.Keyboard);
                ScrollToSlot(to);
            }
            e.Handled = true;
        }

        /// <summary>Alt+Up and Alt+Down: moves a row one place, sliding it and the one it swaps with.</summary>
        internal void MoveRow(PieceReorderRow row, int to)
        {
            var from = _rows.IndexOf(row);
            if (from < 0 || to < 0 || to >= _rows.Count || to == from) return;
            _rows.RemoveAt(from);
            _rows.Insert(to, row);
            foreach (var other in _rows) Canvas.SetZIndex(other, other == row ? 1 : 0);
            SlideToSlots(_rows);
            UpdateRowInfo();
            ScrollToSlot(to);
            if (FrameworkElementAutomationPeer.FromElement(row) is AutomationPeer peer)
            {
                peer.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.ImportantMostRecent,
                    $"Moved to {to + 1} of {_rows.Count}", "PieceMoved");
            }
        }

        #endregion

        /// <summary>
        /// What each row is to the keyboard and screen readers, by its place in the order: the tab order (so Tab comes
        /// in at the first), its name, and its place in the list.
        /// </summary>
        private void UpdateRowInfo()
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                row.TabIndex = i;
                var piece = row.Piece;
                AutomationProperties.SetName(row, piece.HasComposer ? $"{piece.DisplayTitle}, {piece.Composer}" : piece.DisplayTitle);
                AutomationProperties.SetPositionInSet(row, i + 1);
                AutomationProperties.SetSizeOfSet(row, _rows.Count);
                AutomationProperties.SetHelpText(row, "Drag it up or down, or press Alt+Up or Alt+Down, to move it.");
            }
        }
    }

    /// <summary>A row of <see cref="PieceReorderList"/>: a piece, with a hand cursor, as a thing to pick up and move.</summary>
    public sealed partial class PieceReorderRow : ContentControl
    {
        public PieceReorderRow() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);

        internal PieceCardViewModel Piece => (PieceCardViewModel)Content;

        // Where it's drawn down the track (its Translation, as XAML hit-tests it where it's drawn), how high it's
        // lifted, and where it's sliding from and to (PieceReorderList).
        internal double Top;
        internal float Depth;
        internal bool Sliding;
        internal double SlideFrom;
        internal double SlideTo;
        internal TimeSpan SlideStart;
        internal bool IsHovered;

        protected override AutomationPeer OnCreateAutomationPeer() => new RowAutomationPeer(this);

        private sealed partial class RowAutomationPeer : FrameworkElementAutomationPeer
        {
            public RowAutomationPeer(PieceReorderRow owner) : base(owner) { }
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
            protected override string GetClassNameCore() => nameof(PieceReorderRow);
        }
    }
}
