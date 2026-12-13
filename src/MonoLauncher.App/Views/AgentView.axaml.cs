using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using MonoLauncher.App.ViewModels;

namespace MonoLauncher.App.Views;

public partial class AgentView : UserControl
{
    private AgentViewModel? _vm;

    public AgentView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
        _vm = DataContext as AgentViewModel;
        if (_vm is not null)
            _vm.Messages.CollectionChanged += OnMessagesChanged;
    }

    /// <summary>
    /// Releasing the subscription here matters because the view model is a long-lived singleton:
    /// leaving the page used to keep the old control (and one more handler per visit) alive.
    /// </summary>
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
            _vm = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Coming back to the page re-attaches; subscribe again if the data context survived.
        if (_vm is null && DataContext is AgentViewModel vm)
        {
            _vm = vm;
            _vm.Messages.CollectionChanged += OnMessagesChanged;
        }
    }

    private bool _scrollQueued;

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A burst of tool messages would otherwise queue one scroll per message.
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (ChatList.ItemCount > 0)
                ChatList.ScrollIntoView(ChatList.ItemCount - 1);
        }, DispatcherPriority.Background);
    }
}
