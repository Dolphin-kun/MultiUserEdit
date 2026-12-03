using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace MultiUserEdit.Commons
{
    internal static class CharacterSettingsAccessor
    {
        private const string CharacterSettingsName = "YukkuriMovieMaker.Settings.CharacterSettings";
        private const string CharacterSettingsType = CharacterSettingsName + ", YukkuriMovieMaker";

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Characters")]
        private static extern ObservableCollection<Character> GetCharacters([UnsafeAccessorType(CharacterSettingsType)] object settings);

        private static ISetting? settings;

        public static string? UnavailableReason { get; private set; }

        private static ISetting? Settings => settings ??= PluginLoader.Settings.FirstOrDefault(setting => setting.GetType().FullName == CharacterSettingsName);

        public static ObservableCollection<Character>? GetCharacters()
        {
            try
            {
                if (Settings is { } found) return GetCharacters(found);

                UnavailableReason = Texts.CharacterSettingsInstanceMissing;
                return null;
            }
            catch (Exception ex)
            {
                UnavailableReason = ex.Message;
                return null;
            }
        }

        public static void Save()
        {
            try
            {
                Settings?.Save();
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not save the character settings", ex);
            }
        }
    }
}
