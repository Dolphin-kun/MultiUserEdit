namespace MultiUserEdit.Commons.Events
{
    public record SceneMovedEvent(int Index, int FromIndex, Guid SceneId) : EditEvent;
}
