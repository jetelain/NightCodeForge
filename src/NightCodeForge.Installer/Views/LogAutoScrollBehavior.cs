namespace NightCodeForge.Installer.Views;

using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

/// <summary>
/// Attached Avalonia behavior that scrolls a <see cref="ScrollViewer"/> to its end whenever
/// the child <see cref="ItemsControl"/>'s <see cref="INotifyCollectionChanged"/> source updates.
/// </summary>
public static class LogAutoScrollBehavior
{
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>(
            "Enabled",
            typeof(LogAutoScrollBehavior));

    private static readonly ConditionalWeakTable<ScrollViewer, SubscriptionState> Subscriptions = new();

    static LogAutoScrollBehavior()
    {
        EnabledProperty.Changed.AddClassHandler<ScrollViewer>(OnEnabledChanged);
    }

    public static bool GetEnabled(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        return scrollViewer.GetValue(EnabledProperty);
    }

    public static void SetEnabled(ScrollViewer scrollViewer, bool value)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        scrollViewer.SetValue(EnabledProperty, value);
    }

    private static void OnEnabledChanged(ScrollViewer scrollViewer, AvaloniaPropertyChangedEventArgs args)
    {
        Detach(scrollViewer);
        if (args.NewValue is true)
        {
            Attach(scrollViewer);
        }
    }

    private static void Attach(ScrollViewer scrollViewer)
    {
        var state = new SubscriptionState(scrollViewer);
        Subscriptions.AddOrUpdate(scrollViewer, state);

        scrollViewer.Loaded += state.OnLoaded;
        scrollViewer.Unloaded += state.OnUnloaded;
        scrollViewer.PropertyChanged += state.OnScrollViewerPropertyChanged;
        state.RefreshItemsControlBinding();
    }

    private static void Detach(ScrollViewer scrollViewer)
    {
        if (!Subscriptions.TryGetValue(scrollViewer, out var state))
        {
            return;
        }

        scrollViewer.Loaded -= state.OnLoaded;
        scrollViewer.Unloaded -= state.OnUnloaded;
        scrollViewer.PropertyChanged -= state.OnScrollViewerPropertyChanged;
        state.Dispose();
        Subscriptions.Remove(scrollViewer);
    }

    private sealed class SubscriptionState(ScrollViewer scrollViewer) : IDisposable
    {
        private const double NearBottomTolerancePx = 32.0;

        private ItemsControl? _itemsControl;
        private INotifyCollectionChanged? _collection;
        private bool _isLoaded;
        private bool _disposed;
        private bool _scrollQueued;

        public void OnLoaded(object? sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            RefreshItemsControlBinding();
            ScheduleScrollToEnd();
        }

        public void OnUnloaded(object? sender, RoutedEventArgs e)
        {
            _isLoaded = false;
            UnhookCollection();
            UnhookItemsControl();
        }

        public void OnScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ContentControl.ContentProperty)
            {
                RefreshItemsControlBinding();
            }
        }

        public void RefreshItemsControlBinding()
        {
            var nextItemsControl = scrollViewer.Content as ItemsControl;
            if (!ReferenceEquals(_itemsControl, nextItemsControl))
            {
                UnhookItemsControl();
                _itemsControl = nextItemsControl;
            }

            if (_itemsControl is not null)
            {
                _itemsControl.PropertyChanged -= OnItemsControlPropertyChanged;
                _itemsControl.PropertyChanged += OnItemsControlPropertyChanged;
            }

            HookCollection(_itemsControl?.ItemsSource as INotifyCollectionChanged);
        }

        private void OnItemsControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ItemsControl.ItemsSourceProperty)
            {
                HookCollection(_itemsControl?.ItemsSource as INotifyCollectionChanged);
                ScheduleScrollToEnd();
            }
        }

        private void HookCollection(INotifyCollectionChanged? next)
        {
            if (ReferenceEquals(_collection, next))
            {
                return;
            }

            UnhookCollection();
            _collection = next;
            if (_collection is not null)
            {
                _collection.CollectionChanged += OnCollectionChanged;
            }
        }

        private void UnhookItemsControl()
        {
            if (_itemsControl is not null)
            {
                _itemsControl.PropertyChanged -= OnItemsControlPropertyChanged;
            }
        }

        private void UnhookCollection()
        {
            if (_collection is not null)
            {
                _collection.CollectionChanged -= OnCollectionChanged;
                _collection = null;
            }
        }

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add ||
                (e.Action == NotifyCollectionChangedAction.Replace && IsNearBottom()))
            {
                ScheduleScrollToEnd();
            }
        }

        private bool IsNearBottom() =>
            scrollViewer.Extent.Height <= scrollViewer.Viewport.Height ||
            scrollViewer.Offset.Y >= scrollViewer.Extent.Height - scrollViewer.Viewport.Height - NearBottomTolerancePx;

        private void ScheduleScrollToEnd()
        {
            if (_disposed || !_isLoaded || _scrollQueued)
            {
                return;
            }

            _scrollQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _scrollQueued = false;
                if (_disposed || !_isLoaded)
                {
                    return;
                }

                scrollViewer.ScrollToEnd();
            }, DispatcherPriority.Background);
        }

        public void Dispose()
        {
            _disposed = true;
            _isLoaded = false;
            UnhookCollection();
            UnhookItemsControl();
            _itemsControl = null;
        }
    }
}
