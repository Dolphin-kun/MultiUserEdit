namespace MultiUserEdit.Commons.Events
{
    public record PointerMovedEvent(int TimelineIndex, double Frame, double Layer, bool IsVisible) : EditEvent;
}
