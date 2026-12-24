using MultiUserEdit.ViewModels;
using MultiUserEdit.Views;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Update;

namespace MultiUserEdit
{
    public class MultiUserEditPlugin : IToolPlugin
    {
        public MultiUserEditPlugin()
        {
            Commons.DeepLinkListener.Start();
            Commons.AudioProxy.DeleteCache();
        }

        public string Name => Texts.PluginName;
        public Type ViewModelType => typeof(MultiUserEditViewModel);
        public Type ViewType => typeof(MultiUserEditView);

        public PluginDetailsAttribute Details => new()
        {
            AuthorName = "いるかぁぁ",
            ContentId = "nc505669"
        };

        public IPluginUpdater? Updater { get; } = new GitHubReleasesPluginUpdater<MultiUserEditPlugin>("Dolphin-kun", "MultiUserEdit");
    }
}
