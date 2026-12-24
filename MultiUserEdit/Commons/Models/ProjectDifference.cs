using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons.Models
{
    internal enum DifferenceKind
    {
        Changed,
        OnlyMine,
        OnlyRoom,
    }

    internal sealed class ProjectDifference(ItemState? mine, ItemState? room, bool isConflict, bool hasBase) : Bindable, IMergeChoice
    {
        private const int MaxTextLength = 200;
        private const int MaxTitleLength = 60;

        private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, JObject>> schemas = new();

        public ItemState? Mine { get; } = mine;
        public ItemState? Room { get; } = room;
        public bool IsConflict { get; } = isConflict && hasBase;

        public DifferenceKind Kind => Mine == null ? DifferenceKind.OnlyRoom : Room == null ? DifferenceKind.OnlyMine : DifferenceKind.Changed;

        public ItemState Shown => (Mine ?? Room)!;

        public Guid SceneId => Shown.SceneId;

        public string Title { get; } = Describe((mine ?? room)!.Item);

        private bool canUseMine = true;
        public bool CanUseMine
        {
            get => canUseMine;
            set
            {
                canUseMine = value;
                if (!value) Choose(false);
            }
        }

        public string? BlockedText => CanUseMine ? null : Texts.MergeNotAllowed;

        private bool useMine = hasBase && !isConflict;
        public bool UseMine => rows is { Count: > 0 } ? rows.Any(row => row.UseMine) : useMine;
        public bool UseRoom => rows is { Count: > 0 } ? rows.Any(row => row.UseRoom) : !useMine;
        public bool IsPartial => UseMine && UseRoom;

        private IReadOnlyList<PropertyDifference>? rows;
        public IReadOnlyList<PropertyDifference> Rows
        {
            get
            {
                if (rows != null) return rows;

                rows = BuildRows();
                foreach (var row in rows) row.PropertyChanged += (_, _) => NotifyChoice();
                return rows;
            }
        }

        public void Choose(bool mine)
        {
            useMine = mine && CanUseMine;
            foreach (var row in rows ?? []) row.Choose(useMine);
            NotifyChoice();
        }

        public void CopyChoice(ProjectDifference other)
        {
            Choose(other.UseMine);
            if (!other.IsPartial) return;
            foreach (var (row, previous) in Rows.Zip(other.Rows)) row.Choose(previous.UseMine);
        }

        private void NotifyChoice()
        {
            OnPropertyChanged(nameof(UseMine));
            OnPropertyChanged(nameof(UseRoom));
        }

        private static string Describe(IItem? item)
        {
            if (item == null) return string.Empty;

            return Shorten(string.IsNullOrWhiteSpace(item.Description) ? item.Label : item.Description, MaxTitleLength);
        }

        private static string Shorten(string text, int length)
        {
            var line = text.ReplaceLineEndings(" ").Trim();
            return line.Length <= length ? line : line[..length] + "…";
        }

        private List<PropertyDifference> BuildRows()
        {
            var result = new List<PropertyDifference>();
            if (Mine?.Text is not { } mineText || Room?.Text is not { } roomText)
            {
                Add(string.Empty, Texts.MergeItem,
                    Mine == null ? Texts.MergeNone : Describe(Mine.Item),
                    Room == null ? Texts.MergeNone : Describe(Room.Item));
                return result;
            }

            var mineJson = JObject.Parse(mineText);
            var roomJson = JObject.Parse(roomText);
            var schema = schemas.GetOrAdd(Mine.TypeName, ReadSchema);
            if (Mine.Frame != Room.Frame) Add("Frame", LabelOf(schema, "Frame"), Mine.Frame.ToString(), Room.Frame.ToString());
            if (Mine.Layer != Room.Layer) Add("Layer", LabelOf(schema, "Layer"), Mine.Layer.ToString(), Room.Layer.ToString());

            foreach (var name in mineJson.Properties().Concat(roomJson.Properties()).Select(property => property.Name).Distinct())
            {
                var left = mineJson[name];
                var right = roomJson[name];
                if (JToken.DeepEquals(left, right)) continue;

                var options = schema.TryGetValue(name, out var entry) ? entry["options"] as JArray : null;
                var leftText = ToText(left, options);
                var rightText = ToText(right, options);
                if (leftText == rightText) rightText = Texts.MergeContentDiffers;
                Add(name, LabelOf(schema, name), leftText, rightText);
            }
            return result;

            void Add(string key, string name, string mine, string room) =>
                result.Add(new PropertyDifference(key, name, mine, room, useMine, CanUseMine));
        }

        private static IReadOnlyDictionary<string, JObject> ReadSchema(string typeName) =>
            JsonConvert.DeserializeObject<List<JObject>>(WebAssistService.BuildSchema(typeName))!
                .DistinctBy(entry => (string)entry["name"]!)
                .ToDictionary(entry => (string)entry["name"]!);

        private static string LabelOf(IReadOnlyDictionary<string, JObject> schema, string name) =>
            schema.TryGetValue(name, out var entry) && (string?)entry["label"] is { Length: > 0 } label ? label : name;

        private static JToken? Unwrap(JToken? token) => token is JObject && token["$values"] is JArray list ? list : token;

        private static string ToText(JToken? token, JArray? options)
        {
            switch (Unwrap(token))
            {
                case null or { Type: JTokenType.Null }:
                    return Texts.MergeNone;

                case JObject animation when Unwrap(animation["Values"]) is JArray { Count: > 0 } values && values.All(value => value is JObject && value["Value"] != null):
                    return string.Join(" → ", values.Select(value => value["Value"]!.ToString()));

                case JArray array:
                    return string.Format(Texts.MergeCount, array.Count);

                case JObject:
                    return Texts.MergeDetails;

                case { Type: JTokenType.Boolean } value:
                    return (bool)value ? Texts.MergeOn : Texts.MergeOff;

                case var other:
                    var text = other.ToString();
                    var option = options?.FirstOrDefault(entry => (string?)entry["value"] == text);
                    return option != null ? (string)option["label"]! : text.Length == 0 ? Texts.MergeNone : Shorten(text, MaxTextLength);
            }
        }
    }
}
