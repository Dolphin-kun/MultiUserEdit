using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Views;

namespace MultiUserEdit.Commons
{
    internal static class MainViewLocator
    {
        private const string ProjectFilePath = "ProjectFilePath";
        private const string ProjectSavedState = "IsProjectFileSaved";
        private const string MainModelType = "YukkuriMovieMaker.Project.MainModel, YukkuriMovieMaker";
        private static readonly FieldInfo? ModelField = typeof(MainView).Assembly.GetType("YukkuriMovieMaker.ViewModels.MainViewModel")?.GetField("model", BindingFlags.Instance | BindingFlags.NonPublic);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Scenes")]
        private static extern Scenes GetScenes([UnsafeAccessorType(MainModelType)] object model);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ProjectFilePath")]
        private static extern string? GetProjectFilePath([UnsafeAccessorType(MainModelType)] object model);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ChangeProjectPath")]
        private static extern void ChangeProjectFilePath([UnsafeAccessorType(MainModelType)] object model, string path);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SaveProject")]
        private static extern void SaveProjectFile([UnsafeAccessorType(MainModelType)] object model, string file);

        public static Window? Find(Scenes? scenes) => FindWithModel(scenes).Window;

        public static object? FindModel(Scenes? scenes) => FindWithModel(scenes).Model;

        private static (Window? Window, object? Model) FindWithModel(Scenes? scenes)
        {
            if (scenes == null || Application.Current == null || ModelField?.DeclaringType is not { } viewModelType) return (null, null);

            try
            {
                foreach (Window window in Application.Current.Windows)
                {
                    if (window is not MainView || !viewModelType.IsInstanceOfType(window.DataContext)) continue;
                    if (ModelField.GetValue(window.DataContext) is { } model && ReferenceEquals(GetScenes(model), scenes)) return (window, model);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not find the main window", ex);
            }
            return (null, null);
        }

        private static bool IsMainModel(object? model) => model != null && ModelField?.FieldType.IsInstanceOfType(model) == true;

        public static bool IsProjectFilePath(string? propertyName) => propertyName == ProjectFilePath;

        public static bool IsProjectSavedState(string? propertyName) => propertyName == ProjectSavedState;

        public static string? GetProjectPath(object? model)
        {
            try
            {
                return IsMainModel(model) ? GetProjectFilePath(model!) : null;
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not read the project file path", ex);
                return null;
            }
        }

        public static void ChangeProjectPath(object? model, string path)
        {
            try
            {
                if (IsMainModel(model)) ChangeProjectFilePath(model!, path);
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not switch the project file path", ex);
            }
        }

        public static bool SaveProject(object? model, string path)
        {
            try
            {
                if (!IsMainModel(model)) return false;
                SaveProjectFile(model!, path);
                return true;
            }
            catch (Exception ex)
            {
                PluginLog.Error("could not save the project file", ex);
                return false;
            }
        }
    }
}
