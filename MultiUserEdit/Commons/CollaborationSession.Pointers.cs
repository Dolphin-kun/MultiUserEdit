using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using System.Diagnostics;
using System.Windows;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        private readonly PointerSender pointerSender;
        private readonly Dictionary<Guid, PointerTrack> pointerTracks = [];

        internal event Action? PointerMoved;

        internal static TimeSpan PointerClock => Stopwatch.GetElapsedTime(0);

        internal PointerTrack? FindPointerTrack(Guid userId) => pointerTracks.GetValueOrDefault(userId);

        internal void ReportPointer(TimelinePointer? pointer)
        {
            if (!IsConnected || IsSpectator) return;

            var hasViewer = Participants.Any(p => p.UserId != LocalUserId && !p.IsWeb && p.Status != UserStatus.Disconnected);
            pointerSender.Report(hasViewer && Settings.MultiUserEditSettings.Default.SharePointer ? pointer : null);
        }

        private void ReceivePointer(PointerMovedEvent evt)
        {
            if (evt.ExecutorId == LocalUserId) return;

            var arrivedAt = PointerClock;
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (!Participants.Any(p => p.UserId == evt.ExecutorId)) return;

                if (!pointerTracks.TryGetValue(evt.ExecutorId, out var track))
                {
                    track = new PointerTrack();
                    pointerTracks[evt.ExecutorId] = track;
                }

                track.Add(evt, arrivedAt);
                PointerMoved?.Invoke();
            });
        }
    }
}
