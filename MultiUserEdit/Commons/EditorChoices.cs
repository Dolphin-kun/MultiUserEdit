using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace MultiUserEdit.Commons
{
    internal static class EditorChoices
    {
        public sealed record Option(string Label, string Group);

        private sealed class Source(IList items, string? displayPath, string? groupPath, Func<object?> current, Action<object> select)
        {
            public IList Items { get; } = items;
            public string? DisplayPath { get; } = displayPath;
            public string? GroupPath { get; } = groupPath;
            public Func<object?> Current { get; } = current;
            public Action<object> Select { get; } = select;
        }

        public static (List<Option> Options, int Selected)? List(object item, object owner, PropertyInfo property)
        {
            return WithSource(item, owner, property, source =>
            {
                var options = new List<Option>(source.Items.Count);
                var current = source.Current();
                var selected = -1;
                for (var i = 0; i < source.Items.Count; i++)
                {
                    var entry = source.Items[i];
                    options.Add(new Option(LabelOf(entry, source.DisplayPath), Text(entry, source.GroupPath)));
                    if (selected < 0 && Equals(entry, current)) selected = i;
                }
                return (options, selected);
            });
        }

        public static bool Choose(object item, object owner, PropertyInfo property, int index, string? label)
        {
            return WithSource(item, owner, property, source =>
            {
                if (index < 0 || index >= source.Items.Count || (label != null && LabelOf(source.Items[index], source.DisplayPath) != label))
                {
                    index = -1;
                    for (var i = 0; i < source.Items.Count && label != null; i++)
                    {
                        if (LabelOf(source.Items[i], source.DisplayPath) != label) continue;
                        index = i;
                        break;
                    }
                }
                if (index < 0 || source.Items[index] is not { } entry) return false;
                source.Select(entry);
                return true;
            });
        }

        private static T? WithSource<T>(object item, object owner, PropertyInfo property, Func<Source, T> use)
        {
            if (property.GetCustomAttributes().OfType<PropertyEditorAttribute>().FirstOrDefault() is not { } editor) return default;

            var control = editor.Create();
            try
            {
                editor.SetBindings(control, item, owner, property);
                var source = FindSource(control);
                if (source == null)
                {
                    RaiseLoaded(control);
                    source = FindSource(control);
                }
                return source == null || source.Items.Count == 0 ? default : use(source);
            }
            finally
            {
                editor.ClearBindings(control);
            }
        }

        private static Source? FindSource(FrameworkElement root)
        {
            foreach (var element in Walk(root))
            {
                switch (element)
                {
                    case CommonComboBox common when common.ItemsSource is { } items:
                        {
                            var list = items.Cast<object>().ToList();
                            var valuePath = common.SelectedValuePath;
                            return new Source(list, common.DisplayMemberPath, common.GroupNameMemberPath,
                                () => list.FirstOrDefault(entry => Equals(ValueOf(entry, valuePath), common.Value)),
                                entry =>
                                {
                                    if (ValueOf(entry, valuePath) is { } value) common.Value = value;
                                });
                        }
                    case Selector selector when selector.Items.Count > 0:
                        {
                            var list = selector.Items.Cast<object>().ToList();
                            return new Source(list, selector.DisplayMemberPath, null,
                                () => selector.SelectedItem,
                                entry => selector.SelectedItem = entry);
                        }
                }
            }
            return null;
        }

        private static IEnumerable<DependencyObject> Walk(DependencyObject root)
        {
            var seen = new HashSet<DependencyObject>();
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current)) continue;
                if (current is Control control) control.ApplyTemplate();
                yield return current;

                foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) queue.Enqueue(child);
                if (current is Visual or System.Windows.Media.Media3D.Visual3D)
                {
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
                }
            }
        }

        private static void RaiseLoaded(FrameworkElement root)
        {
            foreach (var element in Walk(root).OfType<FrameworkElement>().ToList())
                element.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, element));
        }

        private static object? ValueOf(object entry, string? path) => string.IsNullOrEmpty(path) ? entry : Evaluate(entry, path);

        private static object? Evaluate(object source, string path)
        {
            var holder = new FrameworkElement();
            BindingOperations.SetBinding(holder, FrameworkElement.TagProperty, new Binding(path) { Source = source, Mode = BindingMode.OneTime });
            var value = holder.Tag;
            BindingOperations.ClearBinding(holder, FrameworkElement.TagProperty);
            return value;
        }

        private static string Text(object? source, string? path) =>
            source == null || string.IsNullOrEmpty(path) ? string.Empty : Evaluate(source, path)?.ToString() ?? string.Empty;

        private static string LabelOf(object? entry, string? displayPath)
        {
            if (entry == null) return string.Empty;
            if (!string.IsNullOrEmpty(displayPath)) return Text(entry, displayPath);
            if (entry is string text) return text;
            if (entry is ContentControl content) return content.Content?.ToString() ?? string.Empty;

            var label = entry.ToString() ?? string.Empty;
            if (label != entry.GetType().FullName) return label;
            foreach (var name in new[] { "Name", "DisplayName", "Label", "Title" })
            {
                var named = Text(entry, name);
                if (!string.IsNullOrEmpty(named)) return named;
            }
            return entry.GetType().Name;
        }
    }
}
