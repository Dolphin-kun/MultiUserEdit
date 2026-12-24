namespace MultiUserEdit.Commons.Models
{
    internal sealed record MergeReview(IReadOnlyList<ProjectDifference> Differences, ProjectState Room);

    internal sealed class LinkedComparison(ProjectState mine, ProjectState? common, bool isOpen, bool isJoining, IReadOnlyList<ItemState> synced)
    {
        public ProjectState Mine { get; } = mine;
        public ProjectState? Common { get; } = common;
        public bool IsOpen { get; } = isOpen;
        public bool IsJoining { get; } = isJoining;

        private List<ItemState>? unloaded;

        public IReadOnlyList<ItemState> GetUnloaded(ProjectState room)
        {
            var present = room.Items.Select(item => item.Id).ToHashSet();
            return unloaded = [.. (unloaded ?? synced).Where(item => !present.Contains(item.Id))];
        }
    }
}
