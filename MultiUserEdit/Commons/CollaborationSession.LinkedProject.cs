using Microsoft.Win32;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Views;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Windows;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    public partial class CollaborationSession
    {
        private static readonly string[] PositionKeys = [nameof(IItem.Frame), nameof(IItem.Layer)];
        private static readonly TimeSpan StateSaveLimit = TimeSpan.FromSeconds(10);

        private DateTime knownFileTime;
        private Task stateSave = Task.CompletedTask;
        private bool compareOnSync;
        private LinkedComparison? pendingComparison;
        private MergeDialog? mergeDialog;
        private (string RoomId, ProjectState State)? leftState;
        private int leftGeneration;

        public bool IsInKeptRoom => IsConnected && isKeptRoom;

        private string LinkedProjectPath =>
            Settings.MultiUserEditSettings.Default.FindKeptRoom(RoomId)?.ProjectPath ?? string.Empty;

        public string LinkedProjectName =>
            LinkedProjectPath is { Length: > 0 } path ? Path.GetFileName(path) : Texts.NoLinkedProject;

        public string? LinkedProjectTip => LinkedProjectPath is { Length: > 0 } path ? path : null;

        public bool CanLinkProject => IsInKeptRoom && LinkedProjectPath.Length == 0;

        private void NotifyLinkedProject()
        {
            OnPropertyChanged(nameof(IsInKeptRoom));
            OnPropertyChanged(nameof(LinkedProjectName));
            OnPropertyChanged(nameof(LinkedProjectTip));
            OnPropertyChanged(nameof(CanLinkProject));
            (LinkProjectCommand as ActionCommand)?.RaiseCanExecuteChanged();
        }

        private bool IsRoomContentReady => isKeptRoom && IsContentReady;

        private bool IsContentReady =>
            IsConnected && !IsReconnecting && !awaitingInitialSync && !isApplyingSyncScenes && !snapshotDownloading && !syncScenesTransfer.IsHolding;

        private void NoteLinkedFileTime()
        {
            if (LinkedProjectPath is { Length: > 0 } path) knownFileTime = File.GetLastWriteTimeUtc(path);
        }

        private void LinkProject()
        {
            if (!CanLinkProject) return;
            if (!IsRoomContentReady)
            {
                MessageBoxHelper.Show(Texts.LinkAfterSync, Texts.LinkProject, MessageBoxButton.OK);
                return;
            }

            var model = MainViewLocator.FindModel(Scenes);
            var path = MainViewLocator.GetProjectPath(model);
            if (string.IsNullOrEmpty(path))
            {
                var dialog = new SaveFileDialog { Filter = Texts.ProjectFileFilter, DefaultExt = ".ymmp" };
                if (dialog.ShowDialog() != true) return;
                path = dialog.FileName;
            }
            else if (MessageBoxHelper.Show(string.Format(Texts.LinkProjectConfirm, Path.GetFileName(path)), Texts.LinkProject, MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            {
                return;
            }

            if (!IsRoomContentReady) return;
            if (!MainViewLocator.SaveProject(model, path))
            {
                MessageBoxHelper.Show(Texts.LinkProjectFailed, Texts.LinkProject, MessageBoxButton.OK);
                return;
            }

            Settings.MultiUserEditSettings.Default.RememberKeptRoom(RoomId, path);
            RefreshKeptRoomHistory();
            SaveLinkedState();
        }

        private bool IsLinkedProjectOpen(string path) =>
            path.Length > 0 && string.Equals(path, MainViewLocator.GetProjectPath(MainViewLocator.FindModel(Scenes)), StringComparison.OrdinalIgnoreCase);

        private void SaveLinkedState()
        {
            if (!IsConnected)
            {
                KeepLeftState();
                return;
            }

            if (!IsRoomContentReady || LinkedProjectPath is not { Length: > 0 } path) return;

            var fileTime = File.GetLastWriteTimeUtc(path);
            if (fileTime == knownFileTime || !IsLinkedProjectOpen(path)) return;
            knownFileTime = fileTime;

            var open = Scenes.Timelines.Select(timeline => (timeline.ID, timeline.Items.ToList())).ToList();
            QueueStateSave(RoomId, () =>
            {
                var state = ProjectComparer.ReadFile(path, open);
                if (state == null) return null;

                ProjectComparer.KeepDigestsOnly(state);
                state.ProjectPath = path;
                state.FileTime = fileTime;
                return state;
            });
        }

        private void QueueStateSave(string roomId, Func<ProjectState?> read)
        {
            var rooms = Settings.MultiUserEditSettings.Default.GetKeptRoomHistory().Select(record => record.RoomId).ToList();
            stateSave = stateSave.ContinueWith(_ =>
            {
                try
                {
                    if (read() is { } state) LinkedProjectStore.Save(roomId, state);
                    LinkedProjectStore.RemoveExcept(rooms);
                }
                catch (Exception ex)
                {
                    PluginLog.Error("could not keep the state of the linked project", ex);
                }
            }, TaskScheduler.Default);
        }

        private async Task RememberLeftStateAsync()
        {
            leftState = null;
            var generation = ++leftGeneration;
            if (Application.Current?.Dispatcher.CheckAccess() != true) return;
            if (!IsRoomContentReady || !sessionClient.IsConnected || sessionClient.HasUnacknowledgedEdits) return;
            if (LinkedProjectPath is not { Length: > 0 } path || !IsLinkedProjectOpen(path)) return;
            if (undoRedoManager is not { } history) return;

            var roomId = RoomId;
            var isEdited = false;
            void OnEdited(object? sender, EventArgs e) => isEdited = true;
            history.UndoRedoCommandCreated += OnEdited;
            try
            {
                var fileTime = File.GetLastWriteTimeUtc(path);
                var state = await ProjectComparer.CaptureInSlicesAsync([.. Scenes.Timelines]);
                await Task.Run(() => ProjectComparer.KeepDigestsOnly(state));
                if (isEdited || generation != leftGeneration) return;

                state.ProjectPath = path;
                knownFileTime = fileTime;
                leftState = (roomId, state);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not keep the state at the time of leaving", ex);
            }
            finally
            {
                history.UndoRedoCommandCreated -= OnEdited;
            }
        }

        private bool IsStillOpen(ProjectState state)
        {
            var known = state.Items.Select(item => item.Id).ToHashSet();
            return known.Count == 0 || Scenes.Timelines.Any(timeline => timeline.Items.Any(item => known.Contains(ItemIdManager.GetOrCreateId(item))));
        }

        private void KeepLeftState()
        {
            if (leftState is not { } left) return;

            var fileTime = File.GetLastWriteTimeUtc(left.State.ProjectPath);
            if (fileTime == knownFileTime) return;
            knownFileTime = fileTime;

            if (IsLinkedProjectOpen(left.State.ProjectPath) && IsStillOpen(left.State)) QueueStateSave(left.RoomId, () => left.State);
        }

        private async Task<(ProjectState Mine, ProjectState? Common, bool IsOpen)?> ReadLinkedProjectAsync()
        {
            var left = leftState;
            leftState = null;
            leftGeneration++;
            if (LinkedProjectPath is not { Length: > 0 } path) return null;

            var roomId = RoomId;
            knownFileTime = File.GetLastWriteTimeUtc(path);
            try
            {
                await stateSave;
                if (IsLinkedProjectOpen(path))
                {
                    var open = await ProjectComparer.CaptureInSlicesAsync([.. Scenes.Timelines]);
                    var shared = left is { } entry && entry.RoomId == roomId && IsStillOpen(entry.State) ? entry.State : null;
                    var common = await Task.Run(() =>
                    {
                        ProjectComparer.ComputeDigests(open);
                        return shared ?? LinkedProjectStore.Load(roomId);
                    });
                    return open.Items.Count == 0 ? null : (open, common, true);
                }

                if (!File.Exists(path)) return null;

                var fileTime = knownFileTime;
                return await Task.Run<(ProjectState, ProjectState?, bool)?>(() =>
                {
                    var common = LinkedProjectStore.Load(roomId);
                    if (common?.FileTime == fileTime) return null;

                    if (ProjectComparer.ReadFile(path) is not { } saved) return null;
                    ProjectComparer.ComputeDigests(saved);
                    saved.ProjectPath = path;
                    saved.FileTime = fileTime;
                    return saved.Items.Count == 0 ? null : (saved, common, false);
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not read the linked project", ex);
                return null;
            }
        }

        private async Task<ProjectState> CaptureForMergeAsync(OnlineScenes onlineScenes)
        {
            var state = await ProjectComparer.CaptureInSlicesAsync([.. Scenes.Timelines]);
            var sceneIds = FindScenesFor(onlineScenes)
                .Zip(onlineScenes.Timelines)
                .Where(pair => pair.First != null && pair.Second.Id != Guid.Empty && pair.First.ID != pair.Second.Id)
                .ToDictionary(pair => pair.First!.ID, pair => pair.Second.Id);
            await Task.Run(() =>
            {
                ProjectComparer.MoveScenes(state, sceneIds);
                ProjectComparer.ComputeDigests(state);
            });
            return state;
        }

        private async Task CompareLinkedProjectAsync()
        {
            if (pendingComparison is not { } comparison) return;
            pendingComparison = null;

            var generation = Volatile.Read(ref connectGeneration);
            try
            {
                var review = await CompareWithRoomAsync(comparison);
                if (mergeDialog != null || !IsConnected || generation != Volatile.Read(ref connectGeneration)) return;
                if (!review.Differences.Any(difference => difference.CanUseMine))
                {
                    if (comparison.IsJoining) MessageBoxHelper.Show(Texts.MergeNothing, Texts.MergeTitle, MessageBoxButton.OK);
                    return;
                }

                ShowMergeDialog(comparison, review, generation);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not compare the linked project with the room", ex);
            }
        }

        private void ShowMergeDialog(LinkedComparison comparison, MergeReview review, int generation)
        {
            mergeDialog = new MergeDialog(comparison.Mine, review, latest => ApplyReviewAsync(comparison, latest, generation))
            {
                Owner = MainViewLocator.Find(Scenes)
            };
            NotifyMerging();
            try
            {
                mergeDialog.ShowDialog();
            }
            finally
            {
                mergeDialog = null;
                NotifyMerging();
            }
        }

        private void NotifyMerging()
        {
            Participants.FirstOrDefault(participant => participant.UserId == LocalUserId)?.IsMerging = mergeDialog != null;
            BroadcastLocalPresence();
        }

        private async Task<MergeReview> CompareWithRoomAsync(LinkedComparison comparison)
        {
            var room = await ProjectComparer.CaptureInSlicesAsync([.. Scenes.Timelines]);
            room.Items.AddRange(comparison.GetUnloaded(room));

            var differences = await Task.Run(() =>
            {
                ProjectComparer.ComputeDigests(room);
                return ProjectComparer.Compare(comparison.Mine, comparison.Common, room);
            });
            if (comparison.IsJoining) differences.RemoveAll(difference => difference.Kind == DifferenceKind.OnlyRoom);
            foreach (var difference in differences)
            {
                difference.CanUseMine = CanApply(difference);
                if (comparison.IsJoining) difference.Choose(difference.Kind == DifferenceKind.OnlyMine);
            }
            return new MergeReview(differences, room);
        }

        private async Task<MergeReview?> ApplyReviewAsync(LinkedComparison comparison, MergeReview review, int generation)
        {
            try
            {
                while (generation == Volatile.Read(ref connectGeneration))
                {
                    if (!IsContentReady)
                    {
                        MessageBoxHelper.Show(Texts.MergeAfterSync, Texts.MergeTitle, MessageBoxButton.OK);
                        return review;
                    }

                    var chosen = review.Differences.Where(difference => difference.UseMine).ToList();
                    var live = Scenes.Timelines
                        .SelectMany(timeline => timeline.Items.Select(item => (Timeline: timeline, Item: item)))
                        .ToDictionary(entry => ItemIdManager.GetOrCreateId(entry.Item));
                    if (IsUpToDate(chosen, live))
                    {
                        var added = new Dictionary<ItemState, Guid>();
                        var skipped = ApplyMine(chosen, live, comparison.Mine, added);
                        if (skipped > 0) MessageBoxHelper.Show(string.Format(Texts.MergeSkipped, skipped), Texts.MergeTitle, MessageBoxButton.OK);
                        else if (!comparison.IsOpen) QueueStateSave(RoomId, () => ProjectComparer.ToCommon(comparison.Mine, comparison.Common, review.Room, added));
                        return null;
                    }

                    var latest = await CompareWithRoomAsync(comparison);
                    var changed = KeepChoices(review, latest);
                    review = latest;
                    if (changed == 0) continue;

                    MessageBoxHelper.Show(string.Format(Texts.MergeRoomChanged, changed), Texts.MergeTitle, MessageBoxButton.OK);
                    return review;
                }
                return null;
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not apply the changes from the linked project", ex);
                MessageBoxHelper.Show(Texts.MergeFailed, Texts.MergeTitle, MessageBoxButton.OK);
                return review;
            }
        }

        private static bool IsUpToDate(IReadOnlyList<ProjectDifference> chosen, Dictionary<Guid, (Timeline Timeline, IItem Item)> live)
        {
            var compared = chosen.Where(difference => difference.Room != null).Select(difference => difference.Room!).ToList();
            if (!compared.All(item => live.ContainsKey(item.Id))) return false;

            var current = ProjectComparer.Capture(compared.Select(item => live[item.Id]));
            return compared.Zip(current).All(pair => pair.First.Digest == pair.Second.Digest);
        }

        private static int KeepChoices(MergeReview previous, MergeReview latest)
        {
            var changed = 0;
            foreach (var difference in latest.Differences)
            {
                var before = previous.Differences.FirstOrDefault(other => difference.Mine != null
                    ? ReferenceEquals(other.Mine, difference.Mine)
                    : other.Mine == null && other.Room!.Id == difference.Room!.Id);
                if (before != null && before.Room?.Digest == difference.Room?.Digest) difference.CopyChoice(before);
                else changed++;
            }
            return changed;
        }

        private bool CanApply(ProjectDifference difference)
        {
            if (IsHost) return true;

            var permission = CurrentUserPermission;
            switch (difference.Kind)
            {
                case DifferenceKind.OnlyMine:
                    return permission.CanAddItems && (permission.CanAddScenes || FindScene(difference.Mine!.SceneId) != null);
                case DifferenceKind.OnlyRoom:
                    return permission.CanDeleteItems && permission.CanDeleteOthersItems;
                default:
                    var mine = difference.Mine!;
                    var room = difference.Room!;
                    return (mine.ContentDigest == room.ContentDigest || permission.CanEditProperties)
                        && ((mine.Frame == room.Frame && mine.Layer == room.Layer) || permission.CanMoveItems);
            }
        }

        private Timeline? FindScene(Guid sceneId) => Scenes.Timelines.FirstOrDefault(timeline => timeline.ID == sceneId);

        private int ApplyMine(IReadOnlyList<ProjectDifference> chosen, Dictionary<Guid, (Timeline Timeline, IItem Item)> live, ProjectState mine, Dictionary<ItemState, Guid> added)
        {
            var skipped = 0;
            foreach (var group in chosen.Where(difference => difference.Kind == DifferenceKind.OnlyRoom).Select(difference => live[difference.Room!.Id]).GroupBy(entry => entry.Timeline))
            {
                var items = group.Select(entry => entry.Item).Where(IsEditable).ToList();
                skipped += group.Count() - items.Count;
                group.Key.DeleteItems(items);
            }

            var newScenes = CreateScenesFor(chosen, mine);

            var changed = new List<(Timeline Timeline, IItem Item)>();
            foreach (var difference in chosen.Where(difference => difference.Kind == DifferenceKind.Changed))
            {
                var (timeline, item) = live[difference.Room!.Id];
                if (!IsEditable(item) || !TryApply(() => ReplaceItem(timeline, item, difference, mine)))
                {
                    skipped++;
                    continue;
                }
                changed.Add((timeline, item));
            }
            foreach (var (timeline, item) in changed) timeline.ResolveItemCollision(item);
            foreach (var timeline in changed.Select(entry => entry.Timeline).Distinct()) timeline.RefreshTimelineLengthAndMaxLayer();

            foreach (var scene in chosen.Where(difference => difference.Kind == DifferenceKind.OnlyMine).Select(difference => difference.Mine!).GroupBy(item => item.SceneId).ToList())
            {
                var keepsLayout = mine.SceneIds.Values.Contains(scene.Key) || newScenes.Contains(scene.Key);
                foreach (var block in scene.Chunk(keepsLayout ? scene.Count() : 1)) skipped += AddMine(block, mine, added);
            }

            undoRedoManager?.Record();
            return skipped;
        }

        private bool IsEditable(IItem item) => IsItemEditableLocally(ItemIdManager.GetOrCreateId(item));

        private static bool TryApply(Func<bool> apply)
        {
            try
            {
                return apply();
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not apply a change from the linked project", ex);
                return false;
            }
        }

        private bool ReplaceItem(Timeline timeline, IItem item, ProjectDifference difference, ProjectState project)
        {
            var mine = difference.Mine!;
            var keys = difference.IsPartial ? difference.Rows.Where(row => row.UseMine).Select(row => row.Key).ToHashSet() : null;
            if (mine.ContentDigest == difference.Room!.ContentDigest || keys?.IsSubsetOf(PositionKeys) == true)
            {
                if (keys?.Contains(nameof(IItem.Frame)) != false) item.Frame = mine.Frame;
                if (keys?.Contains(nameof(IItem.Layer)) != false) item.Layer = mine.Layer;
                return true;
            }

            var json = ProjectComparer.Serialize(mine.Item!, project);
            if (keys != null) json = new JObject(JObject.Parse(json).Properties().Where(property => keys.Contains(property.Name))).ToString(Formatting.None);

            var previousVoice = VoiceSynthesizer.Capture(item);
            JsonConvert.PopulateObject(json, item, ItemSerializerOptions.Default);
            CharacterResolver.TryResolveCharacter(item);
            timelineSyncManager.SendItemUpdated(item, TimelineIndexOf(timeline));
            VoiceSynthesizer.RequestIfVoiceChanged(item, previousVoice);
            return true;
        }

        private int AddMine(IReadOnlyList<ItemState> block, ProjectState project, Dictionary<ItemState, Guid> added)
        {
            var copies = new List<(ItemState Mine, IItem Item)>();
            foreach (var mine in block)
            {
                TryApply(() =>
                {
                    if (JsonConvert.DeserializeObject(ProjectComparer.Serialize(mine.Item!, project), mine.Item!.GetType(), ItemSerializerOptions.Default) is not IItem item) return false;
                    copies.Add((mine, item));
                    return true;
                });
            }

            return copies.Count > 0 && TryApply(() => PlaceMine(copies, project, added)) ? block.Count - copies.Count : block.Count;
        }

        private bool PlaceMine(IReadOnlyList<(ItemState Mine, IItem Item)> copies, ProjectState project, Dictionary<ItemState, Guid> added)
        {
            var sceneId = copies[0].Mine.SceneId;
            if (FindScene(sceneId) is not { } timeline) return false;

            foreach (var (_, item) in copies) CharacterResolver.TryResolveCharacter(item);
            if (!timeline.TryAddItems([.. copies.Select(copy => copy.Item)], copies.Min(copy => copy.Mine.Frame), copies.Min(copy => copy.Mine.Layer), false)) return false;

            foreach (var (mine, item) in copies)
            {
                added[mine] = ItemIdManager.GetOrCreateId(item);
                VoiceSynthesizer.Request(item);
            }
            return true;
        }

        private HashSet<Guid> CreateScenesFor(IReadOnlyList<ProjectDifference> chosen, ProjectState mine)
        {
            var created = new HashSet<Guid>();
            if (!IsHost && !CurrentUserPermission.CanAddScenes) return created;

            var items = chosen.Where(difference => difference.Mine != null).ToList();
            var needed = items.Where(difference => difference.Kind == DifferenceKind.OnlyMine).Select(difference => difference.Mine!.SceneId)
                .Concat(items.Select(difference => difference.Mine!.Item).OfType<SceneItem>().Select(item => mine.SceneIds.GetValueOrDefault(item.SceneId, item.SceneId)))
                .ToHashSet();
            foreach (var scene in mine.Scenes.Where(scene => needed.Contains(scene.Id) && FindScene(scene.Id) == null))
            {
                Scenes.CreateScene(scene.Name, Scenes.Timelines.Count, scene.VideoInfo ?? new VideoInfo(), new TimelineVerticalLine(), scene.Id);
                created.Add(scene.Id);
            }
            return created;
        }
    }
}
