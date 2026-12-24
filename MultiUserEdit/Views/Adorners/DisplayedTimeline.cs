using MultiUserEdit.Commons;
using System.Windows;
using System.Windows.Media;
using YukkuriMovieMaker.ViewModels;

namespace MultiUserEdit.Views.Adorners
{
    internal static class DisplayedTimeline
    {
        public static TimelineViewModel? FindViewModel(DependencyObject element)
        {
            DependencyObject? current = element;
            while (current != null)
            {
                if (current is FrameworkElement { DataContext: TimelineViewModel timelineViewModel }) return timelineViewModel;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        public static int GetIndex(CollaborationSession session, TimelineViewModel? timelineViewModel)
        {
            if (timelineViewModel == null || session.Scenes?.Timelines is not { } timelines) return -1;

            for (var i = 0; i < timelines.Count; i++)
            {
                if (timelines[i].ID == timelineViewModel.ID) return i;
            }

            return -1;
        }
    }
}
