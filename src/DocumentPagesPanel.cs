using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Sheet_Music_App
{
    /// <summary>
    /// The open project's pages, in order: down the document one or two to a row (<see cref="Columns"/>), or along one
    /// row to scroll side to side (<see cref="SideToSide"/>). Each page is its own size; two to a row, the first of a
    /// pair is on the left (pages 1 | 2, 3 | 4, ...), each centred in a column as wide as the widest page, and a row is as
    /// tall as its taller page. Pages are placed directly in this panel, so a page's ActualOffset is its place in the
    /// document.
    /// </summary>
    internal sealed partial class DocumentPagesPanel : Panel
    {
        /// <summary>Between pages, both ways.</summary>
        public const double Spacing = 12;

        /// <summary>
        /// Around the pages: none at the top, so the first page sits right under the ribbon (or tabs); room at the sides
        /// and bottom.
        /// </summary>
        public static readonly Thickness PagePadding = new(24, 0, 24, 24);

        private int _columns = 1;
        private bool _sideToSide;

        /// <summary>Pages to a row down the document: 1 or 2. (Not used side to side.)</summary>
        public int Columns
        {
            get => _columns;
            set
            {
                value = Math.Clamp(value, 1, 2);
                if (value == _columns) return;
                _columns = value;
                InvalidateMeasure();
            }
        }

        /// <summary>All the pages in one row, scrolled side to side.</summary>
        public bool SideToSide
        {
            get => _sideToSide;
            set
            {
                if (value == _sideToSide) return;
                _sideToSide = value;
                InvalidateMeasure();
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var child in Children) child.Measure(unbounded);
            return Lay(arrange: false);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Lay(arrange: true);
            return finalSize;
        }

        /// <summary>Works out where each page goes (placing them if <paramref name="arrange"/>), and the size of the whole.</summary>
        private Size Lay(bool arrange)
        {
            var children = Children;
            if (children.Count == 0) return new Size(PagePadding.Left + PagePadding.Right, PagePadding.Top + PagePadding.Bottom);

            if (_sideToSide)
            {
                double x = PagePadding.Left, tallest = 0;
                for (int i = 0; i < children.Count; i++)
                {
                    var size = children[i].DesiredSize;
                    if (arrange) children[i].Arrange(new Rect(x, PagePadding.Top, size.Width, size.Height));
                    x += size.Width + (i < children.Count - 1 ? Spacing : 0);
                    tallest = Math.Max(tallest, size.Height);
                }
                return new Size(x + PagePadding.Right, PagePadding.Top + tallest + PagePadding.Bottom);
            }

            var columns = _columns;
            double columnWidth = 0;
            foreach (var child in children) columnWidth = Math.Max(columnWidth, child.DesiredSize.Width);

            double y = PagePadding.Top;
            for (int row = 0; row * columns < children.Count; row++)
            {
                if (row > 0) y += Spacing;
                double rowHeight = 0;
                for (int column = 0; column < columns; column++)
                {
                    var index = row * columns + column;
                    if (index >= children.Count) break;
                    var size = children[index].DesiredSize;
                    rowHeight = Math.Max(rowHeight, size.Height);
                    if (arrange)
                    {
                        var columnLeft = PagePadding.Left + column * (columnWidth + Spacing);
                        children[index].Arrange(new Rect(columnLeft + (columnWidth - size.Width) / 2, y, size.Width, size.Height));
                    }
                }
                y += rowHeight;
            }
            var width = PagePadding.Left + columns * columnWidth + (columns - 1) * Spacing + PagePadding.Right;
            return new Size(width, y + PagePadding.Bottom);
        }
    }
}
