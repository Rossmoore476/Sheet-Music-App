using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Sheet_Music_App
{
    /// <summary>
    /// The picture behind Home's welcome: three printed score pages fanned out on a desk, rising from the banner's bottom
    /// right corner (they run off its bottom and right edges). On linen in light theme; in dark theme, on a dark desk under
    /// a lamp. The pages are from the full score of Holst's The Planets, which is public domain (Boosey &amp; Hawkes, plate
    /// 15970; IMSLP's scan, #05396): in the middle and in front, the opening of Jupiter (the PDF's page 75, printed 73); to
    /// its left and right, the PDF's pages 77 and 78 (printed 75 and 76). Each is just its ink (Assets/Welcome, made by
    /// tools/welcome-pages.py), over paper that follows the theme. Where the text beside it leaves too little room it's
    /// drawn smaller, then without its left page, then not at all (<see cref="FitBeside"/>). It fills the banner and rounds
    /// its corners. Only decoration, so assistive technology skips it.
    /// </summary>
    public sealed class ScoreDeskArt : Grid
    {
        // The picture is drawn in a box this size, whose right and bottom edges are the banner's.
        private const double ArtWidth = 899, ArtHeight = 220;
        // How far in from the right edge it reaches (with the shadows): with all three pages, and without the left one.
        private const double FullReach = 455, FrontReach = 361;
        // Where the text leaves less room, the fan slides off the right edge, up to this far, before it's drawn smaller.
        // It's never drawn smaller than MinScale, and stays TextGap from the text.
        private const double MaxSlide = 120, MinScale = 0.75, TextGap = 16;
        private const float Corner = 8; // (OverlayCornerRadius)
        // A page: the score's shape (its scans are 0.757 as wide as they're tall). The page images are made for this
        // size, and for each page's angle (tools/welcome-pages.py).
        private const double PageWidth = 230, PageHeight = 304;
        // The fan: the pages turn about this point, below the bottom edge, with their centres this far above it.
        private static readonly Point Pivot = new(784, 408);
        private const double FanRadius = 228;

        /// <summary>A theme's colors. The pages' ink is black in both (the paper is light in both).</summary>
        private sealed record Palette(
            Color Ground1, Color Ground2, Color Paper1, Color Paper2,
            Color Shadow, float ShadowOpacity,
            double LampOpacity, double VignetteOpacity, double GrainOpacity,
            Color Heading, Color Subtitle);

        private static readonly Palette Light = new(
            Rgb(0xEDE8DF), Rgb(0xDCD4C7), Rgb(0xFFFFFF), Rgb(0xF2EEE7),
            Rgb(0x4A3A22), 0.30f,
            0, 0, 0.45,
            Rgb(0x1F1C18), Rgb(0x5A544B));

        private static readonly Palette Dark = new(
            Rgb(0x161D33), Rgb(0x0B0F1C), Rgb(0xEFE8DA), Rgb(0xC7BFAF),
            Rgb(0x000000), 0.62f,
            0.20, 0.70, 0.45,
            Rgb(0xFFFFFF), Rgb(0xC3C8D8));

        private static readonly Color LampColor = Rgb(0xFFD7A0), NightColor = Rgb(0x05070F);

        /// <summary>The welcome's heading and subtitle colors, to go with the picture in this theme.</summary>
        public static (Color Heading, Color Subtitle) TextColors(bool dark) =>
            dark ? (Dark.Heading, Dark.Subtitle) : (Light.Heading, Light.Subtitle);

        private readonly LinearGradientBrush _ground = Gradient(new Point(0, 0), new Point(1, 1), 0, 1);
        private readonly LinearGradientBrush _paper = Gradient(new Point(0, 0), new Point(1, 1), 0, 1);
        // The lamp's glow and the vignette (dark theme). Radial gradients are drawn by the compositor, which doesn't see a
        // change to a gradient stop's color, so each is made anew for a theme (ApplyTheme) and, the vignette, for where it's
        // centred (FitStage): changed in place, the dark theme's vignette stayed in the light theme.
        private readonly Rectangle _lamp = new() { Width = ArtWidth, Height = ArtHeight };
        private readonly Rectangle _vignette = new();
        private Palette? _palette;
        private Point _vignetteCenter = new(740, 30);

        private readonly Canvas _stage = new();
        private readonly Canvas _art = new() { Width = ArtWidth, Height = ArtHeight };
        private readonly Canvas _fan = new();
        private readonly ScaleTransform _scale = new() { CenterX = ArtWidth, CenterY = ArtHeight };
        private readonly Image _grain = new() { Stretch = Stretch.None };
        private readonly FrameworkElement _leftPage;
        private readonly List<DropShadow> _shadows = new();
        private readonly CompositionRoundedRectangleGeometry _clip;
        private double _textRight;

        public ScoreDeskArt()
        {
            IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);

            // The desk, with a fine grain; then the picture, placed against the right and bottom edges (FitStage); then
            // the vignette (dark theme). (The grain and the picture are on canvases, so the banner is the size its text
            // makes it, not theirs.)
            Children.Add(new Rectangle { Fill = _ground });
            var grainLayer = new Canvas();
            grainLayer.Children.Add(_grain);
            Children.Add(grainLayer);
            Children.Add(_stage);
            Children.Add(_vignette);
            _stage.Children.Add(_art);
            _art.RenderTransform = _scale;
            _grain.Source = Grain();

            _art.Children.Add(_lamp);
            _art.Children.Add(_fan);
            // The fan, back to front: the side pages, then the middle one over both.
            _leftPage = AddPage("HolstPlanets-p77.png", -40);
            AddPage("HolstPlanets-p78.png", 2);
            AddPage("HolstPlanets-p75.png", -20);

            var visual = ElementCompositionPreview.GetElementVisual(this);
            _clip = visual.Compositor.CreateRoundedRectangleGeometry();
            _clip.CornerRadius = new Vector2(Corner);
            visual.Clip = visual.Compositor.CreateGeometricClip(_clip);

            SizeChanged += (_, _) => FitStage();
            ActualThemeChanged += (_, _) => ApplyTheme();
            Loaded += (_, _) => ApplyTheme();
            ApplyTheme();
        }

        /// <summary>
        /// Fits the picture beside text reaching <paramref name="textRight"/> in from the left edge: as it is if there's
        /// room; if not, with the fan slid right, partly off the edge (up to <see cref="MaxSlide"/>); then without its left
        /// page; then smaller (down to <see cref="MinScale"/>); and if even that won't fit, not at all (the desk stays).
        /// </summary>
        public void FitBeside(double textRight)
        {
            _textRight = textRight;
            FitStage();
        }

        private void FitStage()
        {
            var width = ActualWidth;
            var height = ActualHeight;
            if (width <= 0) return;
            _clip.Size = new Vector2((float)width, (float)height);
            Canvas.SetLeft(_art, width - ArtWidth);
            Canvas.SetTop(_art, height - ArtHeight);
            var center = new Point(width - (ArtWidth - 740), 30);
            if (center != _vignetteCenter)
            {
                _vignetteCenter = center;
                PaintVignette();
            }

            var room = width - _textRight - TextGap;
            var left = room >= FullReach - MaxSlide;
            // (In whole DIPs, so the pages stay on whole pixels at 100%.)
            var slide = left ? Math.Round(Math.Clamp(FullReach - room, 0, MaxSlide)) : MaxSlide;
            var scale = Math.Min(1, room / ((left ? FullReach : FrontReach) - slide));
            Canvas.SetLeft(_fan, slide);
            _leftPage.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
            _art.Visibility = scale >= MinScale ? Visibility.Visible : Visibility.Collapsed;
            _scale.ScaleX = _scale.ScaleY = Math.Max(scale, MinScale);
        }

        private void ApplyTheme()
        {
            var p = ActualTheme == ElementTheme.Dark ? Dark : Light;
            _ground.GradientStops[0].Color = p.Ground1;
            _ground.GradientStops[1].Color = p.Ground2;
            _paper.GradientStops[0].Color = p.Paper1;
            _paper.GradientStops[1].Color = p.Paper2;
            _palette = p;
            var lamp = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = new Point(720, 0),
                GradientOrigin = new Point(720, 0),
                RadiusX = 340,
                RadiusY = 340,
            };
            lamp.GradientStops.Add(new GradientStop { Offset = 0, Color = WithOpacity(LampColor, p.LampOpacity) });
            lamp.GradientStops.Add(new GradientStop { Offset = 1, Color = WithOpacity(LampColor, 0) });
            // (None at all where there's no glow: the light theme.)
            _lamp.Fill = p.LampOpacity > 0 ? lamp : null;
            PaintVignette();
            _grain.Opacity = p.GrainOpacity;
            foreach (var shadow in _shadows)
            {
                shadow.Color = p.Shadow;
                shadow.Opacity = p.ShadowOpacity;
            }
        }

        /// <summary>The vignette, darkening the desk's far edges away from the lamp: in the dark theme only.</summary>
        private void PaintVignette()
        {
            if (_palette is not { VignetteOpacity: > 0 } p)
            {
                _vignette.Fill = null;
                return;
            }
            var vignette = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = _vignetteCenter,
                GradientOrigin = _vignetteCenter,
                RadiusX = 600,
                RadiusY = 600,
            };
            var clear = WithOpacity(NightColor, 0);
            vignette.GradientStops.Add(new GradientStop { Offset = 0, Color = clear });
            vignette.GradientStops.Add(new GradientStop { Offset = 0.45, Color = clear });
            vignette.GradientStops.Add(new GradientStop { Offset = 1, Color = WithOpacity(NightColor, p.VignetteOpacity) });
            _vignette.Fill = vignette;
        }

        #region Drawing

        /// <summary>
        /// A page of printed music in the fan, turned <paramref name="angle"/> degrees about <see cref="Pivot"/>, with its
        /// shadow: paper, then <paramref name="asset"/>'s ink (a file in Assets/Welcome). The ink is already turned to
        /// this angle, so it's drawn upright, in its bounding box (<see cref="InkBox"/>) centred on the page.
        /// </summary>
        private Canvas AddPage(string asset, double angle)
        {
            var radians = angle * Math.PI / 180;
            // (In whole DIPs, so at 100% the paper and the ink line up to the pixel.)
            var cx = Math.Round(Pivot.X + FanRadius * Math.Sin(radians));
            var cy = Math.Round(Pivot.Y - FanRadius * Math.Cos(radians));
            var group = new Canvas();

            var page = new Canvas
            {
                Width = PageWidth,
                Height = PageHeight,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = angle },
            };
            Canvas.SetLeft(page, cx - PageWidth / 2);
            Canvas.SetTop(page, cy - PageHeight / 2);
            var shadowHost = new Canvas { Width = PageWidth, Height = PageHeight };
            page.Children.Add(shadowHost);
            AddShadow(shadowHost, new Vector2((float)PageWidth, (float)PageHeight), angle, 4, 7, 14);
            page.Children.Add(new Rectangle { Width = PageWidth, Height = PageHeight, Fill = _paper });
            group.Children.Add(page);

            // Decoded to the size it's shown at, in the display's pixels, so it's drawn without being scaled again.
            // (Given to the image before it's loaded.)
            var (width, height) = InkBox(radians);
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = width };
            var ink = new Image { Width = width, Height = height, Stretch = Stretch.Fill, Source = bitmap };
            bitmap.UriSource = new Uri("ms-appx:///Assets/Welcome/" + asset);
            Canvas.SetLeft(ink, cx - width / 2);
            Canvas.SetTop(ink, cy - height / 2);
            group.Children.Add(ink);

            _fan.Children.Add(group);
            return group;
        }

        /// <summary>
        /// The size of a page's ink image, in DIPs: the page's bounding box once it's turned, with a margin, made a multiple
        /// of 4 (a whole number of pixels at 125%, 150% and 175% too). tools/welcome-pages.py makes the images this size.
        /// </summary>
        private static (int Width, int Height) InkBox(double radians)
        {
            var cos = Math.Abs(Math.Cos(radians));
            var sin = Math.Abs(Math.Sin(radians));
            static int Round(double size) => (int)Math.Ceiling((size + 2) / 4) * 4;
            return (Round(PageWidth * cos + PageHeight * sin), Round(PageWidth * sin + PageHeight * cos));
        }

        /// <summary>
        /// A soft shadow cast by a rectangle <paramref name="size"/> big drawn over <paramref name="host"/>. The light is the
        /// same for everything, from the upper left, so the offset (<paramref name="dx"/>, <paramref name="dy"/>) is on the
        /// desk: turned back against the thing's own turn.
        /// </summary>
        private void AddShadow(UIElement host, Vector2 size, double angle, double dx, double dy, float blur)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            var shadow = compositor.CreateDropShadow();
            shadow.BlurRadius = blur;
            var r = -angle * Math.PI / 180;
            shadow.Offset = new Vector3((float)(dx * Math.Cos(r) - dy * Math.Sin(r)), (float)(dx * Math.Sin(r) + dy * Math.Cos(r)), 0);
            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = size;
            sprite.Shadow = shadow;
            ElementCompositionPreview.SetElementChildVisual(host, sprite);
            _shadows.Add(shadow);
        }

        /// <summary>
        /// A fine grain for the desk, as linen has: light and dark specks, faint. Made once (1040 by 300, as wide as Home's
        /// content gets) and shared.
        /// </summary>
        private static WriteableBitmap Grain()
        {
            if (s_grain != null) return s_grain;
            const int Width = 1040, Height = 300;
            var bitmap = new WriteableBitmap(Width, Height);
            var pixels = new byte[Width * Height * 4];
            var random = new Random(7);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                // From a dark speck (-1) to a light one (1), most of them near nothing. (Premultiplied: a light speck is
                // white at its opacity, a dark one black.)
                var v = random.NextDouble() * 2 - 1;
                var alpha = (byte)(v * v * 28);
                var shade = v > 0 ? alpha : (byte)0;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = shade;
                pixels[i + 3] = alpha;
            }
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            return s_grain = bitmap;
        }
        private static WriteableBitmap? s_grain;

        #endregion

        #region Helpers

        private static LinearGradientBrush Gradient(Point start, Point end, params double[] offsets)
        {
            var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
            foreach (var offset in offsets) brush.GradientStops.Add(new GradientStop { Offset = offset });
            return brush;
        }

        private static Color Rgb(uint rgb) => Color.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        private static Color WithOpacity(Color color, double opacity) => Color.FromArgb((byte)Math.Round(opacity * 255), color.R, color.G, color.B);

        #endregion
    }
}
