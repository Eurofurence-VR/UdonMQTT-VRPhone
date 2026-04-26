using System.Collections.ObjectModel;
using VRPhoneGUI.Services;

namespace VRPhoneGUI.ViewModels
{
    public class PhonebookEntryViewModel : ViewModelBase
    {
        private string _name   = "";
        private string _number = "";
        private readonly Action _markDirty;

        public int    Slot   { get; }
        public string Name   { get => _name;   set { _name   = value; OnPropertyChanged(); _markDirty(); } }
        public string Number { get => _number; set { _number = value; OnPropertyChanged(); _markDirty(); } }

        public PhonebookEntryViewModel(int slot, Action markDirty)
        {
            Slot       = slot;
            _markDirty = markDirty;
        }
    }

    public class PhonebookViewModel : ViewModelBase
    {
        private const int SlotCount = 10;

        private readonly ConfigService _configService;
        private readonly Func<Task>? _sendPhonebook;
        private readonly Func<bool> _isServiceRunning;

        private bool _hasUnsavedChanges;
        public bool HasUnsavedChanges
        {
            get => _hasUnsavedChanges;
            private set => SetField(ref _hasUnsavedChanges, value);
        }

        private string _statusMessage = "";
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetField(ref _statusMessage, value);
        }

        public ObservableCollection<PhonebookEntryViewModel> Entries { get; } = new();

        public RelayCommand SaveCommand          { get; }
        public RelayCommand ReloadCommand        { get; }
        public RelayCommand SendPhonebookCommand { get; }

        public PhonebookViewModel(ConfigService configService, Func<Task>? sendPhonebook = null, Func<bool>? isServiceRunning = null)
        {
            _configService    = configService;
            _sendPhonebook    = sendPhonebook;
            _isServiceRunning = isServiceRunning ?? (() => false);

            for (int i = 0; i < SlotCount; i++)
                Entries.Add(new PhonebookEntryViewModel(i + 1, MarkDirty));

            LoadEntries(_configService.LoadConfig());

            SaveCommand          = new RelayCommand(Save);
            ReloadCommand        = new RelayCommand(Reload);
            SendPhonebookCommand = new RelayCommand(SendPhonebook, () => _isServiceRunning() && _sendPhonebook != null);
        }

        private void MarkDirty()
        {
            HasUnsavedChanges = true;
            StatusMessage     = "";
        }

        private void LoadEntries(VRPhoneController.Config config)
        {
            var saved = config.PhonebookEntries ?? new List<VRPhoneController.PhonebookEntry>();
            for (int i = 0; i < SlotCount; i++)
            {
                var entry = i < saved.Count ? saved[i] : null;
                Entries[i].Name   = entry?.Name   ?? "";
                Entries[i].Number = entry?.Number ?? "";
            }
        }

        private void Save()
        {
            var config = _configService.LoadConfig();
            config.PhonebookEntries = Entries
                .Select(e => new VRPhoneController.PhonebookEntry { Name = e.Name, Number = e.Number })
                .ToList();
            _configService.SaveConfig(config);
            HasUnsavedChanges = false;
            StatusMessage     = "Saved.";
        }

        private void Reload()
        {
            LoadEntries(_configService.LoadConfig());
            HasUnsavedChanges = false;
            StatusMessage     = "Phonebook reloaded from disk.";
        }

        private void SendPhonebook()
        {
            if (_sendPhonebook == null) return;
            StatusMessage = "Sending…";
            Task.Run(async () =>
            {
                try
                {
                    await _sendPhonebook().ConfigureAwait(false);
                    StatusMessage = "Phonebook sent.";
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Send failed: {ex.Message}";
                }
            });
        }
    }
}
