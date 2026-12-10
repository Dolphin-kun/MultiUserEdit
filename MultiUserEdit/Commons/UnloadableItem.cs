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

        public void MergeOriginalJson(string patch)
        {
            var json = JObject.Parse(OriginalJson);
            json.Merge(JObject.Parse(patch), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            OriginalJson = json.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static bool Place(Timeline timeline, Guid itemId, string typeName, string itemJson, int frame, int layer)
        {
            try
            {
                var length = JObject.Parse(itemJson).Value<int?>(nameof(Length)) ?? 1;
                var item = new UnloadableItem
                {
                    OriginalTypeName = typeName,
                    OriginalJson = itemJson,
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
