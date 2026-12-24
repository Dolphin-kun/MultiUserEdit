using MultiUserEdit.Commons.Models;
using MultiUserEdit.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace MultiUserEdit.Views
{
    public partial class HomeView : UserControl
    {
        public HomeView()
        {
            InitializeComponent();

            UpdateNotice.DataContext = Commons.UpdateChecker.Instance;
            Commons.UpdateChecker.Instance.EnsureChecked();
        }

        private void OnInputPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            Behaviors.MouseWheelRedirector.Redirect(sender, e);
        }

        private void OnInputRoomIdPasswordChanged(object sender, RoutedEventArgs e)
        {
            if (DataContext is MultiUserEditViewModel viewModel)
            {
                viewModel.InputRoomId = InputRoomIdPasswordBox.Password;
            }
        }

        private void OnJoinRoomClick(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(() => InputRoomIdPasswordBox.Password = string.Empty,
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ShowDropDown(Button button, ContextMenu menu)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            Dispatcher.BeginInvoke(() => menu.IsOpen = true, DispatcherPriority.ContextIdle);
        }

        private void OnKeptRoomHistoryClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || DataContext is not MultiUserEditViewModel viewModel) return;

            var menu = new ContextMenu();
            if (viewModel.KeptRoomHistory.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = Texts.NoKeptRoomHistory, IsEnabled = false });
            }
            foreach (var record in viewModel.KeptRoomHistory)
            {
                var item = new MenuItem { Header = record.Label, ToolTip = record.ProjectPath };
                var roomId = record.RoomId;
                item.Click += async (_, _) => await viewModel.JoinKeptRoomAsync(roomId);
                menu.Items.Add(item);
            }
            ShowDropDown(button, menu);
        }

        private async void OnKeptRoomMenuClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || DataContext is not MultiUserEditViewModel viewModel) return;

            button.IsEnabled = false;
            var versions = await viewModel.RequestKeptRoomVersionsAsync();
            button.IsEnabled = true;

            var restore = new MenuItem { Header = Texts.RestoreKeptRoom };
            if (versions.Count == 0)
            {
                restore.Items.Add(new MenuItem { Header = Texts.NoKeptRoomSnapshots, IsEnabled = false });
            }
            foreach (var version in versions.OrderByDescending(version => version.SavedAt))
            {
                var item = new MenuItem { Header = version.Label };
                item.Click += async (_, _) => await viewModel.RestoreKeptRoomAsync(version);
                restore.Items.Add(item);
            }

            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = Texts.OverwriteRoom, ToolTip = Texts.OverwriteRoomTip, Command = viewModel.OverwriteRoomCommand });
            menu.Items.Add(restore);
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = Texts.DeleteKeptRoom, Command = viewModel.DeleteKeptRoomCommand });
            ShowDropDown(button, menu);
        }

        private void OnParticipantMenuClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.DataContext is not Participant participant) return;
            if (DataContext is not MultiUserEditViewModel viewModel) return;

            var isSelf = participant.UserId == viewModel.LocalUserId;
            var canManage = viewModel.IsHost && participant.Role == UserRole.Guest;

            var dialog = new UserProfileDialog(participant, isSelf, canManage,
                () => viewModel.GetTotalParticipationSeconds(participant))
            {
                Owner = Window.GetWindow(this)
            };

            if (dialog.ShowDialog() != true) return;

            if (dialog.KickRequested)
            {
                viewModel.KickUserCommand?.Execute(participant.UserId);
                return;
            }

            if (dialog.SyncFromRequested)
            {
                viewModel.SyncFrom(participant.UserId);
                return;
            }

            if (isSelf)
            {
                viewModel.UserName = dialog.ResultUserName;
                viewModel.UserDescription = dialog.ResultDescription;
            }

            if (canManage)
            {
                viewModel.UpdateUserPermission(participant.UserId, dialog.ResultPermission);
            }
        }
    }
}
