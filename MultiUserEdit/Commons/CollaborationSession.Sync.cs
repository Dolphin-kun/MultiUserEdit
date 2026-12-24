using MultiUserEdit.Commons.EventHandlers;
using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Networking;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        private const int SyncSliceMilliseconds = 30;

        private (OnlineScenes Scenes, Guid ExecutorId, bool IsManual)? queuedSync;

        private readonly List<SyncRequestEvent> deferredSyncRequests = [];

        private async Task ApplySyncScenesAsync(OnlineScenes onlineScenes, Guid ownerId, bool isManual)
        {
            if (onlineScenes == null || Scenes == null) return;

            var showedSceneTabs = SceneTabRefresher.ShowsSceneTabs(Scenes);

            var restoring = restoringFromServer;
            isApplyingSyncScenes = true;
            try
            {
                await ApplySyncScenesCoreAsync(onlineScenes, ownerId, isManual);
            }
            finally
            {
                isApplyingSyncScenes = false;
                SyncTotal = 0;
                SyncProgress = 0;
                RefreshSyncState();
            }

            if (restoring) FinishRestore();
            sceneTabs.RequestSync();
            if (!isManual) SendCurrentCursor(null);

            if (showedSceneTabs != SceneTabRefresher.ShowsSceneTabs(Scenes)) RequestSceneTabRefresh();
        }

        private async Task ApplySyncScenesCoreAsync(OnlineScenes onlineScenes, Guid ownerId, bool isManual)
        {

            if (isManual)
            {
                var requestedByMe = pendingManualSyncSource == ownerId;
                if (requestedByMe) pendingManualSyncSource = null;

                if (!requestedByMe && Scenes.Timelines.Any(t => t.Items.Count > 0))
                {
                    var sourceName = GetParticipantName(ownerId);
                    var accepted = MessageBoxHelper.Show(
                        string.Format(Texts.PeerSyncedData, sourceName) + "\n\n" + SyncFromConfirmMessage(sourceName),
                        Texts.SyncData,
                        MessageBoxButton.OKCancel) == MessageBoxResult.OK;

                    if (!accepted || !IsConnected) return;
                }
            }
            else if (!awaitingInitialSync)
            {
                return;
            }
            else
            {
                awaitingInitialSync = false;
            }

            var isConfirmed = isServerSyncConfirmed;
            if (!isManual) isServerSyncConfirmed = false;

            (ProjectState Mine, ProjectState? Common, bool IsOpen)? linked = null;
            var isJoining = !isManual && !restoringFromServer && compareOnSync;
            var mergesOpenProject = false;
            if (isJoining)
            {
                compareOnSync = false;
                if (mergeDialog == null) linked = await ReadLinkedProjectAsync();
                if (!IsConnected) return;
            }

            if (!isManual && !isConfirmed && !restoringFromServer && Scenes.Timelines.Any(t => t.Items.Count > 0))
            {
                var canMerge = isJoining && linked is not { IsOpen: true } && mergeDialog == null && (IsHost || CurrentUserPermission.CanAddItems);
                var answer = MessageBoxHelper.Show(
                    canMerge ? Texts.JoinMergeConfirm : linked is { IsOpen: true } ? Texts.LinkedSyncConfirm : Texts.InitialSyncConfirm,
                    Texts.InitialSyncTitle,
                    canMerge ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel);

                if (!IsConnected) return;

                if (answer == MessageBoxResult.Cancel)
                {
                    LeaveImmediately();
                    return;
                }

                if (answer == MessageBoxResult.Yes)
                {
                    linked = (await CaptureForMergeAsync(onlineScenes), null, true);
                    mergesOpenProject = true;
                    if (!IsConnected) return;
                }
            }

            if (linked is { } project)
            {
                pendingComparison = new LinkedComparison(project.Mine, project.Common, project.IsOpen, mergesOpenProject,
                    [.. onlineScenes.Timelines.SelectMany(timeline => timeline.Items.Select(item => new ItemState
                    {
                        SceneId = timeline.Id,
                        Id = item.ItemId,
                        TypeName = item.ItemTypeName,
                        Frame = item.Frame,
                        Layer = item.Layer
                    }))]);
            }

            RememberLocalOriginals();
            waitingItems.Clear();
            eventSender.ClearAllBaselines();

            var previousApplying = isApplyingRemoteEvent;
            isApplyingRemoteEvent = true;
            var undoScope = UndoRecordSuppressor.Suppress(undoRedoManager);
            SyncTotal = onlineScenes.Timelines.Sum(t => t.Items.Count);
            SyncProgress = 0;
            var slice = Stopwatch.StartNew();
            var yielded = false;
            try
            {
                var existing = FindScenesFor(onlineScenes);
                var received = new List<(Timeline Timeline, OnlineTimeline Online)>(onlineScenes.Timelines.Count);

                for (int i = 0; i < onlineScenes.Timelines.Count; i++)
                {
                    var onlineTimeline = onlineScenes.Timelines[i];
                    var timeline = existing[i] ?? CreateSceneForSync(onlineTimeline, Scenes.Timelines.Count);

                    if (timeline == null)
                    {
                        ErrorNotifier.NotifyList(
                            Texts.SceneUnavailableTitle,
                            Texts.SceneUnavailableLead,
                            ErrorNotifier.Quote(onlineTimeline.Name),
                            Texts.SceneUnavailableNote);
                        continue;
                    }

                    received.Add((timeline, onlineTimeline));
                    if (onlineTimeline.Id != Guid.Empty && timeline.ID != onlineTimeline.Id) timeline.ID = onlineTimeline.Id;

                    timeline.Name = onlineTimeline.Name;

                    if (timeline.VideoInfo != null)
                    {
                        VideoInfoSerializer.Apply(timeline.VideoInfo, onlineTimeline.Width, onlineTimeline.Height,
                            onlineTimeline.FPS, onlineTimeline.Hz, onlineTimeline.BackgroundColor);
                    }
                }

                foreach (var (timeline, onlineTimeline) in received)
                {
                    if (timeline.Items.Count > 0)
                        timeline.DeleteItems([.. timeline.Items]);

                    var reader = new SyncedItemReader(onlineTimeline.Items);
                    foreach (var onlineItem in onlineTimeline.Items)
                    {
                        var prepared = reader.NextAsync();
                        if (!prepared.IsCompleted || slice.ElapsedMilliseconds >= SyncSliceMilliseconds)
                        {
                            undoScope.Dispose();
                            isApplyingRemoteEvent = false;
                            yielded = true;
                            await prepared;
                            await Dispatcher.Yield(DispatcherPriority.Background);
                            isApplyingRemoteEvent = true;
                            undoScope = UndoRecordSuppressor.Suppress(undoRedoManager);
                            slice.Restart();
                        }

                        AddSyncedItem(timeline, onlineItem, await prepared, ownerId);
                        SyncProgress++;
                    }
                }

                var ordered = received.Select(entry => entry.Timeline).ToList();
                if (ordered.Count > 0 && !Scenes.Timelines.SequenceEqual(ordered))
                {
                    try
                    {
                        Scenes.Timelines = [.. ordered];
                    }
                    catch
                    {
                    }
                }

                TrackRemoteSceneChanges();
            }
            finally
            {
                isApplyingRemoteEvent = !yielded && previousApplying;
                undoScope.Dispose();
                if (activeViewModel != null)
                {
                    adornerManager.AttachAdorner(activeViewModel);
                }
            }

            ApplyRememberedProjectPath();
        }

        private List<Timeline?> FindScenesFor(OnlineScenes onlineScenes)
        {
            var hostSceneIds = onlineScenes.Timelines.Select(timeline => timeline.Id).Where(id => id != Guid.Empty).ToHashSet();
            var remaining = Scenes.Timelines.ToList();
            var found = new List<Timeline?>(onlineScenes.Timelines.Count);
            for (var index = 0; index < onlineScenes.Timelines.Count; index++)
            {
                var timeline = remaining.FirstOrDefault(scene => scene.ID == onlineScenes.Timelines[index].Id)
                    ?? remaining.FirstOrDefault(scene => ReferenceEquals(scene, Scenes.Timelines.ElementAtOrDefault(index)) && !hostSceneIds.Contains(scene.ID));
                if (timeline != null) remaining.Remove(timeline);
                found.Add(timeline);
            }
            return found;
        }

        private Timeline? CreateSceneForSync(OnlineTimeline onlineTimeline, int index)
        {
            if (Scenes == null) return null;

            try
            {
                var videoInfo = new VideoInfo();
                if (FirstOrDefaultTimeline?.VideoInfo is { } source)
                {
                    VideoInfoSerializer.Apply(videoInfo, source.Width, source.Height, source.FPS, source.Hz, null);
                    videoInfo.BackgroundColor = source.BackgroundColor;
                }

                var name = string.IsNullOrWhiteSpace(onlineTimeline.Name) ? string.Format(Texts.SceneDefaultName, index + 1) : onlineTimeline.Name;
                var sceneId = onlineTimeline.Id == Guid.Empty ? (Guid?)null : onlineTimeline.Id;

                Scenes.CreateScene(name, index, videoInfo, new TimelineVerticalLine(), sceneId);

                return (sceneId != null ? Scenes.Timelines.FirstOrDefault(t => t.ID == sceneId) : null)
                    ?? Scenes.Timelines.ElementAtOrDefault(index);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not create a scene while syncing", ex);
                return null;
            }
        }

        private void AddSyncedItem(Timeline timeline, OnlineItem onlineItem, Guid ownerId) =>
            AddSyncedItem(timeline, onlineItem, SyncedItemReader.Prepare(onlineItem), ownerId);

        private void AddSyncedItem(Timeline timeline, OnlineItem onlineItem, SyncedItemReader.PreparedItem? prepared, Guid ownerId, bool canWait = true)
        {
            var itemType = ItemTypeResolver.Resolve(onlineItem.ItemTypeName);
            if (itemType != null && !typeof(IItem).IsAssignableFrom(itemType)) return;
            if (itemType == null)
            {
                RenderReadiness.MarkMissing(onlineItem.ItemId, TimelineIndexOf(timeline));
                ResourceAvailabilityChecker.Notify(onlineItem.ItemId, ownerId, GetParticipantName(ownerId),
                    onlineItem.ItemJson, onlineItem.ItemTypeName);
                KeepUnloadable(timeline, onlineItem);
                return;
            }

            if (prepared == null)
            {
                RenderReadiness.MarkMissing(onlineItem.ItemId, TimelineIndexOf(timeline));
                KeepUnloadable(timeline, onlineItem);
                return;
            }

            try
            {
                var characterName = prepared.CharacterName;
                if (!string.IsNullOrEmpty(characterName) && !IsCharacterDecided(characterName))
                {
                    RequestCharacter(characterName, ownerId, WaitForItem(onlineItem, timeline.ID, () => AddSyncedItem(timeline, onlineItem, ownerId)));
                    return;
                }

                if (MediaFileResolver.RequiresRealMediaContainer(itemType))
                {
                    var pending = MediaFileResolver.GetMissingFileNames(onlineItem.MediaFileNames);
                    if (pending.Count > 0)
                    {
                        if (canWait && activeViewModel != null)
                        {
                            TransferWaiter.WhenFilesReady(activeViewModel, pending,
                                WaitForItem(onlineItem, timeline.ID, () => AddSyncedItem(timeline, onlineItem, SyncedItemReader.Prepare(onlineItem), ownerId, canWait: false)),
                                FileWaitTimeout);
                            return;
                        }

                        foreach (var name in pending)
                        {
                            ErrorNotifier.NotifyList(
                                Texts.MediaNotReceivedTitle,
                                string.Format(Texts.MediaNotReceivedLead, GetParticipantName(ownerId)),
                                ErrorNotifier.Quote(name),
                                Texts.ResyncToReceiveNote);
                        }
                        KeepUnloadable(timeline, onlineItem);
                        return;
                    }
                }

                if (SyncedItemReader.Read(prepared, onlineItem, itemType) is not { } item) return;

                CharacterResolver.TryResolveCharacter(item);

                ItemIdManager.RegisterId(item, onlineItem.ItemId);
                timeline.TryAddItems([item], onlineItem.Frame, onlineItem.Layer, false);
                RenderReadiness.MarkPresent(onlineItem.ItemId);

                VoiceSynthesizer.Request(item);

                var missingFiles = MediaFileResolver.GetMissingFileNames(
                    onlineItem.MediaFileNames, TachieFileResolver.GetBaseDirectory(item));
                if (missingFiles.Count > 0 && activeViewModel != null)
                {
                    TransferWaiter.WhenFilesReady(activeViewModel, missingFiles, () => MissingFiles.Fill(item), FileWaitTimeout);
                }
            }
            catch
            {
                RenderReadiness.MarkMissing(onlineItem.ItemId, TimelineIndexOf(timeline));
                KeepUnloadable(timeline, onlineItem);
            }
        }

        internal Action WaitForItem(OnlineItem item, Guid sceneId, Action place) =>
            waitingItems.Wait(item, sceneId, place, edit => ApplyHeldEdit(item.ItemId, edit));

        private void ApplyHeldEdit(Guid itemId, EditEvent editEvent)
        {
            var timeline = Scenes?.Timelines.FirstOrDefault(scene => scene.Items.Any(item => ItemIdManager.GetOrCreateId(item) == itemId));
            if (timeline == null) return;

            var index = TimelineIndexOf(timeline);
            DispatchEvent(editEvent switch
            {
                ItemUpdatedEvent updated => updated with { TimelineIndex = index },
                ItemMovedEvent moved => moved with { TimelineIndex = index },
                _ => editEvent
            }, suppressRedraw: true);
        }

        private static void KeepUnloadable(Timeline timeline, OnlineItem onlineItem)
        {
            if (timeline.Items.Any(existing => ItemIdManager.GetOrCreateId(existing) == onlineItem.ItemId)) return;
            UnloadableItem.Place(timeline, onlineItem.ItemId, onlineItem.ItemTypeName, onlineItem.ItemJson, onlineItem.MediaFileNames, onlineItem.Frame, onlineItem.Layer);
        }

        internal void HandleSyncRequestEvent(SyncRequestEvent evt)
        {
            var isAddressedToMe = evt.SourceUserId == LocalUserId
                || (evt.SourceUserId == null && localUserRole == UserRole.Host);
            if (!isAddressedToMe) return;

            if (isApplyingSyncScenes)
            {
                deferredSyncRequests.Add(evt);
                return;
            }

            SendSyncScenes(evt.ExecutorId.ToString(), evt.IsManual, transferFiles: !webParticipants.ContainsKey(evt.ExecutorId), knownDigests: evt.KnownDigests, useBrotli: evt.ReadsBrotli);
        }

        private static string ItemDigest(OnlineItem item)
        {
            var text = $"{item.ItemTypeName}|{item.Frame}|{item.Layer}|{string.Join('/', item.MediaFileNames ?? [])}|{item.ItemJson}";
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));
        }

        private void SendSyncScenes(string? targetId, bool isManual, bool useBrotli, long baseSeq = 0, bool transferFiles = true, IReadOnlyDictionary<Guid, string>? knownDigests = null)
        {
            if (BuildOnlineScenes(knownDigests) is not var (onlineScenes, filesToTransfer)) return;

            var syncId = Guid.NewGuid();

            _ = sessionClient.SendAsync(targetId, new SyncScenesBeginEvent(syncId, isManual, baseSeq)
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = LocalUserId
            });

            _ = SendSyncThenFilesAsync(targetId, syncId, onlineScenes, isManual, useBrotli, transferFiles ? filesToTransfer : []);
        }

        private (OnlineScenes Scenes, List<(SharedFile File, string? CharacterName)> Files)? BuildOnlineScenes(IReadOnlyDictionary<Guid, string>? knownDigests = null)
        {
            if (Scenes == null) return null;

            var onlineScenes = new OnlineScenes();
            var filesToTransfer = new List<(SharedFile File, string? CharacterName)>();
            foreach (var timeline in Scenes.Timelines)
            {
                var onlineTimeline = new OnlineTimeline
                {
                    Id = timeline.ID,
                    Name = timeline.Name,
                    Length = timeline.Length,
                    Width = timeline.VideoInfo?.Width ?? 0,
                    Height = timeline.VideoInfo?.Height ?? 0,
                    FPS = timeline.VideoInfo?.FPS ?? 0,
                    Hz = timeline.VideoInfo?.Hz ?? 0,
                    BackgroundColor = timeline.VideoInfo is { } info ? VideoInfoSerializer.ToText(info.BackgroundColor) : null
                };
                foreach (var item in timeline.Items)
                {
                    var (rawJson, files, mediaFileNames) = MediaFileResolver.SerializeWithMissingFiles(item);
                    var onlineItem = new OnlineItem
                    {
                        ItemId = ItemIdManager.GetOrCreateId(item),
                        ItemTypeName = ItemTypeResolver.GetTypeName(item),
                        ItemJson = LocalMediaGuard.StripVoiceCache(rawJson),
                        MediaFileNames = mediaFileNames,
                        Frame = item.Frame,
                        Layer = item.Layer
                    };
                    if (knownDigests != null)
                    {
                        onlineItem.Digest = ItemDigest(onlineItem);
                        if (knownDigests.TryGetValue(onlineItem.ItemId, out var known) && known == onlineItem.Digest)
                        {
                            onlineItem.ItemJson = string.Empty;
                            onlineItem.MediaFileNames = null;
                            onlineItem.Unchanged = true;
                        }
                    }
                    onlineTimeline.Items.Add(onlineItem);

                    var characterName = CharacterResolver.GetSharedName(item);
                    filesToTransfer.AddRange(files.Where(file => file.ShouldTransfer).Select(file => (file, characterName)));
                }
                onlineTimeline.Items.AddRange(waitingItems.InScene(timeline.ID));
                onlineScenes.Timelines.Add(onlineTimeline);
            }

            return (onlineScenes, filesToTransfer);
        }

        private async Task SendSyncThenFilesAsync(string? targetId, Guid syncId, OnlineScenes onlineScenes, bool isManual, bool useBrotli, List<(SharedFile File, string? CharacterName)> filesToTransfer)
        {
            await SendSyncChunksAsync(targetId, syncId, onlineScenes, isManual, useBrotli);

            if (filesToTransfer.Count == 0) return;

            fileTransferManager.ForgetAnnouncedFiles();

            var entries = filesToTransfer.DistinctBy(entry => entry.File.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
            var allowed = await Task.WhenAll(entries.Select(entry => fileTransferManager.ConfirmSendAsync(entry.File.FullPath)));
            for (var index = 0; index < entries.Count; index++)
            {
                if (allowed[index]) _ = fileTransferManager.TransferAsync(entries[index].File, entries[index].CharacterName, sessionClient, LocalUserId);
            }
        }

        private Task SendSyncChunksAsync(string? targetId, Guid syncId, OnlineScenes onlineScenes, bool isManual, bool useBrotli) =>
            Task.Run(async () =>
            {
                try
                {
                    var (overFileChannel, overControlChannel) = SplitSyncRecipients(targetId);

                    foreach (var chunk in SyncScenesTransfer.Split(syncId, onlineScenes, isManual, useBrotli))
                    {
                        if (!sessionClient.IsConnected) return;

                        var stamped = chunk with
                        {
                            DateTime = DateTime.UtcNow,
                            ExecutorId = LocalUserId
                        };

                        if (overFileChannel.Count > 0) await sessionClient.SendFileDataToManyAsync(overFileChannel, stamped);

                        if (overControlChannel == null) await sessionClient.SendAsync(targetId, stamped);
                        else if (overControlChannel.Count > 0) await sessionClient.SendToManyAsync(overControlChannel, stamped);
                    }
                }
                catch
                {
                }
            });

        private (List<string> OverFileChannel, List<string>? OverControlChannel) SplitSyncRecipients(string? targetId)
        {
            if (IsKeptRoom || targetId == "server" || !sessionClient.HasFileChannel) return ([], null);

            var recipients = targetId != null && Guid.TryParse(targetId, out var target)
                ? [target]
                : Participants.Where(p => p.UserId != LocalUserId).Select(p => p.UserId).ToList();

            var overFile = new List<string>();
            var overControl = new List<string>();
            foreach (var recipient in recipients)
            {
                var hasChannel = peerFileChannels.TryGetValue(recipient, out var channel) && channel;
                (hasChannel ? overFile : overControl).Add(recipient.ToString());
            }

            return overFile.Count == 0 ? ([], null) : (overFile, overControl);
        }

        internal TimeSpan? FileWaitTimeout => IsKeptRoom ? null : TransferWaiter.DefaultTimeout;

        private bool IsTrustedSyncSource(Guid executorId) =>
            IsFromHost(executorId) || (IsKeptRoom && executorId == SessionClient.ServerUserId);

        private bool AcceptsSyncFrom(Guid executorId, bool isManual) =>
            IsTrustedSyncSource(executorId) || (isManual && pendingManualSyncSource == executorId);

        internal void HandleSyncScenesBegin(SyncScenesBeginEvent evt)
        {
            if (!AcceptsSyncFrom(evt.ExecutorId, evt.IsManual)) return;

            syncScenesTransfer.BeginHolding(evt.SyncId);
            RefreshSyncState();

            if (syncScenesTransfer.TryTakeCompleted(evt.SyncId, out var completed))
                ApplyAndReleaseSync(completed.Scenes, completed.ExecutorId, completed.IsManual);
        }

        internal void HandleSyncScenesChunk(SyncScenesChunkEvent evt)
        {
            if (!AcceptsSyncFrom(evt.ExecutorId, evt.IsManual)) return;

            var scenes = syncScenesTransfer.Receive(evt);
            if (scenes == null) return;

            if (!syncScenesTransfer.IsHoldingFor(evt.SyncId))
            {
                syncScenesTransfer.KeepUntilBegin(evt.SyncId, scenes, evt.ExecutorId, evt.IsManual);
                return;
            }

            ApplyAndReleaseSync(scenes, evt.ExecutorId, evt.IsManual);
        }

        private void ApplyAndReleaseSync(OnlineScenes scenes, Guid executorId, bool isManual)
        {
            if (isApplyingSyncScenes)
            {
                queuedSync = (scenes, executorId, isManual);
                return;
            }

            _ = ApplyAndReleaseSyncAsync(scenes, executorId, isManual);
        }

        private async Task ApplyAndReleaseSyncAsync(OnlineScenes scenes, Guid executorId, bool isManual)
        {
            try
            {
                RenderReadiness.Clear();
                await ApplySyncScenesAsync(scenes, executorId, isManual);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not apply the synced data", ex);
            }

            if (queuedSync is { } next)
            {
                queuedSync = null;
                ApplyAndReleaseSync(next.Scenes, next.ExecutorId, next.IsManual);
                return;
            }

            ReleaseHeldEvents();
            RefreshSyncState();
            _ = CompareLinkedProjectAsync();

            var requests = deferredSyncRequests.ToList();
            deferredSyncRequests.Clear();
            foreach (var request in requests) HandleSyncRequestEvent(request);
        }

        private void ReleaseHeldEvents()
        {
            var heldEvents = syncScenesTransfer.TakeHeld();

            for (var index = 0; index < heldEvents.Count; index++)
                DispatchEvent(heldEvents[index], suppressRedraw: index < heldEvents.Count - 1);
        }

        private void DispatchEvent(EditEvent editEvent, bool suppressRedraw)
        {
            if (editEvent is SequenceMarkerEvent marker)
            {
                if (marker.Seq > lastAppliedSeq) lastAppliedSeq = marker.Seq;
                return;
            }

            if (activeViewModel == null || waitingItems.Hold(editEvent)) return;

            var previous = isApplyingRemoteEvent;
            isApplyingRemoteEvent = true;
            using var undoScope = UndoRecordSuppressor.Suppress(undoRedoManager, notify: !suppressRedraw);
            try
            {
                var webExpected = CaptureWebExpectation(editEvent);
                eventDispatcher.Dispatch(editEvent, activeViewModel);
                if (webExpected != null) EchoWebResult(editEvent, webExpected);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"could not apply a received {editEvent.GetType().Name}", ex);
            }
            finally
            {
                isApplyingRemoteEvent = previous;
            }
        }

        private static readonly TimeSpan CursorEchoWindow = TimeSpan.FromSeconds(2);

        private static readonly TimeSpan[] ReconnectDelays =
        [
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(30),
        ];

        private const int MaxReconnectAttempts = 24;

        private readonly WaitingItems waitingItems = new();

        private DateTime heardBeforeDrop = DateTime.Now;
    }
}
