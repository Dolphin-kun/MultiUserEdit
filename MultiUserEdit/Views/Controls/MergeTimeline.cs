using MultiUserEdit.Commons.Models;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Resources.Icons;
using YukkuriMovieMaker.Settings;

namespace MultiUserEdit.Views.Controls
{
    internal sealed record MergeTimelineItem(int Frame, int Length, int Layer, string Label, Color Color, ProjectDifference? Difference)
    {
        public IReadOnlyList<int> KeyFrames { get; init; } = [];
        public bool IsHidden { get; init; }
        public bool IsClipping { get; init; }
        public bool IsMissing { get; init; }
    }

    internal sealed class MergeTimeline : FrameworkElement
    {
        public const double HeaderWidth = 80;
        public const double RulerHeight = 26;

        private const double ItemMarginTop = 4;
        private const double LabelPadding = 6;
        private const double MiniItemWidth = 10;
        private const double IconSize = 16;
        private const double IconGeometrySize = 24;
        private const double SeparatorsPerWidth = 13;
        private const double DashLength = 8;
        private const double UnchangedOpacity = 0.35;
        private const double UnusedOpacity = 0.6;

        private static readonly int[] TypicalTenSeconds =
            [1, 2, 5, 10, 15, 20, 30, 60, 120, 300, 600, 900, 1200, 1800, 3600, 7200, 14400, 21600, 43200, 86400];

        private static readonly Typeface LabelTypeface = new(SystemFonts.MessageFontFamily.Source);
        private static readonly Typeface SelectedLabelTypeface = new(SystemFonts.MessageFontFamily, SystemFonts.MessageFontStyle, FontWeights.Bold, FontStretches.Normal);
        private static readonly Brush ClipBrush = Freeze(new SolidColorBrush(Color.FromArgb(179, 255, 0, 0)));
        private static readonly Pen SelectedPen = Freeze(new Pen(Brushes.White, 1) { DashStyle = new DashStyle([5, 3], 0) });
        private static readonly Pen MissingPen = Freeze(new Pen(Brushes.Gray, 1) { DashStyle = new DashStyle([5, 3], 0) });
        private static readonly Pen ConflictPen = Freeze(new Pen(Brushes.OrangeRed, 2));
        private static readonly Pen MissingConflictPen = Freeze(new Pen(Brushes.OrangeRed, 1) { DashStyle = new DashStyle([5, 3], 0) });

        public static double LayerHeight => SettingsBase<YMMSettings>.Default.LayerHeight;

        public IReadOnlyList<MergeTimelineItem> Items { get; set; } = [];
        public LayerSettings Layers { get; set; } = new();
        public ProjectDifference? Selected { get; set; }
        public bool IsMine { get; set; }
        public string Caption { get; set; } = string.Empty;
        public int FramesPerSecond { get; set; } = 60;
        public double Zoom { get; set; } = 1;
        public double FrameOffset { get; set; }
        public double TopOffset { get; set; }

        public double VisibleFrames => Math.Max(0, ActualWidth - HeaderWidth) / Zoom;
        public double VisibleHeight => Math.Max(0, ActualHeight - RulerHeight);

        public event Action<ProjectDifference>? DifferenceClicked;

        public MergeTimeline()
        {
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
        }

        private static T Freeze<T>(T value) where T : Freezable
        {
            value.Freeze();
            return value;
        }

        private static Color GetDarkerColor(Color color) => Color.FromRgb(
            (byte)Math.Max(0, color.R - 128),
            (byte)Math.Max(0, color.G - 128),
            (byte)Math.Max(0, color.B - 128));

        private Brush GetBrush(ResourceKey key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        private Rect RectOf(MergeTimelineItem item) => new(
            HeaderWidth + (item.Frame - FrameOffset) * Zoom,
            RulerHeight + item.Layer * LayerHeight - TopOffset + ItemMarginTop,
            Math.Max(1, item.Length * Zoom),
            Math.Max(1, LayerHeight - ItemMarginTop));

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext context)
        {
            var area = new Rect(0, 0, ActualWidth, ActualHeight);
            if (area.Width <= HeaderWidth || area.Height <= RulerHeight) return;

            var foreground = TextElement.GetForeground(this);

            context.PushClip(Freeze(new RectangleGeometry(area)));
            context.DrawRectangle(Brushes.Transparent, null, area);
            DrawRuler(context);

            var caption = CreateText(Caption, SelectedLabelTypeface, TextElement.GetFontSize(this), foreground);
            context.DrawText(caption, new Point((HeaderWidth - caption.Width) / 2, (RulerHeight - caption.Height) / 2));

            context.PushClip(Freeze(new RectangleGeometry(new Rect(0, RulerHeight, area.Width, area.Height - RulerHeight))));
            for (var layer = (int)(TopOffset / LayerHeight); layer * LayerHeight - TopOffset < VisibleHeight; layer++)
                DrawLayer(context, layer, foreground);
            context.Pop();

            var content = new Rect(HeaderWidth, RulerHeight, area.Width - HeaderWidth, area.Height - RulerHeight);
            context.PushClip(Freeze(new RectangleGeometry(content)));
            foreach (var item in Items.OrderBy(item => item.Difference == null ? 0 : ReferenceEquals(item.Difference, Selected) ? 2 : 1))
            {
                var rect = RectOf(item);
                if (rect.IntersectsWith(content)) DrawItem(context, item, rect, content, foreground);
            }
            context.Pop();
            context.Pop();
        }

