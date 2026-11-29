using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Sheet_Music_App
{
    /// <summary>
    /// A page with a frame on it the shape of a piece card's preview (<see cref="PreviewFrame"/>), which can be moved
    /// up and down the page: dragged, put where the page is clicked, or moved with the arrow keys.
    /// </summary>
    public sealed partial class PreviewFramePicker : UserControl
    {
        // The most room the page takes in the dialog.
        private const double MaxPageWidth = 360;
        private const double MaxPageHeight = 420;

        // In DIPs, as shown.
        private readonly double _pageHeight;
        private readonly double _frameHeight;
        private double _top;

        // While dragging: how far below the frame's top it was grabbed.
        private double? _grabOffset;

        /// <param name="pageWidth">The page's width (any units; only its shape matters).</param>
        /// <param name="top">Where the frame starts, as a fraction of the page's height from its top.</param>
        public PreviewFramePicker(ImageSource page, double pageWidth, double pageHeight, double top)
        {
            InitializeComponent();
            // Up and down is the only way the frame moves.
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);

            var scale = Math.Min(MaxPageWidth / pageWidth, MaxPageHeight / pageHeight);
            Root.Width = pageWidth * scale;
            Root.Height = _pageHeight = pageHeight * scale;
            PageImage.Source = page;
            _frameHeight = PreviewFrame.HeightFraction(pageWidth, pageHeight) * _pageHeight;
            FrameBox.Height = _frameHeight;
            MoveFrame(top * _pageHeight);
        }

        /// <summary>Where the frame starts, as a fraction of the page's height from its top.</summary>
        public double Top => _top / _pageHeight;

        private double MaxTop => _pageHeight - _frameHeight;

        /// <summary>Puts the frame's top this far down the page (in DIPs as shown), kept on the page.</summary>
        private void MoveFrame(double top)
        {
            var oldPercent = Percent(_top);
            _top = Math.Clamp(top, 0, MaxTop);
            FrameBox.Margin = new Thickness(0, _top, 0, 0);
            ShadeAbove.Height = _top;
            ShadeBelow.Height = MaxTop - _top;

            if (FrameworkElementAutomationPeer.FromElement(this) is AutomationPeer peer && oldPercent != Percent(_top))
            {
                peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, oldPercent, Percent(_top));
            }
        }

        // For screen readers: how far down the page the frame starts, in percent.
        private double Percent(double top) => Math.Round(top / _pageHeight * 100);

        private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var y = e.GetCurrentPoint(Root).Position.Y;
            // Grabbing the frame keeps hold of it where it was grabbed; clicking elsewhere centres it there.
            _grabOffset = y >= _top && y <= _top + _frameHeight ? y - _top : _frameHeight / 2;
            MoveFrame(y - _grabOffset.Value);
            Root.CapturePointer(e.Pointer);
            Focus(FocusState.Pointer);
            e.Handled = true;
        }

        private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_grabOffset is not double offset) return;
            MoveFrame(e.GetCurrentPoint(Root).Position.Y - offset);
            e.Handled = true;
        }

        private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _grabOffset = null;
            Root.ReleasePointerCaptures();
        }

        protected override void OnKeyDown(KeyRoutedEventArgs e)
        {
            double? to = e.Key switch
            {
                VirtualKey.Up => _top - _pageHeight * 0.02,
                VirtualKey.Down => _top + _pageHeight * 0.02,
                VirtualKey.PageUp => _top - _frameHeight,
                VirtualKey.PageDown => _top + _frameHeight,
                VirtualKey.Home => 0,
                VirtualKey.End => MaxTop,
                _ => null,
            };
            if (to is double top)
            {
                MoveFrame(top);
                e.Handled = true;
            }
            else
            {
                base.OnKeyDown(e);
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new PickerAutomationPeer(this);

        /// <summary>A slider to screen readers: how far down the page the frame starts, in percent.</summary>
        private sealed partial class PickerAutomationPeer : FrameworkElementAutomationPeer, IRangeValueProvider
        {
            private readonly PreviewFramePicker _owner;

            public PickerAutomationPeer(PreviewFramePicker owner) : base(owner) => _owner = owner;

            protected override object GetPatternCore(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);

            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;

            protected override string GetClassNameCore() => nameof(PreviewFramePicker);

            public bool IsReadOnly => false;
            public double Minimum => 0;
            public double Maximum => _owner.Percent(_owner.MaxTop);
            public double SmallChange => 2;
            public double LargeChange => _owner.Percent(_owner._frameHeight);
            public double Value => _owner.Percent(_owner._top);
            public void SetValue(double value) => _owner.MoveFrame(value / 100 * _owner._pageHeight);
        }
    }
}
