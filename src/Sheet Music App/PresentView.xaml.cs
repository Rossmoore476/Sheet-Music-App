using Microsoft.UI;
using Microsoft.UI.Xaml;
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
    /// of page n + 1.
    /// </summary>
    public sealed partial class PresentView : UserControl
    {
        /// <summary>
        /// Solid colours for the controls drawn over the page: this view's Back button and the window's
        /// caption buttons (MainWindow applies these to them too), so the two corners match.
        /// </summary>
        internal readonly record struct ChromeColors(
            Color Background,
            Color BackgroundPointerOver,
            Color BackgroundPressed,
            Color Foreground,
            Color ForegroundPressed,
            Color ForegroundInactive);

        // Rest colours are the Windows 11 window background for each theme; hover and pressed step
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

        // The Back button's brushes. Kept as the same instances and recoloured on theme changes, since
        // its template holds on to them for the hover and pressed states.
        private readonly SolidColorBrush _backBackground = new();
        private readonly SolidColorBrush _backBackgroundPointerOver = new();
        private readonly SolidColorBrush _backBackgroundPressed = new();
        private readonly SolidColorBrush _backForeground = new();
        private readonly SolidColorBrush _backForegroundPressed = new();

        private IReadOnlyList<ImageSource> _pages = Array.Empty<ImageSource>();

        // Where we are, in half-page steps: 2n shows all of page n, and 2n + 1 is the half turn
        // from page n to page n + 1 (top half of page n + 1 above the bottom half of page n).
        private int _position;

        public PresentView()
        {
            InitializeComponent();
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

        /// <summary>The page being read: page n both when it is shown whole and during the half turn to page n + 1.</summary>
        public int CurrentPage => _position / 2;

        private bool IsHalfTurn => _position % 2 == 1;

        /// <summary>Starts at the whole of <paramref name="startPage"/>.</summary>
        /// <param name="pages">The document's page images, in order. It may keep growing while later pages load.</param>
        public void Show(IReadOnlyList<ImageSource> pages, int startPage)
        {
            _pages = pages;
            _position = 2 * Math.Clamp(startPage, 0, Math.Max(0, pages.Count - 1));
            UpdatePages();
        }

        public void TurnForward()
        {
            // The last page can be shown whole, but there's no next page to half turn to.
            if (_position >= 2 * (_pages.Count - 1)) return;
            _position++;
            UpdatePages();
        }

        public void TurnBack()
        {
            if (_position <= 0) return;
            _position--;
            UpdatePages();
        }

        private void UpdatePages()
        {
            var page = CurrentPage;
            LowerPageImage.Source = page < _pages.Count ? _pages[page] : null;

            var halfTurn = IsHalfTurn;
            UpperPageImage.Source = halfTurn ? _pages[page + 1] : null;
            UpperPageImage.Visibility = halfTurn ? Visibility.Visible : Visibility.Collapsed;
            HalfTurnDivider.Visibility = halfTurn ? Visibility.Visible : Visibility.Collapsed;

            UpdateHalfTurnClips();
        }

        private void PageImage_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateHalfTurnClips();

        /// <summary>During a half turn, trims each page to its half, so pages of different sizes still split cleanly.</summary>
        private void UpdateHalfTurnClips()
        {
            if (!IsHalfTurn)
            {
                LowerPageImage.Clip = null;
                UpperPageImage.Clip = null;
                return;
            }

            var lowerWidth = LowerPageImage.ActualWidth;
            var lowerHeight = LowerPageImage.ActualHeight;
            var upperWidth = UpperPageImage.ActualWidth;
            var upperHeight = UpperPageImage.ActualHeight;

            LowerPageImage.Clip = new RectangleGeometry { Rect = new Rect(0, lowerHeight / 2, lowerWidth, lowerHeight / 2) };
            UpperPageImage.Clip = new RectangleGeometry { Rect = new Rect(0, 0, upperWidth, upperHeight / 2) };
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

        /// <summary>Recolours the Back button for the current light or dark theme.</summary>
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
