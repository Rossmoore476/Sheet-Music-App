using System;
using System.Collections.Generic;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>The text boxes' part of the editor: the look new ones have, changing those selected, and copying them.</summary>
    internal sealed partial class InkEditor
    {
        /// <summary>How the next text box looks: as the last one was made to.</summary>
        public TextLook NewTextLook { get; set; } = new();

        /// <summary>The text boxes selected (on the page with the selection).</summary>
        public IReadOnlyList<TextBoxItem> SelectedBoxes => _selectionLayer?.SelectedBoxes ?? Array.Empty<TextBoxItem>();

        /// <summary>Only text boxes are selected: what the Text tab is for.</summary>
        public bool HasOnlyBoxesSelected => _selectionLayer is { Selection.Count: 0 } && SelectedBoxes.Count > 0;

        /// <summary>The right button was clicked on a text box (now selected): its menu goes there.</summary>
        public event Action<PageInkLayer, Point>? BoxMenuRequested;

        /// <summary>The text being typed on a page was right-clicked: its menu is wanted, at a point on the page.</summary>
        public event Action<PageInkLayer, Point>? TypingMenuRequested;

        internal void RequestTypingMenu(PageInkLayer layer, Point at) => TypingMenuRequested?.Invoke(layer, at);

        internal void RequestBoxMenu(PageInkLayer layer, Point at) => BoxMenuRequested?.Invoke(layer, at);

        /// <summary>
        /// Something on a page was clicked, or Esc ended typing: keyboard focus goes to the document, for the keys that work on
        /// what's selected.
        /// </summary>
        public event EventHandler? DocumentFocusWanted;

        internal void FocusDocument() => DocumentFocusWanted?.Invoke(this, EventArgs.Empty);

        /// <summary>Raised when a text box's own settings changed while it stayed selected.</summary>
        public event EventHandler? SelectedBoxesChanged;

        internal void NotifyBoxesChanged(PageInkLayer layer)
        {
            if (ReferenceEquals(layer, _selectionLayer)) SelectedBoxesChanged?.Invoke(this, EventArgs.Empty);
        }

        #region Typing

        private PageInkLayer? _typingLayer;

        public bool IsTyping => _typingLayer != null;

        internal void TypingStarted(PageInkLayer layer) => _typingLayer = layer;

        internal void TypingEnded(PageInkLayer layer)
        {
            if (ReferenceEquals(_typingLayer, layer)) _typingLayer = null;
            RaiseTypingSelectionChanged();
        }

        /// <summary>While typing in a text box: which of its text is selected changed (or typing ended).</summary>
        public event EventHandler? TypingSelectionChanged;

        internal void RaiseTypingSelectionChanged() => TypingSelectionChanged?.Invoke(this, EventArgs.Empty);

        /// <summary>Whether some of the text being typed is selected, to cut or copy.</summary>
        public bool HasTypedSelection => _typingLayer?.TypingBox?.SelectionLength > 0;

        public void CutTypedText() => _typingLayer?.TypingBox?.CutSelectionToClipboard();

        public void CopyTypedText() => _typingLayer?.TypingBox?.CopySelectionToClipboard();

        /// <summary>Pastes words from the clipboard into the text being typed.</summary>
        public void PasteTypedText() => _typingLayer?.TypingBox?.PasteFromClipboard();

        public void SelectAllTypedText() => _typingLayer?.TypingBox?.SelectAll();

        /// <summary>Puts characters in the text being typed, at the caret, in place of any that are selected.</summary>
        public void InsertTypedText(string text)
        {
            if (_typingLayer?.TypingBox is not { } box) return;
            // (MaxLength is only for what's typed.)
            if (box.Text.Length - box.SelectionLength + text.Length > TextBoxItem.MaxTextLength) return;
            var start = box.SelectionStart;
            box.SelectedText = text;
            box.Select(start + text.Length, 0);
        }

        /// <summary>Whether the clipboard has words, to paste into the text being typed.</summary>
        public static bool CanPasteText()
        {
            try
            {
                return Clipboard.GetContent().Contains(StandardDataFormats.Text);
            }
            catch (Exception)
            {
                // (The clipboard can be busy with another app.)
                return false;
            }
        }

        /// <summary>Ends typing in a text box, keeping what's been typed (as one change to undo).</summary>
        public void FinishTyping() => _typingLayer?.FinishTyping();

        /// <summary>Puts focus back in the text box being typed in, after a click on the ribbon. False if none is.</summary>
        public bool ResumeTyping()
        {
            _typingLayer?.FocusTyping();
            return _typingLayer != null;
        }

        /// <summary>Types in the selected text box, if there's just one.</summary>
        public void EditSelectedBox()
        {
            if (_selectionLayer is { } layer && HasOnlyBoxesSelected && SelectedBoxes.Count == 1 && !IsTyping) layer.StartTyping(SelectedBoxes[0]);
        }

        #endregion

        #region One change at a time

        // A change made bit by bit (typing, dragging a side, a slider): the page's boxes as they were before it. What's done
        // inside it, such as Bold while typing, is part of it, so all of it is undone at once.
        private string _changeName = string.Empty;
        private PageText? _changing;
        private IReadOnlyList<TextBoxItem> _before = Array.Empty<TextBoxItem>();
        private int _changeDepth;

        internal void BeginChange(string name, PageText page)
        {
            if (_changing != null && !ReferenceEquals(_changing, page))
            {
                _changeDepth = 1;
                EndChange();
            }
            if (_changeDepth++ > 0) return;
            _changeName = name;
            _changing = page;
            _before = page.Boxes;
        }

        internal void EndChange()
        {
            if (_changeDepth == 0 || --_changeDepth > 0) return;
            var page = _changing!;
            _changing = null;
            if (!_before.SequenceEqual(page.Boxes)) History.Record(new TextChange(_changeName, page, _before, page.Boxes));
        }

        /// <summary>Changes each selected text box. What it changes to is made to fit the page.</summary>
        public void ChangeSelectedBoxes(string name, Func<TextBoxItem, TextBoxItem> change)
        {
            if (_selectionLayer is not { } layer || SelectedBoxes.Count == 0) return;
            var changed = SelectedBoxes.ToDictionary(b => b.Id, b => layer.Fit(change(b), b));
            BeginChange(name, layer.Texts);
            layer.Texts.Set(layer.Texts.Boxes.Select(b => changed.TryGetValue(b.Id, out var now) ? now : b).ToList());
            EndChange();
        }

        /// <summary>
        /// Begins a change to the selected text boxes that's made bit by bit (while a menu of colors is open): it ends, as one
        /// change to undo, when what's returned is called.
        /// </summary>
        public Action BeginBoxChange(string name)
        {
            if (_selectionLayer is not { } layer) return () => { };
            var page = layer.Texts;
            BeginChange(name, page);
            var ended = false;
            return () =>
            {
                if (ended) return;
                ended = true;
                if (ReferenceEquals(_changing, page)) EndChange();
            };
        }

        #endregion

        /// <summary>
        /// Moves the selected text boxes a little, by the arrow keys. (One change to undo, however many times.) False if it
        /// isn't only text boxes that are selected.
        /// </summary>
        public bool NudgeSelection(double dx, double dy)
        {
            if (!HasOnlyBoxesSelected || IsTyping) return false;
            ChangeSelectedBoxes(TextChange.NudgeName, b => b with { X = b.X + dx, Y = b.Y + dy });
            return true;
        }

        /// <summary>Takes the selection off its page, as one change.</summary>
        private void RemoveSelection(PageInkLayer layer, string verb)
        {
            var strokes = layer.Selection.ToList();
            var boxes = layer.SelectedBoxes.Select(b => b.Id).ToHashSet();
            ClearSelection();
            var changes = new List<IUndoableChange>();
            if (strokes.Count > 0)
            {
                layer.Ink.Remove(strokes);
                changes.Add(new InkChange(verb + " ink", layer.Ink, Array.Empty<InkStroke>(), strokes));
            }
            if (boxes.Count > 0)
            {
                var before = layer.Texts.Boxes;
                layer.Texts.Set(before.Where(b => !boxes.Contains(b.Id)).ToList());
                changes.Add(new TextChange(verb + (boxes.Count == 1 ? " text box" : " text boxes"), layer.Texts, before, layer.Texts.Boxes));
            }
            Record(changes, verb + " selection");
        }

        /// <summary>Records changes made together: under <paramref name="name"/>, if there's more than one.</summary>
        internal void Record(IReadOnlyList<IUndoableChange> changes, string name)
        {
            if (changes.Count == 1) History.Record(changes[0]);
            else if (changes.Count > 1) History.Record(new CombinedChange(name, changes.ToArray()));
        }

        #region Clipboard

        /// <summary>
        /// Text boxes copied (with any ink selected with them). They're kept here, for any project in this app; the clipboard
        /// gets their words, for other apps, and a mark by which it's known to hold them still.
        /// </summary>
        private sealed class CopiedItems
        {
            public required string Mark { get; init; }
            public required IReadOnlyList<InkStroke> Strokes { get; init; }
            public required IReadOnlyList<TextBoxItem> Boxes { get; init; }
            public required Rect Bounds { get; init; }
            public required PageText From { get; init; }
            // How many times it's been pasted on the page it came from: each goes a step further on.
            public int Pastes { get; set; }
        }

        private static CopiedItems? s_copied;

        private static bool HasCopiedItems()
        {
            try
            {
                return s_copied != null && Clipboard.GetContent().Contains(s_copied.Mark);
            }
            catch (Exception)
            {
                // (The clipboard can be busy with another app.)
                return false;
            }
        }

        private static bool CopyItems(PageInkLayer layer)
        {
            var boxes = layer.SelectedBoxes.ToList();
            var copied = new CopiedItems
            {
                Mark = "SheetMusicApp.Copied." + Guid.NewGuid().ToString("N"),
                Strokes = layer.Selection.Select(s => s.Clone()).ToList(),
                Boxes = boxes,
                Bounds = layer.SelectedArea(),
                From = layer.Texts,
            };
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            // (Top to bottom, as they'd be read.)
            package.SetText(string.Join(Environment.NewLine, boxes.OrderBy(b => b.Y).ThenBy(b => b.X).Select(b => b.Text.Replace("\n", Environment.NewLine))));
            package.SetData(copied.Mark, copied.Mark);
            try
            {
                Clipboard.SetContent(package);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Couldn't copy the text boxes: " + ex);
                return false;
            }
            s_copied = copied;
            return true;
        }

        private void PasteItems(PageInkLayer layer)
        {
            var copied = s_copied!;
            var steps = ReferenceEquals(layer.Texts, copied.From) ? ++copied.Pastes : 0;
            // On the page, as far as it goes.
            var x = Math.Max(0, Math.Min(copied.Bounds.X + steps * CopyOffset, layer.PageSize.Width - copied.Bounds.Width));
            var y = Math.Max(0, Math.Min(copied.Bounds.Y + steps * CopyOffset, layer.PageSize.Height - copied.Bounds.Height));
            double dx = x - copied.Bounds.X, dy = y - copied.Bounds.Y;
            Place(layer, PageInk.Moved(copied.Strokes, dx, dy), copied.Boxes, dx, dy, "paste");
        }

        #endregion

        /// <summary>Copies of strokes (already where they go) and text boxes onto a page, selected, undone as one.</summary>
        private void Place(PageInkLayer layer, IReadOnlyList<InkStroke> strokes, IReadOnlyList<TextBoxItem> boxes, double dx, double dy, string verb)
        {
            ClearSelection();
            var changes = new List<IUndoableChange>();
            IReadOnlyList<InkStroke> added = Array.Empty<InkStroke>();
            if (strokes.Count > 0)
            {
                added = layer.Ink.Add(strokes);
                changes.Add(new InkChange(verb + " ink", layer.Ink, added, Array.Empty<InkStroke>()));
            }
            var copies = boxes.Select(b => layer.Fit(b with { Id = Guid.NewGuid(), X = b.X + dx, Y = b.Y + dy }, null)).ToList();
            if (copies.Count > 0)
            {
                var before = layer.Texts.Boxes;
                layer.Texts.Set(before.Concat(copies).ToList());
                changes.Add(new TextChange(verb + (copies.Count == 1 ? " text box" : " text boxes"), layer.Texts, before, layer.Texts.Boxes));
            }
            Record(changes, verb);
            if (Tool is not (InkTool.Select or InkTool.Lasso)) Tool = InkTool.Select;
            Select(layer, added, copies.Select(b => b.Id).ToList());
        }
    }
}
