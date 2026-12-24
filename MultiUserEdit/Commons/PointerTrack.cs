using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;

namespace MultiUserEdit.Commons
{
    internal sealed class PointerTrack
    {
        private static readonly TimeSpan MinimumDelay = TimeSpan.FromMilliseconds(33);
        private static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan MaximumInterval = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan ClockChange = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan IdleDuration = TimeSpan.FromSeconds(10);
        private const int MaxSamples = 64;
        private const double Smoothing = 0.1;
        private const double SlowdownSmoothing = 0.5;
        private const double ClockDriftRate = 0.02;
        private const double JitterMargin = 2;

        private readonly record struct Sample(TimeSpan SentAt, TimelinePointer? Pointer);

        private readonly List<Sample> samples = [];
        private TimeSpan? clockOffset;
        private TimeSpan interval = MinimumDelay;
        private TimeSpan jitter;
        private TimeSpan lastArrivedAt;

        public void Add(PointerMovedEvent evt, TimeSpan arrivedAt)
        {
            var sentAt = TimeSpan.FromTicks(evt.DateTime.Ticks);
            UpdateClock(arrivedAt - sentAt);
            lastArrivedAt = arrivedAt;

            if (samples.Count > 0)
            {
                var gap = sentAt - samples[^1].SentAt;
                if (gap <= TimeSpan.Zero) samples.Clear();
                else if (gap < MaximumInterval) interval += (gap - interval) * (gap > interval ? SlowdownSmoothing : Smoothing);
            }

            if (samples.Count >= MaxSamples) samples.RemoveAt(0);
            samples.Add(new(sentAt, evt.IsVisible ? new TimelinePointer(evt.TimelineIndex, evt.Frame, evt.Layer) : null));
        }

        private void UpdateClock(TimeSpan offset)
        {
            if (clockOffset is not { } current || offset < current || offset - current > ClockChange)
            {
                clockOffset = offset;
                return;
            }

            jitter += (offset - current - jitter) * Smoothing;
            clockOffset = current + (offset - current) * ClockDriftRate;
        }

        public TimelinePointer? GetPointer(TimeSpan now, out bool isMoving)
        {
            isMoving = false;
            if (samples.Count == 0 || clockOffset is not { } offset || now - lastArrivedAt > IdleDuration) return null;

            var delay = interval + jitter * JitterMargin;
            if (delay < MinimumDelay) delay = MinimumDelay;
            if (delay > MaximumDelay) delay = MaximumDelay;

            var time = now - offset - delay;
            while (samples.Count > 1 && samples[1].SentAt <= time) samples.RemoveAt(0);

            var from = samples[0];
            if (samples.Count == 1)
            {
                isMoving = from.SentAt > time;
                return from.Pointer;
            }

            isMoving = true;
            var to = samples[1];
            var gap = to.SentAt - from.SentAt;
            if (gap > MaximumInterval
                || from.Pointer is not { } start
                || to.Pointer is not { } end
                || start.TimelineIndex != end.TimelineIndex) return from.Pointer;

            var progress = Math.Max(0, (time - from.SentAt) / gap);
            return start with
            {
                Frame = start.Frame + (end.Frame - start.Frame) * progress,
                Layer = start.Layer + (end.Layer - start.Layer) * progress
            };
        }
    }
}
