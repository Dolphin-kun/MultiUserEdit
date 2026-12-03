using System.IO;

namespace MultiUserEdit.Commons.Models
{
    public sealed class KeptRoomRecord
    {
        public string RoomId { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public DateTime LastUsedAt { get; set; }

        public string Label
        {
            get
            {
                var name = string.IsNullOrEmpty(ProjectPath) ? Texts.UntitledProject : Path.GetFileNameWithoutExtension(ProjectPath);
                return $"{name}  ({LastUsedAt.ToLocalTime():M/d HH:mm})";
            }
        }
    }
}
