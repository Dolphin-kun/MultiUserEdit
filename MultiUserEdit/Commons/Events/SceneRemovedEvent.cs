namespace MultiUserEdit.Commons.Events
{
    public record SceneRemovedEvent(int Index, Guid SceneId = default) : EditEvent;
}
