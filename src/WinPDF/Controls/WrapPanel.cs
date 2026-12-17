using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace WinPDF.Controls;

/// <summary>
/// A lightweight layout panel that arranges child elements sequentially from left to right,
/// wrapping to a new line when the available width is exceeded.
/// </summary>
public sealed partial class WrapPanel : Panel
{
    /// <summary>
    /// Identifies the <see cref="HorizontalSpacing"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HorizontalSpacingProperty =
        DependencyProperty.Register(
            nameof(HorizontalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0.0, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="VerticalSpacing"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty VerticalSpacingProperty =
        DependencyProperty.Register(
            nameof(VerticalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0.0, OnLayoutPropertyChanged));

    /// <summary>
    /// Gets or sets the horizontal distance between adjacent items on the same line, in DIPs.
    /// </summary>
    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    /// <summary>
    /// Gets or sets the vertical distance between wrapped lines, in DIPs.
    /// </summary>
    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        double hSpacing = Math.Max(0.0, HorizontalSpacing);
        double vSpacing = Math.Max(0.0, VerticalSpacing);
        bool hasFiniteWidth = !double.IsInfinity(availableSize.Width);

        double lineWidth = 0.0;
        double lineHeight = 0.0;
        double maxLineWidth = 0.0;
        double totalHeight = 0.0;
        bool hasAnyLine = false;

        Size childConstraint = new(availableSize.Width, double.PositiveInfinity);

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(childConstraint);
            double childW = child.DesiredSize.Width;
            double childH = child.DesiredSize.Height;

            if (lineWidth > 0.0 && hasFiniteWidth && (lineWidth + hSpacing + childW > availableSize.Width))
            {
                maxLineWidth = Math.Max(maxLineWidth, lineWidth);
                totalHeight += (hasAnyLine ? vSpacing : 0.0) + lineHeight;
                hasAnyLine = true;
                lineWidth = childW;
                lineHeight = childH;
            }
            else
            {
                lineWidth = lineWidth > 0.0 ? lineWidth + hSpacing + childW : childW;
                lineHeight = Math.Max(lineHeight, childH);
            }
        }

        if (lineWidth > 0.0 || lineHeight > 0.0)
        {
            maxLineWidth = Math.Max(maxLineWidth, lineWidth);
            totalHeight += (hasAnyLine ? vSpacing : 0.0) + lineHeight;
        }

        double resultWidth = hasFiniteWidth ? Math.Min(maxLineWidth, availableSize.Width) : maxLineWidth;
        return new Size(resultWidth, totalHeight);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        double hSpacing = Math.Max(0.0, HorizontalSpacing);
        double vSpacing = Math.Max(0.0, VerticalSpacing);

        List<UIElement> lineChildren = [];
        double lineWidth = 0.0;
        double lineHeight = 0.0;
        double y = 0.0;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            double childW = child.DesiredSize.Width;
            double childH = child.DesiredSize.Height;

            if (lineChildren.Count > 0 && (lineWidth + hSpacing + childW > finalSize.Width + 0.5))
            {
                ArrangeLine(lineChildren, y, lineHeight, hSpacing, finalSize.Width);
                y += lineHeight + vSpacing;
                lineChildren.Clear();
                lineWidth = childW;
                lineHeight = childH;
                lineChildren.Add(child);
            }
            else
            {
                lineWidth = lineChildren.Count > 0 ? lineWidth + hSpacing + childW : childW;
                lineHeight = Math.Max(lineHeight, childH);
                lineChildren.Add(child);
            }
        }

        if (lineChildren.Count > 0)
        {
            ArrangeLine(lineChildren, y, lineHeight, hSpacing, finalSize.Width);
        }

        return finalSize;
    }

    private static void ArrangeLine(List<UIElement> children, double y, double lineHeight, double hSpacing, double maxWidth)
    {
        double x = 0.0;
        foreach (UIElement child in children)
        {
            double childW = Math.Min(child.DesiredSize.Width, maxWidth);
            double childH = child.DesiredSize.Height;
            double childY = y + Math.Max(0.0, (lineHeight - childH) / 2.0);
            child.Arrange(new Rect(x, childY, childW, childH));
            x += childW + hSpacing;
        }
    }
}
