using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

namespace MultiUserEdit.Commons
{
    internal static class SceneResolver
    {
        public static void ResolveSceneId(IItem item, Scenes? scenes)
        {
            if (scenes == null || item is not SceneItem sceneItem) return;

            if (sceneItem.SceneId == Guid.Empty) return;

            if (scenes.Timelines.Any(t => t.ID == sceneItem.SceneId)) return;

            var fallbackTimeline = scenes.Timelines.FirstOrDefault();
            if (fallbackTimeline != null)
            {
                sceneItem.SceneId = fallbackTimeline.ID;
            }
        }
    }
}
