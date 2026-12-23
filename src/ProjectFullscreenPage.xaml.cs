using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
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
        // The room around the pages (DocumentPagesPanel.PagePadding): at the sides, and at the bottom only (no top
        // padding, so the first page sits right under the ribbon).
        private static readonly double PagesHorizontalPadding = DocumentPagesPanel.PagePadding.Left + DocumentPagesPanel.PagePadding.Right;
        private static readonly double PagesVerticalPadding = DocumentPagesPanel.PagePadding.Top + DocumentPagesPanel.PagePadding.Bottom;

        private enum FitMode { None, Width, Height }

        private double _widestPageWidth;
        private double _tallestPageHeight;
        private FitMode _fitMode = FitMode.Width;

        // View > Document views: one page at a time, or two side by side (down the document while they fit across the
        // view, and in Fullscreen). View > Page movement: the document scrolls down, or side to side along one row of
        // pages (two at a time then only in Fullscreen). Both saved for next time.
        private enum DocumentView { SinglePage, TwoPages }
        private enum PageMovement { Vertical, SideToSide }

        private DocumentView _documentView;
        private PageMovement _pageMovement;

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
            AddControlKeyAccelerators();
            InitializeInk();
            InitializeText();

            // Ctrl+F1 toggles the ribbon display mode, as in Word.
            AddAccelerator(VirtualKey.F1, ToggleRibbonDisplayMode);
            // Ctrl+P prints (File > Print).
            AddAccelerator(VirtualKey.P, () => _ = PrintAsync());

            // handledEventsToo: the document ScrollViewer marks pointer events handled.
            AddHandler(PointerPressedEvent, new PointerEventHandler(Page_PointerPressed), true);
            // (handledEventsToo: the tabs handle their own clicks.)
            RibbonSelectorBar.AddHandler(PointerPressedEvent, new PointerEventHandler(RibbonSelectorBar_PointerPressed), true);
            RibbonSelectorBar.AddHandler(TappedEvent, new TappedEventHandler(RibbonSelectorBar_Tapped), true);
            // (handledEventsToo: the document marks the wheel handled even when it has nowhere to scroll.)
            PdfScrollViewer.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(PdfScrollViewer_PointerWheelChanged), true);
            KeyDown += Page_KeyDown;
            PresentViewControl.ExitRequested += PresentView_ExitRequested;
            PresentViewControl.CurrentPageChanged += (_, _) => FocusRendererOnPresentedPages();

            SetRibbonDisplayMode(LoadRibbonDisplayMode(), save: false);
            LoadPageLayout();
        }

        private void RibbonSelector_SelectionChanged(Microsoft.UI.Xaml.Controls.SelectorBar sender, Microsoft.UI.Xaml.Controls.SelectorBarSelectionChangedEventArgs? args)
        {
            // Use the sender.SelectedItem (new selection) rather than IsSelected flags which may reflect previous state
            var selectedItem = sender?.SelectedItem as Microsoft.UI.Xaml.Controls.SelectorBarItem;
            var underlinedTab = _underlinedTab;
            _underlinedTab = selectedItem;

            // No tab: the floating ribbon is closing (or closed). Its commands stay as they are, so it doesn't
            // slide up empty.
            if (selectedItem == null) return;

            // Straight from one tab to another: the line under the open tab slides across, as in Word. (Not when a
            // tab is picked with none selected: the ribbon closed in "Show tabs only".)
            if (underlinedTab != null && !ReferenceEquals(underlinedTab, selectedItem)) SlideTabUnderline(underlinedTab, selectedItem);

            // The tab shown until now, if the ribbon is on screen (docked, or open and not closing).
            var shownPanel = IsRibbonShowing ? RibbonPanels.FirstOrDefault(p => p.Visibility == Visibility.Visible) : null;
            var panel = RibbonPanelFor(selectedItem);
            foreach (var p in RibbonPanels) p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
            // Another tab's commands: from their start.
            if (panel != shownPanel) RibbonScroller.ChangeView(0, null, null, disableAnimation: true);

            _lastSelectedTab = selectedItem;

            // In "Show tabs only" mode no tab is selected while the ribbon is closed,
            // so selecting one (click, touch or keyboard) is what opens it.
            ShowRibbonOverlay();

            // Switched from one tab to another: the new tab's commands ease in from the left, as in Word.
            if (shownPanel != null && panel != null && shownPanel != panel) SlideInTabContent(panel);
        }

        private IEnumerable<FrameworkElement> RibbonPanels => new FrameworkElement[] { HomeRibbon, DrawRibbon, ViewRibbon, TextRibbon };

        private FrameworkElement? RibbonPanelFor(Microsoft.UI.Xaml.Controls.SelectorBarItem? tab) =>
            ReferenceEquals(tab, HomeItem) ? HomeRibbon :
            ReferenceEquals(tab, DrawItem) ? DrawRibbon :
            ReferenceEquals(tab, ViewItem) ? ViewRibbon :
            ReferenceEquals(tab, TextItem) ? TextRibbon : null;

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

        #region Scrolling the ribbon

        // The room kept at the end of each tab's commands for the display options button (RibbonTabPanelStyle's padding).
        private const double RibbonEndRoom = 36;

        private void RibbonScroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateRibbonScroll();

        // (The window's width changed, or the commands': another tab, or a pen added.)
        private void RibbonScroller_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRibbonScroll();

        private void RibbonScrollLeft_Click(object sender, RoutedEventArgs e) => ScrollRibbon(-1);

        private void RibbonScrollRight_Click(object sender, RoutedEventArgs e) => ScrollRibbon(1);

        /// <summary>Scrolls the ribbon most of its width, so some of the commands in view stay in view.</summary>
        private void ScrollRibbon(int direction) =>
            RibbonScroller.ChangeView(RibbonScroller.HorizontalOffset + direction * RibbonScroller.ActualWidth * 0.7, null, null);

        /// <summary>
        /// Where the ribbon is too narrow for its commands: shows a scroll button at each side with more of them, and backs
        /// the display options button while there are commands under it.
        /// </summary>
        private void UpdateRibbonScroll()
        {
            static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
            var width = RibbonScroller.ActualWidth;
            var most = Math.Max(0, RibbonContent.ActualWidth - width);
            var offset = Math.Min(RibbonScroller.HorizontalOffset, most);
            // (Within a DIP of the end is the end.)
            RibbonScrollLeft.Visibility = Shown(most > 1 && offset > 1);
            RibbonScrollRight.Visibility = Shown(most > 1 && offset < most - 1);
            var commandsEnd = RibbonContent.ActualWidth - RibbonEndRoom - offset;
            var buttonStart = width - RibbonDisplayOptionsButton.ActualWidth - RibbonDisplayOptionsButton.Margin.Right;
            RibbonDisplayOptionsBacking.Visibility = Shown(most > 1 && commandsEnd > buttonStart);
        }

        #endregion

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
                RibbonSelectorBar.SelectedItem ??= _lastSelectedTab ?? HomeItem;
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

        // The tab with the accent line under it (the selected one, if any), so a switch knows where the line comes from.
        private Microsoft.UI.Xaml.Controls.SelectorBarItem? _underlinedTab;
        private Storyboard? _tabUnderlineStoryboard;
        // The slide under way, if any: whose line it moves, where that line set off from and where it's going (in its
        // own terms), and how long ago. So a switch that cuts it short can carry on from wherever the line has got to.
        private (FrameworkElement Line, Windows.Foundation.Rect Start, Windows.Foundation.Rect End, System.Diagnostics.Stopwatch Clock)? _tabUnderlineSlide;
        private static readonly TimeSpan TabUnderlineDuration = TimeSpan.FromMilliseconds(300);
        // The open tab's line widens while it's hovered (RibbonTabItemStyle: by RibbonTabMarkHoverScale, over this long,
        // on the decelerate curve). A tab that's clicked is hovered, so its line is widening as it slides in.
        private static readonly TimeSpan TabUnderlineWidenDuration = TimeSpan.FromMilliseconds(167);
        // The line's front edge sets off at once (Fluent's fast-out curve) and its back edge a moment later, catching up,
        // so it stretches toward the new tab, then draws in behind as it arrives: Fluent's selection indicator.
        private static readonly (double X1, double Y1, double X2, double Y2) UnderlineLeadingEdge = (0.1, 0.9, 0.2, 1);
        private static readonly (double X1, double Y1, double X2, double Y2) UnderlineTrailingEdge = (0.7, 0, 0.1, 1);
        // Points along the way: the compositor runs straight between them, close enough together to be smooth (and to
        // follow the widening, which is quickest at its start).
        private const int TabUnderlineSteps = 60;

        /// <summary>
        /// Slides the accent line from under the tab that was open to under the one just opened, as in Word: from the old
        /// tab's line as it is at rest (as wide as its name) to the new tab's as it will be (wider if it's hovered). The
        /// new tab's line (already shown) is moved and stretched to start where the old one was, then eased home.
        /// </summary>
        private void SlideTabUnderline(Microsoft.UI.Xaml.Controls.SelectorBarItem from, Microsoft.UI.Xaml.Controls.SelectorBarItem to)
        {
            // One at a time. One cut short: where its line has got to (worked out, as the compositor's moving it).
            (FrameworkElement Line, Windows.Foundation.Rect Bounds)? cutShort = null;
            if (_tabUnderlineStoryboard != null && _tabUnderlineSlide is { } running)
            {
                double along = Math.Min(running.Clock.Elapsed / TabUnderlineDuration, 1);
                var (left, right) = UnderlineAt(running.Start, running.End, along);
                cutShort = (running.Line, new Windows.Foundation.Rect(left, 0, Math.Max(right - left, 0), running.Line.ActualHeight));
            }
            _tabUnderlineStoryboard?.Stop();
            _tabUnderlineStoryboard = null;
            _tabUnderlineSlide = null;
            if (!UiSettings.AnimationsEnabled) return;

            // From the old tab's line at rest, or from where a slide cut short has got to.
            var fromLine = cutShort?.Line ?? FindNamed(from, "SelectionMarkHost");
            if (fromLine is not { ActualWidth: > 0 } || FindNamed(to, "SelectionMarkHost") is not { ActualWidth: > 0 } toLine) return;
            Windows.Foundation.Rect start;
            try
            {
                start = fromLine.TransformToVisual(toLine).TransformBounds(
                    cutShort?.Bounds ?? new Windows.Foundation.Rect(0, 0, fromLine.ActualWidth, fromLine.ActualHeight));
            }
            catch (ArgumentException)
            {
                return; // (Not in the same tree any more.)
            }

            // In the new line's own terms: its left edge at 0 and its right at its width (its holder's, at rest). Where
            // it comes to rest: as wide as the name, or wider about its middle while the pointer's over the tab.
            double width = toLine.ActualWidth;
            double widen = IsPointerOverTab(to) ? (double)Resources["RibbonTabMarkHoverScale"] : 1;
            var end = new Windows.Foundation.Rect(width / 2 * (1 - widen), 0, width * widen, toLine.ActualHeight);

            // The holder is moved, and stretched from its left edge, so that the line in it (widening about its middle,
            // if it's hovered) is seen where it should be along the way.
            if (toLine.RenderTransform is not CompositeTransform slide) toLine.RenderTransform = slide = new CompositeTransform();
            var move = new DoubleAnimationUsingKeyFrames();
            var stretch = new DoubleAnimationUsingKeyFrames();
            for (int i = 0; i <= TabUnderlineSteps; i++)
            {
                double t = (double)i / TabUnderlineSteps;
                var (left, right) = UnderlineAt(start, end, t);
                double lineWiden = 1 + (widen - 1) * Ease(Decelerate, Math.Min(TabUnderlineDuration * t / TabUnderlineWidenDuration, 1));
                double scale = Math.Max(right - left, 0) / (width * lineWiden);
                var time = KeyTime.FromTimeSpan(TabUnderlineDuration * t);
                move.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = time, Value = left - scale * width / 2 * (1 - lineWiden) });
                stretch.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = time, Value = scale });
            }
            Storyboard.SetTarget(move, slide);
            Storyboard.SetTargetProperty(move, nameof(CompositeTransform.TranslateX));
            Storyboard.SetTarget(stretch, slide);
            Storyboard.SetTargetProperty(stretch, nameof(CompositeTransform.ScaleX));
            var storyboard = new Storyboard();
            storyboard.Children.Add(move);
            storyboard.Children.Add(stretch);
            // Ends where it rests anyway (no move, no stretch).
            storyboard.Completed += (_, _) =>
            {
                if (_tabUnderlineStoryboard != storyboard) return;
                storyboard.Stop();
                _tabUnderlineStoryboard = null;
                _tabUnderlineSlide = null;
            };
            _tabUnderlineStoryboard = storyboard;
            _tabUnderlineSlide = (toLine, start, end, System.Diagnostics.Stopwatch.StartNew());
            storyboard.Begin();
        }

        /// <summary>
        /// Where a sliding line's edges are seen, part way (0 to 1) from start to end. The edge in front leads; the other
        /// follows.
        /// </summary>
        private static (double Left, double Right) UnderlineAt(Windows.Foundation.Rect start, Windows.Foundation.Rect end, double along)
        {
            bool rightward = start.Left + start.Width / 2 < end.Left + end.Width / 2;
            var leftEdge = rightward ? UnderlineTrailingEdge : UnderlineLeadingEdge;
            var rightEdge = rightward ? UnderlineLeadingEdge : UnderlineTrailingEdge;
            return (start.Left + (end.Left - start.Left) * Ease(leftEdge, along),
                start.Right + (end.Right - start.Right) * Ease(rightEdge, along));
        }

        /// <summary>The pointer's over a tab (so its line, if it's the open tab, is the wider one): as its look shows.</summary>
        private static bool IsPointerOverTab(Microsoft.UI.Xaml.Controls.SelectorBarItem tab) =>
            VisualTreeHelper.GetChildrenCount(tab) > 0 && VisualTreeHelper.GetChild(tab, 0) is FrameworkElement root
            && VisualStateManager.GetVisualStateGroups(root).FirstOrDefault(g => g.Name == "CombinedStates")?.CurrentState?.Name is { } state
            && (state.Contains("PointerOver") || state.Contains("Pressed"));

        /// <summary>How far along a curve (a KeySpline's control points) is at time t, both 0 to 1.</summary>
        private static double Ease((double X1, double Y1, double X2, double Y2) curve, double t)
        {
            static double Bezier(double a, double b, double s) => 3 * (1 - s) * (1 - s) * s * a + 3 * (1 - s) * s * s * b + s * s * s;
            // The curve's x always grows with s: halve the way to the s where x is t.
            double low = 0, high = 1;
            for (int i = 0; i < 40; i++)
            {
                double mid = (low + high) / 2;
                if (Bezier(curve.X1, curve.X2, mid) < t) low = mid; else high = mid;
            }
            return Bezier(curve.Y1, curve.Y2, (low + high) / 2);
        }

        /// <summary>The element with this name in an element's visual tree (its template's parts, say).</summary>
        private static FrameworkElement? FindNamed(DependencyObject root, string name)
        {
            for (int i = 0, count = VisualTreeHelper.GetChildrenCount(root); i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement { Name: var childName } element && childName == name) return element;
                if (FindNamed(child, name) is { } found) return found;
            }
            return null;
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
            FinishTypingOnClickOff(e.OriginalSource as DependencyObject);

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
            else if (e.Key == VirtualKey.Escape && _ink != null && !(e.OriginalSource is TextBox))
            {
                // Esc lets go of the selection, then of a drawing tool (back to Select).
                if (_ink.HasSelection) _ink.ClearSelection();
                else if (_ink.Tool != Ink.InkTool.Select) SetTool(Ink.InkTool.Select);
                else return;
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

        private const int RecentProjectCount = 8;
        // The projects File > Open lists now (their ids and names), so it's only rebuilt when they change.
        private string? _recentProjectsShown;

        private void FileMenu_Opening(object sender, object e)
        {
            // With AutoSave on there's nothing to press Save for.
            SaveMenuItem.Visibility = SaveMenuSeparator.Visibility = AppSettings.Current.AutoSave ? Visibility.Collapsed : Visibility.Visible;
            SaveMenuItem.IsEnabled = HasUnsavedChanges;
            // One of each at a time.
            ExportProjectMenuItem.IsEnabled = !ProjectExporting.IsExportingProject;
            ExportPdfMenuItem.IsEnabled = !ProjectExporting.IsExportingPdf;
            PrintMenuItem.IsEnabled = !ProjectPrinting.IsBusy;
            _ = RefreshRecentProjectsAsync();
        }

        /// <summary>
        /// File > Open: the projects opened most recently, newest first, as Word lists its recent documents; not this one,
        /// which is open already. Read from the projects as they are on disk.
        /// </summary>
        private async Task RefreshRecentProjectsAsync()
        {
            if (_storage == null) return;
            var storage = _storage;
            var current = _projectId;
            List<ProjectSummary> recent;
            try
            {
                // (Reads every project.json: off the UI thread.)
                recent = (await Task.Run(() => storage.ListProjectsAsync()))
                    .Where(p => p.LastOpened != null && p.Id != current)
                    .OrderByDescending(p => p.LastOpened)
                    .Take(RecentProjectCount)
                    .ToList();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Couldn't list the recent projects: {ex}");
                return;
            }
            var shown = string.Join("\n", recent.Select(p => $"{p.Id} {p.Name}"));
            if (_closed || shown == _recentProjectsShown) return;
            _recentProjectsShown = shown;

            var items = OpenMenuItem.Items;
            items.Clear();
            items.Add(new MenuFlyoutItem
            {
                Text = "Recently opened",
                IsEnabled = false,
                Template = (ControlTemplate)Resources["MenuFlyoutHeadingTemplate"],
            });
            if (recent.Count == 0)
            {
                items.Add(new MenuFlyoutItem { Text = "No other projects opened yet", IsEnabled = false });
            }
            foreach (var project in recent)
            {
                // (The navigation pane's icon for a project.)
                var item = new MenuFlyoutItem { Text = project.Name, Icon = new SymbolIcon(Symbol.Library) };
                var id = project.Id.ToString();
                item.Click += (_, _) => MainWindow.Current?.SwitchProjectFullscreen(id);
                items.Add(item);
            }
        }

        private async void ExportProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectExporting.IsExportingProject) return;
            if (await LoadProjectForCommandAsync("Couldn't export the project") is Project project)
            {
                await ProjectExporting.ExportProjectAsync(this, _storage!, project);
            }
        }

        private async void ExportPdfMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectExporting.IsExportingPdf) return;
            if (await LoadProjectForCommandAsync("Couldn't export the PDF") is Project project)
            {
                await ProjectExporting.ExportPdfAsync(this, _storage!, project);
            }
        }

        private async void PrintMenuItem_Click(object sender, RoutedEventArgs e) => await PrintAsync();

        /// <summary>File > Print (and Ctrl+P).</summary>
        private async Task PrintAsync()
        {
            // (Not from the present view, which has the window to itself.)
            if (ProjectPrinting.IsBusy || PresentViewControl.Visibility == Visibility.Visible) return;
            if (await LoadProjectForCommandAsync("Couldn't print the project") is Project project)
            {
                await ProjectPrinting.PrintAsync(this, _storage!, project);
            }
        }

        /// <summary>
        /// For File > Export and Print: the project as it is on disk now (pieces may have been added since it opened), or
        /// null, having said why, if it can't be read.
        /// </summary>
        private async Task<Project?> LoadProjectForCommandAsync(string failureTitle)
        {
            if (_projectId is not Guid id || _storage == null) return null;
            // With everything in it: what was drawn a moment ago too. With AutoSave off, only if the user says so (it's the
            // project as saved that's exported or printed).
            if (HasUnsavedChanges)
            {
                if (!AppSettings.Current.AutoSave)
                {
                    var answer = await Dialogs.AskToSaveAsync(this, "Save your changes first?",
                        $"'{ProjectName}' has unsaved changes. If you don't save them, they'll be left out.", losesChanges: false);
                    if (answer == ContentDialogResult.None) return null;
                    if (answer == ContentDialogResult.Secondary) return await LoadSavedAsync();
                }
                if (!await SaveAsync())
                {
                    await Dialogs.ShowMessageAsync(this, failureTitle, "Your changes couldn't be saved. " + SaveError);
                    return null;
                }
            }
            return await LoadSavedAsync();

            async Task<Project?> LoadSavedAsync()
            {
                Project? project;
                try
                {
                    project = await _storage.LoadProjectAsync(id);
                }
                catch (Exception ex)
                {
                    await Dialogs.ShowMessageAsync(this, failureTitle, ex.Message);
                    return null;
                }
                if (project == null) await Dialogs.ShowMessageAsync(this, failureTitle, "The project couldn't be found.");
                return project;
            }
        }

        /// <summary>Close project: closes it, onto its own page (whatever page it was opened from).</summary>
        private void CloseProjectMenuItem_Click(object sender, RoutedEventArgs e) =>
            MainWindow.Current?.CloseProjectFullscreen(_projectId?.ToString());

        private async void SaveMenuItem_Click(object sender, RoutedEventArgs e) => await SaveOrSayWhyNotAsync();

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

            ShowTitle(project);
            await LoadAndRenderPdfPagesAsync(project);
            if (_closed) return;
            // Its first page, once the pages have their places.
            var added = _pieces.FirstOrDefault(p => p.Id == piece.Id);
            if (added != null) JumpToPiece(added);
        }

        #endregion

        #region Document views and page movement

        private void LoadPageLayout()
        {
            _documentView = AppSettings.Current.DocumentView == nameof(DocumentView.TwoPages) ? DocumentView.TwoPages : DocumentView.SinglePage;
            _pageMovement = AppSettings.Current.PageMovement == nameof(PageMovement.SideToSide) ? PageMovement.SideToSide : PageMovement.Vertical;
            _fitMode = DefaultFitMode;
            PdfPagesPanel.SideToSide = IsSideToSide;
            UpdatePageLayoutButtons();
        }

        private bool IsSideToSide => _pageMovement == PageMovement.SideToSide;

        // Down the document, pages fit to the view's width; side to side, to its height, so the row reads across.
        private FitMode DefaultFitMode => IsSideToSide ? FitMode.Height : FitMode.Width;

        /// <summary>Shows which are chosen. (Clicking the chosen one would untick it: it's ticked again.)</summary>
        private void UpdatePageLayoutButtons()
        {
            SinglePageButton.IsChecked = _documentView == DocumentView.SinglePage;
            TwoPagesButton.IsChecked = _documentView == DocumentView.TwoPages;
            VerticalMovementButton.IsChecked = _pageMovement == PageMovement.Vertical;
            SideToSideMovementButton.IsChecked = _pageMovement == PageMovement.SideToSide;
        }

        private void SinglePageButton_Click(object sender, RoutedEventArgs e) => SetDocumentView(DocumentView.SinglePage);

        private void TwoPagesButton_Click(object sender, RoutedEventArgs e) => SetDocumentView(DocumentView.TwoPages);

        private void VerticalMovementButton_Click(object sender, RoutedEventArgs e) => SetPageMovement(PageMovement.Vertical);

        private void SideToSideMovementButton_Click(object sender, RoutedEventArgs e) => SetPageMovement(PageMovement.SideToSide);

        private void SetDocumentView(DocumentView view)
        {
            var changed = view != _documentView;
            _documentView = view;
            UpdatePageLayoutButtons();
            if (!changed) return;
            AppSettings.Current.DocumentView = view.ToString();
            AppSettings.Current.Save();

            // Side to side the pages are one row either way: the choice is for Fullscreen.
            if (IsSideToSide) return;
            // Two pages: zoomed so two fit across (fit to height keeps a whole row in view); one page: back to the width
            // of one.
            ApplyFit(_fitMode == FitMode.Height ? FitMode.Height : FitMode.Width);
        }

        private void SetPageMovement(PageMovement movement)
        {
            if (movement == _pageMovement)
            {
                UpdatePageLayoutButtons();
                return;
            }
            // The page being read stays the one in view, now at the start of the view.
            var page = GetCurrentPageIndex();
            _pageMovement = movement;
            UpdatePageLayoutButtons();
            AppSettings.Current.PageMovement = movement.ToString();
            AppSettings.Current.Save();

            PdfPagesPanel.SideToSide = IsSideToSide;
            UpdateLayout();
            if (page >= 0) ApplyFit(DefaultFitMode, startPage: page);
            else _fitMode = DefaultFitMode;
            UpdatePageNumber();
        }

        // Two pages to a row down the document, as far as the pages go (two at least).
        private bool TwoToARow => !IsSideToSide && _documentView == DocumentView.TwoPages && _documentPages.Count > 1;

        // Two of the widest page side by side (borders included), and the room around and between them.
        private double TwoPagesWidth => 2 * (_widestPageWidth + 2) + DocumentPagesPanel.Spacing + PagesHorizontalPadding;

        /// <summary>Pages to a row at this zoom: two, if chosen and they fit across the view; otherwise one.</summary>
        private int ColumnsAt(float zoom) => TwoToARow && TwoPagesWidth * zoom <= PdfScrollViewer.ViewportWidth + 0.5 ? 2 : 1;

        /// <summary>Lays the pages out one or two to a row, as they'll fit at this zoom.</summary>
        private void SetColumnsFor(float zoom)
        {
            var columns = ColumnsAt(zoom);
            if (columns == PdfPagesPanel.Columns) return;
            PdfPagesPanel.Columns = columns;
            UpdateLayout();
            UpdatePageNumber();
        }

        /// <summary>
        /// Says which page is being read, and of how many: "Page 3 of 17", or while two are side by side, both ("Pages
        /// 3|4 of 17"). Side to side it's the one page being read, as down the document.
        /// </summary>
        private void UpdatePageNumber()
        {
            var index = GetCurrentPageIndex();
            if (index < 0)
            {
                PageNumberChip.Visibility = Visibility.Collapsed;
                return;
            }
            var count = _documentPages.Count;
            var twoAcross = !IsSideToSide && PdfPagesPanel.Columns == 2;
            // (The row's first page; the last page may be on its own.)
            if (twoAcross) index -= index % 2;
            PageNumberText.Text = twoAcross && index + 1 < count
                ? $"Pages {index + 1}|{index + 2} of {count}"
                : $"Page {index + 1} of {count}";
            PageNumberChip.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// After the user zooms or the view changes size: lays the pages out one or two to a row as they now fit, keeping
        /// the place being read in the middle of the view. True if they moved.
        /// </summary>
        private bool UpdateColumns()
        {
            var zoom = PdfScrollViewer.ZoomFactor;
            if (ColumnsAt(zoom) == PdfPagesPanel.Columns) return false;
            var anchor = GetViewAnchor();
            SetColumnsFor(zoom);
            if (anchor is ViewAnchor at) ShowAnchor(at, zoom);
            return true;
        }

        /// <summary>A place in the document: on which page, and how far across and down it (0 to 1).</summary>
        private readonly record struct ViewAnchor(int Page, double Across, double Down);

        /// <summary>Where the middle of the view is, or null if there are no pages.</summary>
        private ViewAnchor? GetViewAnchor()
        {
            var index = GetCurrentPageIndex();
            if (index < 0) return null;
            var card = _documentPages[index].Card;
            var view = ViewOnPages();
            return new ViewAnchor(index,
                Fraction(view.X + view.Width / 2, card.ActualOffset.X, card.ActualWidth),
                Fraction(view.Y + view.Height / 2, card.ActualOffset.Y, card.ActualHeight));
        }

        private static double Fraction(double at, double start, double length) =>
            length > 0 ? Math.Clamp((at - start) / length, 0, 1) : 0.5;

        /// <summary>Puts that place in the middle of the view, at this zoom (as near as the document's edges allow).</summary>
        private void ShowAnchor(ViewAnchor anchor, float zoom)
        {
            var card = _documentPages[anchor.Page].Card;
            var x = ClampOffset((card.ActualOffset.X + anchor.Across * card.ActualWidth) * zoom - PdfScrollViewer.ViewportWidth / 2,
                PdfPagesPanel.ActualWidth * zoom, PdfScrollViewer.ViewportWidth);
            var y = ClampOffset((card.ActualOffset.Y + anchor.Down * card.ActualHeight) * zoom - PdfScrollViewer.ViewportHeight / 2,
                PdfPagesPanel.ActualHeight * zoom, PdfScrollViewer.ViewportHeight);
            FocusRenderer(IsSideToSide ? x : y, zoom);
            PdfScrollViewer.ChangeView(x, y, zoom, disableAnimation: true);
        }

        /// <summary>Shows a page at the start of the view (top, or left side to side) at this zoom.</summary>
        private void ShowPageStart(int index, float zoom)
        {
            SetColumnsFor(zoom);
            var card = _documentPages[index].Card;
            var width = PdfPagesPanel.ActualWidth * zoom;
            var height = PdfPagesPanel.ActualHeight * zoom;
            double x, y;
            if (IsSideToSide)
            {
                x = ClampOffset(PageStart(card) * zoom, width, PdfScrollViewer.ViewportWidth);
                y = 0;
            }
            else
            {
                // (Centred across, if the pages are wider than the view.)
                x = ClampOffset((width - PdfScrollViewer.ViewportWidth) / 2, width, PdfScrollViewer.ViewportWidth);
                y = ClampOffset(PageStart(card) * zoom, height, PdfScrollViewer.ViewportHeight);
            }
            FocusRenderer(IsSideToSide ? x : y, zoom);
            PdfScrollViewer.ChangeView(x, y, zoom, disableAnimation: true);
        }

        private static double ClampOffset(double offset, double extent, double viewport) =>
            Math.Clamp(offset, 0, Math.Max(0, extent - viewport));

        /// <summary>
        /// Where a page starts along the way the document scrolls (unzoomed): its top, or side to side the gap before its
        /// left side, so the page is shown with a little room before it rather than hard against the edge.
        /// </summary>
        private double PageStart(FrameworkElement card) =>
            IsSideToSide ? Math.Max(0, card.ActualOffset.X - DocumentPagesPanel.Spacing) : card.ActualOffset.Y;

        /// <summary>From <see cref="PageStart"/> to the page's far edge.</summary>
        private double PageLength(FrameworkElement card) =>
            IsSideToSide ? card.ActualOffset.X + card.ActualWidth - PageStart(card) : card.ActualHeight;

        // How far a notch of the mouse wheel moves the pages side to side (zoomed DIPs), and where the last notches
        // are taking the view (so quick notches add up rather than each starting from part way).
        private const double WheelNotchDistance = 120;
        private double? _wheelTarget;

        /// <summary>
        /// Side to side, the mouse wheel moves along the row while the pages fit the view's height, as Windows leaves it
        /// unused then. (Zoomed in further, it scrolls down the page as usual. Shift+wheel or tilting the wheel goes
        /// sideways, and Ctrl+wheel zooms, by themselves.)
        /// </summary>
        private void PdfScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (!IsSideToSide || PdfScrollViewer.ScrollableHeight > 0.5 || e.KeyModifiers != VirtualKeyModifiers.None) return;
            var point = e.GetCurrentPoint(PdfScrollViewer);
            if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || point.Properties.IsHorizontalMouseWheel) return;

            // Up (away) goes back towards the first page, down on towards the last.
            var from = _wheelTarget ?? PdfScrollViewer.HorizontalOffset;
            var to = Math.Clamp(from - point.Properties.MouseWheelDelta / 120.0 * WheelNotchDistance, 0, PdfScrollViewer.ScrollableWidth);
            _wheelTarget = to;
            PdfScrollViewer.ChangeView(to, null, null, disableAnimation: false);
            e.Handled = true;
        }

        // The view along the way the document scrolls: how far it's scrolled, how long it is, and how far it can go.
        private double ScrollOffset => IsSideToSide ? PdfScrollViewer.HorizontalOffset : PdfScrollViewer.VerticalOffset;
        private double ViewportLength => IsSideToSide ? PdfScrollViewer.ViewportWidth : PdfScrollViewer.ViewportHeight;
        private double ScrollableLength => IsSideToSide ? PdfScrollViewer.ScrollableWidth : PdfScrollViewer.ScrollableHeight;

        #endregion

        #region Present view

        private void PresentButton_Click(object sender, RoutedEventArgs e) => EnterPresentView();

        /// <summary>Shows the page being read (the one under the middle of the view) full screen.</summary>
        private void EnterPresentView()
        {
            // Nothing to present without pages.
            if (_documentPages.Count == 0 || PresentViewControl.Visibility == Visibility.Visible) return;

            var startPage = GetCurrentPageIndex();
            HideRibbonOverlay();
            MainWindow.Current?.EnterPresentMode();

            // Hide the editor: it would cover the Mica behind the page, and the Present button would
            // otherwise keep keyboard focus (so Space or Enter would "press" it again behind the view).
            EditorView.Visibility = Visibility.Collapsed;
            // It asks for each page as it's turned to (null while it's still rendering; RefreshPage says when it's in).
            _ink?.ClearSelection();
            PresentViewControl.Show(
                _documentPages.Count,
                i => _documentPages[i].Bitmap,
                PresentedInk,
                i => _documentPages[i].Bitmap == null && !_documentPages[i].Failed,
                Math.Max(0, startPage),
                twoPages: _documentView == DocumentView.TwoPages);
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

            // Come back to the page that was being presented, at the top (or left) of the view. Lay out at the
            // restored window size first, so a fit-to-width or fit-to-height zoom is worked out for the
            // size the document now has.
            UpdateLayout();
            if (page < _documentPages.Count)
            {
                if (GetFitZoomFactor(_fitMode) != null) ApplyFit(_fitMode, startPage: page);
                else ShowPageStart(page, PdfScrollViewer.ZoomFactor);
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

        /// <summary>A page's ink and text boxes for the present view (over its picture), or null if it has none.</summary>
        private FrameworkElement? PresentedInk(int index)
        {
            if (index < 0 || index >= _documentPages.Count || _annotations == null) return null;
            var page = _documentPages[index];
            var ink = _annotations.FindInk(page.PdfId, (int)page.PageIndex);
            var texts = _annotations.FindText(page.PdfId, (int)page.PageIndex);
            return ink is not { IsEmpty: false } && texts is not { Boxes.Count: > 0 } ? null : Ink.InkRendering.ReadOnlyVisual(ink, texts, page.Size);
        }

        private void Renderer_PageShown(int index)
        {
            if (PresentViewControl.Visibility == Visibility.Visible) PresentViewControl.RefreshPage(index);
        }

        #endregion

        #region Zoom

        private void AddControlKeyAccelerators()
        {
            // Ctrl + '=' / numpad '+' zooms in, Ctrl + '-' / numpad '-' zooms out, Ctrl + 0 fits to width.
            // (Ctrl + mouse wheel, pinch and touchpad gestures are handled natively by the ScrollViewer.)
            AddAccelerator((VirtualKey)187, () => ZoomBy(ZoomStep));       // VK_OEM_PLUS
            AddAccelerator(VirtualKey.Add, () => ZoomBy(ZoomStep));
            AddAccelerator((VirtualKey)189, () => ZoomBy(1 / ZoomStep));   // VK_OEM_MINUS
            AddAccelerator(VirtualKey.Subtract, () => ZoomBy(1 / ZoomStep));
            AddAccelerator(VirtualKey.Number0, () => ApplyFit(FitMode.Width));
            AddAccelerator(VirtualKey.NumberPad0, () => ApplyFit(FitMode.Width));
            AddAccelerator(VirtualKey.S, () => _ = SaveOrSayWhyNotAsync());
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

        /// <summary>
        /// Zooms to fit pages to the view, and keeps them fitted as the view changes size. Fit to height shows the whole
        /// of the page being read, in the middle; fit to width keeps the place on it. Or, given <paramref name="startPage"/>,
        /// that page's start (top, or left side to side).
        /// </summary>
        private void ApplyFit(FitMode mode, int? startPage = null)
        {
            _fitMode = mode;
            if (GetFitZoomFactor(mode) is not float zoom) return;

            if (startPage is int page)
            {
                ShowPageStart(page, zoom);
                return;
            }
            // (Where it is now, before the pages perhaps move to fit one or two to a row at this zoom.)
            var anchor = GetViewAnchor();
            SetColumnsFor(zoom);
            if (anchor is ViewAnchor at)
            {
                ShowAnchor(mode == FitMode.Height ? at with { Across = 0.5, Down = 0.5 } : at with { Across = 0.5 }, zoom);
            }
            else
            {
                PdfScrollViewer.ChangeView(null, null, zoom, disableAnimation: true);
            }
        }

        private float? GetFitZoomFactor(FitMode mode)
        {
            double viewport, content;
            switch (mode)
            {
                case FitMode.Width:
                    // Two pages: two across (the zoom where they first fit side by side).
                    viewport = PdfScrollViewer.ViewportWidth;
                    // (Pages have a 1px border each side.)
                    content = TwoToARow ? TwoPagesWidth : _widestPageWidth + 2 + PagesHorizontalPadding;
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

        /// <summary>
        /// The page being read: down the document, the one under the middle of the view (the first of a row of two); side
        /// to side, where more than one is in view, the first at least half in view (or filling half of it). -1 if there
        /// are no pages.
        /// </summary>
        private int GetCurrentPageIndex()
        {
            if (_documentPages.Count == 0) return -1;
            var view = ViewOnPages();
            if (IsSideToSide)
            {
                for (int i = 0; i < _documentPages.Count; i++)
                {
                    var card = _documentPages[i].Card;
                    var start = card.ActualOffset.X;
                    var end = start + card.ActualWidth;
                    var inView = Math.Min(end, view.Right) - Math.Max(start, view.Left);
                    if (inView >= Math.Min(card.ActualWidth, view.Width) / 2) return i;
                }
            }
            var centre = view.Y + view.Height / 2;
            for (int i = 0; i < _documentPages.Count; i++)
            {
                var card = _documentPages[i].Card;
                if (centre < card.ActualOffset.Y + card.ActualHeight + DocumentPagesPanel.Spacing) return i;
            }
            return _documentPages.Count - 1;
        }

        /// <summary>What's in view, where it is on the pages (unzoomed, as the pages' ActualOffsets are).</summary>
        private Windows.Foundation.Rect ViewOnPages() =>
            PdfScrollViewer.TransformToVisual(PdfPagesPanel).TransformBounds(
                new Windows.Foundation.Rect(0, 0, PdfScrollViewer.ViewportWidth, PdfScrollViewer.ViewportHeight));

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

            // Wheeled there (or stopped on the way).
            if (!e.IsIntermediate) _wheelTarget = null;
            // (The eraser and the selection's outline keep their size on screen.)
            if (!e.IsIntermediate && _ink != null) _ink.Zoom = zoom;
            UpdatePageNumber();

            // Two pages: zoomed in too far for two across, or back out far enough, by the user (a fit does this itself).
            if (!e.IsIntermediate && UpdateColumns()) return;

            // The renderer follows the view, except on the way to a jump's target (until it's there).
            if (_scrollingToTarget)
            {
                if (e.IsIntermediate) return;
                _scrollingToTarget = false;
            }
            if (PresentViewControl.Visibility != Visibility.Visible) FocusRenderer(ScrollOffset);
        }

        /// <summary>
        /// Has the renderer work on the pages in view with the document scrolled this far (zoomed DIPs, down the document
        /// or across it side to side), at this zoom (the view's, if not given).
        /// </summary>
        private void FocusRenderer(double offset, float? zoomFactor = null)
        {
            if (_renderer == null || _documentPages.Count == 0) return;
            var zoom = zoomFactor ?? PdfScrollViewer.ZoomFactor;
            var start = offset / zoom;
            var end = (offset + ViewportLength) / zoom;

            // The first page that ends past the start of the view (the pages are in order, so a binary search).
            int low = 0, high = _documentPages.Count - 1;
            while (low < high)
            {
                var mid = (low + high) / 2;
                var card = _documentPages[mid].Card;
                if (PageStart(card) + PageLength(card) < start) low = mid + 1;
                else high = mid;
            }
            var last = low;
            while (last + 1 < _documentPages.Count && PageStart(_documentPages[last + 1].Card) <= end) last++;
            _renderer.Focus(low, last);
            RenderInkNear(low, last);
        }

        private void PdfScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDocumentClip();

            // Its first size: the pages, if they're in already, were fitted for it when they were laid out. (Fitting
            // again now could start from the zoom that's still on its way, and leave the view part way down the page.)
            if (e.PreviousSize.Width == 0 || e.PreviousSize.Height == 0) return;

            // Keep the chosen fit as the window resizes, until the user picks their own zoom. (Either way, two pages
            // go one to a row when the view gets too narrow for both.)
            if (_fitMode != FitMode.None)
            {
                ApplyFit(_fitMode);
            }
            else
            {
                UpdateColumns();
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

        // (Side to side: the first page and the last.)
        private void JumpToTopButton_Click(object sender, RoutedEventArgs e) => ScrollTo(0);

        private void JumpToBottomButton_Click(object sender, RoutedEventArgs e) => ScrollTo(ScrollableLength);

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

            // Page offsets are unzoomed, relative to the pages panel; scroll offsets are zoomed. Line the start of the
            // piece up with the top (or left) of the viewport.
            ScrollTo(PageStart(firstPage) * PdfScrollViewer.ZoomFactor);
        }

        /// <summary>Scrolls this far (zoomed DIPs) down the document, or across it side to side.</summary>
        private void ScrollTo(double offset)
        {
            var clamped = Math.Clamp(offset, 0, ScrollableLength);
            // Render where it's going first, not the pages it scrolls past. (If it's there already, there'll be no
            // scrolling to wait for.)
            FocusRenderer(clamped);
            _scrollingToTarget = Math.Abs(clamped - ScrollOffset) > 1;
            if (IsSideToSide) PdfScrollViewer.ChangeView(clamped, null, null, disableAnimation: false);
            else PdfScrollViewer.ChangeView(null, clamped, null, disableAnimation: false);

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
            _ = CloseAnnotationsAsync();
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

        /// <summary>The project's title and description, as last loaded or saved (for the title bar's flyout).</summary>
        internal string ProjectName { get; private set; } = string.Empty;
        internal string ProjectDescription { get; private set; } = string.Empty;

        /// <summary>The project's copyright, for the title bar's menu.</summary>
        internal CopyrightLevel ProjectCopyrightLevel { get; private set; }
        internal string ProjectCopyrightDescription { get; private set; } = string.Empty;
        /// <summary>The folder the project is saved in.</summary>
        internal string? ProjectFolder { get; private set; }

        // The title, description or copyright has been changed but not saved (AutoSave is off, or saving failed).
        private bool _detailsUnsaved;
        private string? _detailsSaveError;
        // When the project was last saved (as it opened: when it last changed), for the title bar.
        private DateTime? _lastSavedUtc;

        /// <summary>Why the last save failed, or null if it didn't.</summary>
        internal string? SaveError => _detailsSaveError ?? _annotations?.SaveError;

        /// <summary>
        /// Shows the project's title (and whether it's saved) in the title bar, with its other details, as they are on disk;
        /// not over ones changed here and not saved yet.
        /// </summary>
        private void ShowTitle(Project project)
        {
            if (!_detailsUnsaved)
            {
                ProjectName = project.Name;
                ProjectDescription = project.Description ?? string.Empty;
                ProjectCopyrightLevel = project.CopyrightLevel;
                ProjectCopyrightDescription = project.CopyrightDescription ?? string.Empty;
            }
            ProjectFolder = _storage?.GetProjectFolderPath(project);
            _lastSavedUtc ??= project.LastModified.ToUniversalTime();
            ShowTitle();
        }

        private void ShowTitle()
        {
            if (_closed) return;
            MainWindow.Current?.ShowProjectTitle(this, ProjectName);
            ReportSaveState();
        }

        /// <summary>Whether everything's saved, for the title bar.</summary>
        internal void ReportSaveState()
        {
            if (_closed) return;
            MainWindow.Current?.ShowSaveState(HasUnsavedChanges, _lastSavedUtc, SaveError);
        }

        private void RecordSaved()
        {
            _lastSavedUtc = DateTime.UtcNow;
            ReportSaveState();
        }

        // One change to project.json at a time: each reads it, changes it and writes it back.
        private readonly SemaphoreSlim _projectFile = new(1, 1);

        /// <summary>
        /// Changes the project as it is on disk, so nothing else about it is changed, and moves its "last modified" on.
        /// False if it isn't there any more.
        /// </summary>
        private async Task<bool> UpdateProjectFileAsync(LocalFolderStorage storage, Guid id, Action<Project>? change)
        {
            await _projectFile.WaitAsync();
            try
            {
                if (await storage.LoadProjectAsync(id) is not Project project) return false;
                change?.Invoke(project);
                await storage.SaveProjectAsync(project);
                return true;
            }
            finally
            {
                _projectFile.Release();
            }
        }

        /// <summary>Saves the title, description and copyright. False if they couldn't be (<see cref="SaveError"/>).</summary>
        private async Task<bool> SaveDetailsAsync()
        {
            if (_storage == null || _projectId is not Guid id) return false;
            var details = (ProjectName, ProjectDescription, ProjectCopyrightLevel, ProjectCopyrightDescription);
            try
            {
                var found = await UpdateProjectFileAsync(_storage, id, project =>
                {
                    (project.Name, project.Description, project.CopyrightLevel, project.CopyrightDescription) = details;
                });
                if (!found) throw new InvalidOperationException("The project couldn't be found.");
                // (Unless they were changed again meanwhile.)
                if (details == (ProjectName, ProjectDescription, ProjectCopyrightLevel, ProjectCopyrightDescription)) _detailsUnsaved = false;
                _detailsSaveError = null;
                RecordSaved();
                return true;
            }
            catch (Exception ex)
            {
                _detailsSaveError = ex.Message;
                ReportSaveState();
                return false;
            }
        }

        /// <summary>
        /// Changes the title, description or copyright: saved now with AutoSave on (or, if they can't be, put back as they
        /// were, saying why), or by Save with it off. False if they couldn't be saved.
        /// </summary>
        private async Task<bool> ChangeDetailsAsync(string name, string description, CopyrightLevel level, string copyrightDescription, string failureTitle)
        {
            var before = (ProjectName, ProjectDescription, ProjectCopyrightLevel, ProjectCopyrightDescription);
            (ProjectName, ProjectDescription, ProjectCopyrightLevel, ProjectCopyrightDescription) = (name, description, level, copyrightDescription);
            _detailsUnsaved = true;
            ShowTitle();
            if (!AppSettings.Current.AutoSave || await SaveDetailsAsync()) return true;

            var error = _detailsSaveError;
            (ProjectName, ProjectDescription, ProjectCopyrightLevel, ProjectCopyrightDescription) = before;
            _detailsUnsaved = false;
            _detailsSaveError = null;
            ShowTitle();
            await Dialogs.ShowMessageAsync(this, failureTitle, error ?? string.Empty);
            return false;
        }

        /// <summary>A new title and description (from the title bar's flyout). False if they couldn't be saved.</summary>
        internal Task<bool> SetTitleAsync(string name, string description) =>
            ChangeDetailsAsync(name, description, ProjectCopyrightLevel, ProjectCopyrightDescription, "Couldn't save the title");

        /// <summary>Copyright details (from the title bar's menu): the project's copyright level and notes.</summary>
        internal async Task EditCopyrightAsync()
        {
            var details = new Project { CopyrightLevel = ProjectCopyrightLevel, CopyrightDescription = ProjectCopyrightDescription };
            if (!await ProjectCommands.EditCopyrightAsync(this, details)) return;
            await ChangeDetailsAsync(ProjectName, ProjectDescription, details.CopyrightLevel, details.CopyrightDescription ?? string.Empty,
                "Couldn't save the copyright details");
        }

        /// <summary>Show in folder (from the title bar's menu).</summary>
        internal Task ShowFolderAsync() => ProjectCommands.ShowFolderAsync(this, ProjectFolder);

        private async Task LoadProjectAsync(Guid id)
        {
            try
            {
                _storage = AppSettings.Current.CreateProjectStorage();

                var proj = await _storage.LoadProjectAsync(id);
                if (proj != null)
                {
                    ShowTitle(proj);
                    await RecordOpenedAsync(proj);
                    // Ready for the first time File > Open is looked at.
                    _ = RefreshRecentProjectsAsync();
                }
                else
                {
                    MainWindow.Current?.ShowProjectTitle(this, "Project not found");
                }
                // After loading basic project info, load and render PDF pages
                if (proj != null)
                {
                    await LoadAndRenderPdfPagesAsync(proj);
                }
            }
            catch
            {
                MainWindow.Current?.ShowProjectTitle(this, "Error loading project");
            }
        }

        /// <summary>Saves when the project was opened, for the project page's "Opened" date.</summary>
        private async Task RecordOpenedAsync(Project proj)
        {
            proj.LastOpened = DateTime.UtcNow;
            try
            {
                await _storage!.SaveOpenedAsync(proj);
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
            PageNumberChip.Visibility = Visibility.Collapsed;
            _widestPageWidth = 0;
            _tallestPageHeight = 0;
            _fitMode = DefaultFitMode;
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
            ApplyFit(_fitMode, startPage: 0);
            FocusRenderer(ScrollOffset);
            UpdatePageNumber();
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

            // The ink is read before the pages are laid out, so each page has its ink as it's made.
            try
            {
                await LoadAnnotationsAsync(proj, projectFolder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't read the annotations: " + ex);
            }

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
                        var page = CreateDocumentPage(pdfDoc, meta.Id, (uint)i, piece);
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
        private DocumentPage CreateDocumentPage(WinPdf.PdfDocument pdfDoc, Guid pdfId, uint pageIndex, Piece piece)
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

            // The page's ink, over its picture (drawn once it's near the view).
            var inkLayer = CreateInkLayer(pdfId, pageIndex, size);
            var pageGrid = new Grid { Children = { image } };
            if (inkLayer != null) pageGrid.Children.Add(inkLayer);
            pageGrid.Children.Add(loadingRing);
            var card = new Border
            {
                Child = pageGrid,
                // Sheet music is printed on white regardless of the app theme (so the ring takes the light theme's
                // colors too).
                Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                RequestedTheme = ElementTheme.Light,
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
            };
            return new DocumentPage(pdfDoc, pdfId, pageIndex, piece, size, card, image, loadingRing) { InkLayer = inkLayer };
        }
    }
}
