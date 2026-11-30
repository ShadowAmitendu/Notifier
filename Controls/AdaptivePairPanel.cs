using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Notifier.Controls
{
    /// <summary>
    /// Displays two children side-by-side (primary fills remaining space, secondary auto-sized on the right)
    /// above <see cref="SideBySideThreshold"/>, and stacks them vertically below it so narrow cards don't crush text.
    /// </summary>
    public sealed class AdaptivePairPanel : Panel
    {
        public static readonly DependencyProperty SideBySideThresholdProperty =
            DependencyProperty.Register(
                nameof(SideBySideThreshold),
                typeof(double),
                typeof(AdaptivePairPanel),
                new PropertyMetadata(620.0, OnLayoutPropertyChanged));

        public static readonly DependencyProperty ColumnSpacingProperty =
            DependencyProperty.Register(
                nameof(ColumnSpacing),
                typeof(double),
                typeof(AdaptivePairPanel),
                new PropertyMetadata(12.0, OnLayoutPropertyChanged));

        public static readonly DependencyProperty RowSpacingProperty =
            DependencyProperty.Register(
                nameof(RowSpacing),
                typeof(double),
                typeof(AdaptivePairPanel),
                new PropertyMetadata(10.0, OnLayoutPropertyChanged));

        public double SideBySideThreshold
        {
            get => (double)GetValue(SideBySideThresholdProperty);
            set => SetValue(SideBySideThresholdProperty, value);
        }

        public double ColumnSpacing
        {
            get => (double)GetValue(ColumnSpacingProperty);
            set => SetValue(ColumnSpacingProperty, value);
        }

        public double RowSpacing
        {
            get => (double)GetValue(RowSpacingProperty);
            set => SetValue(RowSpacingProperty, value);
        }

        private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AdaptivePairPanel panel)
            {
                panel.InvalidateMeasure();
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (Children.Count == 0)
                return new Size(0, 0);

            if (Children.Count == 1)
            {
                Children[0].Measure(availableSize);
                return Children[0].DesiredSize;
            }

            var primary = Children[0];
            var secondary = Children[1];

            double availWidth = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width)
                ? 1000.0
                : Math.Max(0, availableSize.Width);

            bool sideBySide = availWidth >= SideBySideThreshold;

            if (sideBySide)
            {
                double colGap = secondary.Visibility == Visibility.Visible ? Math.Max(0, ColumnSpacing) : 0;
                secondary.Measure(new Size(availWidth, double.PositiveInfinity));
                double primaryMaxW = Math.Max(0, availWidth - secondary.DesiredSize.Width - colGap);
                primary.Measure(new Size(primaryMaxW, double.PositiveInfinity));

                double totalHeight = Math.Max(primary.DesiredSize.Height, secondary.DesiredSize.Height);
                double totalWidth = double.IsInfinity(availableSize.Width)
                    ? primary.DesiredSize.Width + colGap + secondary.DesiredSize.Width
                    : availWidth;
                return new Size(totalWidth, totalHeight);
            }
            else
            {
                primary.Measure(new Size(availWidth, double.PositiveInfinity));
                secondary.Measure(new Size(availWidth, double.PositiveInfinity));
                double rowGap = secondary.Visibility == Visibility.Visible ? Math.Max(0, RowSpacing) : 0;
                double totalHeight = primary.DesiredSize.Height + rowGap + secondary.DesiredSize.Height;
                return new Size(availWidth, totalHeight);
            }
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (Children.Count == 0)
                return finalSize;

            if (Children.Count == 1)
            {
                Children[0].Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
                return finalSize;
            }

            var primary = Children[0];
            var secondary = Children[1];
            bool sideBySide = finalSize.Width >= SideBySideThreshold;

            if (sideBySide)
            {
                double secW = secondary.Visibility == Visibility.Visible ? Math.Min(secondary.DesiredSize.Width, finalSize.Width) : 0;
                double colGap = secondary.Visibility == Visibility.Visible ? Math.Max(0, ColumnSpacing) : 0;
                double primW = Math.Max(0, finalSize.Width - secW - colGap);

                primary.Arrange(new Rect(0, 0, primW, finalSize.Height));
                if (secondary.Visibility == Visibility.Visible)
                {
                    secondary.Arrange(new Rect(Math.Max(0, finalSize.Width - secW), 0, secW, finalSize.Height));
                }
            }
            else
            {
                double primH = primary.DesiredSize.Height;
                primary.Arrange(new Rect(0, 0, finalSize.Width, primH));

                if (secondary.Visibility == Visibility.Visible)
                {
                    double y = primH + Math.Max(0, RowSpacing);
                    double secH = Math.Max(0, finalSize.Height - y);
                    secondary.Arrange(new Rect(0, y, finalSize.Width, secH));
                }
            }

            return finalSize;
        }
    }
}
