using MultiUserEdit.Commons;
using MultiUserEdit.ViewModels;
using MultiUserEdit.Views.Controls;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.Views;

namespace MultiUserEdit.Views
{
    public partial class MultiUserEditView : UserControl
    {
        private HomeView? homeView;
        private RulesView? rulesView;
        private FilesView? filesView;
        private ScriptsView? scriptsView;
        private FilesViewModel? filesViewModel;

        private SettingsPages.ProfileSettingsView? profileSettingsView;
        private SettingsPages.FileSettingsView? fileSettingsView;
        private SettingsPages.DisplaySettingsView? displaySettingsView;
        private SettingsPages.LinkSettingsView? linkSettingsView;
        private SettingsPages.AboutSettingsView? aboutSettingsView;

        private object? lastMainContent;
        private SidebarButton? lastMainNavButton;

        private const double CompactSidebarThreshold = 96;
        private const string PreviewViewModelName = "YukkuriMovieMaker.ViewModels.PreviewViewModel";

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsPlaying")]
        private static extern bool GetIsPlaying([UnsafeAccessorType(PreviewViewModelName + ", YukkuriMovieMaker")] object previewViewModel);

        public MultiUserEditView()
        {
            InitializeComponent();

            var savedWidth = Settings.MultiUserEditSettings.Default.SidebarWidth;
            if (savedWidth > 0)
                SidebarColumn.Width = new GridLength(Math.Clamp(savedWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));

            DataContextChanged += MultiUserEditView_DataContextChanged;
            Loaded += MultiUserEditView_Loaded;
        }

        private void MultiUserEditView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            homeView = new HomeView { DataContext = DataContext };
            rulesView = new RulesView { DataContext = DataContext };
            scriptsView = new ScriptsView { DataContext = DataContext };

            profileSettingsView = new SettingsPages.ProfileSettingsView { DataContext = DataContext };
            fileSettingsView = new SettingsPages.FileSettingsView { DataContext = DataContext };
            displaySettingsView = new SettingsPages.DisplaySettingsView { DataContext = DataContext };
            linkSettingsView = new SettingsPages.LinkSettingsView { DataContext = DataContext };
            aboutSettingsView = new SettingsPages.AboutSettingsView { DataContext = DataContext };

            filesViewModel?.Dispose();
            filesViewModel = new FilesViewModel(DataContext as MultiUserEditViewModel);
            filesView = new FilesView { DataContext = filesViewModel };

            MainContentControl.Content = homeView;
        }

        private void OnSidebarSizeChanged(object sender, SizeChangedEventArgs e) =>
            SidebarButton.SetIsCompact(SidebarBorder, e.NewSize.Width < CompactSidebarThreshold);

