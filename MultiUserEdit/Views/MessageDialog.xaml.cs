using System.Windows;

namespace MultiUserEdit.Views
{
    public partial class MessageDialog : Window
    {
        private readonly MessageBoxButton buttons;
        private MessageBoxResult result;

        private MessageDialog(string message, string title, MessageBoxButton buttons)
        {
            InitializeComponent();
            this.buttons = buttons;
            Title = title;
            MessageText.Text = message;

            var isYesNo = buttons == MessageBoxButton.YesNo;
            AcceptButton.Content = isYesNo ? Texts.Yes : Texts.OK;
            RejectButton.Content = isYesNo ? Texts.No : Texts.Cancel;
            if (buttons == MessageBoxButton.OK)
                RejectButton.Visibility = Visibility.Collapsed;

            result = RejectResult;
        }

        private MessageBoxResult RejectResult => buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.OK => MessageBoxResult.OK,
            _ => MessageBoxResult.Cancel,
        };

        public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return MessageBox.Show(message, title, buttons);
            if (!dispatcher.CheckAccess())
                return dispatcher.Invoke(() => Show(message, title, buttons));

            var dialog = new MessageDialog(message, title, buttons);
            var owner = Application.Current!.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? Application.Current.MainWindow;
            if (owner != null && owner.IsVisible)
                dialog.Owner = owner;
            else
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.ShowDialog();
            return dialog.result;
        }

        private void OnAcceptClick(object sender, RoutedEventArgs e)
        {
            result = buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
            Close();
        }

        private void OnRejectClick(object sender, RoutedEventArgs e)
        {
            result = RejectResult;
            Close();
        }
    }
}
