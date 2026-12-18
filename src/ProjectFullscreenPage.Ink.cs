using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Sheet_Music_App.Ink;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Foundation;
using Windows.System;

namespace Sheet_Music_App
{
    /// <summary>
    /// The project view's ink: the Draw tab's tools and pens, the Home tab's recent pens, each page's ink layer, Undo and
    /// Redo (in the title bar), and saving it all as it's drawn (<see cref="AnnotationStore"/>).
    /// </summary>
    public sealed partial class ProjectFullscreenPage
    {
        // How many of the Draw tab's pens the Home tab shows (its first ones), before the highlighter.
        private const int HomePenCount = 3;
        // Pages either side of those in view whose ink is drawn ready, so scrolling on finds it there.
        private const int InkAhead = 3;

        private AnnotationStore? _annotations;
        private InkEditor? _ink;
        private List<PenPreset> _pens = new();
        private PenPreset _highlighter = PenPreset.DefaultHighlighter();
        // When the project's "last modified" was last moved on for annotation changes (not on every save while drawing).
        private DateTime _modifiedRecorded = DateTime.MinValue;

        /// <summary>The open project's annotation history (for Undo and Redo in the title bar), once it has loaded.</summary>
        internal AnnotationHistory? AnnotationHistory => _ink?.History;

        internal bool HasUnsavedAnnotations => _annotations?.HasUnsavedChanges == true;

        private void InitializeInk()
        {
            FollowChecked(EraserChevron, EraserToolButton);
            FollowChecked(HomeEraserChevron, HomeEraserToolButton);
            // Pens and the highlighter as saved. (Settings saved while the Draw tab offered pencils and several
            // highlighters: a pencil becomes a pen, and the first highlighter is the highlighter.)
            var saved = AppSettings.Current.Pens?.Where(p => p != null).ToList() ?? new List<PenPreset>();
            _pens = saved.Where(p => p.Kind != PenKind.Highlighter).Select(p => p.Normalized(PenKind.Pen)).ToList();
            if (_pens.Count == 0) _pens = PenPreset.Defaults();
            _highlighter = (AppSettings.Current.Highlighter ?? saved.FirstOrDefault(p => p.Kind == PenKind.Highlighter))?.Normalized(PenKind.Highlighter)
                ?? PenPreset.DefaultHighlighter();
            DrawWithTouchButton.IsChecked = AppSettings.Current.DrawWithTouch;

            AddInkAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control, UndoAnnotation);
            AddInkAccelerator(VirtualKey.Y, VirtualKeyModifiers.Control, RedoAnnotation);
            AddInkAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, RedoAnnotation);
            AddInkAccelerator(VirtualKey.Delete, VirtualKeyModifiers.None, () => _ink?.DeleteSelection());
            AddInkAccelerator(VirtualKey.X, VirtualKeyModifiers.Control, CutInk);
            AddInkAccelerator(VirtualKey.C, VirtualKeyModifiers.Control, CopyInk);
            AddInkAccelerator(VirtualKey.V, VirtualKeyModifiers.Control, PasteInk);
            AddInkAccelerator(VirtualKey.D, VirtualKeyModifiers.Control, DuplicateInk);

