using Avalonia;
using Avalonia.Controls;

namespace MusicSpin.App.Controls;

/// <summary>
/// A horizontal row that lines up its <see cref="TextBlock"/> children on their typographic baseline (so a heading and
/// its smaller count, or a label and a version, sit on the same line) and centres non-text children (such as icons)
/// against the row. Mark one child with <see cref="ExpandProperty"/> to give it whatever width the other children leave.
/// </summary>
public sealed class BaselineRow : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<BaselineRow, double>(nameof(Spacing));

    public static readonly AttachedProperty<bool> ExpandProperty =
        AvaloniaProperty.RegisterAttached<BaselineRow, Control, bool>("Expand");

    static BaselineRow()
    {
        AffectsMeasure<BaselineRow>(SpacingProperty);
        AffectsParentMeasure<BaselineRow>(ExpandProperty);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public static bool GetExpand(Control element) => element.GetValue(ExpandProperty);

    public static void SetExpand(Control element, bool value) => element.SetValue(ExpandProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = new List<Control>(Children.Count);
        Control? fill = null;
        foreach (var child in Children)
        {
            if (!child.IsVisible)
            {
                continue;
            }

            visible.Add(child);
            if (fill is null && GetExpand(child))
            {
                fill = child;
            }
        }

        if (visible.Count == 0)
        {
            return default;
        }

        double fixedWidth = 0;
        var activeCount = 0;
        foreach (var child in visible)
        {
            if (ReferenceEquals(child, fill))
            {
                continue;
            }

            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (HasExtent(child))
            {
                fixedWidth += child.DesiredSize.Width;
                activeCount++;
            }
        }

        if (fill is not null)
        {
            var gaps = activeCount * Spacing;
            var remaining = double.IsInfinity(availableSize.Width)
                ? double.PositiveInfinity
                : Math.Max(0, availableSize.Width - fixedWidth - gaps);
            fill.Measure(new Size(remaining, availableSize.Height));
            if (HasExtent(fill))
            {
                activeCount++;
            }
        }

        var (maxAbove, maxBelow, maxNonText) = Metrics(visible);
        var height = Math.Max(maxAbove + maxBelow, maxNonText);
        var contentWidth = fixedWidth + (fill is not null && HasExtent(fill) ? fill.DesiredSize.Width : 0)
            + Math.Max(0, activeCount - 1) * Spacing;
        var width = fill is not null && !double.IsInfinity(availableSize.Width)
            ? Math.Max(contentWidth, availableSize.Width)
            : contentWidth;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = new List<Control>(Children.Count);
        Control? fill = null;
        double fixedWidth = 0;
        var activeCount = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible)
            {
                continue;
            }

            visible.Add(child);
            if (fill is null && GetExpand(child))
            {
                fill = child;
                if (HasExtent(child))
                {
                    activeCount++;
                }
            }
            else if (HasExtent(child))
            {
                fixedWidth += child.DesiredSize.Width;
                activeCount++;
            }
        }

        if (visible.Count == 0)
        {
            return finalSize;
        }

        var (maxAbove, maxBelow, _) = Metrics(visible);
        var textHeight = maxAbove + maxBelow;
        var textTop = Math.Floor((finalSize.Height - textHeight) / 2);
        var fillWidth = fill is not null
            ? Math.Max(0, finalSize.Width - fixedWidth - Math.Max(0, activeCount - 1) * Spacing)
            : 0;

        double x = 0;
        var placed = 0;
        foreach (var child in visible)
        {
            if (!HasExtent(child))
            {
                child.Arrange(new Rect(x, 0, 0, 0));
                continue;
            }

            if (placed > 0)
            {
                x += Spacing;
            }

            var w = ReferenceEquals(child, fill) ? fillWidth : child.DesiredSize.Width;
            var h = child.DesiredSize.Height;
            var y = TryBaseline(child, out var baseline)
                ? textTop + Math.Round(maxAbove - baseline)
                : Math.Floor((finalSize.Height - h) / 2);
            child.Arrange(new Rect(x, y, w, h));
            x += w;
            placed++;
        }

        return finalSize;
    }

    private static (double MaxAbove, double MaxBelow, double MaxNonText) Metrics(List<Control> visible)
    {
        double maxAbove = 0, maxBelow = 0, maxNonText = 0;
        foreach (var child in visible)
        {
            if (!HasExtent(child))
            {
                continue;
            }

            if (TryBaseline(child, out var baseline))
            {
                maxAbove = Math.Max(maxAbove, baseline);
                maxBelow = Math.Max(maxBelow, Math.Max(0, child.DesiredSize.Height - baseline));
            }
            else
            {
                maxNonText = Math.Max(maxNonText, child.DesiredSize.Height);
            }
        }

        return (maxAbove, maxBelow, maxNonText);
    }

    private static bool HasExtent(Control child)
        => child is TextBlock tb
            ? (!string.IsNullOrEmpty(tb.Text) || (tb.Inlines?.Count > 0))
            : child.DesiredSize.Width > 0 || child.DesiredSize.Height > 0;

    private static bool TryBaseline(Control child, out double baseline)
    {
        if (child is TextBlock tb && HasExtent(tb) && tb.TextLayout.TextLines.Count > 0)
        {
            baseline = tb.Margin.Top + tb.Padding.Top + tb.TextLayout.TextLines[0].Baseline;
            return true;
        }

        baseline = 0;
        return false;
    }
}
