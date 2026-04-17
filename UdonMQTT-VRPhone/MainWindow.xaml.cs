using System.Collections.Specialized;
using System.Windows;
using VRPhoneGUI.ViewModels;

namespace VRPhoneGUI
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _vm;

        public MainWindow()
        {
            InitializeComponent();

            _vm = new MainViewModel();
            DataContext = _vm;

            // Initialise PasswordBoxes from loaded config (unhook handlers to avoid spurious Dirty() calls)
            MqttPasswordBox.PasswordChanged -= MqttPasswordBox_PasswordChanged;
            SipPasswordBox.PasswordChanged  -= SipPasswordBox_PasswordChanged;
            MqttPasswordBox.Password = _vm.Settings.Password;
            SipPasswordBox.Password  = _vm.Settings.SipPassword;
            MqttPasswordBox.PasswordChanged += MqttPasswordBox_PasswordChanged;
            SipPasswordBox.PasswordChanged  += SipPasswordBox_PasswordChanged;

            // Pull PasswordBox values back from VM when settings are reloaded or reset
            _vm.Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(_vm.Settings.Password))
                    MqttPasswordBox.Password = _vm.Settings.Password;

                if (e.PropertyName == nameof(_vm.Settings.SipPassword))
                    SipPasswordBox.Password = _vm.Settings.SipPassword;
            };

            // Wire auto-scroll: whenever LogLines changes, scroll to the bottom
            _vm.Status.LogLines.CollectionChanged += OnLogLinesChanged;
        }

        private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_vm.Status.AutoScroll) return;
            if (e.Action != NotifyCollectionChangedAction.Add) return;

            LogScrollViewer.Dispatcher.InvokeAsync(
                () => LogScrollViewer.ScrollToBottom(),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void MqttPasswordBox_PasswordChanged(object _, RoutedEventArgs __)
        {
            _vm.Settings.Password = MqttPasswordBox.Password;
        }

        private void SipPasswordBox_PasswordChanged(object _, RoutedEventArgs __)
        {
            _vm.Settings.SipPassword = SipPasswordBox.Password;
        }

        private void BrowseRingingFile_Click(object sender, RoutedEventArgs e)
            => BrowseSoundFile("Ringing Sound File", path => _vm.Settings.RingingFile = path);

        private void BrowseRingtoneFile_Click(object sender, RoutedEventArgs e)
            => BrowseSoundFile("Ringtone File", path => _vm.Settings.RingtoneFile = path);

        private void BrowseHangupFile_Click(object sender, RoutedEventArgs e)
            => BrowseSoundFile("Hangup Sound File", path => _vm.Settings.HangupFile = path);

        private static void BrowseSoundFile(string title, Action<string> setter)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = $"Select {title}",
                Filter = "Audio Files|*.wav;*.mp3|All Files|*.*"
            };
            if (dlg.ShowDialog() == true)
                setter(dlg.FileName);
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _vm.Dispose();
        }
    }
}
