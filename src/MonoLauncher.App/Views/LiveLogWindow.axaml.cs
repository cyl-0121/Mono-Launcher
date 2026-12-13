using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using MonoLauncher.App.ViewModels;
using MonoLauncher.Core.Launch;

namespace MonoLauncher.App.Views;

/// <summary>
/// Standalone console window for a running game ("显示 MC 的实时日志").
/// The window owns its view model and disposes it on close so the registry subscription
/// never leaks between openings.
/// </summary>
public partial class LiveLogWindow : Window
{
    private readonly LiveLogViewModel _vm;
    private ListBox? _list;
    private ScrollViewer? _scroller;

    public LiveLogWindow() : this(null) { }

    public LiveLogWindow(GameSession? session)
    {
        InitializeComponent();
        _vm = new LiveLogViewModel(session);
        DataContext = _vm;

        _vm.ScrollRequested += ScrollToEnd;
        _list = this.FindControl<ListBox>("LogList");
        if (_list is not null)
        {
            _list.Loaded += (_, _) => _scroller ??= FindScrollViewer(_list);
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>Switches the console to another running game (called when re-using the window).</summary>
    public void SelectSession(GameSession session)
    {
        _vm.ReloadSessions();
        _vm.SelectedSession = _vm.Sessions.FirstOrDefault(s => s.ProcessId == session.ProcessId);
    }

    private void ScrollToEnd()
    {
        if (_scroller is null && _list is not null) _scroller = FindScrollViewer(_list);
        _scroller?.ScrollToEnd();
    }

    private static ScrollViewer? FindScrollViewer(Control control) =>
        control.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    protected override void OnClosed(EventArgs e)
    {
        _vm.ScrollRequested -= ScrollToEnd;
        _vm.Dispose();
        base.OnClosed(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
