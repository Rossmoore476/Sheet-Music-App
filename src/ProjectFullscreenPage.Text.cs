using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Sheet_Music_App.Ink;
using Sheet_Music_App.Storage;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Sheet_Music_App
{
    /// <summary>
    /// The project view's text boxes: the Home tab's Text box button; the Text tab, there while text boxes are selected; their
    /// menu; and their keys. (The boxes themselves are the page's: PageInkLayer.Text.cs.)
    /// </summary>
    public sealed partial class ProjectFullscreenPage
    {
        // The tab to go back to when the Text tab goes.
        private SelectorBarItem? _tabBeforeText;
        private bool _hidingTextTab;
        // The Text tab is being made to show what's selected: its own changes aren't the user's.
        private bool _updatingText;
        private List<TextStyle> _textStyles = new();
        // Ends the change being made with one of the Colors menus, when it closes.
        private Action? _endColorChange;

        private void InitializeText()
        {
            foreach (var font in TextLook.Fonts) FontBox.Items.Add(new ComboBoxItem { Content = font, FontFamily = new FontFamily(font) });
            foreach (var size in TextLook.Sizes) FontSizeBox.Items.Add(SizeText(size));
            _textStyles = AppSettings.Current.TextStyles?.Where(s => s?.Look != null && !string.IsNullOrWhiteSpace(s.Name)).ToList() ?? new List<TextStyle>();
            foreach (var style in _textStyles) style.Look = style.Look.Normalized();
            BuildStyleButtons();
            // (Before the ScrollViewer, or a button, does anything with them.)
            PreviewKeyDown += Text_PreviewKeyDown;
            // (Which colors need an outline on their buttons depends on the theme.)
            ActualThemeChanged += (_, _) => UpdateTextControls();
        }

        /// <summary>The project's editor is ready: its text boxes and this page work together.</summary>
        private void ConnectText(InkEditor ink)
        {
            ink.NewTextLook = (AppSettings.Current.NewTextLook ?? TextStyle.BuiltIn.First(s => s.Name == "Note").Look).Normalized();
            ink.SelectionChanged += (_, _) => UpdateTextTab();
            ink.SelectedBoxesChanged += (_, _) => UpdateTextControls();
            ink.DocumentFocusWanted += (_, _) => FocusDocument();
            ink.BoxMenuRequested += ShowBoxMenu;
        }

        /// <summary>A click in the document, but not on a page: typing in a text box ends, as it does for a click on one.</summary>
        private void FinishTypingOnClickOff(DependencyObject? source)
        {
            if (_ink?.IsTyping != true || !IsWithin(source, PdfScrollViewer)) return;
            for (var element = source; element != null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is PageInkLayer) return;
            }
            _ink.ClearSelection();
        }

        private void TextBoxButton_Click(object sender, RoutedEventArgs e) =>
            SetTool(_ink?.Tool == InkTool.TextBox ? InkTool.Select : InkTool.TextBox);

        #region The tab

        /// <summary>
        /// Shows the Text tab, and opens it, when text boxes (and nothing else) are selected; when they no longer are, it goes,
        /// and the tab that was open before is again. With only the tabs shown, it's there to open, but doesn't by itself.
        /// </summary>
        private void UpdateTextTab()
        {
            if (_ink?.HasOnlyBoxesSelected == true)
            {
                if (TextItem.Visibility != Visibility.Visible)
                {
                    _tabBeforeText = _lastSelectedTab ?? HomeItem;
                    TextItem.Visibility = Visibility.Visible;
                    UpdateTextControls();
                    if (IsRibbonShowing)
                    {
                        // (Laid out first, for the line under the open tab to slide to it.)
                        RibbonSelectorBar.UpdateLayout();
                        RibbonSelectorBar.SelectedItem = TextItem;
                    }
                }
                else UpdateTextControls();
                return;
            }
            if (TextItem.Visibility != Visibility.Visible || _hidingTextTab) return;
            // In a moment, if nothing's been selected by then: moved to another page, say, a text box is let go of and selected again.
            _hidingTextTab = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                _hidingTextTab = false;
                if (_ink?.HasOnlyBoxesSelected != true) HideTextTab();
            });
        }

        private void HideTextTab()
        {
            var focused = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            if (IsWithin(focused, TextRibbon) || IsWithin(focused, TextItem)) FocusDocument();
            if (ReferenceEquals(_lastSelectedTab, TextItem)) _lastSelectedTab = _tabBeforeText;
            if (ReferenceEquals(RibbonSelectorBar.SelectedItem, TextItem)) RibbonSelectorBar.SelectedItem = _tabBeforeText;
            TextItem.Visibility = Visibility.Collapsed;
        }

        private static string SizeText(double size) => size.ToString("0.#", CultureInfo.CurrentCulture);

        /// <summary>Makes the Text tab show how the selected text boxes look: a setting they don't share is left blank.</summary>
        private void UpdateTextControls()
        {
            if (_ink?.HasOnlyBoxesSelected != true) return;
            var boxes = _ink.SelectedBoxes;
            var looks = boxes.Select(b => b.Look).ToList();
            var first = looks[0];
            bool All(Func<TextLook, bool> has) => looks.All(has);

            _updatingText = true;
            var font = All(l => l.Font == first.Font) ? first.Font : null;
            FontBox.SelectedItem = FontBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Content == font);
            var size = All(l => Math.Abs(l.Size - first.Size) < 0.01) ? SizeText(first.Size) : string.Empty;
            FontSizeBox.SelectedItem = FontSizeBox.Items.OfType<string>().FirstOrDefault(s => s == size);
            if (FontSizeBox.Text != size) FontSizeBox.Text = size;
            SmallerTextButton.IsEnabled = looks.Any(l => l.Size > TextLook.MinSize);
            LargerTextButton.IsEnabled = looks.Any(l => l.Size < TextLook.MaxSize);
            BoldButton.IsChecked = All(l => l.Bold);
            ItalicButton.IsChecked = All(l => l.Italic);
            UnderlineButton.IsChecked = All(l => l.Underline);
            AlignLeftButton.IsChecked = All(l => l.Align == TextBoxAlign.Left);
            AlignCenterButton.IsChecked = All(l => l.Align == TextBoxAlign.Center);
            AlignRightButton.IsChecked = All(l => l.Align == TextBoxAlign.Right);
            foreach (var button in StylesPanel.Children.OfType<ToggleButton>())
            {
                button.IsChecked = button.Tag is TextStyle style && All(l => l with { Extra = null } == style.Look with { Extra = null });
            }
            // The Colors: each one's own, on its button.
            UpdateColorMarks(first);
            EditTextButton.IsEnabled = boxes.Count == 1;
            _updatingText = false;
        }

        private void UpdateColorMarks(TextLook look)
        {
            var text = PenPreset.ParseColor(look.Color);
            TextColorMark.Fill = new SolidColorBrush(text);
            TextColorMark.Stroke = OutlineFor(text);

            var bordered = look.Border != TextBoxBorder.None;
            var border = PenPreset.ParseColor(look.BorderColor);
            BorderColorMark.Stroke = bordered ? new SolidColorBrush(border) : null;
            BorderColorMark.RadiusX = BorderColorMark.RadiusY = look.Border switch { TextBoxBorder.Rounded => 3, TextBoxBorder.Circle => 7, _ => 0 };
            BorderColorOutline.Stroke = bordered ? OutlineFor(border) : null;
            BorderColorOutline.RadiusX = BorderColorOutline.RadiusY = look.Border switch { TextBoxBorder.Rounded => 4, TextBoxBorder.Circle => 8, _ => 0 };
            BorderNoneMark.Visibility = bordered ? Visibility.Collapsed : Visibility.Visible;

            var background = look.Background is string color ? PenPreset.ParseColor(color) : (Windows.UI.Color?)null;
            BackgroundColorMark.Fill = background is { } fill ? new SolidColorBrush(fill) : null;
            BackgroundColorMark.Stroke = background is { } edge ? OutlineFor(edge) : null;
            BackgroundNoneMark.Visibility = background == null ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// A gray outline for a color that can't be told from the ribbon (white in the light theme, say), or nothing: around any
        /// other it'd only be a pale fringe.
        /// </summary>
        private Brush? OutlineFor(Windows.UI.Color color)
        {
            static double Luminance(Windows.UI.Color c)
            {
                static double Linear(byte b) => b <= 10 ? b / 3294.6 : Math.Pow((b / 255.0 + 0.055) / 1.055, 2.4);
                return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
            }
            var ribbon = ActualTheme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 44, 44, 44) : Windows.UI.Color.FromArgb(255, 251, 251, 251);
            var (a, b) = (Luminance(color) + 0.05, Luminance(ribbon) + 0.05);
            return Math.Max(a, b) / Math.Min(a, b) < 1.25 ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 138, 138, 138)) : null;
        }

        #endregion

        #region Changing how they look

        /// <summary>Changes how each selected text box looks. The next one added looks the same.</summary>
        private void ChangeLook(string name, Func<TextLook, TextLook> change)
        {
            if (_ink?.HasOnlyBoxesSelected != true) return;
            _ink.ChangeSelectedBoxes(name, b => b with { Look = change(b.Look) });
            _ink.NewTextLook = _ink.SelectedBoxes[0].Look with { Extra = null };
            AppSettings.Current.NewTextLook = _ink.NewTextLook;
            // (A menu's slider changes it many times: saved once it closes.)
            if (_endColorChange == null) AppSettings.Current.Save();
            UpdateTextControls();
        }

        /// <summary>
        /// After a command on the ribbon: back to typing, if a text box was being typed in; or else to the document, for its
        /// keys, unless the command was given with the keyboard, which stays where it is.
        /// </summary>
        private void BackToDocument(object? from = null)
        {
            if (from is Control { FocusState: FocusState.Keyboard }) return;
            if (_ink?.ResumeTyping() != true) FocusDocument();
        }

        // (Pointer: Programmatic would draw a focus frame around the whole document when a key was pressed last.)
        private void FocusDocument() => PdfScrollViewer.Focus(FocusState.Pointer);

        private void FontBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingText || FontBox.SelectedItem is not ComboBoxItem { Content: string font }) return;
            ChangeLook("change font", l => l with { Font = font });
        }

        private void FontSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingText || FontSizeBox.SelectedItem is not string text) return;
            SetTextSize(text);
        }

        private void FontSizeBox_TextSubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
        {
            // (It's put back as it was if it's not a size.)
            args.Handled = true;
            SetTextSize(args.Text);
            UpdateTextControls();
        }

        private void SetTextSize(string text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var size) || double.IsNaN(size) || size <= 0) return;
            size = Math.Clamp(Math.Round(size, 1), TextLook.MinSize, TextLook.MaxSize);
            if (_ink?.SelectedBoxes.All(b => Math.Abs(b.Look.Size - size) < 0.01) == true) return;
            ChangeLook("change text size", l => l with { Size = size });
        }

        // (Chosen from the list: back to the document. Typed, Enter closes nothing, and focus stays for another try.)
        private void TextComboBox_DropDownClosed(object sender, object e) => DispatcherQueue.TryEnqueue(() => BackToDocument());

        private void SmallerTextButton_Click(object sender, RoutedEventArgs e)
        {
            StepTextSize(-1);
            BackToDocument(sender);
        }

        private void LargerTextButton_Click(object sender, RoutedEventArgs e)
        {
            StepTextSize(1);
            BackToDocument(sender);
        }

        /// <summary>Each text box a size up or down from its own.</summary>
        private void StepTextSize(int direction) => ChangeLook("change text size", l => l with { Size = l.SizeStep(direction) });

        private void ToggleBold() => Toggle("bold", l => l.Bold, (l, on) => l with { Bold = on });

        private void ToggleItalic() => Toggle("italic", l => l.Italic, (l, on) => l with { Italic = on });

        private void ToggleUnderline() => Toggle("underline", l => l.Underline, (l, on) => l with { Underline = on });

        // (On for all of them, unless they all have it.)
        private void Toggle(string name, Func<TextLook, bool> has, Func<TextLook, bool, TextLook> set)
        {
            if (_ink?.HasOnlyBoxesSelected != true) return;
            var on = !_ink.SelectedBoxes.All(b => has(b.Look));
            ChangeLook(name, l => set(l, on));
        }

        private void BoldButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleBold();
            BackToDocument(sender);
        }

        private void ItalicButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleItalic();
            BackToDocument(sender);
        }

        private void UnderlineButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleUnderline();
            BackToDocument(sender);
        }

        private void AlignButton_Click(object sender, RoutedEventArgs e)
        {
            var align = ReferenceEquals(sender, AlignRightButton) ? TextBoxAlign.Right : ReferenceEquals(sender, AlignCenterButton) ? TextBoxAlign.Center : TextBoxAlign.Left;
            ChangeLook("align text", l => l with { Align = align });
            // (Also when it was chosen already: the click unchecked its button.)
            UpdateTextControls();
            BackToDocument(sender);
        }

        #endregion

        #region Styles

        private const double StyleButtonWidth = 70;

        private void BuildStyleButtons()
        {
            StylesPanel.Children.Clear();
            foreach (var style in TextStyle.BuiltIn) StylesPanel.Children.Add(CreateStyleButton(style, own: false));
            foreach (var style in _textStyles) StylesPanel.Children.Add(CreateStyleButton(style, own: true));
            UpdateTextControls();
        }

        /// <summary>A style's button: a sample of it, over its name. The user's own have a menu, on a right-click.</summary>
        private ToggleButton CreateStyleButton(TextStyle style, bool own)
        {
            var button = new ToggleButton
            {
                Style = (Style)Resources["RibbonLargeToggleButtonStyle"],
                Width = StyleButtonWidth,
                Tag = style,
            };
            var look = style.Look;
            // (Black is shown in the ribbon's own text color, to be seen in the dark theme too.)
            void Color(FrameworkElement element, DependencyProperty property, string color)
            {
                if (color == "#000000") element.SetBinding(property, new Binding { Source = button, Path = new PropertyPath(nameof(Control.Foreground)) });
                else element.SetValue(property, new SolidColorBrush(PenPreset.ParseColor(color)));
            }
            var sample = new TextBlock
            {
                Text = style.Sample,
                FontFamily = new FontFamily(look.Font),
                FontSize = 17,
                FontWeight = look.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                FontStyle = look.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
                TextDecorations = look.Underline ? Windows.UI.Text.TextDecorations.Underline : Windows.UI.Text.TextDecorations.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Color(sample, TextBlock.ForegroundProperty, look.Color);
            var box = new Border
            {
                Child = sample,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (look.Background is string background && background != "#FFFFFF") box.Background = new SolidColorBrush(PenPreset.ParseColor(background));
            if (look.Border != TextBoxBorder.None || box.Background != null) box.Padding = new Thickness(7, 0, 7, 1);
            if (look.Border != TextBoxBorder.None)
            {
                box.BorderThickness = new Thickness(1.5);
                box.CornerRadius = new CornerRadius(look.Border switch { TextBoxBorder.Rounded => 4, TextBoxBorder.Circle => 12, _ => 0 });
                Color(box, Border.BorderBrushProperty, look.BorderColor);
            }
            var caption = new TextBlock { Text = style.Name, Style = (Style)Resources["RibbonLargeCaptionStyle"], TextTrimming = TextTrimming.CharacterEllipsis };
            button.Content = new StackPanel { Spacing = 2, Children = { new Grid { Height = 28, Children = { box } }, caption } };
            ToolTipService.SetToolTip(button, own ? $"{style.Name} (right-click to change it)" : style.Name);
            AutomationProperties.SetName(button, $"{style.Name} style");
            button.Click += (_, _) =>
            {
                ChangeLook("text style", l => style.Look with { Extra = l.Extra });
                UpdateTextControls();
                BackToDocument(button);
            };
            if (own) button.ContextFlyout = CreateStyleMenu(button, style);
            return button;
        }

        private MenuFlyout CreateStyleMenu(FrameworkElement button, TextStyle style)
        {
            var update = MenuItem("Update to match the selection", "\uE72C", () =>
            {
                if (_ink?.HasOnlyBoxesSelected != true) return;
                style.Look = _ink.SelectedBoxes[0].Look with { Extra = null };
                SaveStyles();
            });
            var rename = MenuItem("Rename", "\uE8AC", () => ShowNameFlyout(button, null, "Rename style", style.Name, "Rename", name =>
            {
                style.Name = name;
                SaveStyles();
            }));
            var delete = MenuItem("Delete style", "\uE74D", () =>
            {
                _textStyles.Remove(style);
                SaveStyles();
            });
            delete.Resources.MergedDictionaries.Add(Dialogs.RedHover());
            return new MenuFlyout { Items = { update, rename, new MenuFlyoutSeparator(), delete } };
        }

        private void SaveStyles()
        {
            AppSettings.Current.TextStyles = _textStyles;
            AppSettings.Current.Save();
            BuildStyleButtons();
        }

        private void AddStyleButton_Click(object sender, RoutedEventArgs e) => ShowAddStyle(AddStyleButton, null);

        /// <summary>Asks for a name, then keeps how the selected text box looks as a style of the user's own.</summary>
        private void ShowAddStyle(FrameworkElement target, Point? at)
        {
            if (_ink?.HasOnlyBoxesSelected != true) return;
            var look = _ink.SelectedBoxes[0].Look with { Extra = null };
            ShowNameFlyout(target, at, "Add style", string.Empty, "Add style", name =>
            {
                _textStyles.Add(new TextStyle { Name = name, Look = look });
                SaveStyles();
            });
        }

        private void ShowNameFlyout(FrameworkElement target, Point? at, string heading, string name, string action, Action<string> done)
        {
            var box = new TextBox { Text = name, PlaceholderText = "Name", MaxLength = 40 };
            AutomationProperties.SetName(box, "Style name");
            var button = new Button
            {
                Content = action,
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = name.Length > 0,
            };
            var flyout = new Flyout
            {
                Content = new StackPanel { Spacing = 8, Width = 240, Children = { Heading(heading), box, button } },
                Placement = FlyoutPlacementMode.Bottom,
            };
            void Finish()
            {
                var typed = box.Text.Trim();
                if (typed.Length == 0) return;
                flyout.Hide();
                done(typed);
            }
            box.TextChanged += (_, _) => button.IsEnabled = box.Text.Trim().Length > 0;
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter) return;
                e.Handled = true;
                Finish();
            };
            button.Click += (_, _) => Finish();
            flyout.Opened += (_, _) =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            };
            flyout.Closed += (_, _) => BackToDocument();
            if (at is Point position) flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
            else flyout.ShowAt(target);
        }

        #endregion

        #region Colors

        // Behind text: white first (it hides the music under it), then colors light enough to read it on.
        private static readonly string[] BackgroundSwatches = { "#FFFFFF", "#FFF3B0", "#FFD9A8", "#FFD1DC", "#D6F5C9", "#CDEBFF", "#E5D8FF", "#E6E6E6" };

        private static readonly double[] BorderWidths = { 0.5, 1, 1.5, 2, 3, 4.5, 6 };

        /// <summary>One of the Colors menus opened: what's done in it is one change to undo.</summary>
        private void BeginColorMenu(string name)
        {
            EndColorMenu();
            _endColorChange = _ink?.BeginBoxChange(name);
        }

        private void EndColorMenu()
        {
            if (_endColorChange is not { } end) return;
            _endColorChange = null;
            end();
            AppSettings.Current.Save();
        }

        private void ColorMenu_Closed(object sender, object e)
        {
            EndColorMenu();
            // A color made with More colors joins the Draw tab's own colors.
            if (_ink?.HasOnlyBoxesSelected == true)
            {
                var look = _ink.SelectedBoxes[0].Look;
                var color = ReferenceEquals(sender, TextColorFlyout) ? look.Color
                    : ReferenceEquals(sender, BorderFlyout) ? look.BorderColor : look.Background;
                if (color != null && !BackgroundSwatches.Contains(color)) AddCustomColor(color);
            }
            BackToDocument();
        }

        private void TextColorFlyout_Opening(object sender, object e)
        {
            BeginColorMenu("text color");
            var panel = new StackPanel { Spacing = 8, Width = PenMenuWidth };
            panel.Children.Add(Heading("Color"));
            AddColorChoices(panel, PenPreset.SwatchesFor(PenKind.Pen).Append("#FFFFFF").ToList(), l => l.Color, null,
                color => ChangeLook("text color", l => l with { Color = color! }));
            AddOpacity(panel, l => l.Opacity, opacity => ChangeLook("text opacity", l => l with { Opacity = opacity }));
            TextColorFlyout.Content = panel;
        }

        private void BorderFlyout_Opening(object sender, object e)
        {
            BeginColorMenu("border");
            var panel = new StackPanel { Spacing = 8, Width = PenMenuWidth };

            var widthHeading = Heading("Thickness");
            var lines = new Grid { ColumnSpacing = 4, Height = 32, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };

            // Which border: a small drawing of each, over its name.
            panel.Children.Add(Heading("Style"));
            var styles = new Grid { ColumnSpacing = 4, Height = 56 };
            panel.Children.Add(styles);
            foreach (var border in Enum.GetValues<TextBoxBorder>())
            {
                var button = new ToggleButton { Style = (Style)Resources["RibbonSmallToggleButtonStyle"], HorizontalContentAlignment = HorizontalAlignment.Center, Tag = border };
                var shape = new Rectangle { Width = 24, Height = 20, StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Center };
                shape.SetBinding(Shape.StrokeProperty, new Binding { Source = button, Path = new PropertyPath(nameof(Control.Foreground)) });
                if (border == TextBoxBorder.None) shape.StrokeDashArray = new DoubleCollection { 1, 2 };
                if (border == TextBoxBorder.Rounded) shape.RadiusX = shape.RadiusY = 5;
                if (border == TextBoxBorder.Circle)
                {
                    shape.Width = 20;
                    shape.RadiusX = shape.RadiusY = 10;
                }
                button.Content = new StackPanel { Spacing = 4, Children = { shape, new TextBlock { Text = border.ToString(), HorizontalAlignment = HorizontalAlignment.Center } } };
                AutomationProperties.SetName(button, border == TextBoxBorder.None ? "No border" : $"{border} border");
                button.Click += (_, _) => Change(l => l with { Border = border });
                Grid.SetColumn(button, styles.ColumnDefinitions.Count);
                styles.ColumnDefinitions.Add(new ColumnDefinition());
                styles.Children.Add(button);
            }

            // Picking a color, thickness or line for no border gives it one.
            static TextLook Bordered(TextLook look) => look.Border == TextBoxBorder.None ? look with { Border = TextBoxBorder.Box } : look;

            panel.Children.Add(Heading("Color"));
            AddColorChoices(panel, PenPreset.SwatchesFor(PenKind.Pen).Append("#FFFFFF").ToList(), l => l.Border == TextBoxBorder.None ? null : l.BorderColor, null,
                color => Change(l => Bordered(l) with { BorderColor = color! }));

            panel.Children.Add(widthHeading);
            var width = new Slider
            {
                Minimum = 0,
                Maximum = BorderWidths.Length - 1,
                StepFrequency = 1,
                TickFrequency = 1,
                TickPlacement = TickPlacement.Outside,
                SnapsTo = SliderSnapsTo.Ticks,
                IsThumbToolTipEnabled = false,
                Value = BorderWidths.Select((w, i) => (Distance: Math.Abs(w - FirstLook.BorderWidth), Index: i)).Min().Index,
            };
            AutomationProperties.SetName(width, "Thickness");
            panel.Children.Add(width);

            panel.Children.Add(Heading("Line"));
            panel.Children.Add(lines);
            foreach (var dashed in new[] { false, true })
            {
                var button = new ToggleButton { Style = (Style)Resources["RibbonSmallToggleButtonStyle"], HorizontalContentAlignment = HorizontalAlignment.Center, Tag = dashed };
                var line = new Line { X2 = 40, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center };
                if (dashed) line.StrokeDashArray = new DoubleCollection { TextBoxLayout.DashLength, TextBoxLayout.DashGap };
                line.SetBinding(Shape.StrokeProperty, new Binding { Source = button, Path = new PropertyPath(nameof(Control.Foreground)) });
                button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { line, new TextBlock { Text = dashed ? "Dashed" : "Solid", VerticalAlignment = VerticalAlignment.Center } } };
                AutomationProperties.SetName(button, dashed ? "Dashed line" : "Solid line");
                button.Click += (_, _) => Change(l => Bordered(l) with { BorderDashed = dashed });
                Grid.SetColumn(button, dashed ? 1 : 0);
                lines.Children.Add(button);
            }

            width.ValueChanged += (_, args) => Change(l => Bordered(l) with { BorderWidth = BorderWidths[(int)Math.Clamp(Math.Round(args.NewValue), 0, BorderWidths.Length - 1)] });

            void Change(Func<TextLook, TextLook> change)
            {
                ChangeLook("border", change);
                Show();
            }
            void Show()
            {
                var look = FirstLook;
                foreach (var button in styles.Children.OfType<ToggleButton>()) button.IsChecked = (TextBoxBorder)button.Tag == look.Border;
                foreach (var button in lines.Children.OfType<ToggleButton>()) button.IsChecked = look.Border != TextBoxBorder.None && (bool)button.Tag == look.BorderDashed;
                widthHeading.Text = $"Thickness: {SizeText(look.BorderWidth)}";
                (panel.Tag as Action)?.Invoke();
            }
            Show();
            BorderFlyout.Content = panel;
        }

        private void BackgroundFlyout_Opening(object sender, object e)
        {
            BeginColorMenu("background");
            var panel = new StackPanel { Spacing = 8, Width = PenMenuWidth };
            panel.Children.Add(Heading("Color"));
            Slider? opacity = null;
            void ShowOpacity()
            {
                if (opacity != null) opacity.IsEnabled = FirstLook.Background != null;
            }
            AddColorChoices(panel, BackgroundSwatches, l => l.Background, "No background", color =>
            {
                ChangeLook("background", l => l with { Background = color });
                ShowOpacity();
            });
            opacity = AddOpacity(panel, l => l.BackgroundOpacity, value => ChangeLook("background opacity", l => l with { BackgroundOpacity = value }));
            ShowOpacity();
            BackgroundFlyout.Content = panel;
        }

        /// <summary>How the (first) selected text box looks.</summary>
        private TextLook FirstLook => _ink?.SelectedBoxes.FirstOrDefault()?.Look ?? new TextLook();

        /// <summary>
        /// Adds colors to pick to a menu, as the pen menu has them: circles, and a rainbow for more. The panel's Tag is what
        /// shows which is chosen again, after something else in the menu changed it.
        /// </summary>
        /// <param name="none">What to call no color at all, if that can be picked.</param>
        private void AddColorChoices(StackPanel panel, IReadOnlyList<string> offered, Func<TextLook, string?> current, string? none, Action<string?> pick)
        {
            var swatches = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 36, ItemHeight = 36, MaximumRowsOrColumns = 8 };
            panel.Children.Add(swatches);
            var picker = CreateColorPicker(PenPreset.ParseColor(current(FirstLook) ?? "#FFFFFF"));
            picker.Visibility = Visibility.Collapsed;
            panel.Children.Add(picker);
            var moreChosen = false;

            void Pick(string? color)
            {
                // One of these after More colors: the picker goes away again.
                picker.Visibility = Visibility.Collapsed;
                moreChosen = false;
                pick(color);
                if (color != null) picker.Color = PenPreset.ParseColor(color);
                Fill();
            }

            void Fill()
            {
                swatches.Children.Clear();
                var now = current(FirstLook);
                if (none != null) swatches.Children.Add(CreateNoColorSwatch(!moreChosen && now == null, none, () => Pick(null)));
                foreach (var color in offered)
                {
                    swatches.Children.Add(CreateSwatch(new SolidColorBrush(PenPreset.ParseColor(color)), !moreChosen && color == now, 32, SwatchName(color), () => Pick(color)));
                }
                var more = CreateSwatch(RainbowBrush(), moreChosen || (now != null && !offered.Contains(now)), 32, "More colors", () =>
                {
                    moreChosen = true;
                    picker.Visibility = Visibility.Visible;
                    Fill();
                    if (swatches.Children.LastOrDefault() is Control again) again.Focus(FocusState.Programmatic);
                });
                swatches.Children.Add(more);
            }
            Fill();
            panel.Tag = (Action)Fill;

            picker.ColorChanged += (_, args) =>
            {
                var color = PenPreset.ToHex(args.NewColor);
                if (!moreChosen || color == current(FirstLook)) return;
                pick(color);
                Fill();
            };
        }

        private static string SwatchName(string color) => color switch
        {
            "#FFFFFF" => "White",
            "#FFF3B0" => "Light yellow",
            "#FFD9A8" => "Light orange",
            "#FFD1DC" => "Light pink",
            "#D6F5C9" => "Light green",
            "#CDEBFF" => "Light blue",
            "#E5D8FF" => "Light purple",
            "#E6E6E6" => "Light gray",
            _ => PenPreset.ColorName(color),
        };

        /// <summary>No color: an empty circle with a line across it.</summary>
        private Button CreateNoColorSwatch(bool chosen, string name, Action click)
        {
            var swatch = CreateSwatch(new SolidColorBrush(Microsoft.UI.Colors.Transparent), chosen, 32, name, click);
            var line = new Line { X1 = 9, Y1 = 23, X2 = 23, Y2 = 9, StrokeThickness = 2, Stroke = new SolidColorBrush(PenPreset.ParseColor("#D13438")), IsHitTestVisible = false };
            ((Grid)swatch.Content).Children.Add(line);
            return swatch;
        }

        private Slider AddOpacity(StackPanel panel, Func<TextLook, double> current, Action<double> set)
        {
            var heading = Heading("Opacity");
            panel.Children.Add(heading);
            var slider = new Slider
            {
                Minimum = PenPreset.MinOpacity * 100,
                Maximum = 100,
                StepFrequency = 5,
                TickFrequency = 10,
                TickPlacement = TickPlacement.Outside,
                Value = Math.Round(current(FirstLook) * 100),
            };
            AutomationProperties.SetName(slider, "Opacity");
            panel.Children.Add(slider);
            void Show() => heading.Text = $"Opacity: {current(FirstLook).ToString("P0", CultureInfo.CurrentCulture)}";
            Show();
            slider.ValueChanged += (_, args) =>
            {
                set(Math.Clamp(args.NewValue / 100, PenPreset.MinOpacity, 1));
                Show();
            };
            return slider;
        }

        #endregion

        #region Commands, menu and keys

        private void EditTextButton_Click(object sender, RoutedEventArgs e)
        {
            if (_ink?.IsTyping == true) _ink.ResumeTyping();
            else _ink?.EditSelectedBox();
        }

        private void TextDuplicateButton_Click(object sender, RoutedEventArgs e)
        {
            DuplicateInk();
            BackToDocument(sender);
        }

        private void TextDeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (CanEditInk) _ink!.DeleteSelection();
            BackToDocument();
        }

        private static MenuFlyoutItem MenuItem(string text, string glyph, Action click, string? keys = null)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            // (Only shown: the page has the shortcuts themselves.)
            if (keys != null) item.KeyboardAcceleratorTextOverride = keys;
            item.Click += (_, _) => click();
            return item;
        }

        /// <summary>A right-click on a text box, now selected.</summary>
        private void ShowBoxMenu(PageInkLayer layer, Point at)
        {
            if (_ink is not { } ink) return;
            var onlyBoxes = ink.HasOnlyBoxesSelected;
            var edit = MenuItem("Edit text", "\uE70F", ink.EditSelectedBox, "Enter");
            edit.IsEnabled = onlyBoxes && ink.SelectedBoxes.Count == 1;
            var paste = MenuItem("Paste", "\uE77F", PasteInk, "Ctrl+V");
            paste.IsEnabled = InkEditor.CanPaste();
            var save = MenuItem("Save as style", "\uE710", () => ShowAddStyle(layer, at));
            save.IsEnabled = onlyBoxes;
            var delete = MenuItem("Delete", "\uE74D", () => ink.DeleteSelection(), "Delete");
            delete.Resources.MergedDictionaries.Add(Dialogs.RedHover());
            var menu = new MenuFlyout
            {
                Items =
                {
                    edit,
                    new MenuFlyoutSeparator(),
                    MenuItem("Cut", "\uE8C6", CutInk, "Ctrl+X"),
                    MenuItem("Copy", "\uE8C8", CopyInk, "Ctrl+C"),
                    paste,
                    MenuItem("Duplicate", "\uF5ED", DuplicateInk, "Ctrl+D"),
                    new MenuFlyoutSeparator(),
                    save,
                    new MenuFlyoutSeparator(),
                    delete,
                },
            };
            menu.ShowAt(layer, at);
        }

        private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

        /// <summary>
        /// Keys for the selected text boxes: Ctrl+B, I and U, and Ctrl+Shift+&gt; and &lt; for the size (while typing too); and in
        /// the document, Enter to type in one, and the arrows to move it a little (with Shift, further).
        /// </summary>
        private void Text_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!CanEditInk || !_ink!.HasOnlyBoxesSelected || XamlRoot == null) return;
            var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            var inDocument = IsWithin(focused, PdfScrollViewer);
            // (Another box being typed in, such as the zoom's, has its own keys.)
            if (!inDocument && focused is TextBox) return;
            bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift), alt = IsDown(VirtualKey.Menu);
            if (alt) return;
            if (HandleTextKey(e.Key, ctrl, shift, inDocument)) e.Handled = true;
        }

        private bool HandleTextKey(VirtualKey key, bool ctrl, bool shift, bool inDocument)
        {
            const double Nudge = 1, FarNudge = 10;
            if (ctrl)
            {
                switch (key)
                {
                    case VirtualKey.B when !shift: ToggleBold(); return true;
                    case VirtualKey.I when !shift: ToggleItalic(); return true;
                    case VirtualKey.U when !shift: ToggleUnderline(); return true;
                    case (VirtualKey)190 when shift: StepTextSize(1); return true;
                    case (VirtualKey)188 when shift: StepTextSize(-1); return true;
                }
                return false;
            }
            if (!inDocument || _ink!.IsTyping) return false;
            var by = shift ? FarNudge : Nudge;
            switch (key)
            {
                case VirtualKey.Left: return _ink.NudgeSelection(-by, 0);
                case VirtualKey.Right: return _ink.NudgeSelection(by, 0);
                case VirtualKey.Up: return _ink.NudgeSelection(0, -by);
                case VirtualKey.Down: return _ink.NudgeSelection(0, by);
                case VirtualKey.Enter when _ink.SelectedBoxes.Count == 1:
                    _ink.EditSelectedBox();
                    return true;
            }
            return false;
        }

        #endregion
    }
}
