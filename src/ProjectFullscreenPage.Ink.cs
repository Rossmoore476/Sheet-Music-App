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
        // How many of the Draw tab's pens the Home tab shows (its first ones), before the first highlighter.
        private const int HomePenCount = 3;
        // Pages either side of those in view whose ink is drawn ready, so scrolling on finds it there.
        private const int InkAhead = 3;

        private AnnotationStore? _annotations;
        private InkEditor? _ink;
        private List<PenPreset> _pens = new();
        private List<PenPreset> _highlighters = new();
        // When the project's "last modified" was last moved on for annotation changes (not on every save while drawing).
        private DateTime _modifiedRecorded = DateTime.MinValue;

        // Every PDF in the project, those of hidden pieces too (Erase all ink in project).
        private IReadOnlyList<Guid> _allPdfIds = Array.Empty<Guid>();

        /// <summary>The open project's annotation history (for Undo and Redo in the title bar), once it has loaded.</summary>
        internal AnnotationHistory? AnnotationHistory => _ink?.History;

        internal bool HasUnsavedChanges => _detailsUnsaved || _annotations?.HasUnsavedChanges == true;

        private void InitializeInk()
        {
            FollowChecked(HomeEraserChevron, HomeEraserToolButton);
            BuildColors();
            EraserSizeSlider.Maximum = HomeEraserSizeSlider.Maximum = InkEditor.BrushSizes.Count - 1;
            // Pens and highlighters as saved. (Settings saved while the Draw tab offered pencils: a pencil becomes a pen.
            // Saved while it had one highlighter: that's the first, with the usual green, or yellow, beside it.)
            var saved = AppSettings.Current.Pens?.Where(p => p != null).ToList() ?? new List<PenPreset>();
            _pens = saved.Where(p => p.Kind != PenKind.Highlighter).Select(p => p.Normalized(PenKind.Pen)).ToList();
            if (_pens.Count == 0) _pens = PenPreset.Defaults();
            _highlighters = AppSettings.Current.Highlighters?.Where(p => p != null).Select(p => p.Normalized(PenKind.Highlighter)).ToList() ?? new List<PenPreset>();
            if (_highlighters.Count == 0)
            {
                _highlighters = PenPreset.DefaultHighlighters();
                if ((AppSettings.Current.Highlighter ?? saved.FirstOrDefault(p => p.Kind == PenKind.Highlighter))?.Normalized(PenKind.Highlighter) is { } only)
                {
                    _highlighters = new List<PenPreset> { only, _highlighters.Last(p => p.Color != only.Color) };
                }
            }
            DrawWithTouchButton.IsChecked = AppSettings.Current.DrawWithTouch;

            AddInkAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control, UndoAnnotation);
            AddInkAccelerator(VirtualKey.Y, VirtualKeyModifiers.Control, RedoAnnotation);
            AddInkAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, RedoAnnotation);
            AddInkAccelerator(VirtualKey.Delete, VirtualKeyModifiers.None, () => _ink?.DeleteSelection());
            AddInkAccelerator(VirtualKey.X, VirtualKeyModifiers.Control, CutInk);
            AddInkAccelerator(VirtualKey.C, VirtualKeyModifiers.Control, CopyInk);
            AddInkAccelerator(VirtualKey.V, VirtualKeyModifiers.Control, PasteInk);
            AddInkAccelerator(VirtualKey.D, VirtualKeyModifiers.Control, DuplicateInk);

            // Paste is only offered while there's something to paste.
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
            var allPdfIds = project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).ToList();
            _allPdfIds = allPdfIds;
            if (_annotations == null)
            {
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
                _annotations.UnsavedChanged += (_, _) => ReportSaveState();
                _ink = new InkEditor(_annotations) { ActivePen = _pens.FirstOrDefault(), DrawWithTouch = AppSettings.Current.DrawWithTouch };
                _ink.EraseWithBrush = AppSettings.Current.EraseWithBrush;
                _ink.BrushSize = AppSettings.Current.EraserBrushSize ?? InkEditor.DefaultBrushSize;
                _ink.ToolChanged += (_, _) => UpdateToolButtons();
                _ink.SelectionChanged += (_, _) => UpdateCommandButtons();
                _ink.TypingSelectionChanged += (_, _) => UpdateClipboardButtons(paste: !_ink.IsTyping);
                _ink.History.Changed += (_, _) => UpdateCommandButtons();
                _ink.Zoom = PdfScrollViewer.ZoomFactor;
                ConnectText(_ink);
                ConnectStatusBar(_ink);
                _ink.SelectionChanged += (_, _) => UpdateRulers();
                _ink.ShownChanged += (_, _) => UpdateShownBoxes();
                UpdateShownBoxes();
                UpdateToolButtons();
                MainWindow.Current?.SetUndoTarget(this);
                UpdateCommandButtons();
            }
            // (Only the pages shown need their ink: those of hidden pieces stay on disk, untouched.)
            await _annotations.LoadAsync(_pieces.SelectMany(p => p.Pdfs).Select(p => p.Id));
        }

        /// <summary>The layer over a page with its ink and text boxes: its own size, so the zoom scales it with the page.</summary>
        private PageInkLayer? CreateInkLayer(Guid pdfId, uint pageIndex, Size size)
        {
            if (_ink == null || _annotations == null) return null;
            return new PageInkLayer(_ink, _annotations.GetInk(pdfId, (int)pageIndex), _annotations.GetText(pdfId, (int)pageIndex), size);
        }

        /// <summary>Draws the ink of the pages in view and those near them.</summary>
        private void RenderInkNear(int first, int last)
        {
            for (int i = Math.Max(0, first - InkAhead); i <= Math.Min(_documentPages.Count - 1, last + InkAhead); i++)
            {
                _documentPages[i].InkLayer?.EnsureRendered();
            }
        }

        /// <summary>
        /// Saves everything not saved yet: the title, description and copyright, and the annotations. False if any of it
        /// couldn't be (<see cref="SaveError"/> says why; it's still there to save).
        /// </summary>
        internal async Task<bool> SaveAsync()
        {
            // (The details first: saving annotations moves the project's "last modified" on, in the same file.)
            var saved = !_detailsUnsaved || await SaveDetailsAsync();
            if (_annotations is { } annotations)
            {
                var unsaved = annotations.HasUnsavedChanges;
                saved &= await annotations.FlushAsync();
                if (unsaved) await RecordAnnotationsModifiedAsync(force: true);
            }
            return saved;
        }

        /// <summary>Save, in the title bar and the File menu (and Ctrl+S): says so if it couldn't.</summary>
        internal async Task SaveOrSayWhyNotAsync()
        {
            if (HasUnsavedChanges && !await SaveAsync())
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't save the project", SaveError ?? "Something went wrong.");
            }
        }

        /// <summary>
        /// The project is closing: its selection goes, and with AutoSave on, anything not saved yet is saved. (With it off,
        /// the user has been asked: MainWindow.ConfirmLeavingProjectAsync.)
        /// </summary>
        internal async Task CloseAnnotationsAsync()
        {
            _ink?.ClearSelection();
            if (AppSettings.Current.AutoSave) await SaveAsync();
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
                await UpdateProjectFileAsync(_storage, id, null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't record that the project changed: " + ex);
            }
        }

        #endregion

        #region Showing and hiding

        // View > Show > Ink and Text. Not saved: a project always opens with everything shown, so nothing seems to be lost.
        // (Symbols is there for when there are symbols: until then it does nothing.)
        private void ShowInkCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (_ink != null) _ink.ShowInk = ShowInkCheckBox.IsChecked == true;
        }

        private void ShowTextCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (_ink != null) _ink.ShowText = ShowTextCheckBox.IsChecked == true;
        }

        /// <summary>As they're shown: also when one was shown again by using it.</summary>
        private void UpdateShownBoxes()
        {
            ShowInkCheckBox.IsChecked = _ink?.ShowInk != false;
            ShowTextCheckBox.IsChecked = _ink?.ShowText != false;
        }

        #endregion

        #region Undo and Redo

        internal void UndoAnnotation()
        {
            if (_ink == null || PresentViewControl.Visibility == Visibility.Visible) return;
            EndColorMenu();
            _ink.ClearSelection();
            _ink.History.Undo();
        }

        internal void RedoAnnotation()
        {
            if (_ink == null || PresentViewControl.Visibility == Visibility.Visible) return;
            EndColorMenu();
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
            if (CanEditInk && _ink!.CopySelection()) UpdatePaste();
        }

        private void DuplicateInk()
        {
            if (CanEditInk) _ink!.DuplicateSelection();
        }

        /// <summary>
        /// Pastes ink or text boxes onto the page with the selection, or else the page being read (under the middle of the view).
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

        // The Clipboard's buttons, on the Home and Text tabs. While typing in a text box, Cut, Copy and Paste are for its words, as
        // their keys are.
        private void CutButton_Click(object sender, RoutedEventArgs e)
        {
            if (_ink?.IsTyping == true)
            {
                _ink.CutTypedText();
                UpdatePaste();
            }
            else CutInk();
            BackToDocument(sender);
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_ink?.IsTyping == true)
            {
                _ink.CopyTypedText();
                UpdatePaste();
            }
            else CopyInk();
            BackToDocument(sender);
        }

        private void PasteButton_Click(object sender, RoutedEventArgs e)
        {
            if (_ink?.IsTyping == true) _ink.PasteTypedText();
            else PasteInk();
            BackToDocument(sender);
        }

        private void DuplicateButton_Click(object sender, RoutedEventArgs e)
        {
            DuplicateInk();
            BackToDocument(sender);
        }

        private void Clipboard_ContentChanged(object? sender, object e) => DispatcherQueue.TryEnqueue(UpdatePaste);

        private int _pasteUpdates;

        /// <summary>
        /// What's on the clipboard changed. Just after, it can be busy, and seem to have nothing to paste: then it's asked again
        /// a few times, or Paste would stay off until the next change.
        /// </summary>
        private async void UpdatePaste()
        {
            var update = ++_pasteUpdates;
            UpdateClipboardButtons();
            foreach (var wait in new[] { 100, 300, 800 })
            {
                if (PasteButton.IsEnabled) return;
                await Task.Delay(wait);
                // (Changed again since, or the project's been closed.)
                if (update != _pasteUpdates || !IsLoaded) return;
                UpdateClipboardButtons();
            }
        }

        /// <summary>The Clipboard, on the Home and Text tabs: each button offered when it'd do something.</summary>
        /// <param name="paste">Paste too, which asks the clipboard what it has: not for each move of the caret.</param>
        private void UpdateClipboardButtons(bool paste = true)
        {
            var selection = _ink?.HasSelection == true;
            var typing = _ink?.IsTyping == true;
            CutButton.IsEnabled = CopyButton.IsEnabled = TextCutButton.IsEnabled = TextCopyButton.IsEnabled = typing ? _ink!.HasTypedSelection : selection;
            DuplicateButton.IsEnabled = TextDuplicateButton.IsEnabled = selection;
            if (paste) PasteButton.IsEnabled = TextPasteButton.IsEnabled = _ink != null && (typing ? InkEditor.CanPasteText() : InkEditor.CanPaste());
        }

        /// <summary>The Clipboard, and the Home tab's Actions: offered when they'd do something.</summary>
        private void UpdateCommandButtons()
        {
            UpdateClipboardButtons();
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
            if (_ink?.Tool == InkTool.Eraser)
            {
                // A click on the eraser when it's already the tool opens its menu (as a pen's does): on the Draw tab, its
                // brush's size, if it has one; on Home, all there is about it.
                UpdateToolButtons();
                if (ReferenceEquals(sender, HomeEraserToolButton) || _ink.EraseWithBrush) FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);
                return;
            }
            SetTool(InkTool.Eraser);
        }

        private void SetTool(InkTool tool)
        {
            if (_ink != null) _ink.Tool = tool;
            UpdateToolButtons();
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
            TextBoxButton.IsChecked = tool == InkTool.TextBox;
            var pen = tool == InkTool.Pen ? _ink?.ActivePen : null;
            foreach (var button in PensPanel.Children.Concat(HighlightersPanel.Children).Concat(HomePensPanel.Children).OfType<ToggleButton>())
            {
                button.IsChecked = pen != null && button.Tag is PenPreset preset && preset.Id == pen.Id;
            }
            UpdateColors();
            UpdateEraser();
            UpdateStatusTool();
        }

        #endregion

        #region Eraser

        private bool _updatingEraser;

        private void EraseStrokeButton_Click(object sender, RoutedEventArgs e) => SetEraser(withBrush: false);

        private void EraseBrushButton_Click(object sender, RoutedEventArgs e) => SetEraser(withBrush: true);

        private void SetEraser(bool withBrush)
        {
            if (_ink != null) _ink.EraseWithBrush = withBrush;
            AppSettings.Current.EraseWithBrush = withBrush;
            AppSettings.Current.Save();
            // (Also when it was chosen already: the click unchecked its button.)
            UpdateEraser();
        }

        private void EraserSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_updatingEraser || _ink == null) return;
            _ink.BrushSize = InkEditor.BrushSizes[(int)Math.Clamp(Math.Round(e.NewValue), 0, InkEditor.BrushSizes.Count - 1)];
            AppSettings.Current.EraserBrushSize = _ink.BrushSize;
            AppSettings.Current.Save();
        }

        /// <summary>The Eraser section and the Home eraser's menu, as the eraser is: whole strokes or a brush, and its size.</summary>
        private void UpdateEraser()
        {
            var brush = _ink?.EraseWithBrush ?? AppSettings.Current.EraseWithBrush;
            var size = _ink?.BrushSize ?? InkEditor.DefaultBrushSize;
            EraseStrokeButton.IsChecked = HomeEraseStrokeButton.IsChecked = !brush;
            EraseBrushButton.IsChecked = HomeEraseBrushButton.IsChecked = brush;
            EraserChevron.Opacity = brush && EraserToolButton.IsChecked == true ? 1 : 0;
            HomeEraserSizePanel.Visibility = brush ? Visibility.Visible : Visibility.Collapsed;
            EraserSizeText.Text = HomeEraserSizeText.Text = $"Brush size: {size.ToString("0", CultureInfo.CurrentCulture)}";
            _updatingEraser = true;
            EraserSizeSlider.Value = HomeEraserSizeSlider.Value = InkEditor.BrushSizes.Select((s, i) => (Distance: Math.Abs(s - size), Index: i)).Min().Index;
            _updatingEraser = false;
            ToolTipService.SetToolTip(EraserToolButton, brush
                ? "Eraser: rub out the ink under the brush. Click again for its size."
                : "Eraser: erase the strokes you touch");
            ToolTipService.SetToolTip(HomeEraserToolButton, brush
                ? "Eraser: rub out the ink under the brush. Click again for more."
                : "Eraser: erase the strokes you touch. Click again for more.");
        }

        /// <summary>The page being read (under the middle of the view), and its number; null if there are none.</summary>
        private (DocumentPage Page, int Number)? PageBeingRead()
        {
            var index = GetCurrentPageIndex();
            return index < 0 || index >= _documentPages.Count ? null : (_documentPages[index], index + 1);
        }

        /// <summary>Erase all: only what has ink to erase can be chosen.</summary>
        private void EraseAllFlyout_Opening(object sender, object e)
        {
            var reading = PageBeingRead();
            var page = reading?.Page.InkLayer?.Ink.IsEmpty == false;
            var piece = reading is { } r && _annotations?.InkOn(r.Page.Piece.Pdfs.Select(p => p.Id)).Count > 0;
            // (A hidden piece's ink isn't loaded: its files say whether it has any.)
            var project = _annotations is { } store && (store.InkOn(_allPdfIds).Count > 0
                || _allPdfIds.Except(_pieces.SelectMany(p => p.Pdfs).Select(p => p.Id)).Any(id => AnnotationStore.InkPages(store.ProjectFolder, id).Count > 0));
            ErasePageMenuItem.IsEnabled = HomeErasePageButton.IsEnabled = page;
            ErasePieceMenuItem.IsEnabled = HomeErasePieceButton.IsEnabled = piece;
            EraseProjectMenuItem.IsEnabled = HomeEraseProjectButton.IsEnabled = project;
        }

        private async void ErasePage_Click(object sender, RoutedEventArgs e)
        {
            if (PageBeingRead() is not { } reading || reading.Page.InkLayer is not { } layer) return;
            await EraseAllAsync($"on page {reading.Number}", new[] { layer.Ink });
        }

        private async void ErasePiece_Click(object sender, RoutedEventArgs e)
        {
            if (PageBeingRead() is not { } reading || _annotations == null) return;
            var piece = reading.Page.Piece;
            var title = string.IsNullOrWhiteSpace(piece.Title) ? $"Piece {_pieces.IndexOf(piece) + 1}" : piece.Title;
            await EraseAllAsync($"on '{title}'", _annotations.InkOn(piece.Pdfs.Select(p => p.Id)));
        }

        private async void EraseProject_Click(object sender, RoutedEventArgs e)
        {
            if (_annotations is not { } store) return;
            try
            {
                // (Hidden pieces' ink too, which isn't loaded until now.)
                await store.LoadAsync(_allPdfIds);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't erase the ink", ex.Message);
                return;
            }
            await EraseAllAsync($"in '{ProjectName}'", store.InkOn(_allPdfIds));
        }

        /// <summary>
        /// Asks, then erases all the ink on these pages (undone as one). Says so if some of it can't be seen: on pages
        /// trimmed off their PDF, or in hidden pieces.
        /// </summary>
        private async Task EraseAllAsync(string where, IReadOnlyList<PageInk> pages)
        {
            (FlyoutBase.GetAttachedFlyout(HomeEraserToolButton) as Flyout)?.Hide();
            if (_ink is not { } ink) return;
            var shown = _documentPages.Select(p => p.InkLayer?.Ink).ToHashSet();
            var text = $"Are you sure you would like to erase all ink {where}?";
            if (pages.Any(p => !shown.Contains(p))) text += " This includes ink on pages or pieces that are hidden.";
            var dialog = Dialogs.Create(this, "Erase all ink?", Dialogs.Text(text), "Erase", "Cancel", ContentDialogButton.Close,
                destructiveButton: ContentDialogButton.Primary);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            // (Not if the project closed meanwhile.)
            if (!_closed && ReferenceEquals(ink, _ink)) ink.EraseAll(pages);
        }

        #endregion

        #region Pens

        // The colors of the pen menu's More colors swatch, a rainbow.
        private static readonly string[] RainbowColors = { "#FF3B30", "#FF9500", "#FFCC00", "#34C759", "#00C7BE", "#007AFF", "#AF52DE", "#FF2D92" };

        /// <summary>Builds the buttons of the Draw tab's pens and highlighters, and of the Home tab's pens.</summary>
        private void UpdatePenButtons()
        {
            PensPanel.Children.Clear();
            foreach (var pen in _pens) PensPanel.Children.Add(CreatePenButton(pen, PenButtonWidth));
            HighlightersPanel.Children.Clear();
            foreach (var highlighter in _highlighters) HighlightersPanel.Children.Add(CreatePenButton(highlighter, PenButtonWidth));
            UpdateHomePens();
            UpdateToolButtons();
        }

        /// <summary>The Home tab's pens: the Draw tab's first ones, in its order, and its first highlighter.</summary>
        private void UpdateHomePens()
        {
            HomePensPanel.Children.Clear();
            foreach (var pen in _pens.Take(HomePenCount).Concat(_highlighters.Take(1))) HomePensPanel.Children.Add(CreatePenButton(pen, PenButtonWidth));
            UpdateToolButtons();
        }

        // The pens' and highlighter's buttons, on both tabs: narrower than the ribbon's large buttons (they have no
        // captions to fit), so a row of them takes less room.
        private const double PenButtonWidth = 40;

        /// <summary>
        /// A drawing of the pen (or highlighter), as the Segoe Fluent icons draw them (Edit's pen, Highlight's highlighter),
        /// but with a longer body to fill the ribbon, and its tip filled in its color; and, at the bottom of its button, a
        /// small chevron while it's the pen in use, as a click on it then opens its menu.
        /// </summary>
        private static FrameworkElement PenGraphic(PenPreset pen, ToggleButton button)
        {
            // Drawn at 24 DIPs across, with the icon font's line weight.
            var canvas = PenDrawing(pen, button, 24.0 / 256, 214, 1.5);
            canvas.HorizontalAlignment = HorizontalAlignment.Center;
            // (Up into the button's top padding, to leave the chevron room.)
            canvas.Margin = new Thickness(0, -2, 0, 0);
            return OverChevron(canvas, button);
        }

        /// <summary>
        /// The drawing itself, in the icon font's units (an icon is 256 across) times <paramref name="scale"/>, its body that much
        /// <paramref name="longer"/> than the icon's; outlined in the color of the text of <paramref name="control"/>.
        /// </summary>
        private static Canvas PenDrawing(PenPreset pen, Control control, double scale, double longer, double line)
        {
            string Y(double y) => (y + longer).ToString(CultureInfo.InvariantCulture);
            // (The tip at the pen's opacity, so a faint pen looks faint; a highlighter's light colors shown solid.)
            var tip = new SolidColorBrush(pen.ColorValue) { Opacity = pen.IsHighlighter ? 1 : Math.Max(pen.EffectiveOpacity, 0.2) };
            Path Shape(string markup, Brush? fill)
            {
                var geometry = InkRendering.ParseGeometry(markup);
                geometry.Transform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
                var path = new Path
                {
                    Data = geometry,
                    Fill = fill,
                    StrokeThickness = line,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };
                // (Which follows the app's theme, and dims when a button is disabled.)
                path.SetBinding(Microsoft.UI.Xaml.Shapes.Shape.StrokeProperty, new Binding { Source = control, Path = new PropertyPath(nameof(Control.Foreground)) });
                return path;
            }
            var canvas = new Canvas
            {
                Width = 226 * scale,
                Height = (262 + longer) * scale,
            };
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
            return canvas;
        }

        /// <summary>
        /// What's on a large button, over a small chevron at the button's bottom, there while it's the one chosen: a click on it
        /// then opens its menu.
        /// </summary>
        private static Grid OverChevron(FrameworkElement graphic, ToggleButton button)
        {
            // (The button's content fills it, so the chevron sits at its bottom.)
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            var chevron = new FontIcon
            {
                Glyph = "\uE70D",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                // (Down into the button's bottom padding.)
                Margin = new Thickness(0, 0, 0, -2),
            };
            Grid.SetRow(chevron, 1);
            // Hidden (its room kept, so what's over it doesn't jump) unless it's the one chosen.
            FollowChecked(chevron, button);
            return new Grid
            {
                RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
                Children = { graphic, chevron },
            };
        }

        /// <summary>
        /// Shows a button's chevron only while it's checked (the tool in use, whose next click opens its menu); hidden, it
        /// keeps its room, so nothing moves. Followed only while it's shown.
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

        private void AddPenButton_Click(object sender, RoutedEventArgs e) =>
            // A copy of the pen in use (or a black pen), to change as wanted.
            AddPen(_pens, PensPanel, _ink?.ActivePen is { IsHighlighter: false } active ? active.Clone() : new PenPreset());

        private void AddHighlighterButton_Click(object sender, RoutedEventArgs e) =>
            AddPen(_highlighters, HighlightersPanel, _ink?.ActivePen is { IsHighlighter: true } active ? active.Clone() : PenPreset.DefaultHighlighter());

        private void AddPen(List<PenPreset> pens, Panel panel, PenPreset pen)
        {
            pens.Add(pen);
            SavePens();
            UpdatePenButtons();
            UsePen(pen);
            // Straight to its settings: a new pen is added to be changed.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (panel.Children.OfType<ToggleButton>().FirstOrDefault(b => b.Tag == pen) is { } button) ShowPenFlyout(button, pen);
            });
        }

        private void SavePens()
        {
            AppSettings.Current.Pens = _pens;
            AppSettings.Current.Highlighters = _highlighters;
            AppSettings.Current.Highlighter = null;
            AppSettings.Current.Save();
        }

        #endregion

        #region Colors

        // The Draw tab's Colors, as built: each color's button, and the color it picks.
        private readonly List<(Button Swatch, string Color)> _colorSwatches = new();
        private const double ColorSwatchSize = 22;

        /// <summary>Fills in the Draw tab's Colors: the palette's two rows, the user's own row, and the wheel of Add color.</summary>
        private void BuildColors()
        {
            for (var i = 0; i < PenPreset.PaletteColumns; i++) ColorsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var i = 0; i < 3; i++) ColorsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            DrawColorWheel();
            BuildColorSwatches();
        }

        private void BuildColorSwatches()
        {
            ColorsPanel.Children.Clear();
            _colorSwatches.Clear();

            void Add(FrameworkElement element, int index)
            {
                Grid.SetRow(element, index / PenPreset.PaletteColumns);
                Grid.SetColumn(element, index % PenPreset.PaletteColumns);
                ColorsPanel.Children.Add(element);
            }

            var custom = CustomColors();
            var colors = PenPreset.Palette.Concat(custom.Select(c => (Color: c, Name: $"{PenPreset.ColorName(c)} ({c})"))).ToList();
            for (var i = 0; i < colors.Count; i++)
            {
                var (color, name) = colors[i];
                var swatch = CreateSwatch(new SolidColorBrush(PenPreset.ParseColor(color)), chosen: false, ColorSwatchSize, name, () => PickColor(color));
                _colorSwatches.Add((swatch, color));
                Add(swatch, i);
            }
            // The rest of the user's own row: empty circles, for the colors to come.
            for (var i = custom.Count; i < PenPreset.PaletteColumns; i++)
            {
                var empty = new Ellipse { Width = ColorSwatchSize - 6, Height = ColorSwatchSize - 6, StrokeThickness = 1 };
                empty.SetBinding(Shape.StrokeProperty, new Binding { Source = ThemeBrushes, Path = new PropertyPath(nameof(Border.BorderBrush)) });
                Add(empty, PenPreset.Palette.Count + i);
            }
            UpdateColors();
        }

        /// <summary>The user's own colors, newest first (a row of them at most).</summary>
        private static List<string> CustomColors() =>
            (AppSettings.Current.CustomColors ?? new List<string>())
                .Where(c => c != null).Select(PenPreset.Normalize).Distinct().Take(PenPreset.PaletteColumns).ToList();

        /// <summary>Keeps a color the user made, first in the user's own row (unless it's among the colors already).</summary>
        private void AddCustomColor(string color)
        {
            color = PenPreset.Normalize(color);
            if (_colorSwatches.Any(s => s.Color == color) || PenPreset.SwatchesFor(PenKind.Highlighter).Contains(color)) return;
            AppSettings.Current.CustomColors = CustomColors().Prepend(color).Take(PenPreset.PaletteColumns).ToList();
            AppSettings.Current.Save();
            BuildColorSwatches();
        }

        /// <summary>The pen (or highlighter) the colors are for: the one in use, or null with another tool.</summary>
        private PenPreset? PenToColor => _ink is { Tool: InkTool.Pen } ? _ink.ActivePen : null;

        /// <summary>The colors are offered while a pen or the highlighter is in use, with its color ringed; else greyed out.</summary>
        private void UpdateColors()
        {
            var pen = PenToColor;
            ColorsHost.IsEnabled = pen != null;
            // (What isn't a control isn't greyed out by itself.)
            ColorWheel.Opacity = pen != null ? 1 : 0.4;
            foreach (var empty in ColorsPanel.Children.OfType<Ellipse>()) empty.Opacity = pen != null ? 1 : 0.4;
            var current = pen == null ? null : PenPreset.Normalize(pen.Color);
            foreach (var (swatch, color) in _colorSwatches) SetChosen(swatch, color == current);
        }

        private void PickColor(string color)
        {
            if (PenToColor is not { } pen) return;
            pen.Color = PenPreset.Normalize(color);
            SavePens();
            UpdatePenButtons();
            _ink!.ActivePen = pen;
        }

        /// <summary>The picker for any color, as the pen menu's More colors and Add color show it.</summary>
        private static ColorPicker CreateColorPicker(Windows.UI.Color color) => new()
        {
            IsAlphaEnabled = false,
            IsMoreButtonVisible = false,
            IsColorChannelTextInputVisible = false,
            IsHexInputVisible = true,
            ColorSpectrumShape = ColorSpectrumShape.Box,
            Color = color,
        };

        // The width of the pen menu, and of Add color's: the narrowest a ColorPicker fits in.
        private const double PenMenuWidth = 312;

        /// <summary>Add color: any color. Its Add color button puts it in the user's own row, and picks it for the pen in use.</summary>
        private void AddColorButton_Click(object sender, RoutedEventArgs e)
        {
            if (PenToColor is not { } pen) return;
            var picker = CreateColorPicker(pen.ColorValue);
            var add = new Button
            {
                Content = "Add color",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var flyout = new Flyout
            {
                Content = new StackPanel { Spacing = 8, Width = PenMenuWidth, Children = { picker, add } },
                Placement = FlyoutPlacementMode.Bottom,
            };
            add.Click += (_, _) =>
            {
                flyout.Hide();
                var color = PenPreset.ToHex(picker.Color);
                AddCustomColor(color);
                PickColor(color);
            };
            flyout.ShowAt(AddColorButton);
        }

        /// <summary>
        /// The wheel on Add color: every hue round it, paling to white in the middle. (XAML has no brush that turns through
        /// colors round a point, so it's drawn in slices.)
        /// </summary>
        private void DrawColorWheel()
        {
            const int Slices = 72;
            var radius = ColorWheel.Width / 2;
            string At(double degrees)
            {
                var angle = degrees * Math.PI / 180;
                return string.Create(CultureInfo.InvariantCulture, $"{radius + radius * Math.Sin(angle):0.###},{radius - radius * Math.Cos(angle):0.###}");
            }
            var middle = string.Create(CultureInfo.InvariantCulture, $"{radius},{radius}");
            var arc = string.Create(CultureInfo.InvariantCulture, $"{radius},{radius}");
            const double Step = 360.0 / Slices;
            for (var i = 0; i < Slices; i++)
            {
                // (Each a little into the next, which is drawn over it, so no gap shows between them.)
                var end = (i + (i < Slices - 1 ? 1.5 : 1)) * Step;
                ColorWheel.Children.Add(new Path
                {
                    Data = InkRendering.ParseGeometry($"M {middle} L {At(i * Step)} A {arc} 0 0 1 {At(end)} Z"),
                    Fill = new SolidColorBrush(Hue((i + 0.5) * Step)),
                });
            }
            var white = new RadialGradientBrush();
            white.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(255, 255, 255, 255), Offset = 0 });
            white.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 255, 255, 255), Offset = 0.9 });
            ColorWheel.Children.Add(new Ellipse { Width = ColorWheel.Width, Height = ColorWheel.Height, Fill = white });
        }

        /// <summary>The pure color at a hue, in degrees.</summary>
        private static Windows.UI.Color Hue(double degrees)
        {
            byte Channel(double from)
            {
                var k = (from + degrees / 60) % 6;
                return (byte)Math.Round(255 * (1 - Math.Clamp(Math.Min(k, 4 - k), 0, 1)));
            }
            return Windows.UI.Color.FromArgb(255, Channel(5), Channel(3), Channel(1));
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
            var ring = new Ellipse { StrokeThickness = 2 };
            ring.SetBinding(Shape.StrokeProperty, new Binding { Source = ThemeBrushes, Path = new PropertyPath(nameof(Border.Background)) });
            content.Children.Add(ring);
            var circle = new Ellipse
            {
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
            SetChosen(swatch, chosen);
            return swatch;
        }

        /// <summary>Shows a color (CreateSwatch) as the one chosen, with its ring, or not.</summary>
        private static void SetChosen(Button swatch, bool chosen)
        {
            var content = (Grid)swatch.Content;
            content.Children[0].Opacity = chosen ? 1 : 0;
            ((Ellipse)content.Children[1]).Margin = new Thickness(chosen ? 4 : 3);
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
            var panel = new StackPanel { Spacing = 8, Width = PenMenuWidth };
            var changed = false;
            var colorBefore = pen.Color;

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
            var picker = CreateColorPicker(pen.ColorValue);
            picker.Visibility = Visibility.Collapsed;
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

            // Delete pen, or highlighter (not the last one).
            var pens = pen.IsHighlighter ? _highlighters : _pens;
            if (pens.Count > 1)
            {
                var delete = new Button { Content = pen.IsHighlighter ? "Delete highlighter" : "Delete pen", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
                delete.Resources.MergedDictionaries.Add(Dialogs.RedHover());
                delete.Click += (_, _) =>
                {
                    flyout.Hide();
                    pens.Remove(pen);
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
                // A color made with More colors joins the Draw tab's own colors.
                if (pen.Color != colorBefore) AddCustomColor(pen.Color);
                // Rebuilt, focus would move on to the next button: it stays on the pen (if it wasn't deleted).
                // (Its button may be on the Draw tab or among Home's pens: the same one again, in the same place.)
                var parent = target.Parent as Panel;
                UpdatePenButtons();
                if (parent?.Children.OfType<ToggleButton>().FirstOrDefault(b => b.Tag is PenPreset p && p.Id == pen.Id) is { } button)
                {
                    button.Focus(FocusState.Programmatic);
                }
                else if (ReferenceEquals(parent, PensPanel))
                {
                    AddPenButton.Focus(FocusState.Programmatic);
                }
                else if (ReferenceEquals(parent, HighlightersPanel))
                {
                    AddHighlighterButton.Focus(FocusState.Programmatic);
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
