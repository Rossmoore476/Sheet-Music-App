using System;
using System.Collections.Generic;
using System.Linq;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>Something done to the annotations that can be undone and redone.</summary>
    public interface IUndoableChange
    {
        /// <summary>What it was, for the Undo and Redo tooltips: "Undo <i>draw</i>".</summary>
        string Name { get; }
        void Undo();
        void Redo();
    }

    /// <summary>
    /// What's been done to the open project's annotations, to undo and redo: one history for all of them (ink and text
    /// boxes; symbols later), as Word has one for a document. Kept only while the project is open.
    /// </summary>
    public sealed class AnnotationHistory
    {
        // As far back as undo goes: plenty for a session of marking up, without keeping every stroke ever erased.
        private const int MaxChanges = 200;

        private readonly LinkedList<IUndoableChange> _undo = new();
        private readonly Stack<IUndoableChange> _redo = new();

        /// <summary>Something was done, undone or redone, or the history was cleared.</summary>
        public event EventHandler? Changed;

        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;

        public string? UndoName => _undo.Last?.Value.Name;
        public string? RedoName => _redo.Count > 0 ? _redo.Peek().Name : null;

        /// <summary>Records a change that has just been made (it isn't made again). Anything undone can't be redone after it.</summary>
        public void Record(IUndoableChange change)
        {
            // (Nudges one after another are one change.)
            if (change is TextChange next && _undo.Last?.Value is TextChange last && last.MergedWith(next) is { } merged)
            {
                _undo.RemoveLast();
                change = merged;
            }
            _undo.AddLast(change);
            if (_undo.Count > MaxChanges) _undo.RemoveFirst();
            _redo.Clear();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Undo()
        {
            if (_undo.Last is not { } last) return;
            _undo.RemoveLast();
            last.Value.Undo();
            _redo.Push(last.Value);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Redo()
        {
            if (_redo.Count == 0) return;
            var change = _redo.Pop();
            change.Redo();
            _undo.AddLast(change);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Clear()
        {
            _undo.Clear();
            _redo.Clear();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Changes made together, undone together (in the other order): ink moved from one page to another.</summary>
    public sealed class CombinedChange : IUndoableChange
    {
        private readonly IReadOnlyList<IUndoableChange> _changes;

        public CombinedChange(string name, params IUndoableChange[] changes)
        {
            Name = name;
            _changes = changes;
        }

        public string Name { get; }

        public void Undo()
        {
            for (var i = _changes.Count - 1; i >= 0; i--) _changes[i].Undo();
        }

        public void Redo()
        {
            foreach (var change in _changes) change.Redo();
        }
    }

    /// <summary>
    /// Strokes added to a page, or taken off it, or both at once (a move takes strokes away and adds moved copies). Undo and
    /// redo are the same swap: take off what's on, put back what's off.
    /// </summary>
    public sealed class InkChange : IUndoableChange
    {
        private readonly PageInk _page;
        // On the page while the change is done; off it (kept to put back) while it's undone, and the other way round.
        private IReadOnlyList<InkStroke> _on;
        private IReadOnlyList<InkStroke> _off;

        /// <param name="added">Strokes now on the page because of the change.</param>
        /// <param name="removed">Strokes the change took off the page.</param>
        public InkChange(string name, PageInk page, IReadOnlyList<InkStroke> added, IReadOnlyList<InkStroke> removed)
        {
            Name = name;
            _page = page;
            _on = added;
            _off = removed;
        }

        public string Name { get; }

        public void Undo() => Swap();
        public void Redo() => Swap();

        private void Swap()
        {
            var on = _on;
            _page.Remove(on);
            // (Copies of the strokes go back: the page owns the ones it has.)
            _on = _page.Add(_off);
            _off = on;
        }

        /// <summary>The strokes on the page while the change is done (after it's made, or redone).</summary>
        internal IReadOnlyList<InkStroke> StrokesOn => _on;

        public bool IsEmpty => _on.Count == 0 && _off.Count == 0;
    }
}
