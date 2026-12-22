using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace VRPhoneGUI.ViewModels
{
    /// <summary>
    /// Log buffer that takes a batch of lines with one Reset notification instead of one
    /// Add (and one Remove for the trimmed head) per line.
    /// </summary>
    public sealed class LogLineCollection : ObservableCollection<string>
    {
        public void AppendCapped(IReadOnlyList<string> lines, int max)
        {
            if (lines.Count == 0) return;
            CheckReentrancy();
            for (int i = Math.Max(0, lines.Count - max); i < lines.Count; i++) Items.Add(lines[i]);
            int excess = Items.Count - max;
            if (excess > 0)
            {
                if (Items is List<string> list) list.RemoveRange(0, excess);
                else for (int i = 0; i < excess; i++) Items.RemoveAt(0);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
