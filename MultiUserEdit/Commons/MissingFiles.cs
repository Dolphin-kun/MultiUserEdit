using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal static class MissingFiles
    {
        private sealed record Reference(string OwnerPath, string? OwnerType, string Property, string Name, string Placed);

        private static readonly ConditionalWeakTable<IItem, List<Reference>> table = [];

        public static void Note(IItem item, string receivedJson, string appliedJson, IReadOnlyList<string>? mediaFileNames)
        {
            var received = JObject.Parse(receivedJson);
            var references = table.TryGetValue(item, out var known)
                ? known.Where(reference => received[TopProperty(reference)] == null).ToList()
                : [];

            var applied = JObject.Parse(appliedJson);
            JObject? placed = null;
            foreach (var property in MediaFileResolver.FindFileReferences(received, mediaFileNames))
            {
                if ((string?)property.Value is not { } name || !Path.HasExtension(name)) continue;

                var owner = (JObject)property.Parent!;
                if (!string.IsNullOrEmpty(ReadText(Find(applied, owner.Path), property.Name))) continue;

                placed ??= Serialize(item);
                var placedPath = ReadText(Find(placed, owner.Path), property.Name);
                if (File.Exists(placedPath) && FileNameOf(placedPath) == FileNameOf(name)) continue;

                references.Add(new Reference(owner.Path, TypeOf(owner), property.Name, name, FileNameOf(placedPath)));
            }

            table.Remove(item);
            if (references.Count > 0) table.Add(item, references);
        }

        public static List<(string Name, string Placed)> Restore(IItem item, JObject json)
        {
            var restored = new List<(string Name, string Placed)>();
            if (!table.TryGetValue(item, out var references)) return restored;

            foreach (var reference in references)
            {
                if (FindUnchanged(json, reference) is not { } owner) continue;

                owner[reference.Property] = reference.Name;
                restored.Add((reference.Name, reference.Placed));
            }
            return restored;
        }

        public static void Fill(IItem item)
        {
            if (!table.TryGetValue(item, out var references)) return;

            var baseDirectory = TachieFileResolver.GetBaseDirectory(item);
            var current = Serialize(item);
            var filled = new JObject();
            foreach (var reference in references.ToList())
            {
                if (MediaFileResolver.FindLocalFile(reference.Name, baseDirectory) is not { } path) continue;

                references.Remove(reference);
                if (FindUnchanged(current, reference) is not { } owner) continue;

                owner[reference.Property] = path;
                filled[TopProperty(reference)] = current[TopProperty(reference)]!.DeepClone();
            }

            if (filled.Count > 0) JsonConvert.PopulateObject(filled.ToString(Formatting.None), item, ItemSerializerOptions.Default);
        }

        private static JObject Serialize(IItem item) => JObject.Parse(JsonConvert.SerializeObject(item, ItemSerializerOptions.Default));

        private static JObject? FindUnchanged(JObject root, Reference reference) =>
            Find(root, reference.OwnerPath) is { } owner
            && TypeOf(owner) == reference.OwnerType
            && FileNameOf(ReadText(owner, reference.Property)) == reference.Placed
                ? owner
                : null;

        private static JObject? Find(JObject root, string path) => (path.Length == 0 ? root : root.SelectToken(path)) as JObject;

        private static string? TypeOf(JObject owner) => (string?)owner[ItemJsonSanitizer.TypeProperty];

        private static string? ReadText(JObject? owner, string property) =>
            owner?[property] is JValue { Type: JTokenType.String } value ? (string?)value : null;

        private static string FileNameOf(string? path) => Path.GetFileName(path) ?? string.Empty;

        private static string TopProperty(Reference reference) =>
            reference.OwnerPath.Length == 0 ? reference.Property : reference.OwnerPath.Split('.', '[')[0];
    }
}
