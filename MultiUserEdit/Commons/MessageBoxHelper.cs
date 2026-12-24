using System.Windows;

namespace MultiUserEdit.Commons
{
    internal static class MessageBoxHelper
    {
        public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons) =>
            Application.Current.Dispatcher.Invoke(() =>
            {
                var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? Application.Current.MainWindow;
                return owner is { IsVisible: true }
                    ? MessageBox.Show(owner, message, title, buttons)
                    : MessageBox.Show(message, title, buttons);
            });
    }
}
