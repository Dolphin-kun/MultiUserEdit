using MultiUserEdit.Commons.Events;
using MultiUserEdit.Commons.Models;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal sealed class WaitingItems
    {
        private sealed class Entry(OnlineItem item, Guid sceneId)
        {
            public OnlineItem Item { get; } = item;
            public Guid SceneId { get; } = sceneId;
            public List<EditEvent> Edits { get; } = [];
            public bool IsReplaced { get; set; }
        }

        private readonly Dictionary<Guid, Entry> entries = [];

        public void Clear()
        {
            foreach (var itemId in entries.Keys.ToList()) Forget(itemId);
        }

        public void ForgetScene(Guid sceneId)
        {
            foreach (var itemId in entries.Where(entry => entry.Value.SceneId == sceneId).Select(entry => entry.Key).ToList()) Forget(itemId);
        }

        public List<OnlineItem> InScene(Guid sceneId) =>
            [.. entries.Values
                .Where(entry => entry.SceneId == sceneId && !entry.Edits.Any(edit => edit is ItemRemovedEvent))
                .Select(WithEdits)];

        private static OnlineItem WithEdits(Entry entry)
        {
            var item = new OnlineItem
            {
                ItemId = entry.Item.ItemId,
                ItemTypeName = entry.Item.ItemTypeName,
                ItemJson = entry.Item.ItemJson,
                MediaFileNames = entry.Item.MediaFileNames,
                Frame = entry.Item.Frame,
                Layer = entry.Item.Layer
            };

            foreach (var edit in entry.Edits)
            {
                switch (edit)
                {
                    case ItemUpdatedEvent updated:
                        item.ItemJson = UnloadableItem.ApplyPatch(item.ItemJson, updated.ItemJson);
                        item.MediaFileNames = UnloadableItem.MergeNames(item.MediaFileNames, updated.MediaFileNames);
                        break;
                    case ItemMovedEvent moved:
                        item.Frame = moved.Frame;
                        item.Layer = moved.Layer;
                        item.ItemJson = UnloadableItem.ApplyPatch(item.ItemJson, new JObject
                        {
                            [nameof(IItem.Frame)] = moved.Frame,
                            [nameof(IItem.Layer)] = moved.Layer,
                            [nameof(IItem.Length)] = moved.Length
                        }.ToString(Newtonsoft.Json.Formatting.None));
                        break;
                }
            }
            return item;
        }

        public bool HasCharacter(string characterName) =>
            entries.Values.Any(entry =>
                !entry.Edits.Any(edit => edit is ItemRemovedEvent) &&
                MediaFileResolver.GetCharacterNameFromJson(entry.Item.ItemJson) == characterName);

        public Action Wait(OnlineItem item, Guid sceneId, Action place, Action<EditEvent> apply)
        {
            var itemId = item.ItemId;
            Forget(itemId);
            var entry = new Entry(item, sceneId);
            entries[itemId] = entry;

            return () =>
            {
                if (entry.IsReplaced) return;
                entries.Remove(itemId);

                if (entry.Edits.Any(edit => edit is ItemRemovedEvent)) return;

                place();

                if (entries.TryGetValue(itemId, out var next))
                {
                    next.Edits.InsertRange(0, entry.Edits);
                    return;
                }

                foreach (var edit in entry.Edits) apply(edit);
            };
        }

        public bool Hold(EditEvent editEvent)
        {
            if (entries.Count == 0) return false;

            switch (editEvent)
            {
                case ItemAddedEvent added:
                    Forget(added.ItemId);
                    return false;
                case ItemUpdatedEvent updated:
                    return Keep(updated.ItemId, updated);
                case ItemMovedEvent moved:
                    return Keep(moved.ItemId, moved);
                case ItemRemovedEvent removed:
                    return Keep(removed.ItemId, removed);
                default:
                    return false;
            }
        }

        private bool Keep(Guid itemId, EditEvent editEvent)
        {
            if (!entries.TryGetValue(itemId, out var entry)) return false;

            entry.Edits.Add(editEvent);
            return true;
        }

        private void Forget(Guid itemId)
        {
            if (entries.Remove(itemId, out var entry)) entry.IsReplaced = true;
        }
    }
}
