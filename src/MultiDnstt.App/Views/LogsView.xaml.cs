using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MultiDnstt.App.ViewModels;

namespace MultiDnstt.App.Views;

public partial class LogsView
{
    private bool _scrollQueued;

    public LogsView()
    {
        InitializeComponent();
        Loaded += (_, _) => QueueScrollToBottom();
        CollectionChangedEventManager.AddHandler(LogEntries.Items, OnEntriesChanged);
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueScrollToBottom();

    private void QueueScrollToBottom()
    {
        if (!IsLoaded || _scrollQueued)
        {
            return;
        }

        // A batch can replace the whole list. Scroll once after the items have been laid out.
        _scrollQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _scrollQueued = false;
            if (IsLoaded && LogEntries.HasItems && DataContext is not LogsViewModel { IsPaused: true })
            {
                FindScrollViewer(LogEntries)?.ScrollToBottom();
            }
        }, DispatcherPriority.Loaded);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer)
        {
            return viewer;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } childViewer)
            {
                return childViewer;
            }
        }

        return null;
    }
}
