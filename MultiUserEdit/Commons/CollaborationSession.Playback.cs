using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using System.Windows;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        internal void HandleCursorMovedEvent(CursorMovedEvent evt)
        {
            if (evt.ExecutorId == Guid.Empty || evt.ExecutorId == LocalUserId) return;
            var p = EnsureParticipant(evt.ExecutorId);
            p.CurrentFrame = evt.CurrentFrame;
            p.CurrentTimelineIndex = evt.TimelineIndex;
            p.IsPlaying = evt.IsPlaying;
            p.FrameUpdatedAt = DateTime.UtcNow;

            if (!IsHost && CurrentUserPermission.CanSyncSeekPosition && p.Role == UserRole.Host)
            {
                QueuePlaybackSync(evt.TimelineIndex, evt.CurrentFrame, evt.IsPlaying);
            }
        }

        private static readonly TimeSpan SeekApplyInterval = TimeSpan.FromMilliseconds(120);

        private readonly System.Threading.Lock seekLock = new();
        private (int TimelineIndex, int Frame, bool IsPlaying)? pendingSeek;
        private DateTime lastSeekAppliedAt = DateTime.MinValue;
        private bool seekFlushScheduled;

        private void QueuePlaybackSync(int timelineIndex, int frame, bool isPlaying)
        {
            lock (seekLock)
            {
                pendingSeek = (timelineIndex, frame, isPlaying);

                var now = DateTime.UtcNow;
                var waited = now - lastSeekAppliedAt;

                if (waited >= SeekApplyInterval)
                {
                    lastSeekAppliedAt = now;
                    pendingSeek = null;
                    _ = SyncPlaybackStateAsync(timelineIndex, frame, isPlaying);
                    return;
                }

                if (seekFlushScheduled) return;
                seekFlushScheduled = true;

                var delay = SeekApplyInterval - waited;
                _ = Task.Delay(delay).ContinueWith(
                    _ => Application.Current?.Dispatcher.InvokeAsync(FlushPendingSeek),
                    TaskScheduler.Default);
            }
        }

        private void FlushPendingSeek()
        {
            (int TimelineIndex, int Frame, bool IsPlaying) target;
            lock (seekLock)
            {
                seekFlushScheduled = false;
                if (pendingSeek == null) return;

                target = pendingSeek.Value;
                pendingSeek = null;
                lastSeekAppliedAt = DateTime.UtcNow;
            }

            _ = SyncPlaybackStateAsync(target.TimelineIndex, target.Frame, target.IsPlaying);
        }

        private int lastAppliedRemoteFrame = -1;
        private DateTime lastAppliedRemoteFrameAt = DateTime.MinValue;

        private async Task SyncPlaybackStateAsync(int timelineIndex, int frame, bool isPlaying)
        {
            lastAppliedRemoteFrame = frame;
            lastAppliedRemoteFrameAt = DateTime.UtcNow;

            if (Scenes?.Timelines.ElementAtOrDefault(timelineIndex) is not { } timeline) return;

            if (!isPlaying)
            {
                var previous = isApplyingRemoteEvent;
                isApplyingRemoteEvent = true;
                try
                {
                    timeline.UnlockCurrentFrame();
                    timeline.CurrentFrame = frame;
                }
                finally
                {
                    isApplyingRemoteEvent = previous;
                }
            }

            if (!ReferenceEquals(timeline, FirstOrDefaultTimeline))
            {
                sceneTabs.Show(timeline);
                return;
            }

            if (previewSeekAction != null)
            {
                await previewSeekAction(frame, isPlaying);
            }
        }
    }
}
