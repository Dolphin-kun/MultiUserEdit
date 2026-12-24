using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MultiUserEdit.Views.Controls
{
    public sealed class DialogLayout : ContentControl
    {
        private const double ButtonWidth = 100;

        public static readonly DependencyProperty FooterProperty =
            DependencyProperty.Register(nameof(Footer), typeof(object), typeof(DialogLayout), new PropertyMetadata(null, OnFooterChanged));

        public object? Footer
        {
            get => GetValue(FooterProperty);
            set => SetValue(FooterProperty, value);
        }

        public ObservableCollection<Button> Buttons { get; } = [];

        public DialogLayout()
        {
            Buttons.CollectionChanged += OnButtonsChanged;
        }

        private static void OnFooterChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
        {
            var layout = (DialogLayout)sender;
            layout.RemoveLogicalChild(e.OldValue);
            layout.AddLogicalChild(e.NewValue);
        }

        private void OnButtonsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            foreach (var button in e.NewItems?.OfType<Button>() ?? [])
            {
                button.Width = ButtonWidth;
                button.Cursor = Cursors.Hand;
                AddLogicalChild(button);
            }
        }
    }
}
