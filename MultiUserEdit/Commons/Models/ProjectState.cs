using Newtonsoft.Json;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons.Models
{
    internal sealed class ItemState
    {
        public Guid SceneId { get; set; }
        public Guid Id { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public int Frame { get; init; }
        public int Layer { get; init; }
        public string Digest { get; set; } = string.Empty;
        public string ContentDigest { get; set; } = string.Empty;

        [JsonIgnore]
        public string? Text { get; set; }

        [JsonIgnore]
        public IItem? Item { get; set; }

        [JsonIgnore]
        public bool IsReadable => Digest.Length > 0;
    }

    internal sealed class SceneState
    {
        public Guid Id { get; set; }
        public string Name { get; init; } = string.Empty;

        [JsonIgnore]
        public VideoInfo? VideoInfo { get; init; }

        [JsonIgnore]
        public LayerSettings Layers { get; } = new();
    }

    internal sealed class ProjectState
    {
        public string ProjectPath { get; set; } = string.Empty;
        public DateTime FileTime { get; set; }
        public List<SceneState> Scenes { get; init; } = [];
        public List<ItemState> Items { get; init; } = [];

        [JsonIgnore]
        public IReadOnlyDictionary<Guid, Guid> SceneIds { get; set; } = new Dictionary<Guid, Guid>();
    }
}
