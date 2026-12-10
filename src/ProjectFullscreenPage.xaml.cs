using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Sheet_Music_App.Storage;
using Sheet_Music_App.Models;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using WinPdf = global::Windows.Data.Pdf;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using System.IO;

namespace Sheet_Music_App
{
    public sealed partial class ProjectFullscreenPage : Page
    {
        private LocalFolderStorage? _storage;
        private Guid? _projectId;

        private const float ZoomStep = 1.25f;
        // Match PdfPagesPanel.Padding in the XAML: 24 on the left and right, 24 at the bottom only
        // (no top padding, so the first page sits right under the ribbon).
        private const double PagesHorizontalPadding = 48;
        private const double PagesVerticalPadding = 24;

        private enum FitMode { None, Width, Height }

        private double _widestPageWidth;
        private double _tallestPageHeight;
        private FitMode _fitMode = FitMode.Width;

        private enum RibbonDisplayMode { AlwaysShow, TabsOnly }

        private RibbonDisplayMode _ribbonDisplayMode = RibbonDisplayMode.AlwaysShow;
        private Microsoft.UI.Xaml.Controls.SelectorBarItem? _lastSelectedTab;

        // The project's pieces in order, and the first page of each. Every page is laid out (blank, its size) before
        // any is rendered, so a piece is here from the start unless it has no PDF that can be read.
        private readonly List<Piece> _pieces = new();
        private readonly Dictionary<Piece, FrameworkElement> _pieceFirstPages = new();

        // Every page, in the same order as PdfPagesPanel.Children, and what renders them as they're looked at.
        private readonly List<DocumentPage> _documentPages = new();
        private PageRenderer? _renderer;
        // Scrolling to a jump's target: the renderer is already on its pages, so the pages scrolled past on the way
        // aren't asked for.
        private bool _scrollingToTarget;
        // Navigated away from (perhaps while the pages were still being laid out): nothing more to render.
        private bool _closed;

        public ProjectFullscreenPage()
        {
            this.InitializeComponent();
            AddZoomKeyboardAccelerators();

            // Ctrl+F1 toggles the ribbon display mode, as in Word.
            AddAccelerator(VirtualKey.F1, ToggleRibbonDisplayMode);

            // handledEventsToo: the document ScrollViewer marks pointer events handled.
            AddHandler(PointerPressedEvent, new PointerEventHandler(Page_PointerPressed), true);
            KeyDown += Page_KeyDown;
            PresentViewControl.ExitRequested += PresentView_ExitRequested;
            PresentViewControl.CurrentPageChanged += (_, _) => FocusRendererOnPresentedPages();

            SetRibbonDisplayMode(LoadRibbonDisplayMode(), save: false);
        }

        private void RibbonSelector_SelectionChanged(Microsoft.UI.Xaml.Controls.SelectorBar sender, Microsoft.UI.Xaml.Controls.SelectorBarSelectionChangedEventArgs? args)
        {
            // Use the sender.SelectedItem (new selection) rather than IsSelected flags which may reflect previous state
            var selectedItem = sender?.SelectedItem as Microsoft.UI.Xaml.Controls.SelectorBarItem;

            DrawRibbon.Visibility = object.ReferenceEquals(selectedItem, DrawItem) ? Visibility.Visible : Visibility.Collapsed;
            InsertRibbon.Visibility = object.ReferenceEquals(selectedItem, InsertItem) ? Visibility.Visible : Visibility.Collapsed;
            ViewRibbon.Visibility = object.ReferenceEquals(selectedItem, ViewItem) ? Visibility.Visible : Visibility.Collapsed;

            if (selectedItem != null)
            {
                _lastSelectedTab = selectedItem;

                // In "Show tabs only" mode no tab is selected while the ribbon is closed,
                // so selecting one (click, touch or keyboard) is what opens it.
                ShowRibbonOverlay();
            }
        }

        #region Ribbon display options

        private static RibbonDisplayMode LoadRibbonDisplayMode() =>
            AppSettings.Current.RibbonDisplayMode == nameof(RibbonDisplayMode.TabsOnly)
                ? RibbonDisplayMode.TabsOnly
                : RibbonDisplayMode.AlwaysShow;

