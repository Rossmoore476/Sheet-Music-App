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
using Microsoft.UI.Xaml.Media.Animation;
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
            // Ctrl+P prints (File > Print).
            AddAccelerator(VirtualKey.P, () => _ = PrintAsync());

            // handledEventsToo: the document ScrollViewer marks pointer events handled.
            AddHandler(PointerPressedEvent, new PointerEventHandler(Page_PointerPressed), true);
            // (handledEventsToo: the tabs handle their own clicks.)
            RibbonSelectorBar.AddHandler(PointerPressedEvent, new PointerEventHandler(RibbonSelectorBar_PointerPressed), true);
            RibbonSelectorBar.AddHandler(TappedEvent, new TappedEventHandler(RibbonSelectorBar_Tapped), true);
            KeyDown += Page_KeyDown;
            PresentViewControl.ExitRequested += PresentView_ExitRequested;
            PresentViewControl.CurrentPageChanged += (_, _) => FocusRendererOnPresentedPages();

            SetRibbonDisplayMode(LoadRibbonDisplayMode(), save: false);
        }

        private void RibbonSelector_SelectionChanged(Microsoft.UI.Xaml.Controls.SelectorBar sender, Microsoft.UI.Xaml.Controls.SelectorBarSelectionChangedEventArgs? args)
        {
            // Use the sender.SelectedItem (new selection) rather than IsSelected flags which may reflect previous state
            var selectedItem = sender?.SelectedItem as Microsoft.UI.Xaml.Controls.SelectorBarItem;

            // No tab: the floating ribbon is closing (or closed). Its commands stay as they are, so it doesn't
            // slide up empty.
            if (selectedItem == null) return;

            // The tab shown until now, if the ribbon is on screen (docked, or open and not closing).
            var shownPanel = IsRibbonShowing ? RibbonPanels.FirstOrDefault(p => p.Visibility == Visibility.Visible) : null;
            var panel = RibbonPanelFor(selectedItem);
            foreach (var p in RibbonPanels) p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;

            _lastSelectedTab = selectedItem;

            // In "Show tabs only" mode no tab is selected while the ribbon is closed,
            // so selecting one (click, touch or keyboard) is what opens it.
            ShowRibbonOverlay();

            // Switched from one tab to another: the new tab's commands ease in from the left, as in Word.
            if (shownPanel != null && panel != null && shownPanel != panel) SlideInTabContent(panel);
        }

        private IEnumerable<FrameworkElement> RibbonPanels => new FrameworkElement[] { DrawRibbon, InsertRibbon, ViewRibbon };

        private FrameworkElement? RibbonPanelFor(Microsoft.UI.Xaml.Controls.SelectorBarItem? tab) =>
            ReferenceEquals(tab, DrawItem) ? DrawRibbon :
            ReferenceEquals(tab, InsertItem) ? InsertRibbon :
            ReferenceEquals(tab, ViewItem) ? ViewRibbon : null;

        // The tab whose ribbon was open when a click on the tabs began (see RibbonSelectorBar_PointerPressed).
        private Microsoft.UI.Xaml.Controls.SelectorBarItem? _openTabAtPress;

        /// <summary>
        /// In "Show tabs only", clicking the tab whose ribbon is open closes it, as in Word. (The tab bar raises no
        /// event for a click on the tab that's already selected, so the open tab is noted when the click starts.)
        /// </summary>
        private void RibbonSelectorBar_PointerPressed(object sender, PointerRoutedEventArgs e) =>
            _openTabAtPress = IsRibbonOverlayOpen ? RibbonSelectorBar.SelectedItem : null;

        private void RibbonSelectorBar_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var tab = _openTabAtPress;
            _openTabAtPress = null;
            if (tab != null && IsRibbonOverlayOpen && ReferenceEquals(RibbonSelectorBar.SelectedItem, tab)
                && IsWithin(e.OriginalSource as DependencyObject, tab))
            {
                HideRibbonOverlay();
            }
        }

        /// <summary>The keyboard's click, Enter or Space, on the open tab closes its ribbon too.</summary>
        private void RibbonSelectorBar_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space && IsRibbonOverlayOpen
                && RibbonSelectorBar.SelectedItem is { } tab
                && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), tab))
            {
                HideRibbonOverlay();
                e.Handled = true;
            }
        }

        #region Ribbon display options

        private static RibbonDisplayMode LoadRibbonDisplayMode() =>
            AppSettings.Current.RibbonDisplayMode == nameof(RibbonDisplayMode.TabsOnly)
                ? RibbonDisplayMode.TabsOnly
                : RibbonDisplayMode.AlwaysShow;

        private void SetRibbonDisplayMode(RibbonDisplayMode mode, bool save)
        {
            // From the docked ribbon to "Show tabs only" by the user's choice: it slides away, as an open one closes.
            bool slideAway = save && mode == RibbonDisplayMode.TabsOnly && _ribbonDisplayMode == RibbonDisplayMode.AlwaysShow;
            _ribbonDisplayMode = mode;
            // Either way the ribbon starts at rest: no open or close animation carries over.
            StopRibbonAnimation();
            _ribbonClosing = false;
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

                // Closed ribbon: no tab is selected, so no tab shows the selection indicator.
                RibbonSelectorBar.SelectedItem = null;

                if (slideAway)
                {
                    // The document moves up into the ribbon's row at once; the ribbon, now floating over its top, then
                    // slides up out of sight like a closing one, uncovering the music as it goes.
                    _ribbonClosing = true;
                    _documentClipShift.Y = RibbonOverlayHeight;
                    UpdateDocumentClip();
                    AnimateRibbon(open: false);
                }
                else
                {
                    RibbonHost.Visibility = Visibility.Collapsed;
                }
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

        // Open and not closing (in "Show tabs only").
        private bool IsRibbonOverlayOpen =>
            _ribbonDisplayMode == RibbonDisplayMode.TabsOnly && RibbonHost.Visibility == Visibility.Visible && !_ribbonClosing;

        // The ribbon's on screen: docked, or open and not closing.
        private bool IsRibbonShowing => _ribbonDisplayMode == RibbonDisplayMode.AlwaysShow || IsRibbonOverlayOpen;

        // Ribbon motion, as in Word: in "Show tabs only" the ribbon slides down out from under the tabs as it opens and
        // back up as it closes; switching tabs eases the new tab's commands in from the left. Every move starts at once
        // and eases off as it arrives (closing a little quicker than opening). None when Windows' animation effects are off.
        private static readonly TimeSpan RibbonOpenDuration = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan RibbonCloseDuration = TimeSpan.FromMilliseconds(167);
        private static readonly TimeSpan TabContentSlideDuration = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan TabContentFadeDuration = TimeSpan.FromMilliseconds(150);
        private const double TabContentSlideDistance = 32;
        private static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();

        // The floating ribbon is sliding up (still visible, but no longer open: no tab is selected).
        private bool _ribbonClosing;
        private Storyboard? _ribbonStoryboard;
        // Counts open and close animations, so one that's been replaced doesn't finish the job.
        private int _ribbonAnimation;
        private Storyboard? _tabContentStoryboard;

        // The document's clip while the ribbon floats over it: everything from the ribbon's bottom edge down.
        // DocumentClipShift moves it with the ribbon as it slides.
        private readonly TranslateTransform _documentClipShift = new();
        private readonly RectangleGeometry _documentClip = new();

        private double RibbonOverlayHeight => RibbonHost.ActualHeight > 0 ? RibbonHost.ActualHeight : (double)Resources["RibbonHeight"];

        private void ShowRibbonOverlay()
        {
            if (_ribbonDisplayMode != RibbonDisplayMode.TabsOnly || IsRibbonOverlayOpen) return;

            // From closed, it starts out of sight above; part way through closing, it turns back from where it is.
            if (!_ribbonClosing)
            {
                StopRibbonAnimation();
                RibbonSlide.Y = -RibbonOverlayHeight;
                _documentClipShift.Y = 0;
            }
            _ribbonClosing = false;
            RibbonHost.Visibility = Visibility.Visible;
            UpdateDocumentClip();
            AnimateRibbon(open: true);
        }

        private void HideRibbonOverlay()
        {
            if (_ribbonDisplayMode != RibbonDisplayMode.TabsOnly) return;

            // Closed ribbon: no tab is selected, so no tab shows the selection indicator.
            bool wasOpen = IsRibbonOverlayOpen;
            _ribbonClosing = wasOpen;
            RibbonSelectorBar.SelectedItem = null;
            if (wasOpen) AnimateRibbon(open: false);
        }

        /// <summary>Slides the floating ribbon (and the edge of the document's clip with it) to open or closed.</summary>
        private void AnimateRibbon(bool open)
        {
            int animation = ++_ribbonAnimation;
            var height = RibbonOverlayHeight;
            if (!UiSettings.AnimationsEnabled)
            {
                FinishRibbonAnimation(open);
                return;
            }

            // No From: each starts from wherever the ribbon is now, so a close can turn back into an open smoothly.
            var duration = open ? RibbonOpenDuration : RibbonCloseDuration;
            var spline = Decelerate;
            var storyboard = new Storyboard();
            storyboard.Children.Add(Slide(RibbonSlide, "Y", open ? 0 : -height, duration, spline, dependent: false));
            // The clip isn't drawn by the compositor, so this one runs on the UI thread.
            storyboard.Children.Add(Slide(_documentClipShift, "Y", open ? height : 0, duration, spline, dependent: true));
            storyboard.Completed += (_, _) =>
            {
                if (animation == _ribbonAnimation) FinishRibbonAnimation(open);
            };
            _ribbonStoryboard = storyboard;
            storyboard.Begin();
        }

        /// <summary>Leaves the ribbon at rest, open or closed (and stops any animation holding it elsewhere).</summary>
        private void FinishRibbonAnimation(bool open)
        {
            StopRibbonAnimation();
            if (open)
            {
                _documentClipShift.Y = RibbonOverlayHeight;
            }
            else
            {
                _ribbonClosing = false;
                RibbonHost.Visibility = Visibility.Collapsed;
                UpdateDocumentClip();
            }
        }

        /// <summary>Stops the open or close animation, leaving the ribbon where it is at rest: in place.</summary>
        private void StopRibbonAnimation()
        {
            _ribbonAnimation++;
            _ribbonStoryboard?.Stop();
            _ribbonStoryboard = null;
            RibbonSlide.Y = 0;
        }

        /// <summary>Eases a tab's commands in from the left as the tab is switched to, fading in as they come.</summary>
        private void SlideInTabContent(FrameworkElement panel)
        {
            _tabContentStoryboard?.Stop();
            _tabContentStoryboard = null;
            if (!UiSettings.AnimationsEnabled) return;

            if (panel.RenderTransform is not TranslateTransform shift) panel.RenderTransform = shift = new TranslateTransform();
            var storyboard = new Storyboard();
            var slide = Slide(shift, "X", 0, TabContentSlideDuration, Decelerate, dependent: false);
            slide.KeyFrames.Insert(0, new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = -TabContentSlideDistance });
            storyboard.Children.Add(slide);
            var fade = Slide(panel, "Opacity", 1, TabContentFadeDuration, Decelerate, dependent: false);
            fade.KeyFrames.Insert(0, new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
            storyboard.Children.Add(fade);
            _tabContentStoryboard = storyboard;
            storyboard.Begin();
        }

        // Fluent's decelerate curve (a KeySpline's control points): moving at once, easing off as it arrives.
        private static readonly (double X1, double Y1, double X2, double Y2) Decelerate = (0, 0, 0, 1);

        private static DoubleAnimationUsingKeyFrames Slide(DependencyObject target, string property, double to, TimeSpan duration,
            (double X1, double Y1, double X2, double Y2) curve, bool dependent)
        {
            // (A KeySpline belongs to one key frame: each gets its own.)
            var spline = new KeySpline
            {
                ControlPoint1 = new Windows.Foundation.Point(curve.X1, curve.Y1),
                ControlPoint2 = new Windows.Foundation.Point(curve.X2, curve.Y2),
            };
            var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = dependent };
            animation.KeyFrames.Add(new SplineDoubleKeyFrame { KeyTime = duration, Value = to, KeySpline = spline });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        /// <summary>
        /// While the ribbon floats over the document, stop drawing the document under it, so the
        /// window's Mica shows behind the ribbon just as it does behind the tabs. The music doesn't
        /// move; the strip under the ribbon is simply hidden, as it would be under an opaque panel.
        /// (While it slides, the clip's edge follows it.)
        /// </summary>
        private void UpdateDocumentClip()
        {
            if (_ribbonDisplayMode != RibbonDisplayMode.TabsOnly || RibbonHost.Visibility != Visibility.Visible)
            {
                PdfScrollViewer.Clip = null;
                return;
            }

            // Both start at the top of row 2, and the clip starts at the ribbon's bottom edge: _documentClipShift
            // moves it down that far. (Taller than the view, so it still reaches the bottom when moved.)
            _documentClip.Rect = new Windows.Foundation.Rect(0, 0, PdfScrollViewer.ActualWidth, PdfScrollViewer.ActualHeight);
            _documentClip.Transform = _documentClipShift;
            PdfScrollViewer.Clip = _documentClip;
        }

        private void RibbonHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // The ribbon slides from out of sight above its place: hide what's above (under the tabs).
            RibbonHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            // Open and still: the document's clip edge sits at the ribbon's bottom edge.
            if (IsRibbonOverlayOpen && _ribbonStoryboard == null) _documentClipShift.Y = e.NewSize.Height;
            UpdateDocumentClip();
        }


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


        #region File menu

        private async void PrintMenuItem_Click(object sender, RoutedEventArgs e) => await PrintAsync();

        /// <summary>File > Print: the project as it is on disk now (pieces may have been added since it opened).</summary>
        private async Task PrintAsync()
        {
            // (Not from the present view, which has the window to itself.)
            if (_projectId is not Guid id || _storage == null || ProjectPrinting.IsBusy
                || PresentViewControl.Visibility == Visibility.Visible) return;
            Project? project;
            try
            {
                project = await _storage.LoadProjectAsync(id);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't print the project", ex.Message);
                return;
            }
            if (project == null)
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't print the project", "The project couldn't be found.");
                return;
            }
            await ProjectPrinting.PrintAsync(this, _storage, project);
        }

        /// <summary>Go to home: closes the project, onto Home.</summary>
        private void GoHomeMenuItem_Click(object sender, RoutedEventArgs e) =>
            MainWindow.Current?.CloseProjectFullscreen(MainWindow.HomeTag);

        /// <summary>New > New project: closes this project, onto a new project's page.</summary>
        private void NewProjectMenuItem_Click(object sender, RoutedEventArgs e) =>
            MainWindow.Current?.CloseProjectFullscreen(MainWindow.NewProjectTag);

        /// <summary>
        /// New > Add piece: the project page's Add piece, from here. The piece goes on the end of the project, which is
        /// laid out again to show it, and the view moves to it. (The page under this one reloads when the project closes.)
        /// </summary>
        private async void AddPieceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_projectId is not Guid id || _storage == null) return;
            if (await AddPieceForm.ShowAsync(this) is not AddPieceViewModel newPiece || _closed) return;

            Project? project;
            Piece piece;
            try
            {
                // As it is on disk now, not as it was when it opened.
                project = await _storage.LoadProjectAsync(id);
                if (project == null)
                {
                    await Dialogs.ShowMessageAsync(this, "Couldn't add the piece", "The project couldn't be found.");
                    return;
                }
                piece = await ProjectPieces.AddAsync(_storage, project, newPiece);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't add the piece", ex.Message);
                return;
            }
            // Without a PDF it adds no pages: nothing here changes.
            if (_closed || piece.Pdfs.Count == 0) return;

            FullscreenTitle.Text = project.Name;
            await LoadAndRenderPdfPagesAsync(project);
            if (_closed) return;
            // Its first page, once the pages have their places.
            var added = _pieces.FirstOrDefault(p => p.Id == piece.Id);
            if (added != null) JumpToPiece(added);
        }

        #endregion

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
