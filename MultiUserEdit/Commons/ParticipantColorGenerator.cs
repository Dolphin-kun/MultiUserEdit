using System.Windows.Media;

namespace MultiUserEdit.Commons
{
    internal static class ParticipantColorGenerator
    {
        private const double GoldenRatio = 0.618033988749895;
        private const double DistinctHueDistance = 0.12;
        private const int HueCandidates = 12;

        public static Color Generate(Guid userId, IEnumerable<Color> usedColors)
        {
            var hue = BitConverter.ToUInt32(userId.ToByteArray(), 0) * GoldenRatio % 1.0;
            var usedHues = usedColors.Select(GetHue).ToList();
            double Distance(double candidate) => usedHues.Select(used => HueDistance(candidate, used)).DefaultIfEmpty(1).Min();

            if (Distance(hue) < DistinctHueDistance)
            {
                hue = Enumerable.Range(0, HueCandidates).Select(i => (hue + i * GoldenRatio) % 1.0).MaxBy(Distance);
            }
            return HslToRgb(hue, 0.85, 0.55);
        }

        private static double GetHue(Color color) => System.Drawing.Color.FromArgb(color.R, color.G, color.B).GetHue() / 360;

        private static double HueDistance(double a, double b)
        {
            var distance = Math.Abs(a - b);
            return Math.Min(distance, 1 - distance);
        }

        private static Color HslToRgb(double h, double s, double l)
        {
            double r, g, b;
            if (s == 0)
            {
                r = g = b = l;
            }
            else
            {
                static double hue2rgb(double p, double q, double t)
                {
                    if (t < 0) t += 1;
                    if (t > 1) t -= 1;
                    if (t < 1.0 / 6) return p + (q - p) * 6 * t;
                    if (t < 1.0 / 2) return q;
                    if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
                    return p;
                }

                double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
                double p = 2 * l - q;
                r = hue2rgb(p, q, h + 1.0 / 3);
                g = hue2rgb(p, q, h);
                b = hue2rgb(p, q, h - 1.0 / 3);
            }
            return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
        }
    }
}