        private void SetRibbonDisplayMode(RibbonDisplayMode mode, bool save)
        {
            _ribbonDisplayMode = mode;
            AlwaysShowRibbonItem.IsChecked = mode == RibbonDisplayMode.AlwaysShow;
            ShowTabsOnlyItem.IsChecked = mode == RibbonDisplayMode.TabsOnly;

            if (mode == RibbonDisplayMode.AlwaysShow)
            {
                // Docked in its own row: the document starts below it.
                Grid.SetRow(RibbonHost, 1);
                RibbonHost.Visibility = Visibility.Visible;

                // A docked ribbon always shows a tab: bring back the last one used.
                RibbonSelectorBar.SelectedItem ??= _lastSelectedTab ?? DrawItem;
            }
            else
            {
                // Floats over the top of the document while open, so opening it doesn't move the music.
                Grid.SetRow(RibbonHost, 2);
                RibbonHost.Visibility = Visibility.Collapsed;

                // Closed ribbon: no tab is selected, so no tab shows the selection indicator.
                RibbonSelectorBar.SelectedItem = null;
            }
            UpdateDocumentClip();

            if (save)
            {
                AppSettings.Current.RibbonDisplayMode = mode.ToString();
                AppSettings.Current.Save();
            }
        }

        private void ToggleRibbonDisplayMode() =>
            SetRibbonDisplayMode(_ribbonDisplayMode == RibbonDisplayMode.AlwaysShow ? RibbonDisplayMode.TabsOnly : RibbonDisplayMode.AlwaysShow, save: true);

        private void AlwaysShowRibbonItem_Click(object sender, RoutedEventArgs e) =>
            SetRibbonDisplayMode(RibbonDisplayMode.AlwaysShow, save: true);

        private void ShowTabsOnlyItem_Click(object sender, RoutedEventArgs e) =>
            SetRibbonDisplayMode(RibbonDisplayMode.TabsOnly, save: true);

        private bool IsRibbonOverlayOpen =>
            _ribbonDisplayMode == RibbonDisplayMode.TabsOnly && RibbonHost.Visibility == Visibility.Visible;

        private void ShowRibbonOverlay()
        {
            if (_ribbonDisplayMode == RibbonDisplayMode.TabsOnly)
            {
                RibbonHost.Visibility = Visibility.Visible;
                UpdateDocumentClip();
            }
        }

        private void HideRibbonOverlay()
        {
            if (_ribbonDisplayMode == RibbonDisplayMode.TabsOnly)
            {
                RibbonHost.Visibility = Visibility.Collapsed;
                RibbonSelectorBar.SelectedItem = null;
                UpdateDocumentClip();
            }
        }

