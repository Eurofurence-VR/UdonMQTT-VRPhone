using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Size = System.Windows.Size;

namespace VRPhoneGUI.Controls
{
    /// <summary>
    /// A row of lamps for an audio level: green, yellow from -12 dB, red from -3 dB, where the
    /// voice starts to distort.
    /// </summary>
    public class LevelMeter : FrameworkElement
    {
        private const double FloorDb = -48, YellowDb = -12, RedDb = -3;
        private const double Step = 6, LampWidth = 4;

        private static readonly Brush[] On  = { Solid(0, 255, 0), Solid(255, 255, 0), Solid(255, 0, 0) };
        private static readonly Brush[] Off = { Solid(0, 64, 0), Solid(64, 64, 0), Solid(64, 0, 0) };

        public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
            nameof(Level), typeof(double), typeof(LevelMeter),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Peak from 0 to 1.</summary>
        public double Level { get => (double)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }

        protected override Size MeasureOverride(Size available) => new(0, 10);

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, ActualWidth, ActualHeight));
            int lamps = (int)((ActualWidth - 2) / Step);
            double db = Level > 0 ? 20 * Math.Log10(Level) : double.NegativeInfinity;
            for (int i = 0; i < lamps; i++)
            {
                double from = FloorDb * (1 - (double)i / lamps);
                int color = from >= RedDb ? 2 : from >= YellowDb ? 1 : 0;
                dc.DrawRectangle((db >= from ? On : Off)[color], null, new Rect(2 + i * Step, 2, LampWidth, ActualHeight - 4));
            }
        }

        private static Brush Solid(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
