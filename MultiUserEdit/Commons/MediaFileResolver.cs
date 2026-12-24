using Newtonsoft.Json.Linq;
using System.IO;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal readonly record struct SharedFile(string FullPath, string Name, bool ShouldTransfer = true);

    internal static class MediaFileResolver
    {
        internal static readonly string[] PropertyNames = ["FilePath", "PsdPath", "ImagePath", "TachiEPath", "PsdFilePath", "ImageFilePath", "SourcePath", "EnableLayersFilePath", "Directory", "File", "Path"];

        private static readonly HashSet<string> PathPropertyNames = new(PropertyNames, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> TextPropertyNames = new(StringComparer.Ordinal) { "Text", "Serif", "Hatsuon", "Remark" };

        internal static bool IsFilePathProperty(string propertyName) => PathPropertyNames.Contains(propertyName);

        [ThreadStatic]
        private static string? serializationBaseDirectory;
        [ThreadStatic]
        private static string? serializationCharacterName;

        public static string ToPortableName(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return filePath;

            return TachieFileResolver.ToPortableName(serializationBaseDirectory, serializationCharacterName, filePath)
                ?? ToAwaitedName(filePath)
                ?? Path.GetFileName(filePath);
        }

        private static string? ToAwaitedName(string filePath) =>
            IsReceivedCopy(filePath) && !File.Exists(filePath)
                ? Path.GetRelativePath(FileTransferManager.GetSaveDirectory(), filePath).Replace(Path.DirectorySeparatorChar, '/')
                : null;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Path, long Length, string Name)> localOriginals =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> allowedOriginals =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ambiguousNames =
            new(StringComparer.OrdinalIgnoreCase);

        private static string OriginalKey(string name) => TachieFileResolver.ToLocalSeparators(name.Trim());

        internal static event Action<string, string>? OriginalNoted;

        internal static void NoteLocalOriginal(string name, string fullPath)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(fullPath)) return;
            if (IsReceivedCopy(fullPath)) return;

            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists) return;

                var key = OriginalKey(name);
                var known = localOriginals.TryGetValue(key, out var existing) && string.Equals(existing.Path, fullPath, StringComparison.OrdinalIgnoreCase);
                localOriginals[key] = (fullPath, info.Length, name);
                if (!known && allowedOriginals.ContainsKey(fullPath)) OriginalNoted?.Invoke(name, fullPath);
            }
            catch
            {
            }
        }

        internal static void SetOriginalAllowed(string fullPath, bool allowed)
        {
            if (!allowed)
            {
                allowedOriginals.TryRemove(fullPath, out _);
                return;
            }

            if (!allowedOriginals.TryAdd(fullPath, 0)) return;
            foreach (var pair in localOriginals.Where(pair => string.Equals(pair.Value.Path, fullPath, StringComparison.OrdinalIgnoreCase)).ToList())
                OriginalNoted?.Invoke(pair.Value.Name, fullPath);
        }

        internal static void NoteRemoteFile(string name, long length)
        {
            if (string.IsNullOrEmpty(name)) return;

            var key = OriginalKey(name);
            if (localOriginals.TryGetValue(key, out var own) && own.Length != length) ambiguousNames.TryAdd(key, 0);
        }

        internal static string? ResolveLocalOriginal(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            var key = OriginalKey(name);
            if (ambiguousNames.ContainsKey(key)) return null;

            return localOriginals.TryGetValue(key, out var own) && allowedOriginals.ContainsKey(own.Path) && File.Exists(own.Path) ? own.Path : null;
        }

        private static bool HasSameLength(string left, string right)
        {
            try
            {
                return new FileInfo(left).Length == new FileInfo(right).Length;
            }
            catch
            {
                return false;
            }
        }

        private static bool LooksLikeFilePath(string value) =>
            value.IndexOfAny(['\\', '/']) >= 0 || Path.HasExtension(value);

        internal static bool IsReceivedCopy(string path)
        {
            try
            {
                var shared = FileTransferManager.GetSaveDirectory();
                if (string.IsNullOrEmpty(shared)) return false;
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shared)) + Path.DirectorySeparatorChar;
                return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static string ResolveLocalTempPath(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;

            var relative = TachieFileResolver.IsSafeRelativePath(name)
                ? TachieFileResolver.ToLocalSeparators(name)
                : Path.GetFileName(name);

            return Path.Combine(FileTransferManager.GetSaveDirectory(), relative);
        }

        public static string? FindLocalFile(string name, string? tachieBaseDirectory)
        {
            if (TachieFileResolver.ResolveLocalPath(tachieBaseDirectory, name) is { } characterPath) return characterPath;

            var receivedPath = ResolveLocalTempPath(name);
            var ownPath = ResolveLocalOriginal(name);
            if (ownPath != null && (!File.Exists(receivedPath) || HasSameLength(ownPath, receivedPath))) return ownPath;

            return File.Exists(receivedPath) ? receivedPath : null;
        }

        public static bool RequiresRealMediaContainer(IItem item) => item is VideoItem or AudioItem;

        public static bool RequiresRealMediaContainer(Type itemType) =>
            typeof(VideoItem).IsAssignableFrom(itemType) || typeof(AudioItem).IsAssignableFrom(itemType);

        public static IReadOnlyList<string> GetMissingFileNames(IReadOnlyList<string>? mediaFileNames, string? tachieBaseDirectory = null)
        {
            if (mediaFileNames == null || mediaFileNames.Count == 0) return [];

            return [.. mediaFileNames
                .Where(name => !string.IsNullOrEmpty(name)
                            && TachieFileResolver.ResolveLocalPath(tachieBaseDirectory, name) == null
                            && ResolveLocalOriginal(name) == null
                            && !File.Exists(ResolveLocalTempPath(name))
                            && IsReceivable(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        private static bool IsReceivable(string name)
        {
            if (Settings.MultiUserEditSettings.Default.IsExtensionAllowed(name)) return true;

            ErrorNotifier.NotifyList(
                Texts.ReceiveFailedTitle,
                Texts.ReceiveExtensionBlocked,
                ErrorNotifier.Quote(Path.GetFileName(name)),
                Texts.AllowInSettingsNote);

            return false;
        }

        public static IReadOnlyList<string> GetMissingFileNames(IReadOnlyList<string>? mediaFileNames, Type itemType, string? tachieBaseDirectory = null) =>
            RequiresRealMediaContainer(itemType) ? [] : GetMissingFileNames(mediaFileNames, tachieBaseDirectory);

        public static IReadOnlyList<string> GetReferencedPaths(IItem item)
        {
            var paths = new List<string>();

            if (item is IFileItem fileItem)
                paths.AddRange(fileItem.GetFiles().Where(f => !string.IsNullOrEmpty(f)));
            else if (GetFilePath(item) is { Length: > 0 } legacyPath)
                paths.Add(legacyPath);

            return [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        public static IReadOnlyList<string> GetFilePaths(IItem item)
        {
            return [.. GetReferencedPaths(item).Where(File.Exists)];
        }

        public static IReadOnlyList<string> GetTransferableFilePaths(IItem item)
        {
            return [.. GetFilePaths(item).Where(fp => ShouldTransfer(item, fp))];
        }

        private static bool ShouldTransfer(IItem item, string filePath) =>
            CharacterResolver.GetCharacter(item) == null ||
            !Path.GetExtension(filePath).Equals(".psd", StringComparison.OrdinalIgnoreCase);

        public static string ResolveJsonFileReferences(string itemJson, IItem item, IReadOnlyList<string>? mediaFileNames) =>
            ResolveJsonFileReferences(itemJson, RequiresRealMediaContainer(item), mediaFileNames, TachieFileResolver.GetBaseDirectory(item));

        public static string ResolveJsonFileReferences(string itemJson, Type itemType, IReadOnlyList<string>? mediaFileNames) =>
            ResolveJsonFileReferences(itemJson, itemType, mediaFileNames, GetTachieBaseDirectoryFromJson(itemJson));

        public static string ResolveJsonFileReferences(string itemJson, Type itemType, IReadOnlyList<string>? mediaFileNames, string? tachieBaseDirectory) =>
            ResolveJsonFileReferences(itemJson, RequiresRealMediaContainer(itemType), mediaFileNames, tachieBaseDirectory);

        private static string ResolveJsonFileReferences(string itemJson, bool requiresRealContainer, IReadOnlyList<string>? mediaFileNames, string? tachieBaseDirectory, bool keepMissingPaths = false)
        {
            JObject root;
            try
            {
                root = JObject.Parse(itemJson);
            }
            catch
            {
                return itemJson;
            }

            ResolveFileReferences(root, requiresRealContainer, mediaFileNames, tachieBaseDirectory, keepMissingPaths);
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static bool ResolveFileReferences(JObject root, Type itemType, IReadOnlyList<string>? mediaFileNames) =>
            ResolveFileReferences(root, RequiresRealMediaContainer(itemType), mediaFileNames, TachieFileResolver.GetBaseDirectory(GetCharacterName(root)), keepMissingPaths: false);

        private static bool ResolveFileReferences(JObject root, bool requiresRealContainer, IReadOnlyList<string>? mediaFileNames, string? tachieBaseDirectory, bool keepMissingPaths)
        {
            var targets = new HashSet<string>(
                mediaFileNames?.Where(name => !string.IsNullOrEmpty(name)) ?? [],
                StringComparer.OrdinalIgnoreCase);

            return EditFilePathProperties(root, targets, property =>
            {
                if (property.Value.Type != JTokenType.String) return false;

                var fileName = (string?)property.Value;
                if (string.IsNullOrEmpty(fileName)) return false;

                var confined = false;
                if (!TachieFileResolver.IsSafeRelativePath(fileName))
                {
                    if (Path.IsPathRooted(fileName) && IsReceivedCopy(fileName)) return false;

                    fileName = Path.GetFileName(fileName);
                    if (string.IsNullOrEmpty(fileName) || !TachieFileResolver.IsSafeRelativePath(fileName))
                    {
                        property.Value = JValue.CreateNull();
                        return false;
                    }
                    property.Value = fileName;
                    confined = true;
                }

                if (TachieFileResolver.ResolveLocalPath(tachieBaseDirectory, fileName) is { } characterPath)
                {
                    property.Value = characterPath;
                    return false;
                }

                if (!targets.Contains(fileName))
                {
                    if (tachieBaseDirectory != null) return true;
                    if (confined || LooksLikeFilePath(fileName)) property.Value = ResolveLocalTempPath(fileName);
                    return false;
                }

                if (FindLocalFile(fileName, tachieBaseDirectory) is { } localPath)
                {
                    property.Value = localPath;
                    return false;
                }

                if (keepMissingPaths)
                {
                    property.Value = ResolveLocalTempPath(fileName);
                    return false;
                }

                if (requiresRealContainer)
                {
                    property.Value = JValue.CreateNull();
                    return false;
                }

                return true;
            });
        }

        public static string? GetCharacterNameFromJson(string itemJson)
        {
            try
            {
                return GetCharacterName(JObject.Parse(itemJson));
            }
            catch
            {
                return null;
            }
        }

        internal const string CharacterNameProperty = "CharacterName";

        public static string? GetCharacterName(JObject root) =>
            root[CharacterNameProperty] is JValue { Type: JTokenType.String } name ? (string?)name : null;

        public static string? GetTachieBaseDirectoryFromJson(string itemJson) =>
            TachieFileResolver.GetBaseDirectory(GetCharacterNameFromJson(itemJson));

        public static List<JProperty> FindFileReferences(JObject root, IReadOnlyList<string>? mediaFileNames) =>
            [.. EnumerateFilePathProperties(root, new HashSet<string>(mediaFileNames ?? [], StringComparer.OrdinalIgnoreCase))
                .Where(property => property.Value.Type == JTokenType.String)];

        private static bool EditFilePathProperties(JObject root, IReadOnlySet<string> referencedValues, Func<JProperty, bool> edit)
        {
            var removals = new List<JProperty>();
            foreach (var property in EnumerateFilePathProperties(root, referencedValues).ToList())
            {
                if (edit(property)) removals.Add(property);
            }

            foreach (var property in removals) property.Remove();
            return removals.Count > 0;
        }

        private static IEnumerable<JProperty> EnumerateFilePathProperties(JToken token, IReadOnlySet<string> referencedValues)
        {
            switch (token)
            {
                case JObject obj:
                    foreach (var property in obj.Properties())
                    {
                        if (IsFileReference(property, referencedValues))
                        {
                            yield return property;
                            continue;
                        }

                        foreach (var nested in EnumerateFilePathProperties(property.Value, referencedValues)) yield return nested;
                    }
                    break;

                case JArray array:
                    foreach (var element in array)
                    {
                        foreach (var nested in EnumerateFilePathProperties(element, referencedValues)) yield return nested;
                    }
                    break;
            }
        }

        private static bool IsFileReference(JProperty property, IReadOnlySet<string> referencedValues)
        {
            if (PathPropertyNames.Contains(property.Name)) return true;
            if (property.Value.Type != JTokenType.String) return false;

            var value = (string?)property.Value;
            if (string.IsNullOrEmpty(value)) return false;

            return referencedValues.Contains(value) || IsFileValue(property.Name, value);
        }

        public static bool NeedsResolving(string propertyName, string value) =>
            PathPropertyNames.Contains(propertyName) || IsFileValue(propertyName, value);

        private static bool IsFileValue(string propertyName, string value) =>
            TachieFileResolver.IsTachieName(value) || (IsNetworkPath(value) && !TextPropertyNames.Contains(propertyName));

        private static bool IsNetworkPath(string value) =>
            value.Length > 2 && value[0] is '\\' or '/' && value[1] is '\\' or '/' && value.AsSpan(2).IndexOfAny('\\', '/') > 0 && !value.Contains('\n');

        public static string? GetFilePath(IItem item)
        {
            if (item is VideoItem videoItem) return videoItem.FilePath;
            if (item is AudioItem audioItem) return audioItem.FilePath;
            if (item is ImageItem imageItem) return imageItem.FilePath;

            var type = item.GetType();
            foreach (var propName in PropertyNames)
            {
                var prop = type.GetProperty(propName);
                if (prop != null && prop.GetValue(item) is string val && !string.IsNullOrEmpty(val))
                    return val;
            }
            return null;
        }

        public static string SerializeWithNullPath(IItem item, Type? itemType = null)
        {
            return itemType != null
                ? Newtonsoft.Json.JsonConvert.SerializeObject(item, itemType, ItemSerializerOptions.NullPath)
                : Newtonsoft.Json.JsonConvert.SerializeObject(item, ItemSerializerOptions.NullPath);
        }

        public static (string ItemJson, IReadOnlyList<SharedFile> Files, List<string>? MediaFileNames) SerializeWithMissingFiles(IItem item)
        {
            if (item is UnloadableItem unloadable) return (unloadable.ToOriginalJson(), [], unloadable.OriginalMediaFileNames);

            var missing = new List<string>();
            var (itemJson, files) = SerializeForSync(item, missing: missing);
            var names = files.Where(file => file.ShouldTransfer).Select(file => file.Name).ToList();
            if (!RequiresRealMediaContainer(item)) names.AddRange(missing.Where(name => IsRequestable(item, name)));

            var root = JObject.Parse(itemJson);
            foreach (var (name, placed) in MissingFiles.Restore(item, root))
            {
                itemJson = root.ToString(Newtonsoft.Json.Formatting.None);
                names.Remove(placed);
                if (IsRequestable(item, name)) names.Add(name);
            }

            return (itemJson, files, names.Count > 0 ? [.. names.Distinct(StringComparer.OrdinalIgnoreCase)] : null);
        }

        private static bool IsRequestable(IItem item, string name) =>
            ShouldTransfer(item, name) && Settings.MultiUserEditSettings.Default.IsExtensionAllowed(name);

        public static (string itemJson, IReadOnlyList<SharedFile> files) SerializeForSync(IItem item, Type? itemType = null, Func<string, bool>? filter = null, List<string>? missing = null)
        {
            if (item is UnloadableItem unloadable) return (unloadable.ToOriginalJson(), []);

            var character = CharacterResolver.GetCharacter(item);
            serializationBaseDirectory = TachieFileResolver.GetBaseDirectory(character);
            serializationCharacterName = CharacterResolver.GetSharedName(item);
            try
            {
                return SerializeForSyncCore(item, itemType, filter, missing);
            }
            finally
            {
                serializationBaseDirectory = null;
                serializationCharacterName = null;
            }
        }

        public static (string characterJson, IReadOnlyList<SharedFile> files) SerializeCharacterForSync(Character character)
        {
            var baseDirectory = TachieFileResolver.GetBaseDirectory(character);
            serializationBaseDirectory = baseDirectory;
            serializationCharacterName = character.Name;
            try
            {
                var referenced = ((IFileItem)character).GetFiles()
                    .Where(path => !string.IsNullOrEmpty(path))
                    .Concat(TachieFileResolver.CollectDeclaredPaths(character.TachieCharacterParameter))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (!referenced.Any(File.Exists) && baseDirectory != null)
                {
                    referenced.AddRange(TachieFileResolver.EnumerateSharedFiles(baseDirectory));
                    referenced = [.. referenced.Distinct(StringComparer.OrdinalIgnoreCase)];
                }

                var files = referenced
                    .Where(File.Exists)
                    .Select(path => new SharedFile(path, ToPortableName(path)))
                    .ToList();
                files.AddRange(GetTachieSiblingImages(files));

                foreach (var file in files) NoteLocalOriginal(file.Name, file.FullPath);

                var characterJson = Newtonsoft.Json.JsonConvert.SerializeObject(character, ItemSerializerOptions.CharacterNullPath);
                characterJson = ReplaceFullPathsInJson(characterJson, files);

                var skipped = referenced
                    .Where(path => !File.Exists(path) && !Directory.Exists(path))
                    .ToList();
                if (skipped.Count > 0) characterJson = ClearFileReferences(characterJson, skipped);

                return (ClearCustomVoiceDirectory(characterJson), files);
            }
            finally
            {
                serializationBaseDirectory = null;
                serializationCharacterName = null;
            }
        }

        public static string ResolveCharacterJson(string characterJson, IReadOnlyList<string>? mediaFileNames, string baseDirectory) =>
            ResolveJsonFileReferences(characterJson, requiresRealContainer: false, mediaFileNames, baseDirectory, keepMissingPaths: true);

        private static (string itemJson, IReadOnlyList<SharedFile> files) SerializeForSyncCore(IItem item, Type? itemType, Func<string, bool>? filter, List<string>? missing)
        {
            var referenced = GetReferencedPaths(item);
            var shared = referenced
                .Where(fp => File.Exists(fp) && (!ShouldTransfer(item, fp) || filter == null || filter(fp)))
                .Select(fp => new SharedFile(fp, ToPortableName(fp), ShouldTransfer(item, fp)))
                .ToList();
            shared.AddRange(GetTachieSiblingImages(shared));

            foreach (var file in shared.Where(file => file.ShouldTransfer)) NoteLocalOriginal(file.Name, file.FullPath);

            var itemJson = SerializeWithNullPath(item, itemType);

            var skipped = referenced
                .Except(shared.Select(file => file.FullPath), StringComparer.OrdinalIgnoreCase)
                .ToList();
            var kept = missing == null ? [] : skipped.Where(Path.HasExtension).Select(path => new SharedFile(path, ToPortableName(path))).ToList();
            missing?.AddRange(kept.Select(file => file.Name));
            skipped.RemoveAll(path => kept.Any(file => file.FullPath == path));

            itemJson = ReplaceFullPathsInJson(itemJson, [.. shared, .. kept]);
            if (skipped.Count > 0) itemJson = ClearFileReferences(itemJson, skipped);

            return (UseSharedCharacterName(item, itemJson), shared);
        }

        private static string UseSharedCharacterName(IItem item, string itemJson)
        {
            if (serializationCharacterName is not { } sharedName || CharacterResolver.GetCharacter(item)?.Name == sharedName) return itemJson;

            var root = JObject.Parse(itemJson);
            root[CharacterNameProperty] = sharedName;
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static readonly TimeSpan SiblingCacheLifetime = TimeSpan.FromSeconds(5);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime CachedAt, string[] Files)> siblingCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static List<SharedFile> GetTachieSiblingImages(List<SharedFile> files)
        {
            var siblings = new List<SharedFile>();
            var known = new HashSet<string>(files.Select(file => file.FullPath), StringComparer.OrdinalIgnoreCase);
            var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files.ToList())
            {
                if (!file.ShouldTransfer) continue;
                if (!TachieFileResolver.IsTachieName(file.Name)) continue;

                var directory = Path.GetDirectoryName(file.FullPath);
                if (string.IsNullOrEmpty(directory) || !visitedDirectories.Add(directory)) continue;

                foreach (var candidate in GetImageFiles(directory))
                {
                    if (!known.Add(candidate)) continue;
                    if (!Settings.MultiUserEditSettings.Default.IsExtensionAllowed(candidate)) continue;

                    var portableName = ToPortableName(candidate);
                    if (string.IsNullOrEmpty(portableName)) continue;

                    siblings.Add(new SharedFile(candidate, portableName));
                }
            }

            return siblings;
        }

        private static string[] GetImageFiles(string directory)
        {
            var now = DateTime.UtcNow;
            if (siblingCache.TryGetValue(directory, out var cached) && now - cached.CachedAt < SiblingCacheLifetime)
                return cached.Files;

            string[] images;
            try
            {
                var fileExtensions = YukkuriMovieMaker.Plugin.SettingsBase<YukkuriMovieMaker.Settings.FileSettings>.Default.FileExtensions;
                images = Directory.Exists(directory)
                    ? [.. Directory.EnumerateFiles(directory)
                        .Where(path => fileExtensions.GetFileType(path).HasFlag(YukkuriMovieMaker.Settings.FileType.画像))]
                    : [];
            }
            catch
            {
                images = [];
            }

            siblingCache[directory] = (now, images);
            return images;
        }

        private static string ReplaceFullPathsInJson(string itemJson, List<SharedFile> files)
        {
            if (files.Count == 0) return itemJson;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (!string.IsNullOrEmpty(file.FullPath) && !string.IsNullOrEmpty(file.Name))
                    map[file.FullPath] = file.Name;
            }

            if (map.Count == 0) return itemJson;

            try
            {
                var root = JObject.Parse(itemJson);
                var changed = false;

                foreach (var token in root.DescendantsAndSelf().OfType<JValue>())
                {
                    if (token.Type != JTokenType.String) continue;
                    if (token.Value is not string text || text.Length == 0) continue;
                    if (!map.TryGetValue(text, out var portableName)) continue;

                    token.Value = portableName;
                    changed = true;
                }

                return changed ? root.ToString(Newtonsoft.Json.Formatting.None) : itemJson;
            }
            catch
            {
                return itemJson;
            }
        }

        internal const string CustomVoiceDirectoryProperty = "CustomVoiceDirectory";

        private static string ClearCustomVoiceDirectory(string characterJson)
        {
            if (characterJson.IndexOf(CustomVoiceDirectoryProperty, StringComparison.Ordinal) < 0) return characterJson;

            try
            {
                var root = JObject.Parse(characterJson);
                var filled = root.Descendants()
                    .OfType<JProperty>()
                    .Where(property => property.Name == CustomVoiceDirectoryProperty
                        && property.Value.Type == JTokenType.String
                        && !string.IsNullOrEmpty((string?)property.Value))
                    .ToList();

                if (filled.Count == 0) return characterJson;

                foreach (var property in filled) property.Value = string.Empty;

                return root.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch
            {
                return characterJson;
            }
        }

        private static string ClearFileReferences(string itemJson, List<string> filePaths)
        {
            if (filePaths.Count == 0) return itemJson;

            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var filePath in filePaths)
            {
                targets.Add(filePath);
                targets.Add(ToPortableName(filePath));
            }

            JObject root;
            try
            {
                root = JObject.Parse(itemJson);
            }
            catch
            {
                return itemJson;
            }

            EditFilePathProperties(root, targets, property =>
                property.Value.Type == JTokenType.String &&
                (string?)property.Value is { Length: > 0 } value &&
                targets.Contains(value));
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

    }
}
