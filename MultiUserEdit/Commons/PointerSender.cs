using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Networking;
using System.Diagnostics;

namespace MultiUserEdit.Commons
{
    internal sealed class PointerSender(SessionClient sessionClient, Func<Guid> getLocalUserId, Func<int> getParticipantCount)
    {
        private static readonly TimeSpan SmallRoomInterval = TimeSpan.FromMilliseconds(30);
        private static readonly TimeSpan MediumRoomInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan LargeRoomInterval = TimeSpan.FromMilliseconds(200);
        private const int SmallRoomSize = 5;
        private const int MediumRoomSize = 10;

        private readonly System.Threading.Lock pointerLock = new();
        private TimelinePointer? latest;
        private TimelinePointer? lastSent;
        private long lastSentAt;
        private bool flushScheduled;

        public void Report(TimelinePointer? pointer)
        {
            var interval = getParticipantCount() switch
            {
                <= SmallRoomSize => SmallRoomInterval,
                <= MediumRoomSize => MediumRoomInterval,
                _ => LargeRoomInterval
            };

            lock (pointerLock)
            {
                latest = pointer;
                if (latest == lastSent) return;

                var elapsed = Stopwatch.GetElapsedTime(lastSentAt);
                if (latest == null || elapsed >= interval)
                {
                    SendLatest();
                    return;
                }

                if (flushScheduled) return;
                flushScheduled = true;
                _ = Task.Delay(interval - elapsed).ContinueWith(_ => Flush(), TaskScheduler.Default);
            }
        }

        private void Flush()
        {
            lock (pointerLock)
            {
                flushScheduled = false;
                if (latest != lastSent) SendLatest();
            }
        }

        private void SendLatest()
        {
            lastSent = latest;
            lastSentAt = Stopwatch.GetTimestamp();

            var pointer = latest.GetValueOrDefault();
            _ = sessionClient.SendPointerAsync(new PointerMovedEvent(pointer.TimelineIndex, pointer.Frame, pointer.Layer, latest != null)
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = getLocalUserId()
            });
        }
    }
}
