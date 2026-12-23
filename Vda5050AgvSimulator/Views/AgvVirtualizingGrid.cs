using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Vda5050AgvSimulator.Views;

/// <summary>以外层 ScrollViewer 为视口的等高卡片网格；只生成可见行及预加载行。</summary>
public sealed class AgvVirtualizingGrid : VirtualizingPanel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(AgvVirtualizingGrid),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.Register(
        nameof(RowHeight), typeof(double), typeof(AgvVirtualizingGrid),
        new FrameworkPropertyMetadata(232.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public int Columns { get => (int)GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }
    private int ColumnCount => Math.Max(1, Columns);
    private double HeightPerRow => Math.Max(1, RowHeight);
    private ScrollViewer? _scroll;
    private int _first = -1, _last = -1;

    public AgvVirtualizingGrid()
    {
        Loaded += (_, _) => { AttachScroll(); InvalidateMeasure(); };
        Unloaded += (_, _) => DetachScroll();
    }

    private void AttachScroll()
    {
        if (_scroll != null) return;
        DependencyObject? current = this;
        while (current != null)
        {
            if (current is ScrollViewer scroll)
            {
                _scroll = scroll;
                scroll.ScrollChanged += ScrollChanged;
                LayoutUpdated += OnLayoutUpdated;
                break;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }
    private void DetachScroll()
    {
        if (_scroll == null) return;
        _scroll.ScrollChanged -= ScrollChanged;
        LayoutUpdated -= OnLayoutUpdated;
        _scroll = null;
        _first = _last = -1;
    }
    private void ScrollChanged(object sender, ScrollChangedEventArgs e) => CheckViewport();
    private void OnLayoutUpdated(object? sender, EventArgs e) => CheckViewport();
    private void CheckViewport()
    {
        if (!IsVisible) return;
        var count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        GetRange(count, out var first, out var last);
        if (first != _first || last != _last) InvalidateMeasure();
    }
    private void GetRange(int count, out int first, out int last)
    {
        if (count == 0) { first = 0; last = -1; return; }
        var columns = ColumnCount;
        var rowHeight = HeightPerRow;
        if (_scroll == null) { first = 0; last = Math.Min(count - 1, columns * 5 - 1); return; }
        var viewport = _scroll.ViewportHeight;
        if (viewport <= 0 || double.IsInfinity(viewport) || double.IsNaN(viewport))
            viewport = Math.Max(1, _scroll.ActualHeight);
        if (viewport <= 1) viewport = 800;
        double top;
        try { top = TranslatePoint(new Point(0, 0), _scroll).Y; }
        catch (InvalidOperationException) { top = 0; }
        // 两侧预加载一行，使用外层物理滚动偏移，不引入第二个滚动条。
        var rows = (count + columns - 1) / columns;
        var startRow = Math.Max(0, Math.Min(rows - 1, (int)Math.Floor(-top / rowHeight) - 1));
        var endRow = Math.Max(startRow, Math.Min(rows - 1, (int)Math.Floor((viewport - top) / rowHeight) + 1));
        first = startRow * columns;
        last = Math.Min(count - 1, (endRow + 1) * columns - 1);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        AttachScroll();
        var owner = ItemsControl.GetItemsOwner(this);
        var count = owner?.Items.Count ?? 0;
        var width = double.IsInfinity(availableSize.Width) ? Math.Max(0, owner?.ActualWidth ?? 0) : Math.Max(0, availableSize.Width);
        var columns = ColumnCount;
        var rowHeight = HeightPerRow;
        var cellWidth = width / columns;
        GetRange(count, out _first, out _last);
        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(position);
            if (index >= _first && index <= _last) continue;
            // 保留键盘焦点所在容器，防止滚动时无故丢失焦点。
            if (index >= 0 && index < count && InternalChildren[i].IsKeyboardFocusWithin)
            { InternalChildren[i].Measure(new Size(cellWidth, rowHeight)); continue; }
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
        if (_last >= _first)
        {
            var start = generator.GeneratorPositionFromIndex(_first);
            var childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
            using (generator.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (var index = _first; index <= _last; index++, childIndex++)
                {
                    var child = (UIElement)generator.GenerateNext(out var newlyRealized);
                    if (newlyRealized)
                    {
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        generator.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(cellWidth, rowHeight));
                }
            }
        }
        return new Size(width, ((count + columns - 1) / columns) * rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = ColumnCount;
        var width = finalSize.Width / columns;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < 0) continue;
            InternalChildren[i].Arrange(new Rect(index % columns * width, index / columns * HeightPerRow, width, HeightPerRow));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                RemoveVisualRange(args.Position.Index, args.ItemUICount); break;
            case NotifyCollectionChangedAction.Move:
                RemoveVisualRange(args.OldPosition.Index, args.ItemUICount); break;
            case NotifyCollectionChangedAction.Reset:
                RemoveVisualRange(0, InternalChildren.Count); break;
        }
        InvalidateMeasure();
    }
    private void RemoveVisualRange(int index, int count)
    {
        if (index >= 0 && count > 0 && index < InternalChildren.Count)
            RemoveInternalChildRange(index, Math.Min(count, InternalChildren.Count - index));
    }
    protected override void BringIndexIntoView(int index)
    {
        AttachScroll();
        if (_scroll == null || index < 0) return;
        var count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        if (index >= count) return;
        var panelTop = TranslatePoint(new Point(0, 0), _scroll).Y + _scroll.VerticalOffset;
        var top = panelTop + index / ColumnCount * HeightPerRow;
        var bottom = top + HeightPerRow;
        if (top < _scroll.VerticalOffset) _scroll.ScrollToVerticalOffset(Math.Max(0, top));
        else if (bottom > _scroll.VerticalOffset + _scroll.ViewportHeight)
            _scroll.ScrollToVerticalOffset(Math.Max(0, bottom - _scroll.ViewportHeight));
        InvalidateMeasure();
    }
}
