using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Notifier.Controls
{
    /// <summary>
    /// Lightweight flow-wrapping panel for WinUI 3 toolbars and action strips.
    /// </summary>
    public sealed class WrapPanel : Panel
    {
        public static readonly DependencyProperty HorizontalSpacingProperty =
            DependencyProperty.Register(
                nameof(HorizontalSpacing),
                typeof(double),
                typeof(WrapPanel),
                new PropertyMetadata(8.0, OnLayoutPropertyChanged));

        public static readonly DependencyProperty VerticalSpacingProperty =
            DependencyProperty.Register(
                nameof(VerticalSpacing),
                typeof(double),
                typeof(WrapPanel),
                new PropertyMetadata(8.0, OnLayoutPropertyChanged));

        public double HorizontalSpacing
        {
            get => (double)GetValue(HorizontalSpacingProperty);
            set => SetValue(HorizontalSpacingProperty, value);
        }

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

        protected override Size MeasureOverride(Size availableSize)
        {
            double maxWidth = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width)
                ? double.PositiveInfinity
                : Math.Max(0, availableSize.Width);

            double hSpace = Math.Max(0, HorizontalSpacing);
            double vSpace = Math.Max(0, VerticalSpacing);

            double lineWidth = 0;
            double lineHeight = 0;
            double totalWidth = 0;
            double totalHeight = 0;
            bool hasVisible = false;

            var childConstraint = new Size(maxWidth, double.PositiveInfinity);

            foreach (var child in Children)
            {
                if (child.Visibility == Visibility.Collapsed)
                    continue;

                child.Measure(childConstraint);
                Size desired = child.DesiredSize;
                hasVisible = true;

                if (lineWidth > 0 && lineWidth + hSpace + desired.Width > maxWidth)
                {
                    totalWidth = Math.Max(totalWidth, lineWidth);
                    totalHeight += lineHeight + vSpace;
                    lineWidth = desired.Width;
                    lineHeight = desired.Height;
                }
                else
                {
                    lineWidth = lineWidth > 0 ? lineWidth + hSpace + desired.Width : desired.Width;
                    lineHeight = Math.Max(lineHeight, desired.Height);
                }
            }

            if (hasVisible)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight;
            }

            if (!double.IsInfinity(maxWidth))
            {
                totalWidth = Math.Min(totalWidth, maxWidth);
            }

            return new Size(totalWidth, totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double hSpace = Math.Max(0, HorizontalSpacing);
            double vSpace = Math.Max(0, VerticalSpacing);
            double maxWidth = Math.Max(0, finalSize.Width);

            // Collect per-line item ranges first so every item in a row receives the row's full height
            // and honors its own VerticalAlignment.
            int count = Children.Count;
            int lineStart = 0;
            double y = 0;

            while (lineStart < count)
            {
                double lineWidth = 0;
                double lineHeight = 0;
                int lineEnd = lineStart;

                for (int i = lineStart; i < count; i++)
                {
                    var child = Children[i];
                    if (child.Visibility == Visibility.Collapsed)
                    {
                        lineEnd = i + 1;
                        continue;
                    }

                    Size desired = child.DesiredSize;
                    if (lineWidth > 0 && lineWidth + hSpace + desired.Width > maxWidth)
                        break;

                    lineWidth = lineWidth > 0 ? lineWidth + hSpace + desired.Width : desired.Width;
                    lineHeight = Math.Max(lineHeight, desired.Height);
                    lineEnd = i + 1;
                }

                double x = 0;
                bool placedInLine = false;
                for (int i = lineStart; i < lineEnd; i++)
                {
                    var child = Children[i];
                    if (child.Visibility == Visibility.Collapsed)
                        continue;

                    double itemWidth = Math.Min(child.DesiredSize.Width, Math.Max(0, maxWidth - x));
                    child.Arrange(new Rect(x, y, itemWidth, lineHeight));
                    x += itemWidth + hSpace;
                    placedInLine = true;
                }

                if (placedInLine)
                {
                    y += lineHeight + vSpace;
                }

                lineStart = lineEnd;
            }

            return finalSize;
        }
    }
}
