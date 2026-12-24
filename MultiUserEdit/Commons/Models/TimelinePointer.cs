using YukkuriMovieMaker.Settings;
using System.Windows;

namespace MultiUserEdit.Commons.Models
{
    internal readonly record struct TimelinePointer(int TimelineIndex, double Frame, double Layer)
    {
        private const int Precision = 3;

        public static TimelinePointer FromCanvas(int timelineIndex, Point position)
        {
            var settings = YMMSettings.Default;
            return new(
                timelineIndex,
                Math.Round(position.X / settings.TimelineZoom * 100, Precision),
                Math.Round(position.Y / settings.LayerHeight, Precision));
        }

        public Point ToCanvas()
        {
            var settings = YMMSettings.Default;
            return new(Frame * settings.TimelineZoom / 100, Layer * settings.LayerHeight);
        }
    }
}
