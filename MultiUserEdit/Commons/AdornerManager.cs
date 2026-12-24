using MultiUserEdit.ViewModels;
using MultiUserEdit.Views.Adorners;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using YukkuriMovieMaker.Views;

namespace MultiUserEdit.Commons
{
    public class AdornerManager(Func<Window?> findMainView)
    {
        private readonly Dictionary<Grid, (AdornerLayer Layer, TimelineCollaborationAdorner Adorner, TimelinePointerAdorner PointerAdorner)> attached = [];
        private DispatcherTimer? monitorTimer;
        private CollaborationSession? currentSession;

        public void AttachAdorner(MultiUserEditViewModel viewModel)
        {
            if (viewModel.CurrentSession != null)
            {
                AttachAdorner(viewModel.CurrentSession);
            }
        }

        public void AttachAdorner(CollaborationSession session)
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(currentSession, session)) DetachAll();
                currentSession = session;
                Refresh();
                StartMonitor();
            }, DispatcherPriority.Loaded);
        }

        public void DetachAdorner()
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                StopMonitor();
                currentSession = null;
                DetachAll();
            });
        }

        private void DetachAll()
        {
            foreach (var grid in attached.Keys.ToList()) Detach(grid);
        }

        private void Detach(Grid grid)
        {
            if (!attached.Remove(grid, out var entry)) return;

            entry.Adorner.Detach();
            entry.PointerAdorner.Detach();
            try
            {
                entry.Layer.Remove(entry.Adorner);
                entry.Layer.Remove(entry.PointerAdorner);
            }
            catch { }
        }

        private void StartMonitor()
        {
            if (monitorTimer != null) return;

            monitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            monitorTimer.Tick += MonitorTick;
            monitorTimer.Start();
        }

        private void StopMonitor()
        {
            monitorTimer?.Stop();
            monitorTimer = null;
        }

        private void MonitorTick(object? sender, EventArgs e)
        {
            if (currentSession == null) { StopMonitor(); return; }
            Refresh();
        }

        private void Refresh()
        {
            if (currentSession is not { } session) return;

            var present = new HashSet<Grid>();
            foreach (var view in EnumerateTimelineViews())
            {
                var grid = VisualTreeHelperExtensions.FindElementByName<Grid>(view, "viewboxGrid")
                           ?? (view as ContentControl)?.Content as Grid;
                if (grid == null || AdornerLayer.GetAdornerLayer(grid) is not { } layer) continue;

                present.Add(grid);
                if (attached.TryGetValue(grid, out var entry) && entry.Layer == layer) continue;

                Detach(grid);
                var adorner = new TimelineCollaborationAdorner(grid, session);
                var pointerAdorner = new TimelinePointerAdorner(grid, session);
                layer.Add(adorner);
                layer.Add(pointerAdorner);
                attached[grid] = (layer, adorner, pointerAdorner);
            }

            foreach (var grid in attached.Keys.Where(grid => !present.Contains(grid)).ToList()) Detach(grid);
        }

        private IEnumerable<TimelineView> EnumerateTimelineViews()
        {
            if (findMainView() is not { } window) yield break;

            foreach (var view in FindAll<TimelineView>(window))
            {
                if (PresentationSource.FromVisual(view) != null) yield return view;
            }
        }

        private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
        {
            var stack = new Stack<DependencyObject>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is T match)
                {
                    yield return match;
                    continue;
                }

                var count = VisualTreeHelper.GetChildrenCount(current);
                for (var i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }
}