            // Paste is only offered while there's ink to paste.
            Loaded += (_, _) =>
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += Clipboard_ContentChanged;
                UpdateCommandButtons();
            };
            Unloaded += (_, _) => Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= Clipboard_ContentChanged;

            UpdatePenButtons();
            UpdateCommandButtons();
        }

        /// <summary>
        /// A shortcut for the annotations, which leaves the key alone while typing in a box (the zoom box's own undo, say).
        /// </summary>
        private void AddInkAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                if (XamlRoot != null && FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
                action();
                args.Handled = true;
            };
            KeyboardAccelerators.Add(accelerator);
        }

        #region Loading and saving

        /// <summary>
        /// Before the pages are laid out: the project's annotations, read from its folder (a whole project's ink is small,
        /// so it's all read at once). Annotations of PDFs no longer in the project are cleared away first.
        /// </summary>
        private async Task LoadAnnotationsAsync(Project project, string projectFolder)
        {
            if (_annotations != null && !AppSettings.IsSameFolder(_annotations.ProjectFolder, projectFolder))
            {
                await _annotations.FlushAsync();
                _annotations = null;
            }
            if (_annotations == null)
            {
                var allPdfIds = project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).ToList();
                try
                {
                    AnnotationStore.RemoveOrphans(projectFolder, allPdfIds);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Couldn't tidy the annotations: " + ex);
                }
                _annotations = new AnnotationStore(projectFolder);
                _annotations.Saved += (_, _) => _ = RecordAnnotationsModifiedAsync(force: false);
                _annotations.Saved += (_, _) => RecordSaved();
                _annotations.SaveFailed += (_, message) => _saveError = message;
                _annotations.UnsavedChanged += (_, _) => ReportSaveState();
                _ink = new InkEditor(_annotations) { ActivePen = _pens.FirstOrDefault(), DrawWithTouch = AppSettings.Current.DrawWithTouch };
                _ink.ToolChanged += (_, _) => UpdateToolButtons();
                _ink.SelectionChanged += (_, _) => UpdateCommandButtons();
                _ink.History.Changed += (_, _) => UpdateCommandButtons();
                _ink.Zoom = PdfScrollViewer.ZoomFactor;
                UpdateToolButtons();
                MainWindow.Current?.SetUndoTarget(this);
                UpdateCommandButtons();
            }
            // (Only the pages shown need their ink: those of hidden pieces stay on disk, untouched.)
            await _annotations.LoadAsync(_pieces.SelectMany(p => p.Pdfs).Select(p => p.Id));
        }

        /// <summary>The ink layer over a page: its own size, so the zoom scales it with the page.</summary>
        private PageInkLayer? CreateInkLayer(Guid pdfId, uint pageIndex, Size size)
        {
            if (_ink == null || _annotations == null) return null;
            return new PageInkLayer(_ink, _annotations.GetInk(pdfId, (int)pageIndex), size);
        }

        /// <summary>Draws the ink of the pages in view and those near them.</summary>
        private void RenderInkNear(int first, int last)
        {
            for (int i = Math.Max(0, first - InkAhead); i <= Math.Min(_documentPages.Count - 1, last + InkAhead); i++)
            {
                _documentPages[i].InkLayer?.EnsureRendered();
            }
        }

        /// <summary>Saves any annotation changes not saved yet (before an export, print or present, and as the project closes).</summary>
        internal async Task FlushAnnotationsAsync()
        {
            if (_annotations == null) return;
            var unsaved = _annotations.HasUnsavedChanges;
            await _annotations.FlushAsync();
            if (unsaved) await RecordAnnotationsModifiedAsync(force: true);
        }

        /// <summary>The project is closing: its annotations are saved, and its selection and history go.</summary>
        internal async Task CloseAnnotationsAsync()
        {
            _ink?.ClearSelection();
            await FlushAnnotationsAsync();
        }

        /// <summary>
        /// Moves the project's "last modified" on, as annotations changed it: now and then while drawing, and once more
        /// when the project closes. Read from disk, so nothing else about the project is changed.
        /// </summary>
        private async Task RecordAnnotationsModifiedAsync(bool force)
        {
            if (_storage == null || _projectId is not Guid id) return;
            if (!force && DateTime.UtcNow - _modifiedRecorded < TimeSpan.FromSeconds(30)) return;
            _modifiedRecorded = DateTime.UtcNow;
            try
            {
                if (await _storage.LoadProjectAsync(id) is Project project) await _storage.SaveProjectAsync(project);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't record that the project changed: " + ex);
            }
        }

        #endregion

        #region Undo and Redo

        internal void UndoAnnotation()
        {
            if (_ink == null || PresentViewControl.Visibility == Visibility.Visible) return;
            _ink.ClearSelection();
            _ink.History.Undo();
        }

        internal void RedoAnnotation()
        {
            if (_ink == null || PresentViewControl.Visibility == Visibility.Visible) return;
            _ink.ClearSelection();
            _ink.History.Redo();
        }

        private void HomeUndoButton_Click(object sender, RoutedEventArgs e) => UndoAnnotation();

        private void HomeRedoButton_Click(object sender, RoutedEventArgs e) => RedoAnnotation();

        #endregion

        #region Clipboard

        private bool CanEditInk => _ink != null && PresentViewControl.Visibility != Visibility.Visible;

        private void CutInk()
        {
            if (CanEditInk) _ink!.CutSelection();
        }

        private void CopyInk()
        {
            if (CanEditInk && _ink!.CopySelection()) UpdateCommandButtons();
        }

        private void DuplicateInk()
        {
            if (CanEditInk) _ink!.DuplicateSelection();
        }

        /// <summary>
        /// Pastes ink onto the page with the selection, or else the page being read (under the middle of the view).
        /// </summary>
        private void PasteInk()
        {
            if (!CanEditInk) return;
            var layer = _ink!.SelectionLayer;
            if (layer == null)
            {
                var index = GetCurrentPageIndex();
                if (index < 0 || index >= _documentPages.Count) return;
                layer = _documentPages[index].InkLayer;
            }
            if (layer == null) return;
            _ink.Paste(layer, VisiblePart(layer));
        }

        /// <summary>The part of a page in view, in its own DIPs (the whole page if it can't be told).</summary>
        private Rect VisiblePart(PageInkLayer layer)
        {
            var page = new Rect(0, 0, layer.Width, layer.Height);
            try
            {
                var view = PdfScrollViewer.TransformToVisual(layer)
                    .TransformBounds(new Rect(0, 0, PdfScrollViewer.ViewportWidth, PdfScrollViewer.ViewportHeight));
                view.Intersect(page);
                return view.IsEmpty || view.Width < 1 || view.Height < 1 ? page : view;
            }
            catch (ArgumentException)
            {
                return page;
            }
        }

        private void CutButton_Click(object sender, RoutedEventArgs e) => CutInk();

        private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyInk();

        private void PasteButton_Click(object sender, RoutedEventArgs e) => PasteInk();

        private void DuplicateButton_Click(object sender, RoutedEventArgs e) => DuplicateInk();

        private void Clipboard_ContentChanged(object? sender, object e) => DispatcherQueue.TryEnqueue(UpdateCommandButtons);

        /// <summary>The Home tab's Clipboard and Actions: offered when they'd do something.</summary>
        private void UpdateCommandButtons()
        {
            var selection = _ink?.HasSelection == true;
            CutButton.IsEnabled = selection;
            CopyButton.IsEnabled = selection;
            DuplicateButton.IsEnabled = selection;
            PasteButton.IsEnabled = _ink != null && InkEditor.CanPaste();
            var history = _ink?.History;
            HomeUndoButton.IsEnabled = history?.CanUndo == true;
            HomeRedoButton.IsEnabled = history?.CanRedo == true;
            ToolTipService.SetToolTip(HomeUndoButton, history?.UndoName is string undo ? $"Undo {undo} (Ctrl+Z)" : "Undo (Ctrl+Z)");
            ToolTipService.SetToolTip(HomeRedoButton, history?.RedoName is string redo ? $"Redo {redo} (Ctrl+Y)" : "Redo (Ctrl+Y)");
        }

        #endregion

        #region Tools

        private void SelectToolButton_Click(object sender, RoutedEventArgs e) => SetTool(InkTool.Select);

        private void LassoToolButton_Click(object sender, RoutedEventArgs e) => SetTool(InkTool.Lasso);

        private void EraserToolButton_Click(object sender, RoutedEventArgs e)
        {
            // A click on the eraser when it's already the tool opens its menu (as a pen's does).
            if (_ink?.Tool == InkTool.Eraser)
            {
                UpdateToolButtons();
                FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);
                return;
            }
            SetTool(InkTool.Eraser);
        }

        private void SetTool(InkTool tool)
        {
            if (_ink != null) _ink.Tool = tool;
            UpdateToolButtons();
        }

        /// <summary>Erase all ink on this page: the page being read (under the middle of the view).</summary>
        private void EraseAllMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var index = GetCurrentPageIndex();
            if (_ink == null || index < 0 || index >= _documentPages.Count) return;
            if (_documentPages[index].InkLayer is { } layer) _ink.EraseAll(layer.Ink);
        }

        private void DrawWithTouchButton_Click(object sender, RoutedEventArgs e)
        {
            var on = DrawWithTouchButton.IsChecked == true;
            if (_ink != null) _ink.DrawWithTouch = on;
            AppSettings.Current.DrawWithTouch = on;
            AppSettings.Current.Save();
        }

        /// <summary>Checks the button of the tool (or pen) in use, and only that one.</summary>
        private void UpdateToolButtons()
        {
            var tool = _ink?.Tool ?? InkTool.Select;
            SelectToolButton.IsChecked = HomeSelectToolButton.IsChecked = tool == InkTool.Select;
            LassoToolButton.IsChecked = HomeLassoToolButton.IsChecked = tool == InkTool.Lasso;
            EraserToolButton.IsChecked = HomeEraserToolButton.IsChecked = tool == InkTool.Eraser;
            var pen = tool == InkTool.Pen ? _ink?.ActivePen : null;
            HighlighterButton.IsChecked = pen != null && pen.Id == _highlighter.Id;
            foreach (var button in PensPanel.Children.Concat(HomePensPanel.Children).OfType<ToggleButton>())
            {
                button.IsChecked = pen != null && button.Tag is PenPreset preset && preset.Id == pen.Id;
            }
        }

        #endregion

        #region Pens

        // The colors of the pen menu's More colors swatch, a rainbow.
        private static readonly string[] RainbowColors = { "#FF3B30", "#FF9500", "#FFCC00", "#34C759", "#00C7BE", "#007AFF", "#AF52DE", "#FF2D92" };

        /// <summary>Builds the Draw tab's pen buttons, its highlighter and colors, and the Home tab's pens.</summary>
        private void UpdatePenButtons()
        {
            PensPanel.Children.Clear();
            foreach (var pen in _pens) PensPanel.Children.Add(CreatePenButton(pen, PenButtonWidth));
            UpdateHighlighter();
            UpdateHomePens();
            UpdateToolButtons();
        }

        /// <summary>The Home tab's pens: the Draw tab's first ones, in its order, and the highlighter.</summary>
        private void UpdateHomePens()
        {
            HomePensPanel.Children.Clear();
            foreach (var pen in _pens.Take(HomePenCount).Append(_highlighter)) HomePensPanel.Children.Add(CreatePenButton(pen, PenButtonWidth));
            UpdateToolButtons();
        }

        // The pens' and highlighter's buttons, on both tabs: narrower than the ribbon's large buttons (they have no
        // captions to fit), so a row of them takes less room. (HighlighterButton's width in XAML matches.)
        private const double PenButtonWidth = 40;

        /// <summary>
        /// A drawing of the pen (or highlighter), as the Segoe Fluent icons draw them (Edit's pen, Highlight's highlighter),
        /// but with a longer body to fill the ribbon, and its tip filled in its color; and, at the bottom of its button, a
        /// small chevron while it's the pen in use, as a click on it then opens its menu.
        /// </summary>
        private static FrameworkElement PenGraphic(PenPreset pen, ToggleButton button)
        {
            // Drawn in the icon font's units (an icon is 256 across), at the ribbon's icon size (24), with its line weight.
            const double Scale = 24.0 / 256;
            const double Longer = 130;
            static string Y(double y) => (y + Longer).ToString(CultureInfo.InvariantCulture);
            // (The tip at the pen's opacity, so a faint pen looks faint; a highlighter's light colors shown solid.)
            var tip = new SolidColorBrush(pen.ColorValue) { Opacity = pen.IsHighlighter ? 1 : Math.Max(pen.EffectiveOpacity, 0.2) };
            Path Shape(string markup, Brush? fill)
            {
                var geometry = InkRendering.ParseGeometry(markup);
                geometry.Transform = new ScaleTransform { ScaleX = Scale, ScaleY = Scale };
                var path = new Path
                {
                    Data = geometry,
                    Fill = fill,
                    StrokeThickness = 1.5,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };
                // Outlined in the button's text color, which follows the app's theme (and dims when it's disabled).
                path.SetBinding(Microsoft.UI.Xaml.Shapes.Shape.StrokeProperty, new Binding { Source = button, Path = new PropertyPath(nameof(Control.Foreground)) });
                return path;
            }
            var canvas = new Canvas
            {
                Width = 226 * Scale,
                Height = (262 + Longer) * Scale,
                HorizontalAlignment = HorizontalAlignment.Center,
                // (Up into the button's top padding, to leave the chevron room.)
                Margin = new Thickness(0, -2, 0, 0),
            };
            // (The button's content fills it, so the chevron sits at its bottom.)
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            if (pen.IsHighlighter)
            {
                // The chisel tip, filled; the collar; and the body.
                canvas.Children.Add(Shape($"M 58,{Y(130)} L 58,{Y(252)} L 164,{Y(202)} Q 171,{Y(198)} 171,{Y(190)} L 171,{Y(130)} Z", tip));
                canvas.Children.Add(Shape($"M 31,{Y(90)} L 31,{Y(118)} Q 31,{Y(130)} 43,{Y(130)} L 183,{Y(130)} Q 195,{Y(130)} 195,{Y(118)} L 195,{Y(90)}", null));
                canvas.Children.Add(Shape($"M 8,8 L 8,{Y(65)} Q 8,{Y(90)} 33,{Y(90)} L 193,{Y(90)} Q 218,{Y(90)} 218,{Y(65)} L 218,8", null));
            }
            else
            {
                // The cone, filled; the body; and the point.
                canvas.Children.Add(Shape($"M 28,{Y(65)} L 81,{Y(178)} L 143,{Y(178)} L 196,{Y(65)} Z", tip));
                canvas.Children.Add(Shape($"M 8,8 L 8,{Y(45)} Q 8,{Y(65)} 28,{Y(65)} L 196,{Y(65)} Q 216,{Y(65)} 216,{Y(45)} L 216,8", null));
                canvas.Children.Add(Shape($"M 89,{Y(178)} L 89,{Y(230)} Q 89,{Y(252)} 112,{Y(252)} Q 135,{Y(252)} 135,{Y(230)} L 135,{Y(178)}", null));
            }
            var chevron = new FontIcon
            {
                Glyph = "\uE70D",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                // (Down into the button's bottom padding.)
                Margin = new Thickness(0, 0, 0, -2),
            };
            Grid.SetRow(chevron, 1);
            // Hidden (its room kept, so the pen doesn't jump) unless the pen is the one in use.
            FollowChecked(chevron, button);
            var content = new Grid
            {
                RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
                Children = { canvas, chevron },
            };
            return content;
        }

        /// <summary>
        /// Shows a button's chevron only while it's checked (the tool in use, whose next click opens its menu); hidden, it
        /// keeps its room, so nothing moves. Followed only while it's shown: the highlighter's button keeps its place as
        /// its drawing is redone.
        /// </summary>
        private static void FollowChecked(FrameworkElement chevron, ToggleButton button)
        {
            void ShowChevron(object? sender, RoutedEventArgs? e) => chevron.Opacity = button.IsChecked == true ? 1 : 0;
            chevron.Loaded += (_, _) =>
            {
                button.Checked += ShowChevron;
                button.Unchecked += ShowChevron;
                ShowChevron(null, null);
            };
            chevron.Unloaded += (_, _) =>
            {
                button.Checked -= ShowChevron;
                button.Unchecked -= ShowChevron;
            };
            ShowChevron(null, null);
        }

        /// <summary>
        /// A pen's button: a drawing of it. A click picks it; a click on the pen in use (or a right-click) opens its color,
        /// opacity and size.
        /// </summary>
        private ToggleButton CreatePenButton(PenPreset pen, double width = double.NaN)
        {
            var button = new ToggleButton
            {
                Style = (Style)Resources["RibbonLargeToggleButtonStyle"],
                Tag = pen,
            };
            if (!double.IsNaN(width)) button.Width = width;
            button.Content = PenGraphic(pen, button);
            var description = pen.Describe();
            ToolTipService.SetToolTip(button, $"{description}. Click again for more.");
            AutomationProperties.SetName(button, description);
            button.Click += (_, _) => PenButton_Click(button, pen);
            button.RightTapped += (_, e) =>
            {
                e.Handled = true;
                ShowPenFlyout(button, pen);
            };
            return button;
        }

        private void PenButton_Click(ToggleButton button, PenPreset pen)
        {
            if (_ink == null) return;
            if (_ink.Tool == InkTool.Pen && _ink.ActivePen?.Id == pen.Id)
            {
                UpdateToolButtons();
                ShowPenFlyout(button, pen);
                return;
            }
            UsePen(pen);
        }

        private void UsePen(PenPreset pen)
        {
            if (_ink == null) return;
            _ink.ActivePen = pen;
            _ink.Tool = InkTool.Pen;
            UpdateToolButtons();
        }

        private void AddPenButton_Click(object sender, RoutedEventArgs e)
        {
            // A copy of the pen in use (or a black pen), to change as wanted.
            var pen = _ink?.ActivePen is { IsHighlighter: false } active ? active.Clone() : new PenPreset();
            _pens.Add(pen);
            SavePens();
            UpdatePenButtons();
            UsePen(pen);
            // Straight to its settings: a new pen is added to be changed.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (PensPanel.Children.OfType<ToggleButton>().FirstOrDefault(b => b.Tag == pen) is { } button) ShowPenFlyout(button, pen);
            });
        }

        private void SavePens()
        {
            AppSettings.Current.Pens = _pens;
            AppSettings.Current.Highlighter = _highlighter;
            AppSettings.Current.Save();
        }

        #endregion

        #region Highlighter

        /// <summary>The highlighter's button (a drawing of it, in its color) and the colors beside it.</summary>
        private void UpdateHighlighter()
        {
            HighlighterButton.Content = PenGraphic(_highlighter, HighlighterButton);
            var description = _highlighter.Describe();
            ToolTipService.SetToolTip(HighlighterButton, $"{description}. Click again for more.");
            AutomationProperties.SetName(HighlighterButton, description);

            HighlighterColorsPanel.Children.Clear();
            var swatches = PenPreset.SwatchesFor(PenKind.Highlighter);
            for (var i = 0; i < swatches.Count; i++)
            {
                var color = swatches[i];
                var index = i;
                var chosen = PenPreset.Normalize(color) == _highlighter.Color;
                var swatch = CreateSwatch(new SolidColorBrush(PenPreset.ParseColor(color)), chosen, 22, PenPreset.ColorName(color) + " highlighter", () =>
                {
                    _highlighter.Color = PenPreset.Normalize(color);
                    SavePens();
                    UsePen(_highlighter);
                    if (_ink?.ActivePen?.Id == _highlighter.Id) _ink.ActivePen = _highlighter;
                    // (Not while this swatch's click is being handled: it would go from under it.)
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        UpdateHighlighter();
                        UpdateHomePens();
                        (HighlighterColorsPanel.Children.ElementAtOrDefault(index) as Control)?.Focus(FocusState.Programmatic);
                    });
                });
                Grid.SetRow(swatch, i / 3);
                Grid.SetColumn(swatch, i % 3);
                HighlighterColorsPanel.Children.Add(swatch);
            }
        }

        private void HighlighterButton_Click(object sender, RoutedEventArgs e)
        {
            if (_ink == null) return;
            if (_ink.Tool == InkTool.Pen && _ink.ActivePen?.Id == _highlighter.Id)
            {
                UpdateToolButtons();
                ShowPenFlyout(HighlighterButton, _highlighter);
                return;
            }
            UsePen(_highlighter);
        }

        private void HighlighterButton_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            e.Handled = true;
            ShowPenFlyout(HighlighterButton, _highlighter);
        }

        #endregion

        #region Pen menu

        /// <summary>
        /// A color to pick: a circle of it, with a slightly larger grey circle behind it while it's hovered (its style,
        /// ColorSwatchButtonStyle), and a ring in the accent color round the one chosen.
        /// </summary>
        private Button CreateSwatch(Brush fill, bool chosen, double size, string name, Action click)
        {
            var content = new Grid();
            // (Colors from ThemeBrushes, which follows the app's theme.)
            if (chosen)
            {
                var ring = new Ellipse { StrokeThickness = 2 };
                ring.SetBinding(Shape.StrokeProperty, new Binding { Source = ThemeBrushes, Path = new PropertyPath(nameof(Border.Background)) });
                content.Children.Add(ring);
            }
            var circle = new Ellipse
            {
                Margin = new Thickness(chosen ? 4 : 3),
                Fill = fill,
                StrokeThickness = 1,
            };
            // (So black shows in the dark theme, and white and yellow in the light.)
            circle.SetBinding(Shape.StrokeProperty, new Binding { Source = ThemeBrushes, Path = new PropertyPath(nameof(Border.BorderBrush)) });
            content.Children.Add(circle);
            var swatch = new Button
            {
                Style = (Style)Resources["ColorSwatchButtonStyle"],
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size / 2),
                Content = content,
            };
            ToolTipService.SetToolTip(swatch, name);
            AutomationProperties.SetName(swatch, name);
            swatch.Click += (_, _) => click();
            return swatch;
        }

        private static Brush RainbowBrush()
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            for (var i = 0; i < RainbowColors.Length; i++)
            {
                brush.GradientStops.Add(new GradientStop { Color = PenPreset.ParseColor(RainbowColors[i]), Offset = i / (double)(RainbowColors.Length - 1) });
            }
            return brush;
        }

        /// <summary>
        /// A pen's (or the highlighter's) color, opacity and size, changed as they're picked. The pen's buttons are rebuilt
        /// once the flyout closes (rebuilding the one it's attached to would close it).
        /// </summary>
        private void ShowPenFlyout(FrameworkElement target, PenPreset pen)
        {
            var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
            var panel = new StackPanel { Spacing = 8, Width = 296 };
            var changed = false;

            void Apply()
            {
                changed = true;
                SavePens();
                if (_ink?.ActivePen?.Id == pen.Id) _ink.ActivePen = pen;
            }

            // Color: the swatches, then a rainbow for more colors.
            panel.Children.Add(Heading("Color"));
            var swatches = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 36, ItemHeight = 36, MaximumRowsOrColumns = 8 };
            panel.Children.Add(swatches);
            var picker = new ColorPicker
            {
                Visibility = Visibility.Collapsed,
                IsAlphaEnabled = false,
                IsMoreButtonVisible = false,
                IsColorChannelTextInputVisible = false,
                IsHexInputVisible = true,
                ColorSpectrumShape = ColorSpectrumShape.Box,
                Color = pen.ColorValue,
            };
            panel.Children.Add(picker);

            // Opacity.
            var opacityHeading = Heading("Opacity");
            panel.Children.Add(opacityHeading);
            var maxOpacity = pen.IsHighlighter ? PenPreset.MaxHighlighterOpacity : 1;
            var opacity = new Slider
            {
                Minimum = PenPreset.MinOpacity * 100,
                Maximum = maxOpacity * 100,
                StepFrequency = 5,
                TickFrequency = 10,
                TickPlacement = TickPlacement.Outside,
                Value = Math.Round(pen.EffectiveOpacity * 100),
            };
            AutomationProperties.SetName(opacity, "Opacity");
            panel.Children.Add(opacity);

            // Size.
            var sizeHeading = Heading("Size");
            panel.Children.Add(sizeHeading);
            var sizes = PenPreset.SizesFor(pen.Kind);
            var size = new Slider
            {
                Minimum = 0,
                Maximum = sizes.Count - 1,
                StepFrequency = 1,
                TickFrequency = 1,
                TickPlacement = TickPlacement.Outside,
                SnapsTo = SliderSnapsTo.Ticks,
                Value = sizes.Select((s, i) => (Distance: Math.Abs(s - pen.Size), Index: i)).Min().Index,
            };
            AutomationProperties.SetName(size, "Size");
            panel.Children.Add(size);

            void ShowValues()
            {
                opacityHeading.Text = $"Opacity: {pen.EffectiveOpacity.ToString("P0", CultureInfo.CurrentCulture)}";
                sizeHeading.Text = $"Size: {pen.Size.ToString("0.#", CultureInfo.CurrentCulture)}";
            }

            // More colors picked: it's the one chosen (its ring), whatever color the picker is on.
            var moreChosen = false;

            void FillSwatches()
            {
                swatches.Children.Clear();
                var offered = PenPreset.SwatchesFor(pen.Kind);
                foreach (var color in offered)
                {
                    var chosen = !moreChosen && PenPreset.Normalize(color) == PenPreset.Normalize(pen.Color);
                    swatches.Children.Add(CreateSwatch(new SolidColorBrush(PenPreset.ParseColor(color)), chosen, 32, PenPreset.ColorName(color), () =>
                    {
                        // One of these after More colors: the picker goes away again.
                        picker.Visibility = Visibility.Collapsed;
                        moreChosen = false;
                        pen.Color = PenPreset.Normalize(color);
                        picker.Color = pen.ColorValue;
                        Apply();
                        FillSwatches();
                    }));
                }
                // More colors: chosen when the pen's color is none of the swatches'.
                var custom = moreChosen || !offered.Any(c => PenPreset.Normalize(c) == PenPreset.Normalize(pen.Color));
                var more = CreateSwatch(RainbowBrush(), custom, 32, "More colors", () =>
                {
                    // Chosen at once (the pen keeps its color until the picker moves), and the picker shows.
                    moreChosen = true;
                    picker.Visibility = Visibility.Visible;
                    FillSwatches();
                    if (swatches.Children.LastOrDefault() is Control again) again.Focus(FocusState.Programmatic);
                });
                swatches.Children.Add(more);
            }

            FillSwatches();
            ShowValues();

            opacity.ValueChanged += (_, args) =>
            {
                pen.Opacity = Math.Clamp(args.NewValue / 100, PenPreset.MinOpacity, maxOpacity);
                ShowValues();
                Apply();
            };
            size.ValueChanged += (_, args) =>
            {
                pen.Size = sizes[(int)Math.Clamp(Math.Round(args.NewValue), 0, sizes.Count - 1)];
                ShowValues();
                Apply();
            };
            picker.ColorChanged += (_, args) =>
            {
                if (PenPreset.Normalize(PenPreset.ToHex(args.NewColor)) == PenPreset.Normalize(pen.Color)) return;
                pen.Color = PenPreset.ToHex(args.NewColor);
                Apply();
                FillSwatches();
            };

            // Delete pen (not the last one, and not the highlighter).
            if (!pen.IsHighlighter && _pens.Count > 1)
            {
                var delete = new Button { Content = "Delete pen", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
                delete.Click += (_, _) =>
                {
                    flyout.Hide();
                    _pens.Remove(pen);
                    if (_ink?.ActivePen?.Id == pen.Id)
                    {
                        _ink.ActivePen = _pens.FirstOrDefault();
                        if (_ink.Tool == InkTool.Pen) _ink.Tool = InkTool.Select;
                    }
                    SavePens();
                    changed = true;
                };
                panel.Children.Add(delete);
            }

            flyout.Content = panel;
            flyout.Closed += (_, _) =>
            {
                if (!changed) return;
                // Rebuilt, focus would move on to the next button: it stays on the pen (if it wasn't deleted).
                // (Its button may be on the Draw tab or among Home's recent pens: the same one again, in the same place.
                // The highlighter's button isn't rebuilt, only redrawn.)
                var parent = target.Parent as Panel;
                UpdatePenButtons();
                if (ReferenceEquals(target, HighlighterButton))
                {
                    HighlighterButton.Focus(FocusState.Programmatic);
                }
                else if (parent?.Children.OfType<ToggleButton>().FirstOrDefault(b => b.Tag is PenPreset p && p.Id == pen.Id) is { } button)
                {
                    button.Focus(FocusState.Programmatic);
                }
                else if (ReferenceEquals(parent, PensPanel))
                {
                    AddPenButton.Focus(FocusState.Programmatic);
                }
            };
            flyout.ShowAt(target);
        }

        private static TextBlock Heading(string text) => new()
        {
            Text = text,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        };

        #endregion
    }
}
