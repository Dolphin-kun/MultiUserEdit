using MultiUserEdit.Commons.Events;
using MultiUserEdit.Views;
using MultiUserEdit.Commons.Models;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using YukkuriMovieMaker.Project;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        private readonly Dictionary<string, string> keptMedia = new(StringComparer.OrdinalIgnoreCase);
        private bool keptMediaDirty;
        private string? pendingProjectPath;
        private INotifyPropertyChanged? watchedModel;

        public ObservableCollection<KeptRoomRecord> KeptRoomHistory { get; } = [];

        private static readonly TimeSpan VersionListTimeout = TimeSpan.FromSeconds(10);
        private TaskCompletionSource<IReadOnlyList<KeptRoomVersion>>? versionRequest;
        private bool restoringFromServer;
        private bool restoreRequestedByMe;
        private DateTime restoredAt;

        public async Task<IReadOnlyList<KeptRoomVersion>> RequestKeptRoomVersionsAsync()
        {
            if (!IsKeptRoomOwner) return [];

            var request = new TaskCompletionSource<IReadOnlyList<KeptRoomVersion>>(TaskCreationOptions.RunContinuationsAsynchronously);
            versionRequest = request;
            await sessionClient.SendAsync("server", new { type = "system:history" });

            var finished = await Task.WhenAny(request.Task, Task.Delay(VersionListTimeout));
            return finished == request.Task ? request.Task.Result : [];
        }

        public async Task RestoreKeptRoomAsync(KeptRoomVersion version)
        {
            if (!IsKeptRoomOwner) return;

            var confirmed = MessageDialog.Show(
                string.Format(Texts.RestoreKeptRoomConfirm, version.Label),
                Texts.RestoreKeptRoom,
                MessageBoxButton.OKCancel) == MessageBoxResult.OK;
            if (!confirmed) return;

            restoreRequestedByMe = true;
            await sessionClient.SendAsync("server", new { type = "system:restore", id = version.Id });
        }

        private void HandleKeptRoomNotice(string type, string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var data = document.RootElement;
                switch (type)
                {
                    case "system:history":
                        var versions = new List<KeptRoomVersion>();
                        if (data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in items.EnumerateArray())
                            {
                                if (item.TryGetProperty("id", out var id) && id.TryGetInt64(out var versionId)
                                    && item.TryGetProperty("savedAt", out var savedAt) && savedAt.TryGetInt64(out var savedAtMs))
                                    versions.Add(new KeptRoomVersion(versionId, DateTimeOffset.FromUnixTimeMilliseconds(savedAtMs).UtcDateTime));
                            }
                        }
                        versionRequest?.TrySetResult(versions);
                        break;

                    case "system:restored":
                        restoredAt = data.TryGetProperty("savedAt", out var restored) && restored.TryGetInt64(out var restoredMs)
                            ? DateTimeOffset.FromUnixTimeMilliseconds(restoredMs).UtcDateTime
                            : DateTime.UtcNow;
                        restoringFromServer = true;
                        RequestServerSync();
                        break;

                    case "system:log_discarded":
                        if (data.TryGetProperty("ok", out var discarded) && discarded.ValueKind == JsonValueKind.True)
                        {
                            StartKeptRoom(true);
                            break;
                        }
                        MessageDialog.Show(Texts.KeptRoomDiscardFailed, Texts.RestoreKeptRoom, MessageBoxButton.OK);
                        _ = StopNetworkAsync();
                        break;

                    case "system:snapshot_ticket":
                        if (data.TryGetProperty("url", out var uploadUrl) && uploadUrl.GetString() is { } upload) UploadSnapshot(upload);
                        break;

                    case "system:snapshot_download":
                        if (data.TryGetProperty("url", out var downloadUrl) && downloadUrl.GetString() is { } download) _ = DownloadSnapshotAsync(download);
                        break;

                    case "system:restore_failed":
                        if (!restoreRequestedByMe) break;
                        restoreRequestedByMe = false;
                        MessageDialog.Show(Texts.RestoreFailed, Texts.RestoreKeptRoom, MessageBoxButton.OK);
                        break;
                }
            }
            catch (JsonException)
            {
            }
        }

        private void FinishRestore()
        {
            restoringFromServer = false;
            var byMe = restoreRequestedByMe;
            restoreRequestedByMe = false;
            if (!byMe)
            {
                MessageDialog.Show(
                    string.Format(Texts.KeptRoomRestored, new KeptRoomVersion(0, restoredAt).Label),
                    Texts.RestoreKeptRoom,
                    MessageBoxButton.OK);
            }
        }

        private void RefreshKeptRoomHistory()
        {
            KeptRoomHistory.Clear();
            foreach (var record in Settings.MultiUserEditSettings.Default.GetKeptRoomHistory()) KeptRoomHistory.Add(record);
        }

        public async Task JoinKeptRoomAsync(string roomId)
        {
            if (IsConnected || isJoining) return;
            InputRoomId = roomId;
            await JoinRoomAsync();
        }

        private void PrepareKeptRoom()
        {
            var settings = Settings.MultiUserEditSettings.Default;
            var known = settings.GetKeptRoomMedia(RoomId).Where(pair => File.Exists(pair.Value)).ToList();
            lock (keptMedia)
            {
                keptMedia.Clear();
                foreach (var (name, path) in known) keptMedia[name] = path;
                keptMediaDirty = false;
            }
            foreach (var (name, path) in known)
            {
                MediaFileResolver.NoteLocalOriginal(name, path);
                MediaFileResolver.SetOriginalAllowed(path, true);
            }

            var model = MainViewLocator.FindModel(Scenes);
            var remembered = settings.FindKeptRoom(RoomId)?.ProjectPath;
            pendingProjectPath = !string.IsNullOrEmpty(remembered)
                && !string.Equals(remembered, MainViewLocator.GetProjectPath(model), StringComparison.OrdinalIgnoreCase)
                    ? remembered
                    : null;

            settings.RememberKeptRoom(RoomId, null);
            RefreshKeptRoomHistory();
            WatchProjectPath(model);
        }

        private void ApplyRememberedProjectPath()
        {
            if (pendingProjectPath is not { } path) return;
            pendingProjectPath = null;
            MainViewLocator.ChangeProjectPath(MainViewLocator.FindModel(Scenes), path);
        }

        private void WatchProjectPath(object? model)
        {
            if (ReferenceEquals(model, watchedModel)) return;
            watchedModel?.PropertyChanged -= OnProjectModelChanged;
            watchedModel = model as INotifyPropertyChanged;
            watchedModel?.PropertyChanged += OnProjectModelChanged;
        }

        private void OnProjectModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!MainViewLocator.IsProjectFilePath(e.PropertyName) || !IsKeptRoom || !IsConnected) return;
            if (MainViewLocator.GetProjectPath(sender) is not { Length: > 0 } path) return;

            Settings.MultiUserEditSettings.Default.RememberKeptRoom(RoomId, path);
            RefreshKeptRoomHistory();
        }

        private void OnOriginalNoted(string name, string path)
        {
            if (!IsKeptRoom || !IsConnected) return;
            lock (keptMedia)
            {
                if (keptMedia.TryGetValue(name, out var known) && string.Equals(known, path, StringComparison.OrdinalIgnoreCase)) return;
                keptMedia[name] = path;
                keptMediaDirty = true;
            }
        }

        private void SaveKeptMedia()
        {
            Dictionary<string, string> files;
            lock (keptMedia)
            {
                if (!keptMediaDirty || !IsKeptRoom || string.IsNullOrEmpty(RoomId)) return;
                keptMediaDirty = false;
                files = new Dictionary<string, string>(keptMedia, StringComparer.OrdinalIgnoreCase);
            }
            Settings.MultiUserEditSettings.Default.SetKeptRoomMedia(RoomId, files);
        }

        private void HandleKeptRoomJoined(bool tooLarge, bool hasSnapshot)
        {
            if (!IsConnected && !isJoining) return;

            if (keptRoomJoined)
            {
                _ = sessionClient.SendAsync("server", new { type = "system:catchup", since = lastAppliedSeq });
                return;
            }

            keptRoomJoined = true;
            PrepareKeptRoom();

            if (localUserRole != UserRole.Host) return;

            if (tooLarge && !hasSnapshot)
            {
                AskToDiscardLog();
                return;
            }

            if (tooLarge) snapshotUploadPending = true;

            if (!sessionClient.IsConnected)
            {
                pendingKeptStart = hasSnapshot;
                return;
            }

            StartKeptRoom(hasSnapshot);
        }

        private bool? pendingKeptStart;

        private void AskToDiscardLog()
        {
            var discard = MessageDialog.Show(Texts.KeptRoomTooLargeQuestion, Texts.RestoreKeptRoom, MessageBoxButton.YesNo) == MessageBoxResult.Yes;
            if (!discard)
            {
                _ = StopNetworkAsync();
                return;
            }

            _ = sessionClient.SendAsync("server", new { type = "system:discard_log" });
        }

        private void StartKeptRoom(bool hasSnapshot)
        {
            if (hasSnapshot) RequestServerSync();
            else RequestSnapshotUpload();
        }

        private void RunPendingKeptStart()
        {
            if (pendingKeptStart is not { } hasSnapshot) return;
            pendingKeptStart = null;
            StartKeptRoom(hasSnapshot);
        }

        private void RequestServerSync()
        {
            if (!sessionClient.IsConnected) return;

            awaitingInitialSync = true;
            RefreshSyncState();
            _ = sessionClient.SendAsync(null, new SyncRequestEvent
            {
                DateTime = DateTime.UtcNow,
                ExecutorId = LocalUserId
            });
        }

        private void RequestSnapshotUpload()
        {
            snapshotUploadPending = true;
            TryUploadSnapshot();
        }

        private bool IsReadyForSnapshot()
        {
            if (isApplyingSyncScenes || awaitingInitialSync || snapshotDownloading || syncScenesTransfer.IsHolding) return false;
            if (sessionClient.HasUnacknowledgedEdits) return false;
            if (DateTime.Now - sessionClient.LastProjectEditAt < SnapshotQuietPeriod) return false;

            lock (receivedEvents) return receivedEvents.Count == 0;
        }

        private void TryUploadSnapshot()
        {
            if (!snapshotUploadPending) return;
            if (!IsKeptRoom || !sessionClient.IsConnected)
            {
                snapshotUploadPending = false;
                return;
            }

            if (!IsReadyForSnapshot()) return;

            snapshotUploadPending = false;
            _ = sessionClient.SendAsync("server", new { type = "system:snapshot_ticket" });
        }

        private static readonly HttpClient snapshotClient = new() { Timeout = TimeSpan.FromMinutes(5) };

        private void UploadSnapshot(string url)
        {
            if (!IsKeptRoom || !sessionClient.IsConnected) return;
            if (!IsReadyForSnapshot())
            {
                snapshotUploadPending = true;
                return;
            }
            if (BuildOnlineScenes() is not var (onlineScenes, _)) return;

            var syncId = Guid.NewGuid();
            var begin = new SyncScenesBeginEvent(syncId, false, lastAppliedSeq) { DateTime = DateTime.UtcNow, ExecutorId = LocalUserId };
            _ = Task.Run(async () =>
            {
                try
                {
                    using var body = new MemoryStream();
                    using (var writer = new StreamWriter(body, new System.Text.UTF8Encoding(false), leaveOpen: true))
                    {
                        writer.WriteLine(JsonSerializer.Serialize<EditEvent>(begin));
                        foreach (var chunk in SyncScenesTransfer.Split(syncId, onlineScenes, false))
                            writer.WriteLine(JsonSerializer.Serialize<EditEvent>(chunk with { DateTime = begin.DateTime, ExecutorId = LocalUserId }));
                    }
                    body.Position = 0;

                    using var response = await snapshotClient.PutAsync(url, new StreamContent(body));
                    if (!response.IsSuccessStatusCode) return;
                    using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    if (!result.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return;

                    await sessionClient.SendAsync("server", new { type = "system:snapshot_stored" });
                }
                catch (Exception ex)
                {
                    PluginLog.Error("could not upload the room snapshot", ex);
                }
            });
        }

        private bool snapshotDownloading;

        private async Task DownloadSnapshotAsync(string url)
        {
            snapshotDownloading = true;
            try
            {
                using var response = await snapshotClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (line.Length > 0) sessionClient.InjectServerMessage(line);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not download the room snapshot", ex);
            }
            finally
            {
                snapshotDownloading = false;
            }
        }

        private void AskWhatToKeepAfterHostLeft(string reason)
        {
            if (hostLeftHandled) return;
            hostLeftHandled = true;

            var keep = MessageDialog.Show(
                string.Format(Texts.KeepTimelineQuestion, reason),
                Texts.RoomEndedTitle,
                MessageBoxButton.YesNo) == MessageBoxResult.Yes;

            if (!keep) ClearAllTimelines();

            _ = StopNetworkAsync();
        }

        private void ClearAllTimelines()
        {
            if (Scenes == null) return;

            var previous = isApplyingRemoteEvent;
            isApplyingRemoteEvent = true;
            try
            {
                using var undoScope = UndoRecordSuppressor.Suppress(undoRedoManager);
                foreach (var timeline in Scenes.Timelines)
                {
                    var items = timeline.Items.ToArray();
                    if (items.Length > 0) timeline.DeleteItems(items);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not clear the timeline while syncing", ex);
            }
            finally
            {
                isApplyingRemoteEvent = previous;
            }
        }
    }
}
