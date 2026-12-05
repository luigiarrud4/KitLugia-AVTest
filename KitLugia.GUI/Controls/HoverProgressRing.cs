using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace KitLugia.GUI.Controls
{
    /// <summary>
    /// Indicador circular compacto e reutilizável de progresso por hover.
    /// O componente consumidor controla Progress e posicionamento; não cria timers nem popups.
    /// </summary>
    public sealed class HoverProgressRing : Grid
    {
        private readonly Path _arc;

        public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
            nameof(Progress), typeof(double), typeof(HoverProgressRing),
            new FrameworkPropertyMetadata(0d, OnProgressChanged, CoerceProgress));

        public double Progress
        {
            get => (double)GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        public HoverProgressRing()
        {
            Width = 20;
            Height = 20;
            IsHitTestVisible = false;

            Children.Add(new Ellipse
            {
                Width = 18,
                Height = 18,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(95, 255, 215, 0)),
                StrokeThickness = 2,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(225, 22, 22, 22))
            });

            _arc = new Path
            {
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 215, 0)),
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = Geometry.Empty
            };
            Children.Add(_arc);
        }

        private static object CoerceProgress(DependencyObject dependencyObject, object baseValue)
        {
            double value = baseValue is double progress && !double.IsNaN(progress) && !double.IsInfinity(progress)
                ? progress
                : 0;
            return Math.Clamp(value, 0, 1);
        }

        private static void OnProgressChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
        {
            ((HoverProgressRing)dependencyObject).UpdateArc((double)e.NewValue);
        }

        private void UpdateArc(double progress)
        {
            if (progress <= 0.001)
            {
                _arc.Data = Geometry.Empty;
                return;
            }

            double angle = Math.Min(359.9, progress * 360.0);
            double radians = (angle - 90) * Math.PI / 180.0;
            const double center = 10;
            const double radius = 8.5;
            var start = new System.Windows.Point(center, center - radius);
            var end = new System.Windows.Point(center + radius * Math.Cos(radians), center + radius * Math.Sin(radians));
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(start, false, false);
                context.ArcTo(end, new System.Windows.Size(radius, radius), 0, angle > 180,
                    SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            _arc.Data = geometry;
        }
    }
}