        /// <summary>
        /// While the ribbon floats over the document, stop drawing the document under it, so the
        /// window's Mica shows behind the ribbon just as it does behind the tabs. The music doesn't
        /// move; the strip under the ribbon is simply hidden, as it would be under an opaque panel.
        /// </summary>
        private void UpdateDocumentClip()
        {
            if (!IsRibbonOverlayOpen)
            {
                PdfScrollViewer.Clip = null;
                return;
            }

            // Both start at the top of row 2. The ribbon's height is fixed, so it is already known
            // here unless this is the first time it opens; RibbonHost_SizeChanged covers that case.
            var top = Math.Min(RibbonHost.ActualHeight, PdfScrollViewer.ActualHeight);
            PdfScrollViewer.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, top, PdfScrollViewer.ActualWidth, PdfScrollViewer.ActualHeight - top),
            };
        }

        private void RibbonHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDocumentClip();


        private void Page_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // Clicking anywhere other than the ribbon or its tabs closes the floating ribbon.
            // (The display options menu is a popup outside this tree, so it doesn't count as clicking off.)
            if (!IsRibbonOverlayOpen) return;

            var source = e.OriginalSource as DependencyObject;
            if (IsWithin(source, RibbonHost) || IsWithin(source, RibbonSelectorBar)) return;

            HideRibbonOverlay();
        }

        private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape && IsRibbonOverlayOpen)
            {
                HideRibbonOverlay();
                e.Handled = true;
            }
        }

        private static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
        {
            while (element != null)
            {
                if (ReferenceEquals(element, ancestor)) return true;
                element = VisualTreeHelper.GetParent(element);
            }
            return false;
        }

        #endregion


        private async void FileSaveMenuItem_Click(object sender, RoutedEventArgs e)
        {
            // (RequestedTheme: a dialog isn't inside the page, so without it it keeps the system's theme, not the app's.)
            var dlg = new ContentDialog { Title = "Save", Content = "Save not implemented.", CloseButtonText = "OK", RequestedTheme = ActualTheme };
            if (this.XamlRoot != null) dlg.XamlRoot = this.XamlRoot;
            await dlg.ShowAsync();
        }

        private void FileCloseMenuItem_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Current?.CloseProjectFullscreen();
        }

        #region Present view

        private void PresentButton_Click(object sender, RoutedEventArgs e) => EnterPresentView();

        /// <summary>Shows the page being read (the one under the middle of the view) full screen.</summary>
        private void EnterPresentView()
        {
            // Nothing to present without pages.
            if (_documentPages.Count == 0 || PresentViewControl.Visibility == Visibility.Visible) return;

            var startPage = GetCurrentPage() is FrameworkElement page ? PdfPagesPanel.Children.IndexOf(page) : 0;
            HideRibbonOverlay();
            MainWindow.Current?.EnterPresentMode();

            // Hide the editor: it would cover the Mica behind the page, and the Present button would
            // otherwise keep keyboard focus (so Space or Enter would "press" it again behind the view).
            EditorView.Visibility = Visibility.Collapsed;
            // It asks for each page as it's turned to (null while it's still rendering; RefreshPage says when it's in).
            PresentViewControl.Show(
                _documentPages.Count,
                i => _documentPages[i].Bitmap,
                i => _documentPages[i].Bitmap == null && !_documentPages[i].Failed,
                Math.Max(0, startPage));
            PresentViewControl.Visibility = Visibility.Visible;
            FocusRendererOnPresentedPages();

            // Focus keeps Tab inside the view. (The page-turn keys work without it.) A just-shown
            // element can refuse focus until it has been laid out, so try again once it has.
            if (!PresentViewControl.Focus(FocusState.Programmatic))
            {
                DispatcherQueue.TryEnqueue(() => PresentViewControl.Focus(FocusState.Programmatic));
            }
        }

        private void PresentView_ExitRequested(object? sender, EventArgs e)
        {
            var page = PresentViewControl.CurrentPage;
            PresentViewControl.Visibility = Visibility.Collapsed;
            PresentViewControl.Clear();
            EditorView.Visibility = Visibility.Visible;
            MainWindow.Current?.ExitPresentMode();

            // Come back to the page that was being presented, at the top of the view. Lay out at the
            // restored window size first, so a fit-to-width or fit-to-height zoom is worked out for the
            // size the document now has.
            UpdateLayout();
            if (page < PdfPagesPanel.Children.Count && PdfPagesPanel.Children[page] is FrameworkElement pageElement)
            {
                var zoom = GetFitZoomFactor(_fitMode) ?? PdfScrollViewer.ZoomFactor;
                var offset = Math.Clamp(pageElement.ActualOffset.Y * zoom, 0, PdfScrollViewer.ScrollableHeight);
                FocusRenderer(offset);
                PdfScrollViewer.ChangeView(null, offset, zoom, disableAnimation: true);
            }
            PresentButton.Focus(FocusState.Programmatic);
        }

        /// <summary>While presenting: the page being read, and the next for a half turn.</summary>
        private void FocusRendererOnPresentedPages()
        {
            if (PresentViewControl.Visibility != Visibility.Visible) return;
            var page = PresentViewControl.CurrentPage;
            _renderer?.Focus(page, page + 1);
        }

        private void Renderer_PageShown(int index)
        {
            if (PresentViewControl.Visibility == Visibility.Visible) PresentViewControl.RefreshPage(index);
        }

        #endregion

        #region Zoom

        private void AddZoomKeyboardAccelerators()
        {
            // Ctrl + '=' / numpad '+' zooms in, Ctrl + '-' / numpad '-' zooms out, Ctrl + 0 fits to width.
            // (Ctrl + mouse wheel, pinch and touchpad gestures are handled natively by the ScrollViewer.)
            AddAccelerator((VirtualKey)187, () => ZoomBy(ZoomStep));       // VK_OEM_PLUS
            AddAccelerator(VirtualKey.Add, () => ZoomBy(ZoomStep));
            AddAccelerator((VirtualKey)189, () => ZoomBy(1 / ZoomStep));   // VK_OEM_MINUS
            AddAccelerator(VirtualKey.Subtract, () => ZoomBy(1 / ZoomStep));
            AddAccelerator(VirtualKey.Number0, () => ApplyFit(FitMode.Width));
            AddAccelerator(VirtualKey.NumberPad0, () => ApplyFit(FitMode.Width));
        }

        private void AddAccelerator(VirtualKey key, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
            accelerator.Invoked += (_, args) =>
            {
                action();
                args.Handled = true;
            };
            KeyboardAccelerators.Add(accelerator);
        }

        private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomBy(ZoomStep);

        private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomBy(1 / ZoomStep);

        private void FitWidthButton_Click(object sender, RoutedEventArgs e) => ApplyFit(FitMode.Width);

        private void FitHeightButton_Click(object sender, RoutedEventArgs e) => ApplyFit(FitMode.Height);

        /// <summary>Multiplies the current zoom factor, keeping the centre of the viewport in place.</summary>
        private void ZoomBy(float multiplier)
        {
            _fitMode = FitMode.None;
            ZoomTo(ClampZoom(PdfScrollViewer.ZoomFactor * multiplier), disableAnimation: false);
        }

        private float ClampZoom(double zoom) =>
            (float)Math.Clamp(zoom, PdfScrollViewer.MinZoomFactor, PdfScrollViewer.MaxZoomFactor);

        private void ApplyFit(FitMode mode)
        {
            _fitMode = mode;
            if (GetFitZoomFactor(mode) is not float zoom) return;

            if (mode == FitMode.Height && GetCurrentPage() is FrameworkElement page)
            {
                // Centre the page the user is currently reading so the whole page is on screen.
                var horizontal = Math.Max(0, (PdfPagesPanel.ActualWidth * zoom - PdfScrollViewer.ViewportWidth) / 2);
                var vertical = Math.Max(0, (page.ActualOffset.Y + page.ActualHeight / 2) * zoom - PdfScrollViewer.ViewportHeight / 2);
                PdfScrollViewer.ChangeView(horizontal, vertical, zoom, disableAnimation: true);
            }
            else
            {
                ZoomTo(zoom, disableAnimation: true);
            }
        }

        private float? GetFitZoomFactor(FitMode mode)
        {
            double viewport, content;
            switch (mode)
            {
                case FitMode.Width:
                    viewport = PdfScrollViewer.ViewportWidth;
                    content = _widestPageWidth + PagesHorizontalPadding;
                    break;
                case FitMode.Height:
                    viewport = PdfScrollViewer.ViewportHeight;
                    content = _tallestPageHeight + PagesVerticalPadding;
                    break;
                default:
                    return null;
            }

            // No pages measured yet (only padding) means there's nothing to fit.
            if (viewport <= 0 || _widestPageWidth <= 0 || _tallestPageHeight <= 0) return null;
            return ClampZoom(viewport / content);
        }

        /// <summary>The page under the vertical centre of the viewport.</summary>
        private FrameworkElement? GetCurrentPage()
        {
            var centreY = (PdfScrollViewer.VerticalOffset + PdfScrollViewer.ViewportHeight / 2) / PdfScrollViewer.ZoomFactor;
            FrameworkElement? last = null;
            foreach (var child in PdfPagesPanel.Children)
            {
                if (child is not FrameworkElement page) continue;
                if (centreY < page.ActualOffset.Y + page.ActualHeight + PdfPagesPanel.Spacing) return page;
                last = page;
            }
            return last;
        }

        private void ZoomTo(float targetZoom, bool disableAnimation)
        {
            var ratio = targetZoom / PdfScrollViewer.ZoomFactor;

            // Offsets are in zoomed coordinates; scale them so the viewport centre stays anchored.
            var halfWidth = PdfScrollViewer.ViewportWidth / 2;
            var halfHeight = PdfScrollViewer.ViewportHeight / 2;
            var horizontal = Math.Max(0, (PdfScrollViewer.HorizontalOffset + halfWidth) * ratio - halfWidth);
            var vertical = Math.Max(0, (PdfScrollViewer.VerticalOffset + halfHeight) * ratio - halfHeight);

            PdfScrollViewer.ChangeView(horizontal, vertical, targetZoom, disableAnimation);
        }

        private static string FormatZoom(float zoom) => $"{Math.Round(zoom * 100)}%";

        private void PdfScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            var zoom = PdfScrollViewer.ZoomFactor;

            // Don't overwrite what the user is typing.
            if (ZoomLevelBox.FocusState == FocusState.Unfocused)
            {
                ZoomLevelBox.Text = FormatZoom(zoom);
            }
            ZoomInButton.IsEnabled = zoom < PdfScrollViewer.MaxZoomFactor - 0.001f;
            ZoomOutButton.IsEnabled = zoom > PdfScrollViewer.MinZoomFactor + 0.001f;

            // A pinch or Ctrl+wheel zoom by the user leaves fit mode.
            if (!e.IsIntermediate && GetFitZoomFactor(_fitMode) is float fitZoom && Math.Abs(zoom - fitZoom) > 0.005f)
            {
                _fitMode = FitMode.None;
            }

            // The renderer follows the view, except on the way to a jump's target (until it's there).
            if (_scrollingToTarget)
            {
                if (e.IsIntermediate) return;
                _scrollingToTarget = false;
            }
            if (PresentViewControl.Visibility != Visibility.Visible) FocusRenderer(PdfScrollViewer.VerticalOffset);
        }

        /// <summary>Has the renderer work on the pages in view with the document scrolled this far (zoomed DIPs).</summary>
        private void FocusRenderer(double verticalOffset)
        {
            if (_renderer == null || _documentPages.Count == 0) return;
            var zoom = PdfScrollViewer.ZoomFactor;
            var top = verticalOffset / zoom;
            var bottom = (verticalOffset + PdfScrollViewer.ViewportHeight) / zoom;

            // The first page whose bottom is below the top of the view (the pages are in order, so a binary search).
            int low = 0, high = _documentPages.Count - 1;
            while (low < high)
            {
                var mid = (low + high) / 2;
                var card = _documentPages[mid].Card;
                if (card.ActualOffset.Y + card.ActualHeight < top) low = mid + 1;
                else high = mid;
            }
            var last = low;
            while (last + 1 < _documentPages.Count && _documentPages[last + 1].Card.ActualOffset.Y <= bottom) last++;
            _renderer.Focus(low, last);
        }

        private void PdfScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDocumentClip();

            // Keep the chosen fit as the window resizes, until the user picks their own zoom.
            if (_fitMode != FitMode.None)
            {
                ApplyFit(_fitMode);
            }
        }

        private void ZoomLevelBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                CommitZoomLevelBox();
                ZoomLevelBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Escape)
            {
                ZoomLevelBox.Text = FormatZoom(PdfScrollViewer.ZoomFactor);
                ZoomLevelBox.SelectAll();
                e.Handled = true;
            }
        }

        private void ZoomLevelBox_LostFocus(object sender, RoutedEventArgs e) => CommitZoomLevelBox();

        /// <summary>Applies a typed zoom level ("150" or "150%"); invalid input reverts to the current zoom.</summary>
        private void CommitZoomLevelBox()
        {
            var text = ZoomLevelBox.Text.Trim().TrimEnd('%').Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var percent) && percent > 0)
            {
                var target = ClampZoom(percent / 100);
                _fitMode = FitMode.None;
                ZoomTo(target, disableAnimation: true);
                ZoomLevelBox.Text = FormatZoom(target);
            }
            else
            {
                ZoomLevelBox.Text = FormatZoom(PdfScrollViewer.ZoomFactor);
            }
        }

        #endregion

        #region Jump

        private void JumpToTopButton_Click(object sender, RoutedEventArgs e) => ScrollToVertical(0);

        private void JumpToBottomButton_Click(object sender, RoutedEventArgs e) => ScrollToVertical(PdfScrollViewer.ScrollableHeight);

        private void JumpToPieceFlyout_Opening(object sender, object e)
        {
            JumpToPieceFlyout.Items.Clear();

            if (_pieces.Count == 0)
            {
                JumpToPieceFlyout.Items.Add(new MenuFlyoutItem { Text = "No pieces", IsEnabled = false });
                return;
            }

            for (int i = 0; i < _pieces.Count; i++)
            {
                var piece = _pieces[i];
                var title = string.IsNullOrWhiteSpace(piece.Title) ? $"Piece {i + 1}" : piece.Title;
                var item = new MenuFlyoutItem
                {
                    Text = title,
                    // (Every page is laid out at once, so only a piece with no PDF that can be read has none.)
                    IsEnabled = _pieceFirstPages.ContainsKey(piece),
                };
                if (!string.IsNullOrWhiteSpace(piece.Composer))
                {
                    // Composer in smaller text under the title (the template reads it from Tag).
                    // Pieces without one keep the default single-line item.
                    item.Tag = piece.Composer.Trim();
                    item.Template = (ControlTemplate)Resources["MenuFlyoutItemWithSubtitleTemplate"];
                    AutomationProperties.SetName(item, $"{title}, {piece.Composer.Trim()}");
                }
                item.Click += (_, _) => JumpToPiece(piece);
                JumpToPieceFlyout.Items.Add(item);
            }
        }

        private void JumpToPiece(Piece piece)
        {
            if (!_pieceFirstPages.TryGetValue(piece, out var firstPage)) return;

            // Page offsets are unzoomed, relative to the pages panel (which has no top padding);
            // scroll offsets are zoomed. Line the top of the piece up with the top of the viewport.
            ScrollToVertical(firstPage.ActualOffset.Y * PdfScrollViewer.ZoomFactor);
        }

        private void ScrollToVertical(double offset)
        {
            var clamped = Math.Clamp(offset, 0, PdfScrollViewer.ScrollableHeight);
            // Render where it's going first, not the pages it scrolls past. (If it's there already, there'll be no
            // scrolling to wait for.)
            FocusRenderer(clamped);
            _scrollingToTarget = Math.Abs(clamped - PdfScrollViewer.VerticalOffset) > 1;
            PdfScrollViewer.ChangeView(null, clamped, null, disableAnimation: false);

            // In "Show tabs only" mode the open ribbon covers the top of the document,
            // which is exactly where a jump lands, so close it.
            HideRibbonOverlay();
        }

        #endregion

        protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _closed = true;
            _renderer?.Stop();
        }

        protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _closed = false;
            if (e.Parameter is string idStr && Guid.TryParse(idStr, out var id))
            {
                _projectId = id;
                _ = LoadProjectAsync(id);
            }
        }

        private async Task LoadProjectAsync(Guid id)
        {
            try
            {
                _storage = AppSettings.Current.CreateProjectStorage();

                var proj = await _storage.LoadProjectAsync(id);
                if (proj != null)
                {
                    FullscreenTitle.Text = proj.Name;
                    await RecordOpenedAsync(proj);
                }
                else
                {
                    FullscreenTitle.Text = "Project not found";
                }
                // After loading basic project info, load and render PDF pages
                if (proj != null)
                {
                    await LoadAndRenderPdfPagesAsync(proj);
                }
            }
            catch
            {
                FullscreenTitle.Text = "Error loading project";
            }
        }

        /// <summary>Saves when the project was opened, for the project page's "Opened" date.</summary>
        private async Task RecordOpenedAsync(Project proj)
        {
            proj.LastOpened = DateTime.UtcNow;
            try
            {
                await _storage!.SaveProjectAsync(proj);
            }
            catch (Exception ex)
            {
                // Not worth interrupting the music for.
                System.Diagnostics.Debug.WriteLine($"Couldn't record that project {proj.Id} was opened: {ex}");
            }
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Current?.CloseProjectFullscreen();
        }

        private async Task LoadAndRenderPdfPagesAsync(Project proj)
        {
            _renderer?.Stop();
            _renderer = null;
            PdfPagesPanel.Children.Clear();
            _widestPageWidth = 0;
            _tallestPageHeight = 0;
            _fitMode = FitMode.Width;
            _pieces.Clear();
            // Hidden pieces aren't shown (or listed to jump to).
            _pieces.AddRange(proj.Pieces.Where(p => !p.IsHidden));
            _pieceFirstPages.Clear();
            _documentPages.Clear();

            if (_storage == null) return;

            ShowLoadingIndicator(true);
            try
            {
                await LayOutPagesAsync(proj, _storage);
            }
            finally
            {
                ShowLoadingIndicator(false);
            }
            if (_closed || _documentPages.Count == 0) return;

            // Every page has its place once laid out: fit them, then render what's in view (ViewChanged keeps the
            // renderer following the view from then on).
            UpdateLayout();
            _renderer = new PageRenderer(_documentPages);
            _renderer.PageShown += Renderer_PageShown;
            ApplyFit(_fitMode);
            FocusRenderer(PdfScrollViewer.VerticalOffset);
            _renderer.Start();
        }

        private void ShowLoadingIndicator(bool show)
        {
            // Toggle Visibility as well as IsActive: an inactive ProgressRing plays a fade-out,
            // which left it lingering over the document after loading finished.
            LoadingRing.IsActive = show;
            LoadingRing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Lays out every page the project shows, blank and its size, before any is rendered: the pieces that aren't
        /// hidden, in order, and of each PDF the pages its range keeps (all, if it isn't trimmed). Present mode shows
        /// the same pages. Reading a PDF's pages and their sizes is quick; it's rendering them that takes time.
        /// </summary>
        private async Task LayOutPagesAsync(Project proj, LocalFolderStorage storage)
        {
            var projectFolder = storage.GetProjectFolderPath(proj);
            var pdfsFolder = Path.Combine(projectFolder, "pdfs");
            if (!Directory.Exists(pdfsFolder)) return;

            // Open them all at once, then lay them out in order.
            var pdfs = _pieces
                .SelectMany(piece => piece.Pdfs.Select(pdf => (Piece: piece, Meta: pdf, Opening: OpenPdfAsync(Path.Combine(pdfsFolder, pdf.FileName)))))
                .ToList();
            foreach (var (piece, meta, opening) in pdfs)
            {
                if (await opening is not WinPdf.PdfDocument pdfDoc || pdfDoc.PageCount == 0) continue;
                try
                {
                    foreach (var i in PageRanges.PageIndexesToShow(meta.PageRange, (int)pdfDoc.PageCount))
                    {
                        var page = CreateDocumentPage(pdfDoc, (uint)i, piece);
                        PdfPagesPanel.Children.Add(page.Card);
                        _documentPages.Add(page);
                        _pieceFirstPages.TryAdd(piece, page.Card);
                    }
                }
                catch (Exception ex)
                {
                    // A damaged PDF: the rest of the project still opens.
                    System.Diagnostics.Debug.WriteLine($"Couldn't lay out {meta.FileName}: {ex}");
                }
            }
        }

        /// <summary>A PDF, or null if it's missing or can't be read.</summary>
        private static async Task<WinPdf.PdfDocument?> OpenPdfAsync(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                return await WinPdf.PdfDocument.LoadFromFileAsync(file);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Couldn't open {path}: {ex}");
                return null;
            }
        }

        /// <summary>A page's place in the document: a blank white page its size, for the renderer to fill in.</summary>
        private DocumentPage CreateDocumentPage(WinPdf.PdfDocument pdfDoc, uint pageIndex, Piece piece)
        {
            Windows.Foundation.Size size;
            using (var pdfPage = pdfDoc.GetPage(pageIndex)) size = pdfPage.Size;

            // A fixed DIP size keeps the layout stable; the ScrollViewer's zoom handles scaling.
            var image = new Image
            {
                Stretch = Stretch.Uniform,
                Width = size.Width,
                Height = size.Height,
            };
            AutomationProperties.SetName(image, string.IsNullOrEmpty(piece.Title)
                ? $"Page {pageIndex + 1}"
                : $"{piece.Title}, page {pageIndex + 1}");
            // While the page is wanted but not in yet.
            var loadingRing = new ProgressRing
            {
                Width = 32,
                Height = 32,
                IsActive = false,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // Page cards add a 1px border on each side.
            _widestPageWidth = Math.Max(_widestPageWidth, size.Width);
            _tallestPageHeight = Math.Max(_tallestPageHeight, size.Height + 2);

            var card = new Border
            {
                Child = new Grid { Children = { image, loadingRing } },
                // Sheet music is printed on white regardless of the app theme (so the ring takes the light theme's
                // colours too).
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                RequestedTheme = ElementTheme.Light,
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            return new DocumentPage(pdfDoc, pageIndex, piece, size, card, image, loadingRing);
        }
    }
}