        private void DrawRuler(DrawingContext context)
        {
            var brush = GetBrush(SystemColors.WindowTextBrushKey, Brushes.Gray);
            var interval = GetSeparatorFrames();
            var framesPerSecond = Math.Max(1, FramesPerSecond);

            context.PushClip(Freeze(new RectangleGeometry(new Rect(HeaderWidth, 0, ActualWidth - HeaderWidth, RulerHeight))));
            for (var index = (long)Math.Ceiling(FrameOffset / interval); ; index++)
            {
                var x = HeaderWidth + (index * interval - FrameOffset) * Zoom;
                if (x > ActualWidth) break;

                var isLarge = index % 10 == 0;
                var height = isLarge ? 10 : index % 5 == 0 ? 7 : 4;
                context.PushOpacity(isLarge ? 1 : 0.7);
                context.DrawRectangle(brush, null, new Rect(x, RulerHeight - height, 1, height));
                context.Pop();

                if (isLarge)
                {
                    var time = TimeSpan.FromSeconds((double)index * interval / framesPerSecond);
                    context.DrawText(CreateText(ToDisplayText(time), GetInheritedTypeface(), TextElement.GetFontSize(this), TextElement.GetForeground(this)), new Point(x, 0));
                }
            }
            context.Pop();
        }

        private static string ToDisplayText(TimeSpan time) =>
            string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time:mm\\:ss\\.ff}");

        private long GetSeparatorFrames()
        {
            var target = Math.Max(1, (int)(SeparatorsPerWidth / Zoom));
            var framesPerSecond = Math.Max(1, FramesPerSecond);
            return Enumerable.Range(1, 119)
                .Where(frames => framesPerSecond % (frames * 10) == 0)
                .Select(frames => (long)frames)
                .Concat(TypicalTenSeconds.Where(value => value * framesPerSecond % 10 == 0).Select(value => (long)value * framesPerSecond / 10))
                .Where(frames => target * 0.7 <= frames)
                .OrderBy(frames => Math.Abs(frames - target))
                .FirstOrDefault(target);
        }

        private void DrawLayer(DrawingContext context, int layer, Brush foreground)
        {
            var top = RulerHeight + layer * LayerHeight - TopOffset;
            var row = new Rect(0, top, ActualWidth, LayerHeight);
            var separator = GetBrush(SystemColors.ControlDarkDarkBrushKey, Brushes.Gray);
            var isVisible = Layers.IsVisibles[layer];

            if (isVisible) context.DrawRectangle(Freeze(new SolidColorBrush(Layers.Colors[layer]) { Opacity = 0.5 }), null, row);
            else context.DrawRectangle(GetBrush(SystemColors.ControlBrushKey, Brushes.Transparent), null, row);

            context.DrawRectangle(separator, null, new Rect(0, top, ActualWidth, 1));
            context.DrawRectangle(separator, null, new Rect(HeaderWidth - 1, top, 1, LayerHeight));

            var text = CreateText(Layers.Labels[layer], GetInheritedTypeface(), TextElement.GetFontSize(this), foreground);
            var scale = Math.Min(1, Math.Min((HeaderWidth - LabelPadding * 2) / text.Width, LayerHeight / text.Height));
            context.PushOpacity(isVisible ? 1 : 0.4);
            context.PushTransform(new MatrixTransform(scale, 0, 0, scale,
                (HeaderWidth - text.Width * scale) / 2, top + (LayerHeight - text.Height * scale) / 2));
            context.DrawText(text, new Point());
            context.Pop();
            context.Pop();
        }

