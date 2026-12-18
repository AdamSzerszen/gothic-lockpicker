using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Threading;

namespace GothicLockpicker.App.Views;

public partial class StatusView : UserControl
{
    public StatusView()
    {
        InitializeComponent();
        ((INotifyCollectionChanged)LogList.Items).CollectionChanged += OnLogChanged;
    }

    /// <summary>Keeps the log scrolled to the newest entry.</summary>
    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || LogList.Items.Count == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        });
    }
}
