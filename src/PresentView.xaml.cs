using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Sheet_Music_App
{
    /// <summary>
    /// Shows one page at a time, fitted to the window, and turns in half-page steps so the music
    /// never jumps: turning forward from page n first replaces only the top half with the top half
    /// of page n + 1 (the bottom half of page n stays to be finished), then the next turn shows all
    /// of page n + 1. Or two pages side by side, turned a page at a time the same way: each turn
    /// replaces the page already read with the next (1 | 2, then 3 | 2, then 3 | 4).
    /// </summary>
    public sealed partial class PresentView : UserControl
    {
        /// <summary>
        /// Solid colors for the controls drawn over the page: this view's Back button and the window's
        /// caption buttons (MainWindow applies these to them too), so the two corners match.
        /// </summary>
        internal readonly record struct ChromeColors(
            Color Background,
            Color BackgroundPointerOver,
            Color BackgroundPressed,
            Color Foreground,
            Color ForegroundPressed,
            Color ForegroundInactive);

        // Rest colors are the Windows 11 window background for each theme; hover and pressed step
        // further from it so the change is easy to see.
        private static readonly ChromeColors LightChrome = new(
            Background: Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3),
            BackgroundPointerOver: Color.FromArgb(0xFF, 0xE3, 0xE3, 0xE3),
            BackgroundPressed: Color.FromArgb(0xFF, 0xD6, 0xD6, 0xD6),
            Foreground: Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A),
            ForegroundPressed: Color.FromArgb(0xFF, 0x5C, 0x5C, 0x5C),
            ForegroundInactive: Color.FromArgb(0xFF, 0x8F, 0x8F, 0x8F));

        private static readonly ChromeColors DarkChrome = new(
            Background: Color.FromArgb(0xFF, 0x20, 0x20, 0x20),
            BackgroundPointerOver: Color.FromArgb(0xFF, 0x33, 0x33, 0x33),
            BackgroundPressed: Color.FromArgb(0xFF, 0x3D, 0x3D, 0x3D),
            Foreground: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            ForegroundPressed: Color.FromArgb(0xFF, 0xC8, 0xC8, 0xC8),
            ForegroundInactive: Color.FromArgb(0xFF, 0x7A, 0x7A, 0x7A));

        internal static ChromeColors GetChromeColors(ElementTheme theme) =>
            theme == ElementTheme.Dark ? DarkChrome : LightChrome;

        // The Back button's brushes. Kept as the same instances and recolored on theme changes, since
        // its template holds on to them for the hover and pressed states.
        private readonly SolidColorBrush _backBackground = new();
        private readonly SolidColorBrush _backBackgroundPointerOver = new();
        private readonly SolidColorBrush _backBackgroundPressed = new();
        private readonly SolidColorBrush _backForeground = new();
        private readonly SolidColorBrush _backForegroundPressed = new();

        // How many pages there are, and each one's picture: null while it's still rendering (RefreshPage says when
        // it's in).
        private int _pageCount;
        private Func<int, ImageSource?> _pageImage = _ => null;
        private Func<int, UIElement?> _pageInk = _ => null;
        private Func<int, bool> _isPageLoading = _ => false;

        // Two pages side by side (if there are two).
        private bool _twoPages;

        // Shown at the top once the end is reached.
        internal const string LastPageMessage = "This is the last page. Press ESC to leave fullscreen";
        private bool _atEnd;

        // Where we are. One page: in half-page steps, 2n shows all of page n, and 2n + 1 is the half
        // turn from page n to page n + 1 (top half of page n + 1 above the bottom half of page n).
        // Two pages: the first of the two shown, n (with n + 1).
        private int _position;

        public PresentView()
        {
            InitializeComponent();
            LastPageNoteText.Text = LastPageMessage;
            SetUpBackButtonBrushes();
            UpdateChromeColors();
            ActualThemeChanged += (_, _) => UpdateChromeColors();
            Loaded += (_, _) => UpdateChromeColors();

            // Keyboard accelerators rather than KeyDown, so the keys work wherever keyboard focus is
            // while this view is showing (they stop when it's collapsed). Page Up/Down too:
            // page-turner pedals usually send those or the arrows.
            AddKeyAccelerator(VirtualKey.Right, TurnForward);
            AddKeyAccelerator(VirtualKey.Down, TurnForward);
            AddKeyAccelerator(VirtualKey.PageDown, TurnForward);
            AddKeyAccelerator(VirtualKey.Left, TurnBack);
            AddKeyAccelerator(VirtualKey.Up, TurnBack);
            AddKeyAccelerator(VirtualKey.PageUp, TurnBack);
            AddKeyAccelerator(VirtualKey.Escape, RequestExit);
        }

        /// <summary>Raised when the user asks to leave: the Back button, or Esc.</summary>
        public event EventHandler? ExitRequested;

        /// <summary>Raised on each turn, so the pages around the new one can be got ready.</summary>
        public event EventHandler? CurrentPageChanged;

        /// <summary>
        /// The page being read: page n both when it is shown whole and during the half turn to page n + 1;
        /// with two pages, the first of the two (n, while n + 1 waits beside it).
        /// </summary>
        public int CurrentPage => _twoPages ? _position : _position / 2;

        private bool IsHalfTurn => !_twoPages && _position % 2 == 1;

        // The last place to turn to: the last page whole, or the last two pages.
        private int LastPosition => _twoPages ? _pageCount - 2 : 2 * (_pageCount - 1);

        /// <summary>Starts at the whole of <paramref name="startPage"/> (with the page after it, two at a time).</summary>
        /// <param name="pageCount">How many pages the document has.</param>
        /// <param name="pageImage">A page's picture (from 0), or null if it isn't rendered yet.</param>
        /// <param name="pageInk">A page's ink to show over it (at the page's size, in DIPs), or null if it has none.</param>
        /// <param name="isPageLoading">Whether a page is still on its way (rather than one that couldn't be rendered).</param>
        /// <param name="twoPages">Two pages side by side (if there are two), rather than one.</param>
        public void Show(int pageCount, Func<int, ImageSource?> pageImage, Func<int, UIElement?> pageInk, Func<int, bool> isPageLoading, int startPage, bool twoPages)
        {
            _pageCount = pageCount;
            _pageImage = pageImage;
            _pageInk = pageInk;
            _isPageLoading = isPageLoading;
            _twoPages = twoPages && pageCount > 1;
            _position = _twoPages
                ? Math.Clamp(startPage, 0, pageCount - 2)
                : 2 * Math.Clamp(startPage, 0, Math.Max(0, pageCount - 1));
            UpdatePages();
        }

        /// <summary>Lets go of the pages (present mode is closing): they may be let go of while it's hidden.</summary>
        public void Clear()
        {
            _pageCount = 0;
            _pageImage = _ => null;
            _pageInk = _ => null;
            _isPageLoading = _ => false;
            LowerPageImage.Source = null;
            UpperPageImage.Source = null;
            LeftPageImage.Source = null;
            RightPageImage.Source = null;
            LowerPageInk.Child = UpperPageInk.Child = LeftPageInk.Child = RightPageInk.Child = null;
            _atEnd = false;
            LastPageNote.Opacity = 0;
        }

        /// <summary>A page's picture is in: shows it, if it's one being shown.</summary>
        public void RefreshPage(int page)
        {
            if (page == CurrentPage || ((_twoPages || IsHalfTurn) && page == CurrentPage + 1)) UpdatePages();
        }

        public void TurnForward()
        {
            // The last page can be shown whole, but there's no next page to half turn to (or, two at a time, the last
            // two are shown).
            if (_position >= LastPosition) return;
            _position++;
            UpdatePages();
            CurrentPageChanged?.Invoke(this, EventArgs.Empty);
        }

        public void TurnBack()
        {
            if (_position <= 0) return;
            _position--;
            UpdatePages();
            CurrentPageChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdatePages()
        {
            UpdatePageNumber();
            TwoPagesPanel.Visibility = _twoPages ? Visibility.Visible : Visibility.Collapsed;
            LowerPageImage.Visibility = _twoPages ? Visibility.Collapsed : Visibility.Visible;
            LowerPageInk.Visibility = LowerPageImage.Visibility;
            if (_twoPages)
            {
                UpdateTwoPages();
                return;
            }

            var page = CurrentPage;
            var lower = page < _pageCount ? _pageImage(page) : null;
            LowerPageImage.Source = lower;
            LowerPageInk.Child = lower != null ? _pageInk(page) : null;

            var halfTurn = IsHalfTurn;
            var upper = halfTurn ? _pageImage(page + 1) : null;
            UpperPageImage.Source = upper;
            UpperPageImage.Visibility = halfTurn ? Visibility.Visible : Visibility.Collapsed;
            UpperPageInk.Child = upper != null ? _pageInk(page + 1) : null;
            UpperPageInk.Visibility = UpperPageImage.Visibility;
            HalfTurnDivider.Visibility = halfTurn ? Visibility.Visible : Visibility.Collapsed;

            // Turned faster than the pages rendered: a ring until they're in.
            var waiting = (page < _pageCount && lower == null && _isPageLoading(page)) ||
                (halfTurn && upper == null && _isPageLoading(page + 1));
            PageLoadingRing.IsActive = waiting;
            PageLoadingRing.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;

            UpdateHalfTurnClips();
        }

        /// <summary>
        /// Says which page is showing, and of how many: "Page 3 of 17" (the page being read, during a half turn too), or
        /// with two side by side "Pages 3|2 of 17", as they are on screen. At the end, says so at the top.
        /// </summary>
        private void UpdatePageNumber()
        {
            if (_pageCount == 0)
            {
                PageNumberText.Text = "";
                return;
            }
            if (_twoPages)
            {
                var (left, right) = TwoPagesShown();
                PageNumberText.Text = $"Pages {left + 1}|{right + 1} of {_pageCount}";
            }
            else
            {
                PageNumberText.Text = $"Page {CurrentPage + 1} of {_pageCount}";
            }

            var atEnd = _position >= LastPosition;
            LastPageNote.Opacity = atEnd ? 1 : 0;
            if (atEnd && !_atEnd)
            {
                var peer = FrameworkElementAutomationPeer.FromElement(this) ?? FrameworkElementAutomationPeer.CreatePeerForElement(this);
                peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent,
                    LastPageMessage, "LastPage");
            }
            _atEnd = atEnd;
        }

        /// <summary>The two pages showing, left and right: each on its own side, the first, third, ... page on the left.</summary>
        private (int Left, int Right) TwoPagesShown()
        {
            var first = _position;
            var second = first + 1;
            return first % 2 == 0 ? (first, second) : (second, first);
        }

        /// <summary>
        /// Two pages: the one being read and the next, each on its own side (the first, third, ... page on the left), so
        /// a turn swaps out only the page that's been read.
        /// </summary>
        private void UpdateTwoPages()
        {
            UpperPageImage.Visibility = Visibility.Collapsed;
            HalfTurnDivider.Visibility = Visibility.Collapsed;
            UpperPageInk.Visibility = Visibility.Collapsed;
            LowerPageImage.Source = null;
            UpperPageImage.Source = null;
            LowerPageInk.Child = UpperPageInk.Child = null;

            var (left, right) = TwoPagesShown();
            var leftImage = _pageImage(left);
            var rightImage = _pageImage(right);
            LeftPageImage.Source = leftImage;
            RightPageImage.Source = rightImage;
            LeftPageInk.Child = leftImage != null ? _pageInk(left) : null;
            RightPageInk.Child = rightImage != null ? _pageInk(right) : null;

            var waiting = (leftImage == null && _isPageLoading(left)) || (rightImage == null && _isPageLoading(right));
            PageLoadingRing.IsActive = waiting;
            PageLoadingRing.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        }

        private void PageImage_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateHalfTurnClips();

        /// <summary>During a half turn, trims each page to its half, so pages of different sizes still split cleanly.</summary>
        private void UpdateHalfTurnClips()
        {
            if (!IsHalfTurn)
            {
                LowerPageImage.Clip = null;
                UpperPageImage.Clip = null;
                LowerPageInk.Clip = null;
                UpperPageInk.Clip = null;
                return;
            }

            var lowerWidth = LowerPageImage.ActualWidth;
            var lowerHeight = LowerPageImage.ActualHeight;
            var upperWidth = UpperPageImage.ActualWidth;
            var upperHeight = UpperPageImage.ActualHeight;

            LowerPageImage.Clip = new RectangleGeometry { Rect = new Rect(0, lowerHeight / 2, lowerWidth, lowerHeight / 2) };
            UpperPageImage.Clip = new RectangleGeometry { Rect = new Rect(0, 0, upperWidth, upperHeight / 2) };
            LowerPageInk.Clip = new RectangleGeometry { Rect = new Rect(0, LowerPageInk.ActualHeight / 2, LowerPageInk.ActualWidth, LowerPageInk.ActualHeight / 2) };
            UpperPageInk.Clip = new RectangleGeometry { Rect = new Rect(0, 0, UpperPageInk.ActualWidth, UpperPageInk.ActualHeight / 2) };
            HalfTurnDivider.Width = Math.Max(lowerWidth, upperWidth);
        }

        private void PageSurface_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (e.GetPosition(PageSurface).X < PageSurface.ActualWidth / 3)
            {
                TurnBack();
            }
            else
            {
                TurnForward();
            }
            e.Handled = true;
        }

        // A swipe: far enough across (in view pixels), or a quick flick a shorter way, more across than up or down.
        private const double SwipeDistance = 48;
        private const double FlickDistance = 16;
        private const double FlickSpeed = 0.5; // view pixels a millisecond
        private const double SwipeSteepness = 1.5; // across, for each one up or down

        /// <summary>
        /// A swipe with a finger or pen: to the left turns forward, as a book's page is turned, and to the right turns
        /// back, a step each (as a tap). Not with a mouse, nor straight up or down. (A tap stays a tap: a stroke short
        /// enough to be one is never a swipe.)
        /// </summary>
        private void PageSurface_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (e.PointerDeviceType == PointerDeviceType.Mouse) return;
            var across = e.Cumulative.Translation.X;
            var upDown = e.Cumulative.Translation.Y;
            var speed = Math.Abs(e.Velocities.Linear.X);
            var distance = Math.Abs(across);
            var isSwipe = distance > SwipeSteepness * Math.Abs(upDown)
                && (distance >= SwipeDistance || (distance >= FlickDistance && speed >= FlickSpeed));
            if (!isSwipe) return;
            if (across < 0)
            {
                TurnForward();
            }
            else
            {
                TurnBack();
            }
            e.Handled = true;
        }

        private void AddKeyAccelerator(VirtualKey key, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key };
            accelerator.Invoked += (_, args) =>
            {
                action();
                args.Handled = true;
            };
            KeyboardAccelerators.Add(accelerator);
        }

        private void RequestExit() => ExitRequested?.Invoke(this, EventArgs.Empty);

        private void BackButton_Click(object sender, RoutedEventArgs e) => RequestExit();

        /// <summary>
        /// Gives the Back button its brushes. The state brushes go in the button's own resources
        /// (WinUI's lightweight styling), where its template looks them up for hover and press.
        /// </summary>
        private void SetUpBackButtonBrushes()
        {
            var transparent = new SolidColorBrush(Colors.Transparent);

            BackButton.Background = _backBackground;
            BackButton.Foreground = _backForeground;
            BackButton.Resources["ButtonBackground"] = _backBackground;
            BackButton.Resources["ButtonBackgroundPointerOver"] = _backBackgroundPointerOver;
            BackButton.Resources["ButtonBackgroundPressed"] = _backBackgroundPressed;
            BackButton.Resources["ButtonForeground"] = _backForeground;
            BackButton.Resources["ButtonForegroundPointerOver"] = _backForeground;
            BackButton.Resources["ButtonForegroundPressed"] = _backForegroundPressed;
            BackButton.Resources["ButtonBorderBrush"] = transparent;
            BackButton.Resources["ButtonBorderBrushPointerOver"] = transparent;
            BackButton.Resources["ButtonBorderBrushPressed"] = transparent;
        }

        /// <summary>Recolors the Back button for the current light or dark theme.</summary>
        private void UpdateChromeColors()
        {
            var colors = GetChromeColors(ActualTheme);
            _backBackground.Color = colors.Background;
            _backBackgroundPointerOver.Color = colors.BackgroundPointerOver;
            _backBackgroundPressed.Color = colors.BackgroundPressed;
            _backForeground.Color = colors.Foreground;
            _backForegroundPressed.Color = colors.ForegroundPressed;
        }
    }
}
