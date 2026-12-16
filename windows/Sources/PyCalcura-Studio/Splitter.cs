using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace PyCalcuraStudio;

/// Divider between two columns (or, with `Horizontal`, two rows) of its parent grid. Dragging moves the
/// space between the neighbouring definitions within their minimum and maximum sizes.
public sealed partial class Splitter : Grid
{
    private double origin;
    private double before;
    private double after;
    private bool dragging;

    public bool Horizontal { get; set; }

    /// Raised after a drag (the window remembers the layout).
    public event Action? Moved;

    public Splitter()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Loaded += (_, _) => ProtectedCursor = InputSystemCursor.Create(
            Horizontal ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast);
        PointerPressed += Pressed;
        PointerMoved += MovedPointer;
        PointerReleased += Released;
        PointerCaptureLost += (_, _) => dragging = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Divider");
    }

    private (object? Before, object? After) Neighbours()
    {
        if (Parent is not Grid grid) return (null, null);
        if (Horizontal)
        {
            var row = GetRow(this);
            return (row > 0 ? grid.RowDefinitions[row - 1] : null,
                    row + 1 < grid.RowDefinitions.Count ? grid.RowDefinitions[row + 1] : null);
        }
        var column = GetColumn(this);
        return (column > 0 ? grid.ColumnDefinitions[column - 1] : null,
                column + 1 < grid.ColumnDefinitions.Count ? grid.ColumnDefinitions[column + 1] : null);
    }

    private static double Size(object definition) => definition switch
    {
        RowDefinition row => row.ActualHeight,
        ColumnDefinition column => column.ActualWidth,
        _ => 0,
    };

    private static (double Min, double Max) Limits(object definition) => definition switch
    {
        RowDefinition row => (row.MinHeight, row.MaxHeight),
        ColumnDefinition column => (column.MinWidth, column.MaxWidth),
        _ => (0, double.PositiveInfinity),
    };

    private static void Resize(object definition, double size)
    {
        switch (definition)
        {
            case RowDefinition row:
                row.Height = new GridLength(size, row.Height.IsStar ? GridUnitType.Star : GridUnitType.Pixel);
                break;
            case ColumnDefinition column:
                column.Width = new GridLength(size, column.Width.IsStar ? GridUnitType.Star : GridUnitType.Pixel);
                break;
        }
    }

    private double Position(PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(Parent as UIElement).Position;
        return Horizontal ? point.Y : point.X;
    }

    private void Pressed(object sender, PointerRoutedEventArgs args)
    {
        var (first, second) = Neighbours();
        if (first is null || second is null) return;
        origin = Position(args);
        before = Size(first);
        after = Size(second);
        dragging = CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void MovedPointer(object sender, PointerRoutedEventArgs args)
    {
        if (!dragging) return;
        var (first, second) = Neighbours();
        if (first is null || second is null) return;
        var delta = Position(args) - origin;
        var (minFirst, maxFirst) = Limits(first);
        var (minSecond, maxSecond) = Limits(second);
        delta = Math.Clamp(delta, Math.Max(minFirst - before, after - maxSecond), Math.Min(maxFirst - before, after - minSecond));
        Resize(first, Math.Max(0, before + delta));
        Resize(second, Math.Max(0, after - delta));
        args.Handled = true;
    }

    private void Released(object sender, PointerRoutedEventArgs args)
    {
        if (!dragging) return;
        dragging = false;
        ReleasePointerCapture(args.Pointer);
        Moved?.Invoke();
        args.Handled = true;
    }
}
