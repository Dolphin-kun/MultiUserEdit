using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.ViewModels;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons.EventHandlers
{
    internal class ItemAddedEventHandler : IClientEventHandler<ItemAddedEvent>
    {
        public void Handle(ItemAddedEvent editEvent, MultiUserEditViewModel viewModel) =>
            Handle(editEvent, viewModel, canWait: true);

        private static void HandleInScene(ItemAddedEvent editEvent, Guid sceneId, MultiUserEditViewModel viewModel, bool canWait)
        {
            var index = viewModel.Scenes?.Timelines.FindIndex(timeline => timeline.ID == sceneId) ?? -1;
            if (index >= 0) Handle(editEvent with { TimelineIndex = index }, viewModel, canWait);
        }

        private static void Handle(ItemAddedEvent editEvent, MultiUserEditViewModel viewModel, bool canWait)
        {
            var timeline = viewModel.Scenes?.Timelines.ElementAtOrDefault(editEvent.TimelineIndex);
            if (timeline == null) return;

            if (timeline.Items.Any(existing => ItemIdManager.GetOrCreateId(existing) == editEvent.ItemId)) return;

            try
            {
                var itemType = ItemTypeResolver.Resolve(editEvent.ItemTypeName);
                if (itemType != null && !typeof(IItem).IsAssignableFrom(itemType)) return;
                if (itemType == null)
                {
                    RenderReadiness.MarkMissing(editEvent.ItemId, editEvent.TimelineIndex);
                    if (editEvent.ExecutorId != viewModel.LocalUserId)
                    {
                        ResourceAvailabilityChecker.Notify(editEvent.ItemId, editEvent.ExecutorId,
                            viewModel.GetUserName(editEvent.ExecutorId), editEvent.ItemJson, editEvent.ItemTypeName);
                    }
                    KeepUnloadable(editEvent, timeline);
                    return;
                }

                var isOwnEvent = editEvent.ExecutorId == viewModel.LocalUserId;
                if (isOwnEvent)
                {
                    var ownJson = LocalMediaGuard.StripVoiceCache(
                        ItemJsonSanitizer.RemoveUnknownEnumValues(
                            MediaFileResolver.ResolveJsonFileReferences(editEvent.ItemJson, itemType, editEvent.MediaFileNames,
                                MediaFileResolver.GetTachieBaseDirectoryFromJson(editEvent.ItemJson))));
                    if (AddItem(editEvent, viewModel, timeline, itemType, ownJson) != null) RenderReadiness.MarkPresent(editEvent.ItemId);
                    return;
                }

                var characterName = MediaFileResolver.GetCharacterNameFromJson(editEvent.ItemJson);
                if (canWait && !string.IsNullOrEmpty(characterName) && !viewModel.IsCharacterDecided(characterName))
                {
                    viewModel.RequestCharacter(characterName, editEvent.ExecutorId,
                        viewModel.WaitForItem(ToOnlineItem(editEvent), timeline.ID, () => HandleInScene(editEvent, timeline.ID, viewModel, canWait: true)));
                    return;
                }

                var tachieBaseDirectory = MediaFileResolver.GetTachieBaseDirectoryFromJson(editEvent.ItemJson);

                var requiresRealContainer = MediaFileResolver.RequiresRealMediaContainer(itemType);

                var missingFiles = requiresRealContainer
                    ? MediaFileResolver.GetMissingFileNames(editEvent.MediaFileNames, tachieBaseDirectory)
                    : MediaFileResolver.GetMissingFileNames(editEvent.MediaFileNames, itemType, tachieBaseDirectory);

                if (canWait && missingFiles.Count > 0)
                {
                    TransferWaiter.WhenFilesReady(viewModel, missingFiles,
                        viewModel.WaitForItem(ToOnlineItem(editEvent), timeline.ID, () => HandleInScene(editEvent, timeline.ID, viewModel, canWait: false)), viewModel.FileWaitTimeout);
                    return;
                }

                if (requiresRealContainer && missingFiles.Count > 0)
                {
                    foreach (var name in missingFiles)
                    {
                        ErrorNotifier.NotifyList(
                            Texts.MediaNotReceivedTitle,
                            string.Format(Texts.MediaNotReceivedAddedLead, viewModel.GetUserName(editEvent.ExecutorId)),
                            ErrorNotifier.Quote(name),
                            Texts.ResendFromSenderNote);
                    }
                    KeepUnloadable(editEvent, timeline);
                    return;
                }

                var itemJson = LocalMediaGuard.StripVoiceCache(
                    ItemJsonSanitizer.RemoveUnknownEnumValues(
                        MediaFileResolver.ResolveJsonFileReferences(editEvent.ItemJson, itemType, editEvent.MediaFileNames, tachieBaseDirectory)));

                ResourceAvailabilityChecker.Notify(editEvent.ItemId, editEvent.ExecutorId,
                    viewModel.GetUserName(editEvent.ExecutorId), itemJson, null);

                var item = AddItem(editEvent, viewModel, timeline, itemType, itemJson);
                if (item == null) return;
                RenderReadiness.MarkPresent(editEvent.ItemId);

                VoiceSynthesizer.Request(item);

                var pendingFiles = MediaFileResolver.GetMissingFileNames(editEvent.MediaFileNames, tachieBaseDirectory);
                if (canWait && pendingFiles.Count > 0)
                {
                    TransferWaiter.WhenFilesReady(viewModel, pendingFiles, () => MissingFiles.Fill(item));
                }
            }
            catch (Exception ex)
            {
                RenderReadiness.MarkMissing(editEvent.ItemId, editEvent.TimelineIndex);
                KeepUnloadable(editEvent, timeline);
                if (ItemJsonSanitizer.GetMissingPluginName(ex) is { } pluginName)
                {
                    ErrorNotifier.NotifyList(
                        ResourceAvailabilityChecker.MissingHereTitle,
                        string.Format(Texts.PeerPluginMissingLead, viewModel.GetUserName(editEvent.ExecutorId)),
                        ErrorNotifier.Quote(pluginName),
                        Texts.ItemNeedsPluginNote);
                    return;
                }

                ErrorNotifier.NotifyOnce(
                    Texts.ItemAddFailedTitle,
                    string.Format(Texts.ItemAddFailedDetail, editEvent.ItemTypeName, ex.Message));
            }
        }

        private static void KeepUnloadable(ItemAddedEvent editEvent, Timeline timeline)
        {
            if (timeline.Items.Any(existing => ItemIdManager.GetOrCreateId(existing) == editEvent.ItemId)) return;
            UnloadableItem.Place(timeline, editEvent.ItemId, editEvent.ItemTypeName, editEvent.ItemJson, editEvent.MediaFileNames, editEvent.Frame, editEvent.Layer);
        }

        private static OnlineItem ToOnlineItem(ItemAddedEvent editEvent) => new()
        {
            ItemId = editEvent.ItemId,
            ItemTypeName = editEvent.ItemTypeName,
            ItemJson = editEvent.ItemJson,
            MediaFileNames = editEvent.MediaFileNames?.ToList(),
            Frame = editEvent.Frame,
            Layer = editEvent.Layer
        };

        private static IItem? AddItem(ItemAddedEvent editEvent, MultiUserEditViewModel viewModel, Timeline timeline, Type itemType, string itemJson)
        {
            if (Newtonsoft.Json.JsonConvert.DeserializeObject(itemJson, itemType, ItemSerializerOptions.Default) is not IItem item)
                return null;

            MissingFiles.Note(item, editEvent.ItemJson, itemJson, editEvent.MediaFileNames);
            CharacterResolver.TryResolveCharacter(item);

            ItemIdManager.RegisterId(item, editEvent.ItemId);

            if (!timeline.TryAddItems([item], editEvent.Frame, editEvent.Layer, false))
            {
                ErrorNotifier.NotifyOnce(
                    Texts.ItemAddFailedTitle,
                    string.Format(Texts.NoRoomOnLayer, editEvent.Layer + 1));
                return null;
            }

            return item;
        }
    }
}
