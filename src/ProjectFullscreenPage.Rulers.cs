using System.Linq;
using Microsoft.UI.Xaml;
using Sheet_Music_App.Storage;
using Windows.Foundation;

namespace Sheet_Music_App
{
    /// <summary>
    /// The project view's rulers (View > Show > Ruler), across the top and down the left of the document, as in Word: in inches, or
    /// centimeters (Metric ruler). They measure the page with what's selected, or else the page being read. They're part of the
    /// editor, so they aren't there while presenting.
    /// </summary>
    public sealed partial class ProjectFullscreenPage
    {
        private void InitializeRulers()
        {
            // (After its own handler, which can fit the pages to its new size.)
            PdfScrollViewer.SizeChanged += (_, _) => UpdateRulers();
            MetricRulerCheckBox.IsChecked = AppSettings.Current.MetricRuler;
            ShowRulers(AppSettings.Current.ShowRuler);
        }

        private void RulerCheckBox_Click(object sender, RoutedEventArgs e)
        {
            var show = RulerCheckBox.IsChecked == true;
            ShowRulers(show);
            AppSettings.Current.ShowRuler = show;
            AppSettings.Current.Save();
        }

        private void MetricRulerCheckBox_Click(object sender, RoutedEventArgs e)
        {
            AppSettings.Current.MetricRuler = MetricRulerCheckBox.IsChecked == true;
            AppSettings.Current.Save();
            UpdateRulers();
        }

        private void ShowRulers(bool show)
        {
            RulerCheckBox.IsChecked = MetricRulerCheckBox.IsEnabled = show;
            TopRuler.Visibility = LeftRuler.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            UpdateRulers();
        }

        /// <summary>Puts the rulers along the page they measure, as the view moves or zooms, or another page is the one.</summary>
        private void UpdateRulers()
        {
            if (TopRuler.Visibility != Visibility.Visible) return;
            if (RuledPage() is not { } page)
            {
                TopRuler.Clear();
                LeftRuler.Clear();
                return;
            }
            // (Inside the card's border.)
            var corner = page.Card.TransformToVisual(PdfScrollViewer).TransformPoint(new Point(1, 1));
            var zoom = PdfScrollViewer.ZoomFactor;
            var metric = MetricRulerCheckBox.IsChecked == true;
            TopRuler.ShowPage(corner.X, page.Size.Width, zoom, metric);
            LeftRuler.ShowPage(corner.Y, page.Size.Height, zoom, metric);
        }

        /// <summary>The page with what's selected, while any of it is in view; or else the page being read.</summary>
        private DocumentPage? RuledPage()
        {
            if (_ink?.SelectionLayer is { } layer && _documentPages.FirstOrDefault(p => ReferenceEquals(p.InkLayer, layer)) is { } selected)
            {
                var card = selected.Card;
                var inView = ViewOnPages();
                inView.Intersect(new Rect(card.ActualOffset.X, card.ActualOffset.Y, card.ActualWidth, card.ActualHeight));
                if (!inView.IsEmpty) return selected;
            }
            return PageBeingRead()?.Page;
        }
    }
}
