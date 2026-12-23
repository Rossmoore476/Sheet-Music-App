using System;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Sheet_Music_App.Ink;
using Sheet_Music_App.Storage;
using Windows.Foundation;

namespace Sheet_Music_App
{
    /// <summary>
    /// The project view's status bar (View > Show > Status bar): the tool in use, where the pointer is on its page, where what's
    /// selected is, the page being read, and the zoom. Places are in the page's own pixels, from its top left corner, whatever the
    /// zoom. It's part of the editor, so it isn't there while presenting.
    /// </summary>
    public sealed partial class ProjectFullscreenPage
    {
        private static readonly int[] ZoomPercents = { 25, 50, 75, 100, 125, 150, 200, 300, 400 };

        // Where the pointer is in the document's view, or null while it isn't over it.
        private Point? _pointerInView;
        // The page it was last on, which it most likely still is.
        private int _pointerPage;
        private Rect _selectedArea;
        private Point _selectionDrag;
        // The zoom's controls are being made to show the zoom: that isn't the user changing it.
        private bool _updatingZoom;
        private float _shownZoom;
        // The zoom slider is being dragged: the view, following it, doesn't move it.
        private bool _slidingZoom;

        // The zoom's box on the View tab, and the same on the status bar.
        private ComboBox[] ZoomBoxes => new[] { ZoomLevelBox, StatusZoomBox };

        private bool IsStatusBarShown => StatusBar.Visibility == Visibility.Visible;

        private void InitializeStatusBar()
        {
            foreach (var box in ZoomBoxes)
            {
                foreach (var percent in ZoomPercents) box.Items.Add(FormatZoom(percent / 100f));
                // (First on screen, when its tab is opened, it's empty if the zoom isn't in its list: it's filled in again.)
                box.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    box.Text = string.Empty;
                    UpdateZoomControls();
                });
            }
            StatusZoomSlider.ThumbToolTipValueConverter = new ZoomSliderConverter();

