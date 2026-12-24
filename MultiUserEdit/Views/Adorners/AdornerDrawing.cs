using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace MultiUserEdit.Views.Adorners
{
    internal static class AdornerDrawing
    {
        private static readonly Typeface Typeface = new("Yu Gothic UI");

        public static FormattedText CreateText(string text, double size, Brush brush, double dpi) =>
            new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, size, brush, dpi);

        public static SolidColorBrush CreateBrush(Color color, double opacity)
        {
            var brush = new SolidColorBrush(color) { Opacity = opacity };
            brush.Freeze();
            return brush;
        }

        public static SolidColorBrush GetReadableForeground(Color background)
        {
            var luminance = (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
            return luminance > 0.6 ? Brushes.Black : Brushes.White;
        }
    }
}
