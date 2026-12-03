namespace MultiUserEdit.Commons.Models
{
    public sealed record KeptRoomVersion(long Id, DateTime SavedAt)
    {
        public string Label => SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }
}
