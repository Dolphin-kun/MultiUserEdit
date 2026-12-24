using MultiUserEdit.Commons.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal static class ProjectComparer
    {
        private const int SliceMilliseconds = 30;

        private static readonly string[] IgnoredProperties =
            ["Frame", "Layer", "Group", "VoiceCache", "Pronounce", "LipSyncFrames", "LipSyncSourceFileStamp", "VoiceLength"];

        public static string Serialize(IItem item) => JsonConvert.SerializeObject(item, ItemSerializerOptions.Default);

        public static string Serialize(IItem item, ProjectState project) => MoveScenes(Serialize(item), project.SceneIds);

        private static string MoveScenes(string json, IReadOnlyDictionary<Guid, Guid> sceneIds) =>
            sceneIds.Aggregate(json, (text, pair) => text.Replace(pair.Key.ToString(), pair.Value.ToString()));

        public static void MoveScenes(ProjectState state, IReadOnlyDictionary<Guid, Guid> sceneIds)
        {
            state.SceneIds = sceneIds;
            foreach (var scene in state.Scenes) scene.Id = sceneIds.GetValueOrDefault(scene.Id, scene.Id);
            foreach (var item in state.Items)
            {
                item.SceneId = sceneIds.GetValueOrDefault(item.SceneId, item.SceneId);
                if (item.Text != null) item.Text = MoveScenes(item.Text, sceneIds);
            }
        }

        public static ProjectState Capture(IEnumerable<Timeline> timelines)
        {
            var state = new ProjectState();
            foreach (var timeline in timelines)
            {
                state.Scenes.Add(ToState(timeline));
                foreach (var item in timeline.Items) state.Items.Add(ToState(timeline, item));
            }
            return state;
        }

        public static async Task<ProjectState> CaptureInSlicesAsync(IReadOnlyList<Timeline> timelines)
        {
            var state = new ProjectState();
            var slice = Stopwatch.StartNew();
            foreach (var timeline in timelines)
            {
                state.Scenes.Add(ToState(timeline));
                foreach (var item in timeline.Items.ToList())
                {
                    state.Items.Add(ToState(timeline, item));
                    if (slice.ElapsedMilliseconds < SliceMilliseconds) continue;

                    await Dispatcher.Yield(DispatcherPriority.Background);
                    slice.Restart();
                }
            }
            return state;
        }

        public static List<ItemState> Capture(IEnumerable<(Timeline Timeline, IItem Item)> items)
        {
            var state = new ProjectState { Items = [.. items.Select(entry => ToState(entry.Timeline, entry.Item))] };
            ComputeDigests(state);
            return state.Items;
        }

        private static SceneState ToState(Timeline timeline)
        {
            var scene = new SceneState { Id = timeline.ID, Name = timeline.Name, VideoInfo = timeline.VideoInfo };
            scene.Layers.CopyFrom(timeline.LayerSettings);
            return scene;
        }

        private static ItemState ToState(Timeline timeline, IItem item)
        {
            string? text = null;
            if (item is not UnloadableItem)
            {
                try
                {
                    text = Serialize(item);
                }
                catch (JsonException)
                {
                }
            }

            return new ItemState
            {
                SceneId = timeline.ID,
                Id = ItemIdManager.GetOrCreateId(item),
                TypeName = ItemTypeResolver.GetTypeName(item),
                Frame = item.Frame,
                Layer = item.Layer,
                Text = text,
                Item = item
            };
        }

        public static void ComputeDigests(ProjectState state)
        {
            Parallel.ForEach(state.Items.Where(item => item.Text != null), item =>
            {
                var json = JObject.Parse(item.Text!);
                foreach (var name in IgnoredProperties) json.Remove(name);
                foreach (var property in json.Descendants().OfType<JProperty>().ToList())
                {
                    if (property.Value.Type == JTokenType.String
                        && MediaFileResolver.IsFilePathProperty(property.Name)
                        && (string?)property.Value is { Length: > 0 } path)
                        property.Value = Path.GetFileName(path);
                }

                item.Text = json.ToString(Formatting.None);
                item.ContentDigest = Hash(item.Text);
                item.Digest = Hash($"{item.Frame}|{item.Layer}|{item.ContentDigest}");
            });
        }

        public static void KeepDigestsOnly(ProjectState state)
        {
            ComputeDigests(state);
            foreach (var item in state.Items)
            {
                item.Text = null;
                item.Item = null;
            }
        }

        public static ProjectState? ReadFile(string path)
        {
            if (YukkuriMovieMaker.Json.Json.Load<Project>(path) is not { } project) return null;
            project.ReplaceFilePath(path);
            return Capture(project.Timelines);
        }

        public static ProjectState? ReadFile(string path, IReadOnlyList<(Guid SceneId, List<IItem> Items)> open)
        {
            if (ReadFile(path) is not { } saved) return null;

            var items = open.SelectMany(scene => scene.Items.Select(item => (scene.SceneId, Item: item))).ToList();
            if (items.Count != saved.Items.Count) return null;

            var state = new ProjectState { Scenes = saved.Scenes };
            for (var index = 0; index < items.Count; index++)
            {
                var written = saved.Items[index];
                var (sceneId, item) = items[index];
                if (written.SceneId != sceneId || written.TypeName != ItemTypeResolver.GetTypeName(item)) return null;

                state.Items.Add(new ItemState
                {
                    SceneId = sceneId,
                    Id = ItemIdManager.GetOrCreateId(item),
                    TypeName = written.TypeName,
                    Frame = written.Frame,
                    Layer = written.Layer,
                    Text = written.Text
                });
            }
            return state;
        }

        private static string Hash(string text) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

        public static List<ProjectDifference> Compare(ProjectState mine, ProjectState? common, ProjectState room)
        {
            var result = new List<ProjectDifference>();

            if (common == null) CompareDirectly();
            else CompareWithCommon(common);

            var scenes = room.Scenes.Concat(mine.Scenes).Select(scene => scene.Id).ToList();
            return [.. result
                .OrderBy(difference => scenes.IndexOf(difference.SceneId))
                .ThenBy(difference => difference.Shown.Frame)];

            void CompareDirectly()
            {
                var moved = mine.SceneIds.Values.ToHashSet();
                var mineItems = mine.Items.ToLookup(item => moved.Contains(item.SceneId));
                var roomItems = room.Items.ToLookup(item => moved.Contains(item.SceneId));
                var pairs = Match([.. mineItems[false]], [.. roomItems[false]], exactOnly: false);
                foreach (var (item, other) in Match([.. mineItems[true]], [.. roomItems[true]], exactOnly: true)) pairs.Add(item, other);

                foreach (var item in mine.Items)
                {
                    if (!pairs.TryGetValue(item, out var other)) Add(item, null, true, false);
                    else if (item.Digest != other.Digest) Add(item, other, true, false);
                }

                var matched = pairs.Values.ToHashSet();
                foreach (var item in room.Items.Where(item => !matched.Contains(item))) Add(null, item, true, false);
            }

            void CompareWithCommon(ProjectState origin)
            {
                var mineByOrigin = Match(mine.Items, origin.Items, exactOnly: false).ToDictionary(pair => pair.Value, pair => pair.Key);
                var roomById = room.Items.ToDictionary(item => item.Id);

                foreach (var before in origin.Items)
                {
                    var own = mineByOrigin.GetValueOrDefault(before);
                    var other = roomById.GetValueOrDefault(before.Id);
                    if (own == null && other == null) continue;
                    if (own?.Digest == before.Digest || own?.Digest == other?.Digest) continue;

                    Add(own, other, other?.Digest != before.Digest, true);
                }

                var handled = mineByOrigin.Values.ToHashSet();
                var addedByMe = mine.Items.Where(item => !handled.Contains(item)).ToList();
                var both = MatchAdded(addedByMe, origin, room);
                foreach (var item in addedByMe)
                {
                    if (!both.TryGetValue(item, out var other)) Add(item, null, false, true);
                    else if (item.Digest != other.Digest) Add(item, other, true, true);
                }
            }

            void Add(ItemState? own, ItemState? other, bool isConflict, bool hasBase)
            {
                if (own is { IsReadable: false } || other is { IsReadable: false }) return;
                result.Add(new ProjectDifference(own, other, isConflict, hasBase));
            }
        }

        public static ProjectState ToCommon(ProjectState mine, ProjectState? common, ProjectState room, IReadOnlyDictionary<ItemState, Guid> added)
        {
            var partners = Match(mine.Items, (common ?? room).Items, exactOnly: false);
            if (common != null)
            {
                foreach (var (item, other) in MatchAdded([.. mine.Items.Where(item => !partners.ContainsKey(item))], common, room))
                    partners.Add(item, other);
            }

            return new ProjectState
            {
                ProjectPath = mine.ProjectPath,
                FileTime = mine.FileTime,
                Scenes = mine.Scenes,
                Items = [.. mine.Items.Select(item => new ItemState
                {
                    SceneId = item.SceneId,
                    Id = added.TryGetValue(item, out var id) ? id : partners.TryGetValue(item, out var partner) ? partner.Id : item.Id,
                    TypeName = item.TypeName,
                    Frame = item.Frame,
                    Layer = item.Layer,
                    Digest = item.Digest,
                    ContentDigest = item.ContentDigest
                })]
            };
        }

        private static Dictionary<ItemState, ItemState> MatchAdded(IReadOnlyList<ItemState> addedByMe, ProjectState origin, ProjectState room)
        {
            var known = origin.Items.Select(item => item.Id).ToHashSet();
            return Match(addedByMe, [.. room.Items.Where(item => !known.Contains(item.Id))], exactOnly: true);
        }

        private static Dictionary<ItemState, ItemState> Match(IReadOnlyList<ItemState> left, IReadOnlyList<ItemState> right, bool exactOnly)
        {
            var pairs = new Dictionary<ItemState, ItemState>();
            var remainingLeft = left.ToList();
            var remainingRight = right.ToList();

            Pass(item => item.Id, false);
            Pass(item => item.IsReadable ? (item.SceneId, item.TypeName, item.Digest) : null, false);
            if (exactOnly) return pairs;

            Pass(item => item.IsReadable ? (item.SceneId, item.TypeName, item.ContentDigest) : null, true);
            Pass(item => (item.SceneId, item.TypeName, item.Frame, item.Layer), false);
            Pass(item => item.IsReadable ? (item.SceneId, item.TypeName, item.ContentDigest) : null, false);
            return pairs;

            void Pass(Func<ItemState, object?> keyOf, bool uniqueOnly)
            {
                var candidates = remainingRight
                    .Select(item => (Key: keyOf(item), Item: item))
                    .Where(entry => entry.Key != null)
                    .GroupBy(entry => entry.Key!, entry => entry.Item)
                    .ToDictionary(group => group.Key, group => new Queue<ItemState>(group));

                foreach (var group in remainingLeft.Select(item => (Key: keyOf(item), Item: item)).Where(entry => entry.Key != null).GroupBy(entry => entry.Key!, entry => entry.Item))
                {
                    if (!candidates.TryGetValue(group.Key, out var queue)) continue;
                    if (uniqueOnly && (queue.Count > 1 || group.Skip(1).Any())) continue;

                    foreach (var item in group)
                    {
                        if (!queue.TryDequeue(out var partner)) break;
                        pairs[item] = partner;
                    }
                }

                var used = pairs.Values.ToHashSet();
                remainingLeft.RemoveAll(pairs.ContainsKey);
                remainingRight.RemoveAll(used.Contains);
            }
        }
    }
}