        private void OnSidebarSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            Settings.MultiUserEditSettings.Default.SidebarWidth = SidebarColumn.ActualWidth;
        }

        private void MultiUserEditView_Loaded(object sender, RoutedEventArgs e)
        {
            SetupPreviewSeekAction();
        }

        private void SetupPreviewSeekAction()
        {
            if (DataContext is not MultiUserEditViewModel viewModel) return;

            var parentWindow = viewModel.CurrentSession?.MainView ?? Window.GetWindow(this);
            viewModel.AdornerManager?.AttachAdorner(viewModel);

            var previewVm = (VisualTreeHelperExtensions.FindVisualChild<PreviewView>(parentWindow) as FrameworkElement)?.DataContext;
            var canReadPlaying = previewVm?.GetType().FullName == PreviewViewModelName;

            Commons.PlaybackStateWatcher.Watch(previewVm, viewModel);

            bool GetCurrentPlaying()
            {
                try
                {
                    return canReadPlaying && GetIsPlaying(previewVm!);
                }
                catch (MissingMemberException)
                {
                    return false;
                }
            }

            viewModel.SetPreviewSeekAction(
                (frame, shouldPlay) =>
                {
                    var seekCmd = CommandSettings.Default[CommandType.Seek];
                    var playPauseCmd = CommandSettings.Default[CommandType.PlayPause];

                    var currentlyPlaying = GetCurrentPlaying();

                    if (!shouldPlay)
                    {
                        if (currentlyPlaying && playPauseCmd != null && playPauseCmd.CanExecute(null, parentWindow))
                        {
                            playPauseCmd.Execute(null, parentWindow);
                        }

                        if (seekCmd != null && seekCmd.CanExecute(frame, parentWindow))
                        {
                            seekCmd.Execute(frame, parentWindow);
                        }
                    }
                    else
                    {
                        if (!currentlyPlaying)
                        {
                            if (seekCmd != null && seekCmd.CanExecute(frame, parentWindow))
                            {
                                seekCmd.Execute(frame, parentWindow);
                            }

                            if (playPauseCmd != null && playPauseCmd.CanExecute(null, parentWindow))
                            {
                                playPauseCmd.Execute(null, parentWindow);
                            }
                        }
                    }

                    return Task.CompletedTask;
                },
                GetCurrentPlaying
            );
        }

        private void OnNavHomeClick(object sender, RoutedEventArgs e)
        {
            if (homeView != null)
                MainContentControl.Content = homeView;
        }

        private void OnTitleClick(object sender, MouseButtonEventArgs e)
        {
            SettingsNavPanel.Visibility = Visibility.Collapsed;
            SettingsNavFooter.Visibility = Visibility.Collapsed;
            MainNavPanel.Visibility = Visibility.Visible;
            MainNavFooter.Visibility = Visibility.Visible;
            SettingsBackButton.IsChecked = false;

            HomeNavButton.IsChecked = true;
            MainContentControl.Content = homeView;
        }

        private void OnNavRulesClick(object sender, RoutedEventArgs e)
        {
            if (rulesView != null)
                MainContentControl.Content = rulesView;
        }

        private void OnNavFilesClick(object sender, RoutedEventArgs e)
        {
            if (filesView != null)
            {
                filesViewModel?.ExecuteRefresh(null);
                MainContentControl.Content = filesView;
            }
        }

        private void OnNavScriptsClick(object sender, RoutedEventArgs e)
        {
            if (scriptsView != null)
                MainContentControl.Content = scriptsView;
        }

        private void OnNavSettingsClick(object sender, RoutedEventArgs e)
        {
            lastMainContent = MainContentControl.Content;
            lastMainNavButton = new[] { HomeNavButton, RulesNavButton, FilesNavButton, ScriptsNavButton }
                .FirstOrDefault(button => button.IsChecked == true);

            MainNavPanel.Visibility = Visibility.Collapsed;
            MainNavFooter.Visibility = Visibility.Collapsed;
            SettingsNavPanel.Visibility = Visibility.Visible;
            SettingsNavFooter.Visibility = Visibility.Visible;

            ProfileSettingsNavButton.IsChecked = true;
            MainContentControl.Content = profileSettingsView;
        }

        private void OnNavSettingsBackClick(object sender, RoutedEventArgs e)
        {
            SettingsNavPanel.Visibility = Visibility.Collapsed;
            SettingsNavFooter.Visibility = Visibility.Collapsed;
            MainNavPanel.Visibility = Visibility.Visible;
            MainNavFooter.Visibility = Visibility.Visible;

            SettingsBackButton.IsChecked = false;

            if (lastMainNavButton != null) lastMainNavButton.IsChecked = true;
            else HomeNavButton.IsChecked = true;

            MainContentControl.Content = lastMainContent ?? homeView;
        }

        private void OnNavProfileSettingsClick(object sender, RoutedEventArgs e)
        {
            MainContentControl.Content = profileSettingsView;
        }

        private void OnNavFileSettingsClick(object sender, RoutedEventArgs e)
        {
            MainContentControl.Content = fileSettingsView;
        }

        private void OnNavDisplaySettingsClick(object sender, RoutedEventArgs e)
        {
            MainContentControl.Content = displaySettingsView;
        }

        private void OnNavLinkSettingsClick(object sender, RoutedEventArgs e)
        {
            MainContentControl.Content = linkSettingsView;
        }

        private void OnNavAboutSettingsClick(object sender, RoutedEventArgs e)
        {
            MainContentControl.Content = aboutSettingsView;
        }
    }
}
