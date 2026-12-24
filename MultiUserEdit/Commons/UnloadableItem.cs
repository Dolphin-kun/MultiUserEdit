using MultiUserEdit.Commons.Events;
using Newtonsoft.Json.Linq;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    public sealed class UnloadableItem : BaseItem
    {
        private Color itemColor = Colors.Gray;

        public string OriginalTypeName { get; set; } = string.Empty;

        public string OriginalJson { get; set; } = "{}";

        public List<string>? OriginalMediaFileNames { get; set; }

        public override string Label => $"{Texts.UnloadableItemLabel} ({ShortTypeName})";

        public override Color ItemColor { get => itemColor; set => Set(ref itemColor, value); }

        public override TimeSpan OriginalContentLength => TimeSpan.Zero;

        public override TimeSpan ContentLength => TimeSpan.Zero;

        private string ShortTypeName
        {
            get
            {
                var name = OriginalTypeName.Split(',')[0];
                return name[(name.LastIndexOf('.') + 1)..];
            }
        }

        protected override IEnumerable<IAnimatable> GetAnimatables() => [];

        public override IAsyncEnumerable<ExoItem> GetExoItemsAsync(ExoOutputDescription outputDescription) => AsyncEnumerable.Empty<ExoItem>();

        public override IEnumerable<string> GetFiles() => [];

        public override void ReplaceFile(string from, string to)
        {
        }

        public string ToOriginalJson()
        {
            var json = JObject.Parse(OriginalJson);
            json[nameof(Frame)] = Frame;
            json[nameof(Layer)] = Layer;
            json[nameof(Length)] = Length;
            return json.ToString(Newtonsoft.Json.Formatting.None);
        }

        public void Merge(ItemUpdatedEvent edit)
        {
            OriginalJson = ApplyPatch(OriginalJson, edit.ItemJson);
            OriginalMediaFileNames = MergeNames(OriginalMediaFileNames, edit.MediaFileNames);
        }

        public static string ApplyPatch(string itemJson, string patch)
        {
            var json = JObject.Parse(itemJson);
            foreach (var property in JObject.Parse(patch).Properties()) json[property.Name] = property.Value;
            return json.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static List<string>? MergeNames(IReadOnlyList<string>? names, IReadOnlyList<string>? added) =>
            names == null && added == null ? null : [.. (names ?? []).Union(added ?? [], StringComparer.OrdinalIgnoreCase)];

        public static bool Place(Timeline timeline, Guid itemId, string typeName, string itemJson, IReadOnlyList<string>? mediaFileNames, int frame, int layer)
        {
            try
            {
                var length = JObject.Parse(itemJson).Value<int?>(nameof(Length)) ?? 1;
                var item = new UnloadableItem
                {
                    OriginalTypeName = typeName,
                    OriginalJson = itemJson,
                    OriginalMediaFileNames = mediaFileNames?.ToList(),
                    Frame = frame,
                    Layer = layer,
                    Length = Math.Max(1, length)
                };
                ItemIdManager.RegisterId(item, itemId);
                return timeline.TryAddItems([item], frame, layer, false);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not keep an unloadable item", ex);
                return false;
            }
        }
    }
}