        private void DrawItem(DrawingContext context, MergeTimelineItem item, Rect rect, Rect content, Brush foreground)
        {
            var difference = item.Difference;
            var isUsed = difference != null && (IsMine ? difference.UseMine : difference.UseRoom);
            var isSelected = difference != null && ReferenceEquals(difference, Selected);
            var outline = Rect.Intersect(rect, Rect.Inflate(content, DashLength, DashLength));
            var border = new Rect(outline.X + 0.5, outline.Y + 0.5, Math.Max(0, outline.Width - 1), Math.Max(0, outline.Height - 1));

            context.PushOpacity(difference == null ? UnchangedOpacity : isUsed || isSelected ? 1 : UnusedOpacity);
            if (item.IsMissing)
            {
                if (isSelected)
                {
                    context.PushOpacity(0.3);
                    context.DrawRectangle(GetBrush(SystemColors.HotTrackBrushKey, Brushes.Gray), null, outline);
                    context.Pop();
                }
                context.DrawRectangle(null, difference?.IsConflict == true ? MissingConflictPen : MissingPen, border);
            }
            else
            {
                var isGradient = !item.IsHidden && SettingsBase<YMMSettings>.Default.IsTimelineItemBackgroundGradientEnabled;
                var color = item.IsHidden ? Colors.DarkGray : item.Color;
                var darker = GetDarkerColor(color);
                context.DrawRectangle(Freeze<Brush>(isGradient ? new LinearGradientBrush(darker, color, 0) : new SolidColorBrush(color)), null, rect);
                if (item.IsClipping) context.DrawRectangle(ClipBrush, null, new Rect(rect.X, rect.Y, rect.Width, Math.Min(4, rect.Height)));
                if (!isGradient) context.DrawRectangle(null, Freeze(new Pen(Freeze(new SolidColorBrush(darker)), 1)), border);
            }

            if (rect.Width >= MiniItemWidth) DrawLabel();
            if (!item.IsMissing) DrawKeyFrames();
            context.Pop();

            if (item.IsMissing) return;
            if (difference?.IsConflict == true)
            {
                context.DrawRectangle(null, ConflictPen, Inset(outline, 1));
                border = Inset(border, 2);
            }
            if (isSelected) context.DrawRectangle(null, SelectedPen, border);

            static Rect Inset(Rect rect, double size) => Rect.Inflate(rect, -Math.Min(size, rect.Width / 2), -Math.Min(size, rect.Height / 2));

            void DrawLabel()
            {
                var left = Math.Max(rect.Left, content.Left) + LabelPadding;
                var width = Math.Min(rect.Right, content.Right) - left - LabelPadding;
                if (width <= 0) return;

                var brush = item.IsMissing ? foreground : Brushes.White;
                var text = CreateText(item.Label, isSelected ? SelectedLabelTypeface : LabelTypeface, SystemFonts.MessageFontSize, brush);
                context.PushClip(Freeze(new RectangleGeometry(new Rect(left, rect.Top, width, rect.Height))));
                if (isUsed && TryFindResource(GeometryKeys.Check) is Geometry check)
                {
                    const double Scale = IconSize / IconGeometrySize;
                    context.PushTransform(new MatrixTransform(Scale, 0, 0, Scale, left, rect.Top + (rect.Height - IconSize) / 2));
                    context.DrawGeometry(brush, null, check);
                    context.Pop();
                    left += IconSize;
                }
                context.DrawText(text, new Point(left, rect.Top + (rect.Height - text.Height) / 2));
                context.Pop();
            }

            void DrawKeyFrames()
            {
                foreach (var frame in item.KeyFrames)
                {
                    var x = rect.Left + frame * Zoom + 0.5;
                    if (x < content.Left - 3 || x > content.Right + 3) continue;

                    var marker = new StreamGeometry();
                    using (var geometry = marker.Open())
                    {
                        geometry.BeginFigure(new Point(x - 3, rect.Top - ItemMarginTop), true, true);
                        geometry.LineTo(new Point(x + 3, rect.Top - ItemMarginTop), true, false);
                        geometry.LineTo(new Point(x, rect.Top), true, false);
                    }
                    context.DrawGeometry(Brushes.Red, null, Freeze(marker));
                }
            }
        }

        private Typeface GetInheritedTypeface() =>
            new(TextElement.GetFontFamily(this), TextElement.GetFontStyle(this), TextElement.GetFontWeight(this), TextElement.GetFontStretch(this));

        private FormattedText CreateText(string text, Typeface typeface, double size, Brush brush)
        {
            var culture = CultureInfo.CurrentUICulture;
            return new FormattedText(text.ReplaceLineEndings(" "), culture,
                culture.TextInfo.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                typeface, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        private MergeTimelineItem? Find(Point point)
        {
            if (point.X < HeaderWidth || point.Y < RulerHeight) return null;
            return Items.LastOrDefault(item => item.Difference != null && RectOf(item).Contains(point));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = Find(e.GetPosition(this)) != null ? Cursors.Hand : null;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (Find(e.GetPosition(this))?.Difference is not { } difference) return;
            DifferenceClicked?.Invoke(difference);
            e.Handled = true;
        }
    }
}