            // (handledEventsToo: the pages handle the pointer while they draw or drag, and a slider while it slides.)
            PdfScrollViewer.AddHandler(PointerMovedEvent, new PointerEventHandler(Document_PointerMoved), true);
            PdfScrollViewer.AddHandler(PointerPressedEvent, new PointerEventHandler(Document_PointerMoved), true);
            PdfScrollViewer.AddHandler(PointerReleasedEvent, new PointerEventHandler(Document_PointerMoved), true);
            PdfScrollViewer.PointerExited += (_, _) =>
            {
                _pointerInView = null;
                UpdateStatusPointer();
            };
            StatusZoomSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _slidingZoom = true), true);
            StatusZoomSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
            {
                _slidingZoom = false;
                UpdateZoomControls();
            }), true);

            ShowStatusBar(AppSettings.Current.ShowStatusBar);
        }

        /// <summary>The project's editor is ready: what's selected in it is shown.</summary>
        private void ConnectStatusBar(InkEditor ink)
        {
            ink.SelectionChanged += (_, _) => UpdateStatusSelection();
            ink.SelectedBoxesChanged += (_, _) => UpdateStatusSelection();
        }

        private void StatusBarCheckBox_Click(object sender, RoutedEventArgs e)
        {
            var show = StatusBarCheckBox.IsChecked == true;
            ShowStatusBar(show);
            AppSettings.Current.ShowStatusBar = show;
            AppSettings.Current.Save();
        }

        private void ShowStatusBar(bool show)
        {
            StatusBarCheckBox.IsChecked = show;
            StatusBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // (Kept up to date only while it's shown.)
            UpdateStatusTool();
            UpdateStatusPointer();
            UpdateStatusSelection();
            UpdateZoomControls();
            UpdatePageNumber();
        }

        /// <summary>In a narrow window, the bar keeps what matters most: the tool, the page and the zoom.</summary>
        private void StatusBar_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            Visibility From(double width) => e.NewSize.Width >= width ? Visibility.Visible : Visibility.Collapsed;
            StatusZoomSlider.Visibility = From(840);
            StatusSelectionRoom.Visibility = From(690);
            StatusPointerText.Visibility = From(520);
            StatusFitWidthButton.Visibility = StatusFitHeightButton.Visibility = From(440);
        }

        #region Tool

        /// <summary>The tool in use: its icon, as on the ribbon, a pen's or highlighter's with its tip in its color.</summary>
        private void UpdateStatusTool()
        {
            if (!IsStatusBarShown) return;
            static FontIcon Icon(string glyph) => new() { Glyph = glyph, FontSize = 16 };
            var (icon, name) = _ink?.Tool switch
            {
                InkTool.Lasso => (Icon("\uEF20"), "Lasso"),
                InkTool.Eraser => (Icon("\uE75C"), "Eraser"),
                InkTool.TextBox => (TextBoxIcon(), "Text box"),
                InkTool.Pen when _ink.ActivePen is { } pen => (PenDrawing(pen, StatusTool, 16.0 / 256, 0, 1.1), pen.Describe()),
                _ => ((FrameworkElement)Icon("\uE8B0"), "Select"),
            };
            StatusTool.Content = icon;
            AutomationProperties.SetName(StatusTool, name);
            ToolTipService.SetToolTip(StatusTool, name);
        }

        // (An A in a box, as on the ribbon's button.)
        private Grid TextBoxIcon()
        {
            var box = new Rectangle { StrokeThickness = 1.1, RadiusX = 2, RadiusY = 2 };
            box.SetBinding(Shape.StrokeProperty, new Binding { Source = StatusTool, Path = new PropertyPath(nameof(Control.Foreground)) });
            var letter = new TextBlock { Text = "A", FontSize = 10, LineHeight = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            return new Grid { Width = 16, Height = 16, Children = { box, letter } };
        }

        #endregion

        #region Pointer and selection

        private void Document_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!IsStatusBarShown) return;
            _pointerInView = e.GetCurrentPoint(PdfScrollViewer).Position;
            UpdateStatusPointer();
            // (What's selected is being dragged, or was just let go.)
            if (_ink?.SelectionLayer is { } layer && layer.SelectionDrag != _selectionDrag) ShowSelectedArea(layer);
        }

        /// <summary>Where the pointer is on the page under it: nothing while it's over none.</summary>
        private void UpdateStatusPointer()
        {
            if (!IsStatusBarShown) return;
            StatusPointerText.Text = _pointerInView is Point at && PlaceOnPage(at) is Point place ? $"{Pixels(place.X)}, {Pixels(place.Y)} px" : string.Empty;
        }

        private Point? PlaceOnPage(Point inView)
        {
            if (_documentPages.Count == 0) return null;
            var at = PdfScrollViewer.TransformToVisual(PdfPagesPanel).TransformPoint(inView);
            Point? On(int index)
            {
                var page = _documentPages[index];
                var corner = page.Card.ActualOffset;
                // (Inside the card's border.)
                double x = at.X - corner.X - 1, y = at.Y - corner.Y - 1;
                return x >= 0 && y >= 0 && x <= page.Size.Width && y <= page.Size.Height ? new Point(x, y) : null;
            }
            if (_pointerPage < _documentPages.Count && On(_pointerPage) is Point same) return same;
            for (var i = 0; i < _documentPages.Count; i++)
            {
                if (On(i) is not Point place) continue;
                _pointerPage = i;
                return place;
            }
            return null;
        }

        /// <summary>The left, top, right and bottom of what's selected, on its page.</summary>
        private void UpdateStatusSelection()
        {
            if (!IsStatusBarShown) return;
            var layer = _ink?.SelectionLayer;
            StatusSelection.Visibility = layer == null ? Visibility.Collapsed : Visibility.Visible;
            if (layer == null) return;
            _selectedArea = layer.SelectedArea();
            ShowSelectedArea(layer);
        }

        private void ShowSelectedArea(PageInkLayer layer)
        {
            _selectionDrag = layer.SelectionDrag;
            double x = _selectedArea.X + _selectionDrag.X, y = _selectedArea.Y + _selectionDrag.Y;
            StatusSelectionText.Text = $"{Pixels(x)}, {Pixels(y)} \u2013 {Pixels(x + _selectedArea.Width)}, {Pixels(y + _selectedArea.Height)} px";
        }

        private static string Pixels(double at) => ((int)Math.Round(at)).ToString(CultureInfo.CurrentCulture);

        #endregion

        #region Zoom

        /// <summary>Shows the zoom, on the View tab and the status bar.</summary>
        private void UpdateZoomControls()
        {
            var zoom = PdfScrollViewer.ZoomFactor;
            var text = FormatZoom(zoom);
            _shownZoom = zoom;
            _updatingZoom = true;
            foreach (var box in ZoomBoxes)
            {
                box.SelectedItem = box.Items.OfType<string>().FirstOrDefault(i => i == text);
                if (box.Text != text) box.Text = text;
            }
            if (!_slidingZoom) StatusZoomSlider.Value = Math.Log2(zoom);
            _updatingZoom = false;
            ZoomInButton.IsEnabled = StatusZoomInButton.IsEnabled = zoom < PdfScrollViewer.MaxZoomFactor - 0.001f;
            ZoomOutButton.IsEnabled = StatusZoomOutButton.IsEnabled = zoom > PdfScrollViewer.MinZoomFactor + 0.001f;
        }

        private void ZoomBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_updatingZoom && ((ComboBox)sender).SelectedItem is string percent) ZoomToTyped(percent);
        }

        private void ZoomBox_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
        {
            args.Handled = true;
            // (Left as it was: the pages stay fitted, if they are.)
            if (args.Text == FormatZoom(PdfScrollViewer.ZoomFactor)) return;
            // (It's put back as it was if it's not a zoom.)
            if (ZoomToTyped(args.Text) is not float zoom) UpdateZoomControls();
            else sender.Text = FormatZoom(zoom);
        }

        // (Left with a level that isn't in its list, the box empties itself: it's filled in again after.)
        private void ZoomBox_LostFocus(object sender, RoutedEventArgs e) => DispatcherQueue.TryEnqueue(UpdateZoomControls);

        private void StatusZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_updatingZoom) return;
            _fitMode = FitMode.None;
            ZoomTo(ClampZoom(Math.Pow(2, e.NewValue)), disableAnimation: true);
        }

        /// <summary>
        /// The zoom slider goes by doublings, so 100% is its middle and each step along it looks as big: this says what zoom it's at.
        /// </summary>
        private sealed partial class ZoomSliderConverter : IValueConverter
        {
            public object Convert(object value, Type targetType, object parameter, string language) =>
                FormatZoom((float)Math.Pow(2, System.Convert.ToDouble(value, CultureInfo.InvariantCulture)));

            public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
        }

        #endregion
    }
}
