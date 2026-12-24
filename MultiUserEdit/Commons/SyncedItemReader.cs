using MultiUserEdit.Commons.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal sealed class SyncedItemReader
    {
        private const int BatchSize = 32;
        private const int MaxParallel = 4;

        public sealed record PreparedItem(string? CharacterName, JObject? Root);

        private readonly List<OnlineItem> items;
        private readonly Queue<Task<PreparedItem?[]>> batches = new();
        private PreparedItem?[] current = [];
        private int queued;
        private int position = BatchSize;

        public SyncedItemReader(IEnumerable<OnlineItem> items)
        {
            this.items = [.. items];
            QueueNext();
            QueueNext();
        }

        public async Task<PreparedItem?> NextAsync()
        {
            if (position >= BatchSize)
            {
                current = await batches.Dequeue();
                position = 0;
                QueueNext();
            }

            var prepared = current[position];
            current[position++] = null;
            return prepared;
        }

        public static PreparedItem? Prepare(OnlineItem item)
        {
            if (item.MediaFileNames is not { Count: > 0 } && TryScan(item.ItemJson, out var characterName)) return new PreparedItem(characterName, null);

            try
            {
                using var reader = new JsonTextReader(new StringReader(item.ItemJson)) { DateParseHandling = DateParseHandling.None };
                var root = JObject.Load(reader);
                ItemJsonSanitizer.RemoveUnknownEnumValues(root);
                LocalMediaGuard.StripVoiceCache(root);
                return new PreparedItem(MediaFileResolver.GetCharacterName(root), root);
            }
            catch
            {
                return null;
            }
        }

        public static IItem? Read(PreparedItem prepared, OnlineItem item, Type itemType)
        {
            if (prepared.Root == null) return JsonConvert.DeserializeObject(item.ItemJson, itemType, ItemSerializerOptions.Default) as IItem;

            var hasRemoved = MediaFileResolver.ResolveFileReferences(prepared.Root, itemType, item.MediaFileNames);
            using var reader = new JTokenReader(prepared.Root);
            var result = Newtonsoft.Json.JsonSerializer.CreateDefault(ItemSerializerOptions.Default).Deserialize(reader, itemType) as IItem;
            if (hasRemoved && result != null) MissingFiles.Note(result, item.ItemJson, prepared.Root.ToString(Formatting.None), item.MediaFileNames);
            return result;
        }

        private static bool TryScan(string itemJson, out string? characterName)
        {
            characterName = null;
            var owners = new Stack<(string? TypeName, bool HasProperties)>();
            var property = string.Empty;

            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(itemJson), new JsonReaderOptions { MaxDepth = 512 });
                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartObject:
                            owners.Push((null, false));
                            break;

                        case JsonTokenType.EndObject:
                            owners.Pop();
                            break;

                        case JsonTokenType.PropertyName:
                            property = reader.GetString() ?? string.Empty;
                            if (property == LocalMediaGuard.VoiceCacheProperty) return false;

                            var owner = owners.Pop();
                            if (property == ItemJsonSanitizer.TypeProperty)
                            {
                                if (owner.HasProperties || !reader.Read() || reader.TokenType != JsonTokenType.String) return false;
                                owner.TypeName = reader.GetString();
                            }
                            owners.Push((owner.TypeName, true));
                            break;

                        case JsonTokenType.String when reader.HasValueSequence || reader.ValueSpan.Length > 0:
                            var value = reader.GetString() ?? string.Empty;
                            if (MediaFileResolver.NeedsResolving(property, value)) return false;
                            if (owners.Count == 1 && property == MediaFileResolver.CharacterNameProperty) characterName = value;
                            break;

                        case JsonTokenType.Number when owners.TryPeek(out var holder) && holder.TypeName != null && reader.TryGetInt64(out var number):
                            if (ItemJsonSanitizer.IsUnknownEnumValue(holder.TypeName, property, number)) return false;
                            break;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private void QueueNext()
        {
            if (queued >= items.Count) return;

            var start = queued;
            var count = Math.Min(BatchSize, items.Count - start);
            queued += count;
            batches.Enqueue(Task.Run(() =>
            {
                var prepared = new PreparedItem?[count];
                Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel }, index => prepared[index] = Prepare(items[start + index]));
                return prepared;
            }));
        }
    }
}
