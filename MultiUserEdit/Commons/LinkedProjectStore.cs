using MultiUserEdit.Commons.Models;
using Newtonsoft.Json;
using System.IO;
using System.IO.Compression;
using YukkuriMovieMaker.Commons;

namespace MultiUserEdit.Commons
{
    internal static class LinkedProjectStore
    {
        private const string Extension = ".json.gz";

        private static string Folder => Path.Combine(AppDirectories.UserDirectory, "MultiUserEdit", "LinkedProjects");

        private static string PathOf(string roomId) => Path.Combine(Folder, roomId + Extension);

        public static ProjectState? Load(string roomId)
        {
            try
            {
                var path = PathOf(roomId);
                if (!File.Exists(path)) return null;

                using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
                return JsonConvert.DeserializeObject<ProjectState>(reader.ReadToEnd());
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not read the saved state of the linked project", ex);
                return null;
            }
        }

        public static void Save(string roomId, ProjectState state)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var path = PathOf(roomId);
                var temporary = path + ".tmp";
                using (var writer = new StreamWriter(new GZipStream(File.Create(temporary), CompressionLevel.Fastest)))
                {
                    writer.Write(JsonConvert.SerializeObject(state));
                }
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not save the state of the linked project", ex);
            }
        }

        public static void RemoveExcept(IEnumerable<string> roomIds)
        {
            try
            {
                if (!Directory.Exists(Folder)) return;

                var kept = roomIds.Select(PathOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in Directory.GetFiles(Folder, "*" + Extension))
                {
                    if (!kept.Contains(path)) File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not clean up the states of linked projects", ex);
            }
        }
    }
}
