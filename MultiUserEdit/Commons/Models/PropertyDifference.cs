using YukkuriMovieMaker.Commons;

namespace MultiUserEdit.Commons.Models
{
    internal interface IMergeChoice
    {
        bool UseMine { get; }
        bool UseRoom { get; }
        void Choose(bool mine);
    }

    internal sealed class PropertyDifference(string key, string name, string mine, string room, bool useMine, bool canUseMine) : Bindable, IMergeChoice
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public string Mine { get; } = mine;
        public string Room { get; } = room;
        public bool CanUseMine { get; } = canUseMine;
        public string? BlockedText => CanUseMine ? null : Texts.MergeNotAllowed;

        public bool UseMine => useMine;
        public bool UseRoom => !useMine;

        public void Choose(bool mine) => Set(ref useMine, mine && CanUseMine, nameof(UseMine), nameof(UseRoom));
    }
}
