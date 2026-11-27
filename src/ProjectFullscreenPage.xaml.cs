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

        // Pages are rasterized above their natural size so they stay crisp when zoomed in.
        private const double RenderScale = 2.0;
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

        // The project's pieces in order, and the first rendered page of each (filled in as pages stream in).
        // A piece with no page here yet is still loading or has no PDF.
        private readonly List<Piece> _pieces = new();
        private readonly Dictionary<Piece, FrameworkElement> _pieceFirstPages = new();

        // Each rendered page's image, in the same order as PdfPagesPanel.Children. The present view
        // shows these; it keeps the same list, so pages that load while presenting are there too.
        private readonly List<ImageSource> _pageImages = new();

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
            // Nothing to present until the first page has rendered.
            if (_pageImages.Count == 0 || PresentViewControl.Visibility == Visibility.Visible) return;

            var startPage = GetCurrentPage() is FrameworkElement page ? PdfPagesPanel.Children.IndexOf(page) : 0;
            HideRibbonOverlay();
            MainWindow.Current?.EnterPresentMode();

            // Hide the editor: it would cover the Mica behind the page, and the Present button would
            // otherwise keep keyboard focus (so Space or Enter would "press" it again behind the view).
            EditorView.Visibility = Visibility.Collapsed;
            PresentViewControl.Show(_pageImages, Math.Max(0, startPage));
            PresentViewControl.Visibility = Visibility.Visible;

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
            EditorView.Visibility = Visibility.Visible;
            MainWindow.Current?.ExitPresentMode();

            // Come back to the page that was being presented, at the top of the view. Lay out at the
            // restored window size first, so a fit-to-width or fit-to-height zoom is worked out for the
            // size the document now has.
            UpdateLayout();
            if (page < PdfPagesPanel.Children.Count && PdfPagesPanel.Children[page] is FrameworkElement pageElement)
            {
                var zoom = GetFitZoomFactor(_fitMode) ?? PdfScrollViewer.ZoomFactor;
                PdfScrollViewer.ChangeView(null, pageElement.ActualOffset.Y * zoom, zoom, disableAnimation: true);
            }
            PresentButton.Focus(FocusState.Programmatic);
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

        // While pages are still streaming in, this is the end of what has loaded so far.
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
                    // Nothing to scroll to until the piece's first page has rendered.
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
            PdfScrollViewer.ChangeView(null, clamped, null, disableAnimation: false);

            // In "Show tabs only" mode the open ribbon covers the top of the document,
            // which is exactly where a jump lands, so close it.
            HideRibbonOverlay();
        }

        #endregion

        protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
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
            PdfPagesPanel.Children.Clear();
            _widestPageWidth = 0;
            _tallestPageHeight = 0;
            _fitMode = FitMode.Width;
            _pieces.Clear();
            // Hidden pieces aren't shown (or listed to jump to).
            _pieces.AddRange(proj.Pieces.Where(p => !p.IsHidden));
            _pieceFirstPages.Clear();
            _pageImages.Clear();

            if (_storage == null) return;

            ShowLoadingIndicator(true);
            try
            {
                await RenderPdfPagesAsync(proj, _storage);
            }
            finally
            {
                ShowLoadingIndicator(false);
            }
        }

        private void ShowLoadingIndicator(bool show)
        {
            // Toggle Visibility as well as IsActive: an inactive ProgressRing plays a fade-out,
            // which left it lingering over the document after loading finished.
            LoadingRing.IsActive = show;
            LoadingRing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task RenderPdfPagesAsync(Project proj, LocalFolderStorage storage)
        {
            var projectFolder = storage.GetProjectFolderPath(proj);
            var pdfsFolder = Path.Combine(projectFolder, "pdfs");
            if (!Directory.Exists(pdfsFolder)) return;

            // Render the pieces that aren't hidden in order, and the pages of each PDF its range keeps (all, if it
            // isn't trimmed). Present mode shows the same pages.
            foreach (var piece in _pieces)
            {
                foreach (var pdfMeta in piece.Pdfs)
                {
                    var filePath = Path.Combine(pdfsFolder, pdfMeta.FileName);
                    if (!File.Exists(filePath)) continue;

                    try
                    {
                        var storageFile = await StorageFile.GetFileFromPathAsync(filePath);
                        var pdfDoc = await WinPdf.PdfDocument.LoadFromFileAsync(storageFile);
                        foreach (var i in PageRanges.PageIndexesToShow(pdfMeta.PageRange, (int)pdfDoc.PageCount))
                        {
                            var (pageElement, pageImage) = await RenderPageAsync(pdfDoc, (uint)i, piece.Title);
                            PdfPagesPanel.Children.Add(pageElement);
                            _pageImages.Add(pageImage);
                            _pieceFirstPages.TryAdd(piece, pageElement);

                            // The music is visible once the first page is in; later pages keep streaming in behind it.
                            if (PdfPagesPanel.Children.Count == 1) ShowLoadingIndicator(false);
                        }
                    }
                    catch
                    {
                        // ignore rendering errors for individual files
                    }
                }
            }
        }

        /// <returns>The page's card for the document, and its rendered image (shared with the present view).</returns>
        private async Task<(FrameworkElement Card, ImageSource Image)> RenderPageAsync(WinPdf.PdfDocument pdfDoc, uint pageIndex, string pieceTitle)
        {
            using var page = pdfDoc.GetPage(pageIndex);
            using var ras = new InMemoryRandomAccessStream();

            // PdfPage.Size is in DIPs; render at a higher pixel density so zooming stays sharp.
            var pageWidth = page.Size.Width;
            var pageHeight = page.Size.Height;
            var options = new WinPdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Round(pageWidth * RenderScale),
                DestinationHeight = (uint)Math.Round(pageHeight * RenderScale),
            };
            await page.RenderToStreamAsync(ras, options);
            ras.Seek(0);

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(ras);

            // A fixed DIP size keeps the layout stable; the ScrollViewer's zoom handles scaling.
            var img = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                Width = pageWidth,
                Height = pageHeight,
            };
            AutomationProperties.SetName(img, string.IsNullOrEmpty(pieceTitle)
                ? $"Page {pageIndex + 1}"
                : $"{pieceTitle}, page {pageIndex + 1}");

            // Page cards add a 1px border on each side.
            var cardHeight = pageHeight + 2;
            if (pageWidth > _widestPageWidth || cardHeight > _tallestPageHeight)
            {
                _widestPageWidth = Math.Max(_widestPageWidth, pageWidth);
                _tallestPageHeight = Math.Max(_tallestPageHeight, cardHeight);
                if (_fitMode != FitMode.None)
                {
                    // Wait for layout so the new page has a size and position.
                    DispatcherQueue.TryEnqueue(() => ApplyFit(_fitMode));
                }
            }

            var card = new Border
            {
                Child = img,
                // Sheet music is printed on white regardless of the app theme.
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            return (card, bitmap);
        }
    }
}
