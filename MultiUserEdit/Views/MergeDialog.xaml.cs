using MultiUserEdit.Commons;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Views.Controls;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Views
{
    public partial class MergeDialog : Window
    {
        private const int PreferredVisibleSeconds = 10;
        private const int MaxVisibleLengths = 8;
        private const int MinVisibleFrames = 20;
        private const double WheelDelta = 120;
        private const double ZoomPerWheel = 0.25;
        private const double MaxZoomLevel = 6;

        private sealed record SceneEntry(Guid Id, string Name, int FramesPerSecond);

        private readonly ProjectState mine;
        private readonly Func<MergeReview, Task<MergeReview?>> apply;
        private MergeReview review;
        private ProjectDifference? selected;
        private double zoomLevel;
        private bool isDecided;
        private bool isUpdatingAll;

        private IReadOnlyList<ProjectDifference> Differences => review.Differences;

        internal MergeDialog(ProjectState mine, MergeReview review, Func<MergeReview, Task<MergeReview?>> apply)
        {
            InitializeComponent();
            this.mine = mine;
            this.review = review;
            this.apply = apply;

            MineTimeline.DifferenceClicked += Select;
            RoomTimeline.DifferenceClicked += Select;
            Loaded += (_, _) => ShowReview();
        }

        internal void Abandon()
        {
            isDecided = true;
            Close();
        }

        private void ShowReview()
        {
            foreach (var difference in Differences) difference.PropertyChanged += OnDifferenceChanged;

            var scenes = review.Room.Scenes.Concat(mine.Scenes).DistinctBy(scene => scene.Id).ToDictionary(scene => scene.Id);
            SceneTabs.ItemsSource = Differences.Select(difference => scenes[difference.SceneId]).Distinct()
                .Select(scene => new SceneEntry(scene.Id, scene.Name, scene.VideoInfo?.FPS ?? 60))
                .ToList();

            RefreshSummary();
            ShowDifference(Differences.FirstOrDefault(difference => difference.IsConflict) ?? Differences[0]);
        }

        private void OnSceneChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SceneTabs.SelectedItem is not SceneEntry scene) return;

            MineTimeline.Items = BuildItems(scene.Id, mine, isMine: true);
            RoomTimeline.Items = BuildItems(scene.Id, review.Room, isMine: false);
            MineTimeline.Layers = GetLayers(scene.Id, mine, review.Room);
            RoomTimeline.Layers = GetLayers(scene.Id, review.Room, mine);
            MineTimeline.FramesPerSecond = RoomTimeline.FramesPerSecond = scene.FramesPerSecond;
            if (selected?.SceneId != scene.Id) ShowDifference(Differences.First(difference => difference.SceneId == scene.Id));
        }

        private static LayerSettings GetLayers(Guid sceneId, ProjectState state, ProjectState other) =>
            state.Scenes.Concat(other.Scenes).First(scene => scene.Id == sceneId).Layers;

        private List<MergeTimelineItem> BuildItems(Guid sceneId, ProjectState state, bool isMine)
        {
            var bySide = Differences
                .Where(difference => difference.SceneId == sceneId)
                .ToLookup(difference => (isMine ? difference.Mine : difference.Room) != null);
            var byState = bySide[true].ToDictionary(difference => (isMine ? difference.Mine : difference.Room)!);

            var layers = state.Scenes.FirstOrDefault(scene => scene.Id == sceneId)?.Layers;
            var items = state.Items
                .Where(item => item.SceneId == sceneId && item.Item != null)
                .Select(item => new MergeTimelineItem(item.Frame, item.Item!.Length, item.Layer, item.Item.Label, item.Item.ItemColor, byState.GetValueOrDefault(item))
                {
                    KeyFrames = [.. item.Item.KeyFrames.Frames],
                    IsHidden = item.Item.IsHidden || layers?.IsVisibles[item.Layer] == false,
                    IsClipping = item.Item is IVideoItem { IsClippingWithObjectAbove: true }
                })
                .ToList();
            var byLayer = items.ToLookup(item => item.Layer);
            items.AddRange(bySide[false].Select(difference =>
            {
                var shown = difference.Shown;
                var length = shown.Item!.Length;
                var isCovered = byLayer[shown.Layer].Any(item => item.Frame < shown.Frame + length && shown.Frame < item.Frame + item.Length);
                return new MergeTimelineItem(shown.Frame, length, shown.Layer, isCovered ? string.Empty : Texts.MergeNone, Colors.Transparent, difference) { IsMissing = true };
            }));
            return items;
        }

        private void ShowDifference(ProjectDifference difference)
        {
            selected = difference;
            var scene = SceneTabs.Items.OfType<SceneEntry>().First(scene => scene.Id == difference.SceneId);
            SceneTabs.SelectedItem = scene;

            var length = difference.Shown.Item!.Length;
            var context = Math.Clamp(length * MaxVisibleLengths, MinVisibleFrames, PreferredVisibleSeconds * Math.Max(MinVisibleFrames, scene.FramesPerSecond));
            var frames = Math.Max(length * 1.5, context);
            SetZoom(Math.Log2(Math.Max(1, MineTimeline.ActualWidth - MergeTimeline.HeaderWidth) / frames));
            FrameScroll.Value = difference.Shown.Frame + length / 2.0 - MineTimeline.VisibleFrames / 2;
            ShowLayers((difference.Mine ?? difference.Shown).Layer, (difference.Room ?? difference.Shown).Layer);
            Select(difference);
        }

        private void ShowLayers(int mineLayer, int roomLayer)
        {
            var centered = Math.Ceiling((mineLayer + roomLayer + 1) / 2.0 - MineTimeline.VisibleHeight / MergeTimeline.LayerHeight / 2);
            LayerScroll.Value = Math.Min(centered, Math.Min(mineLayer, roomLayer)) * MergeTimeline.LayerHeight;
        }

        private void Select(ProjectDifference difference)
        {
            selected = difference;
            DetailPanel.DataContext = difference;
            IndexText.Text = $"{IndexOf(difference) + 1} / {Differences.Count}";
            RefreshTimelines();
        }

        private int IndexOf(ProjectDifference difference)
        {
            for (var index = 0; index < Differences.Count; index++)
            {
                if (ReferenceEquals(Differences[index], difference)) return index;
            }
            return 0;
        }

        private void Step(int direction)
        {
            var index = selected == null ? 0 : IndexOf(selected) + direction;
            ShowDifference(Differences[(index + Differences.Count) % Differences.Count]);
        }

        private void RefreshScrollRange()
        {
            if (!IsLoaded) return;

            var items = MineTimeline.Items.Concat(RoomTimeline.Items).ToList();
            var end = items.Select(item => (double)item.Frame + item.Length).DefaultIfEmpty().Max();
            var layers = items.Select(item => item.Layer + 1).DefaultIfEmpty().Max();

            FrameScroll.ViewportSize = FrameScroll.LargeChange = MineTimeline.VisibleFrames;
            FrameScroll.SmallChange = MineTimeline.VisibleFrames / 10;
            FrameScroll.Maximum = end;
            LayerScroll.ViewportSize = LayerScroll.LargeChange = MineTimeline.VisibleHeight;
            LayerScroll.SmallChange = MergeTimeline.LayerHeight;
            LayerScroll.Maximum = layers * MergeTimeline.LayerHeight;
        }

        private void RefreshTimelines()
        {
            foreach (var timeline in new[] { MineTimeline, RoomTimeline })
            {
                timeline.Selected = selected;
                timeline.FrameOffset = FrameScroll.Value;
                timeline.TopOffset = LayerScroll.Value;
                timeline.InvalidateVisual();
            }
        }

        private void OnScrolled(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (IsLoaded) RefreshTimelines();
        }

        private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RefreshScrollRange();
            RefreshTimelines();
        }

        private void SetZoom(double level)
        {
            var center = FrameScroll.Value + MineTimeline.VisibleFrames / 2;
            zoomLevel = Math.Clamp(level, -MaxZoomLevel, MaxZoomLevel);
            MineTimeline.Zoom = RoomTimeline.Zoom = Math.Pow(2, zoomLevel);
            RefreshScrollRange();
            FrameScroll.Value = center - MineTimeline.VisibleFrames / 2;
            RefreshTimelines();
        }

        private void OnTimelineMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var timeline = (MergeTimeline)sender;
            var isVertical = e.GetPosition(timeline).X < MergeTimeline.HeaderWidth || (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt)) != 0;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetZoom(zoomLevel + e.Delta / WheelDelta * ZoomPerWheel);
            else if (isVertical) ScrollLayers(e.Delta);
            else ScrollFrames(e.Delta);
            e.Handled = true;
        }

        private void OnLayerScrollMouseWheel(object sender, MouseWheelEventArgs e) => ScrollLayers(e.Delta);

        private void OnFrameScrollMouseWheel(object sender, MouseWheelEventArgs e) => ScrollFrames(e.Delta);

        private void ScrollLayers(int delta) => LayerScroll.Value -= delta / WheelDelta * MergeTimeline.LayerHeight;

        private void ScrollFrames(int delta) => FrameScroll.Value -= delta / MineTimeline.Zoom;

        private void OnDifferenceChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (isUpdatingAll || e.PropertyName != nameof(ProjectDifference.UseMine)) return;
            RefreshSummary();
            RefreshTimelines();
        }

        private void RefreshSummary()
        {
            var count = Differences.Count(difference => difference.UseMine);
            SummaryText.Text = string.Format(Texts.MergeSummary, count, Differences.Count(difference => difference.UseRoom), Differences.Count(difference => difference.IsConflict));
        }

        private void UseAll(bool useMine)
        {
            isUpdatingAll = true;
            foreach (var difference in Differences) difference.Choose(useMine);
            isUpdatingAll = false;
            RefreshSummary();
            RefreshTimelines();
        }

        private void OnAllMineClick(object sender, RoutedEventArgs e) => UseAll(true);

        private void OnAllRoomClick(object sender, RoutedEventArgs e) => UseAll(false);

        private void OnUseMineClick(object sender, RoutedEventArgs e) => Choose(sender, true);

        private void OnUseRoomClick(object sender, RoutedEventArgs e) => Choose(sender, false);

        private static void Choose(object sender, bool mine) => ((IMergeChoice)((FrameworkElement)sender).DataContext).Choose(mine);

        private void OnPreviousClick(object sender, RoutedEventArgs e) => Step(-1);

        private void OnNextClick(object sender, RoutedEventArgs e) => Step(1);

        private async void OnApplyClick(object sender, RoutedEventArgs e)
        {
            IsEnabled = false;
            var latest = await apply(review);
            IsEnabled = true;
            if (isDecided) return;

            if (latest is not { Differences.Count: > 0 })
            {
                Abandon();
                return;
            }
            if (ReferenceEquals(latest, review)) return;

            review = latest;
            ShowReview();
        }

        private void OnClosing(object? sender, CancelEventArgs e)
        {
            if (isDecided) return;
            e.Cancel = !IsEnabled || MessageBoxHelper.Show(Texts.MergeCloseConfirm, Texts.MergeTitle, MessageBoxButton.OKCancel) != MessageBoxResult.OK;
        }
    }
}
