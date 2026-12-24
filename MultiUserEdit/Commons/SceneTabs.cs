using AvalonDock;
using AvalonDock.Layout;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using YukkuriMovieMaker.Project;

namespace MultiUserEdit.Commons
{
    internal sealed class SceneTabs(Func<bool> canSync, Action<ImmutableList<Timeline>> reorderScenes) : IDisposable
    {
        private Scenes? scenes;
        private DockingManager? manager;
        private LayoutRoot? layout;
        private LayoutPanel? rootPanel;
        private Guid[] knownScenes = [];
        private HashSet<Guid> knownTabs = [];
        private bool isRequested;

        public void Watch(Scenes watchedScenes, Window? mainView)
        {
            if (!ReferenceEquals(scenes, watchedScenes))
            {
                scenes?.PropertyChanged -= Scenes_PropertyChanged;
                scenes = watchedScenes;
                scenes.PropertyChanged += Scenes_PropertyChanged;
                knownScenes = [];
            }

            if (manager != null || mainView == null || FindManager(mainView) is not { } found) return;

            manager = found;
            manager.LayoutChanged += Manager_LayoutChanged;
            WatchLayout();
        }

        public void Dispose()
        {
            scenes?.PropertyChanged -= Scenes_PropertyChanged;
            manager?.LayoutChanged -= Manager_LayoutChanged;
            layout?.PropertyChanged -= Layout_PropertyChanged;
            rootPanel?.ChildrenTreeChanged -= RootPanel_ChildrenTreeChanged;
            scenes = null;
            manager = null;
            layout = null;
            rootPanel = null;
        }

        public void RequestSync()
        {
            if (isRequested || manager == null) return;

            isRequested = true;
            manager.Dispatcher.InvokeAsync(() =>
            {
                isRequested = false;
                Sync();
            }, DispatcherPriority.Background);
        }

        public ImmutableList<Timeline>? GetOrderByTabs()
        {
            if (scenes == null || layout == null) return null;

            var timelines = scenes.Timelines;
            var ordered = timelines.ToBuilder();
            foreach (var (_, _, shown) in GetPanes(timelines))
            {
                var slots = shown.Select(timeline => timelines.IndexOf(timeline)).Order().ToList();
                for (var i = 0; i < slots.Count; i++) ordered[slots[i]] = shown[i];
            }

            return ordered.SequenceEqual(timelines) ? null : ordered.ToImmutable();
        }

        public void Show(Timeline timeline)
        {
            if (scenes == null || layout == null) return;

            foreach (var (_, documents, shown) in GetPanes(scenes.Timelines))
            {
                var index = shown.IndexOf(timeline);
                if (index >= 0) documents[index].IsActive = true;
            }
        }

        private void Sync()
        {
            if (scenes == null || layout == null || !canSync()) return;

            var isTabMove = knownScenes.SequenceEqual(scenes.Timelines.Select(timeline => timeline.ID)) && knownTabs.SetEquals(GetTabIds());
            if (isTabMove && GetOrderByTabs() is { } moved) reorderScenes(moved);

            ArrangeTabs();
            knownScenes = [.. scenes.Timelines.Select(timeline => timeline.ID)];
            knownTabs = GetTabIds();
        }

        private void ArrangeTabs()
        {
            var timelines = scenes!.Timelines;
            foreach (var (pane, documents, shown) in GetPanes(timelines))
            {
                var slots = documents.Select(document => pane.IndexOfChild(document)).ToList();
                var arranged = documents.Zip(shown).OrderBy(tab => timelines.IndexOf(tab.Second)).Select(tab => tab.First).ToList();
                for (var i = 0; i < slots.Count; i++) pane.MoveChild(pane.IndexOfChild(arranged[i]), slots[i]);
            }
        }

        private HashSet<Guid> GetTabIds() => [.. GetPanes(scenes!.Timelines).SelectMany(pane => pane.Shown).Select(timeline => timeline.ID)];

        private List<(LayoutDocumentPane Pane, List<LayoutDocument> Documents, List<Timeline> Shown)> GetPanes(ImmutableList<Timeline> timelines)
        {
            var panes = new List<(LayoutDocumentPane, List<LayoutDocument>, List<Timeline>)>();
            foreach (var pane in layout!.Descendents().OfType<LayoutDocumentPane>())
            {
                var documents = new List<LayoutDocument>();
                var shown = new List<Timeline>();
                foreach (var document in pane.Children.OfType<LayoutDocument>())
                {
                    if (!Guid.TryParse(document.ContentId, out var id) || timelines.Find(timeline => timeline.ID == id) is not { } timeline) continue;
                    documents.Add(document);
                    shown.Add(timeline);
                }
                if (shown.Count > 0) panes.Add((pane, documents, shown));
            }
            return panes;
        }

        private void WatchLayout()
        {
            layout?.PropertyChanged -= Layout_PropertyChanged;
            layout = manager?.Layout;
            layout?.PropertyChanged += Layout_PropertyChanged;
            WatchRootPanel();
        }

        private void WatchRootPanel()
        {
            rootPanel?.ChildrenTreeChanged -= RootPanel_ChildrenTreeChanged;
            rootPanel = layout?.RootPanel;
            rootPanel?.ChildrenTreeChanged += RootPanel_ChildrenTreeChanged;
        }

        private void Manager_LayoutChanged(object? sender, EventArgs e)
        {
            WatchLayout();
            knownScenes = [];
            RequestSync();
        }

        private void Layout_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LayoutRoot.RootPanel)) WatchRootPanel();
        }

        private void RootPanel_ChildrenTreeChanged(object? sender, ChildrenTreeChangedEventArgs e) => RequestSync();

        private void Scenes_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Scenes.Timelines)) RequestSync();
        }

        private static DockingManager? FindManager(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if ((child as DockingManager ?? FindManager(child)) is { } found) return found;
            }
            return null;
        }
    }
}
