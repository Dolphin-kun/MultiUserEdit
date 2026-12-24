using MultiUserEdit.Commons.Events;
using MultiUserEdit.Networking;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal class EditEventSender(SessionClient sessionClient, FileTransferManager fileTransferManager, Func<Guid> getLocalUserIdFunc)
    {
        private readonly SessionClient sessionClient = sessionClient;
        private readonly FileTransferManager fileTransferManager = fileTransferManager;
        private readonly Func<Guid> getLocalUserIdFunc = getLocalUserIdFunc;

        private Guid LocalUserId => getLocalUserIdFunc();

        public Func<bool>? IsSendingSuppressed { get; set; }

        private bool Suppressed => IsSendingSuppressed?.Invoke() ?? false;

        private const int PlayingCursorIntervalMilliseconds = 1000;
        private const int SeekingCursorIntervalMilliseconds = 16;

        private readonly System.Threading.Lock cursorLock = new();
        private DateTime lastCursorSentTime = DateTime.MinValue;
        private bool cursorFlushScheduled;
        private (int Frame, int TimelineIndex, bool IsPlaying) latestCursor;
        private (int Frame, int TimelineIndex, bool IsPlaying) lastSentCursor = (-1, -1, false);

        private class MoveThrottleState
        {
            public readonly object Lock = new();
            public DateTime LastSent = DateTime.MinValue;
            public bool FlushScheduled;
            public bool Cancelled;
            public int TimelineIndex;
        }

        private readonly ConcurrentDictionary<Guid, MoveThrottleState> itemMovedThrottles = new();

        public void ClearItemThrottleState(Guid itemId)
        {
            if (itemMovedThrottles.TryRemove(itemId, out var moveState))
            {
                lock (moveState.Lock) moveState.Cancelled = true;
            }

            itemUpdateThrottles.TryRemove(itemId, out _);
            lastSentItemJson.TryRemove(itemId, out _);
        }

        public async Task SendCursorMovedAsync(int currentFrame, int timelineIndex, bool isPlaying)
        {
            if (Suppressed) return;

            try
            {
                var evt = new CursorMovedEvent(currentFrame, timelineIndex, isPlaying)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public Task SendCursorMovedThrottledAsync(int currentFrame, int timelineIndex, bool isPlaying)
        {
            if (Suppressed) return Task.CompletedTask;

            lock (cursorLock)
            {
                var next = (currentFrame, timelineIndex, isPlaying);
                if (next == lastSentCursor && !cursorFlushScheduled) return Task.CompletedTask;

                latestCursor = next;

                var stateChanged = isPlaying != lastSentCursor.IsPlaying;
                var interval = isPlaying ? PlayingCursorIntervalMilliseconds : SeekingCursorIntervalMilliseconds;
                var now = DateTime.UtcNow;

                if (stateChanged || (now - lastCursorSentTime).TotalMilliseconds >= interval)
                {
                    lastCursorSentTime = now;
                    lastSentCursor = next;
                    return SendCursorMovedAsync(currentFrame, timelineIndex, isPlaying);
                }

                if (!cursorFlushScheduled)
                {
                    cursorFlushScheduled = true;
                    var delay = (int)Math.Max(1, interval - (now - lastCursorSentTime).TotalMilliseconds);
                    _ = Task.Delay(delay).ContinueWith(_ =>
                    {
                        (int Frame, int TimelineIndex, bool IsPlaying) toSend;
                        lock (cursorLock)
                        {
                            cursorFlushScheduled = false;
                            if (latestCursor == lastSentCursor) return;
                            lastCursorSentTime = DateTime.UtcNow;
                            toSend = latestCursor;
                            lastSentCursor = toSend;
                        }
                        _ = SendCursorMovedAsync(toSend.Frame, toSend.TimelineIndex, toSend.IsPlaying);
                    }, TaskScheduler.Default);
                }

                return Task.CompletedTask;
            }
        }

        public async Task SendItemAddedAsync(IItem item, int frame, int layer, int timelineIndex)
        {
            if (Suppressed) return;

            if (!sessionClient.InRoom) return;

            try
            {
                await Task.Yield();

                if (MediaFileResolver.GetTransferableFilePaths(item).Count > 0
                    && !await ConfirmAllAsync([.. MediaFileResolver.SerializeForSync(item).files.Where(file => file.ShouldTransfer).Select(file => file.FullPath)])) return;

                var itemId = ItemIdManager.GetOrCreateId(item);

                var (rawJson, filesToSend, mediaFileNames) = MediaFileResolver.SerializeWithMissingFiles(item);
                var itemJson = LocalMediaGuard.StripVoiceCache(rawJson);
                var characterName = CharacterResolver.GetSharedName(item);

                var evt = new ItemAddedEvent(itemId, timelineIndex, ItemTypeResolver.GetTypeName(item), itemJson, frame, layer, mediaFileNames)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                SetBaseline(itemId, itemJson);
                await sessionClient.SendAsync(null, evt);

                foreach (var file in filesToSend.Where(file => file.ShouldTransfer))
                {
                    _ = fileTransferManager.TransferAsync(file, characterName, sessionClient, LocalUserId);
                }
            }
            catch { }
        }

        private long moveSequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

        private async Task SendItemMovedAsync(IItem item, int timelineIndex)
        {
            if (Suppressed) return;

            try
            {
                Task sent;
                lock (sessionClient.Clock.Gate)
                {
                    var evt = new ItemMovedEvent(ItemIdManager.GetOrCreateId(item), timelineIndex, item.Frame, item.Length, item.Layer, Interlocked.Increment(ref moveSequence))
                    {
                        DateTime = DateTime.UtcNow,
                        ExecutorId = LocalUserId
                    };
                    sent = sessionClient.SendAsync(null, evt);
                }
                await sent;
            }
            catch { }
        }

        public Task SendItemMovedThrottledAsync(IItem item, int timelineIndex)
        {
            if (Suppressed) return Task.CompletedTask;

            var state = itemMovedThrottles.GetOrAdd(ItemIdManager.GetOrCreateId(item), static _ => new MoveThrottleState());

            lock (state.Lock)
            {
                state.TimelineIndex = timelineIndex;

                var now = DateTime.UtcNow;
                if ((now - state.LastSent).TotalMilliseconds >= MinimumSendIntervalMilliseconds)
                {
                    state.LastSent = now;
                    return SendItemMovedAsync(item, timelineIndex);
                }

                if (!state.FlushScheduled)
                {
                    state.FlushScheduled = true;
                    _ = Task.Delay(MinimumSendIntervalMilliseconds + 2).ContinueWith(_ =>
                    {
                        int latestTimelineIndex;
                        lock (state.Lock)
                        {
                            if (state.Cancelled) return;
                            state.FlushScheduled = false;
                            state.LastSent = DateTime.UtcNow;
                            latestTimelineIndex = state.TimelineIndex;
                        }
                        _ = SendItemMovedAsync(item, latestTimelineIndex);
                    }, TaskScheduler.Default);
                }

                return Task.CompletedTask;
            }
        }

        public async Task SendItemRemovedAsync(Guid itemId, int timelineIndex)
        {
            if (Suppressed) return;

            try
            {
                var evt = new ItemRemovedEvent(itemId, timelineIndex)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        private async Task<bool> ConfirmAllAsync(IReadOnlyList<string> filePaths)
        {
            if (filePaths.Count == 0) return true;

            var results = await Task.WhenAll(filePaths.Select(fileTransferManager.ConfirmSendAsync));
            return results.All(allowed => allowed);
        }

        private readonly ConcurrentDictionary<Guid, string> lastSentItemJson = new();

        public void SetBaseline(Guid itemId, string itemJson) => lastSentItemJson[itemId] = itemJson;

        public void ClearBaseline(Guid itemId) => lastSentItemJson.TryRemove(itemId, out _);

        public string SerializeForBaseline(IItem item) =>
            LocalMediaGuard.StripVoiceCache(MediaFileResolver.SerializeForSync(item, filter: fileTransferManager.MayOffer).itemJson);

        public void ClearAllBaselines() => lastSentItemJson.Clear();

        private string? BuildPayload(Guid itemId, string itemJson)
        {
            try
            {
                var previous = lastSentItemJson.TryGetValue(itemId, out var baseline) ? JObject.Parse(baseline) : [];
                var current = JObject.Parse(itemJson);
                var payload = new JObject();
                var changed = false;

                foreach (var property in current.Properties())
                {
                    if (property.Name == TypeProperty)
                    {
                        payload[property.Name] = property.Value;
                        continue;
                    }

                    if (PositionProperties.Contains(property.Name)) continue;

                    var before = previous[property.Name];
                    if (before != null && JToken.DeepEquals(before, property.Value)) continue;

                    payload[property.Name] = property.Value;
                    changed = true;
                }

                foreach (var property in previous.Properties())
                {
                    if (property.Name == TypeProperty) continue;
                    if (current[property.Name] != null) continue;
                    if (MediaFileResolver.IsFilePathProperty(property.Name)) continue;

                    payload[property.Name] = JValue.CreateNull();
                    changed = true;
                }

                return changed ? payload.ToString(Newtonsoft.Json.Formatting.None) : null;
            }
            catch
            {
                return itemJson;
            }
        }

        private const string TypeProperty = "$type";

        private static readonly HashSet<string> PositionProperties = [nameof(IItem.Frame), nameof(IItem.Layer), nameof(IItem.Length)];

        public Func<IItem, bool>? IsItemAlive { get; set; }

        public async Task SendItemUpdatedAsync(IItem item, int timelineIndex, bool isAutomatic = false, bool isWhole = false)
        {
            if (Suppressed) return;

            if (!sessionClient.InRoom) return;

            try
            {
                await Task.Yield();

                if (IsItemAlive?.Invoke(item) == false) return;

                var characterName = CharacterResolver.GetSharedName(item);
                var itemId = ItemIdManager.GetOrCreateId(item);

                Task sent;
                List<SharedFile> transfers;
                lock (sessionClient.Clock.Gate)
                {
                    var (rawJson, files) = MediaFileResolver.SerializeForSync(item, filter: fileTransferManager.MayOffer);
                    var itemJson = LocalMediaGuard.StripVoiceCache(rawJson);
                    transfers = [.. files.Where(file => file.ShouldTransfer)];

                    var payload = isWhole ? itemJson : BuildPayload(itemId, itemJson);
                    if (payload == null) return;

                    lastSentItemJson[itemId] = itemJson;

                    var evt = new ItemUpdatedEvent(itemId, timelineIndex, payload, files.Count > 0 ? transfers.Select(file => file.Name).ToList() : null)
                    {
                        DateTime = DateTime.UtcNow,
                        ExecutorId = LocalUserId,
                        IsAutomatic = isAutomatic
                    };
                    sent = sessionClient.SendAsync(null, evt);
                }
                await sent;

                foreach (var file in transfers)
                {
                    _ = fileTransferManager.TransferAsync(file, characterName, sessionClient, LocalUserId);
                }
            }
            catch { }
        }

        private class UpdateThrottleState
        {
            public readonly object Lock = new();
            public DateTime LastSent = DateTime.MinValue;
            public bool FlushScheduled;
            public IItem? Item;
            public int TimelineIndex;
        }

        private readonly ConcurrentDictionary<Guid, UpdateThrottleState> itemUpdateThrottles = new();

        private const int CoalesceDelayMilliseconds = 8;
        private const int MinimumSendIntervalMilliseconds = 16;
        private const int PropertySendIntervalMilliseconds = 50;

        public Task SendItemUpdatedThrottledAsync(IItem item, int timelineIndex)
        {
            if (Suppressed) return Task.CompletedTask;

            var itemId = ItemIdManager.GetOrCreateId(item);
            if (VoiceSynthesizer.GetBaseline(item) is { } baseline) SetBaseline(itemId, baseline);

            var state = itemUpdateThrottles.GetOrAdd(itemId, static _ => new UpdateThrottleState());

            lock (state.Lock)
            {
                state.Item = item;
                state.TimelineIndex = timelineIndex;

                if (state.FlushScheduled) return Task.CompletedTask;

                var elapsed = (DateTime.UtcNow - state.LastSent).TotalMilliseconds;
                var delay = (int)Math.Max(CoalesceDelayMilliseconds, PropertySendIntervalMilliseconds - elapsed);

                state.FlushScheduled = true;
                _ = Task.Delay(delay).ContinueWith(_ =>
                {
                    IItem toSendItem;
                    int toSendTimelineIndex;
                    lock (state.Lock)
                    {
                        state.FlushScheduled = false;
                        state.LastSent = DateTime.UtcNow;
                        toSendItem = state.Item;
                        toSendTimelineIndex = state.TimelineIndex;
                    }
                    _ = SendItemUpdatedAsync(toSendItem, toSendTimelineIndex);
                }, TaskScheduler.Default);

                return Task.CompletedTask;
            }
        }

        public async Task SendSceneAddedAsync(int index, string name = "", Guid sceneId = default)
        {
            if (Suppressed) return;

            try
            {
                var evt = new SceneAddedEvent(index, name, sceneId)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendSceneRemovedAsync(int index, Guid sceneId)
        {
            if (Suppressed) return;

            try
            {
                var evt = new SceneRemovedEvent(index, sceneId)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendSceneMovedAsync(int index, int fromIndex, Guid sceneId)
        {
            if (Suppressed) return;

            try
            {
                var evt = new SceneMovedEvent(index, fromIndex, sceneId)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendSceneRenamedAsync(int index, string newName)
        {
            if (Suppressed) return;

            try
            {
                var evt = new SceneRenamedEvent(index, newName)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendVideoInfoUpdatedAsync(int index, int width, int height, int fps, int hz, string? backgroundColor)
        {
            if (Suppressed) return;

            try
            {
                var evt = new VideoInfoUpdatedEvent(index, width, height, fps, hz, backgroundColor)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendItemLockAsync(Guid itemId, long timestamp)
        {
            if (Suppressed) return;

            try
            {
                var evt = new ItemLockedEvent(itemId, LocalUserId, timestamp)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }

        public async Task SendItemUnlockAsync(Guid itemId)
        {
            if (Suppressed) return;

            try
            {
                var evt = new ItemUnlockedEvent(itemId, LocalUserId)
                {
                    DateTime = DateTime.UtcNow,
                    ExecutorId = LocalUserId
                };
                await sessionClient.SendAsync(null, evt);
            }
            catch { }
        }
    }
}
