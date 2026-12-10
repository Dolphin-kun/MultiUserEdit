using MultiUserEdit.Commons;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Navigation;

namespace MultiUserEdit.Views.SettingsPages
{
    public partial class AboutSettingsView : UserControl
    {
        public AboutSettingsView()
        {
            InitializeComponent();

            VersionCard.DataContext = UpdateChecker.Instance;
            UpdateChecker.Instance.EnsureChecked();
        }

        private void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }
    }
}
