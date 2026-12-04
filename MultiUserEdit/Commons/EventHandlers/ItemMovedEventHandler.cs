using MultiUserEdit.Commons.Events;
using MultiUserEdit.ViewModels;
using System.Windows;
using System.Windows.Threading;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons.EventHandlers
{
    internal class ItemMovedEventHandler : IClientEventHandler<ItemMovedEvent>
    {
        private readonly Dictionary<Timeline, HashSet<IItem>> pendingCollisions = [];
        private MultiUserEditViewModel? pendingViewModel;

        public void Handle(ItemMovedEvent editEvent, MultiUserEditViewModel viewModel)
        {
            if (MoveOrdering.IsStale(editEvent.ExecutorId, editEvent.ItemId, editEvent.Sequence)) return;

            var timeline = viewModel.Scenes?.Timelines.ElementAtOrDefault(editEvent.TimelineIndex);
            if (timeline == null) return;

            var item = timeline.Items.FirstOrDefault(i => ItemIdManager.GetOrCreateId(i) == editEvent.ItemId);
            if (item == null) return;

            item.Frame = editEvent.Frame;
            item.Length = editEvent.Length;
            item.Layer = editEvent.Layer;

            if (!pendingCollisions.TryGetValue(timeline, out var items))
            {
                items = [];
                pendingCollisions[timeline] = items;
            }
            items.Add(item);

            if (pendingViewModel != null) return;
            pendingViewModel = viewModel;
            Application.Current?.Dispatcher.BeginInvoke(ResolvePendingCollisions, DispatcherPriority.Background);
        }

        private void ResolvePendingCollisions()
        {
            var viewModel = pendingViewModel;
            pendingViewModel = null;
            var pending = pendingCollisions.ToList();
            pendingCollisions.Clear();
            if (viewModel == null) return;

            viewModel.ExecuteRemoteAction(() =>
            {
                foreach (var (timeline, items) in pending)
                {
                    foreach (var item in items)
                    {
                        if (timeline.Items.Contains(item)) timeline.ResolveItemCollision(item);
                    }
                    timeline.RefreshTimelineLengthAndMaxLayer();
                }
            });
        }
    }
}
