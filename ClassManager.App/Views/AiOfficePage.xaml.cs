using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClassManager.App.Models;
using ClassManager.App.Services;
using ClassManager.App.ViewModels;

namespace ClassManager.App.Views;

public partial class AiOfficePage : Page
{
    private AiOfficeViewModel? _viewModel;
    private readonly HashSet<ChatItem> _observedItems = new();
    private readonly DispatcherTimer _scrollTimer;
    private ScrollViewer? _messageScroll;
    private bool _followLatest = true;
    private bool _isComposing;

    public AiOfficePage()
    {
        InitializeComponent();
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _scrollTimer.Tick += (_, _) =>
        {
            _scrollTimer.Stop();
            if (_followLatest && _messageScroll is not null) _messageScroll.ScrollToEnd();
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += (_, _) => { if (IsLoaded) BindViewModel(); };
        TextCompositionManager.AddPreviewTextInputStartHandler(InputBox, (_, _) => _isComposing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(InputBox, (_, _) => _isComposing = true);
        TextCompositionManager.AddPreviewTextInputHandler(InputBox, (_, _) => _isComposing = false);
        InputBox.LostKeyboardFocus += (_, _) => _isComposing = false;
        PreviewKeyDown += OnPagePreviewKeyDown;
        MessageList.PreviewMouseDown += (_, e) =>
        {
            var node = e.OriginalSource as DependencyObject;
            while (node is Visual && !ReferenceEquals(node, MessageList))
            {
                if (node is ScrollBar) { _followLatest = false; _scrollTimer.Stop(); break; }
                node = VisualTreeHelper.GetParent(node);
            }
        };
        MessageList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.PageUp or Key.Home or Key.Up) { _followLatest = false; _scrollTimer.Stop(); }
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PageHeightBinder.Attach(this, Root);
        MessageList.ApplyTemplate();
        _messageScroll = FindVisualChild<ScrollViewer>(MessageList);
        if (_messageScroll is not null) _messageScroll.ScrollChanged += OnScrollChanged;
        BindViewModel();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 首次测量就必须有限高；等 Loaded 后才约束会先实例化整段历史，虚拟化失效。
        var ancestor = VisualTreeHelper.GetParent(this);
        while (ancestor is not null)
        {
            if (ancestor is Wpf.Ui.Controls.NavigationView host && host.ActualHeight > 0)
            { Root.MaxHeight = host.ActualHeight; break; }
            ancestor = VisualTreeHelper.GetParent(ancestor);
        }
        return base.MeasureOverride(availableSize);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _scrollTimer.Stop();
        _viewModel?.SaveDraft();
        UnbindViewModel();
        if (_messageScroll is not null) _messageScroll.ScrollChanged -= OnScrollChanged;
        _messageScroll = null;
    }

    private void BindViewModel()
    {
        UnbindViewModel();
        _viewModel = DataContext as AiOfficeViewModel;
        if (_viewModel is null) return;
        _viewModel.Messages.CollectionChanged += OnMessagesChanged;
        _viewModel.PropertyChanged += OnViewModelChanged;
        ObserveMessages();
        _followLatest = true;
        UpdatePaneLayout();
        QueueScroll();
    }

    private void UnbindViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.Messages.CollectionChanged -= OnMessagesChanged;
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }
        foreach (var item in _observedItems) item.PropertyChanged -= OnMessageChanged;
        _observedItems.Clear();
        _viewModel = null;
    }

    private void ObserveMessages()
    {
        var current = _viewModel?.Messages.ToHashSet() ?? new HashSet<ChatItem>();
        foreach (var removed in _observedItems.Except(current).ToList())
        { removed.PropertyChanged -= OnMessageChanged; _observedItems.Remove(removed); }
        foreach (var added in current.Except(_observedItems).ToList())
        { added.PropertyChanged += OnMessageChanged; _observedItems.Add(added); }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveMessages();
        if (e.Action == NotifyCollectionChangedAction.Reset || e.NewItems?.OfType<ChatItem>().Any(m => m.IsUser) == true) _followLatest = true;
        QueueScroll();
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatItem.Content) or nameof(ChatItem.IsStreaming) or nameof(ChatItem.ToolGroupSummary)) QueueScroll();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AiOfficeViewModel.IsSidebarOpen) or nameof(AiOfficeViewModel.IsArtifactPaneOpen)) UpdatePaneLayout();
        if (e.PropertyName == nameof(AiOfficeViewModel.SelectedConversation))
        { _followLatest = true; QueueScroll(); }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, _messageScroll) || _messageScroll is null) return;
        // 虚拟化重新估算高度也会改变偏移；只有用户输入才暂停跟随，布局变化不能误判。
        if (!_followLatest && Math.Abs(e.ExtentHeightChange) < 0.1 && Math.Abs(e.VerticalChange) > 0.1
            && _messageScroll.ScrollableHeight - _messageScroll.VerticalOffset < 40) _followLatest = true;
        if (Math.Abs(e.ExtentHeightChange) > 0.1 && _followLatest) QueueScroll();
        JumpToLatest.Visibility = !_followLatest && _messageScroll.ScrollableHeight > 60 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QueueScroll()
    {
        if (_followLatest && !_scrollTimer.IsEnabled) _scrollTimer.Start();
    }

    private void OnMessagesPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_messageScroll is null || _messageScroll.ScrollableHeight <= 0) return;
        // 代码块有独立滚动范围时先交给它；到边缘后才滚动整段对话。
        var node = e.OriginalSource as DependencyObject;
        while (node is not null && !ReferenceEquals(node, MessageList))
        {
            if (node is ScrollViewer inner && !ReferenceEquals(inner, _messageScroll) && inner.ScrollableHeight > 0
                && (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight)) return;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        if (e.Delta > 0) { _followLatest = false; _scrollTimer.Stop(); }
        _messageScroll.ScrollToVerticalOffset(Math.Clamp(_messageScroll.VerticalOffset - e.Delta / 3.0, 0, _messageScroll.ScrollableHeight));
        e.Handled = true;
    }

    private void OnJumpToLatestClick(object sender, RoutedEventArgs e)
    {
        _followLatest = true;
        JumpToLatest.Visibility = Visibility.Collapsed;
        if (MessageList.Items.Count > 0) MessageList.ScrollIntoView(MessageList.Items[^1]);
        _messageScroll?.ScrollToEnd();
        QueueScroll();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePaneLayout();

    private void UpdatePaneLayout()
    {
        if (_viewModel is null || Root.ActualWidth <= 0) return;
        var width = Root.ActualWidth;
        var sidebar = _viewModel.IsSidebarOpen ? 228d : 0;
        if (_viewModel.IsArtifactPaneOpen && width - sidebar < 970) sidebar = 0;
        // 窄屏主动收起历史以保留阅读宽度；仍可用左上角按钮展开。
        if (width < 660) sidebar = _viewModel.IsSidebarOpen && !_viewModel.IsArtifactPaneOpen ? 200 : 0;
        SidebarColumn.Width = new GridLength(sidebar);
        ConversationSidebar.Visibility = sidebar > 0 ? Visibility.Visible : Visibility.Collapsed;
        var open = _viewModel.IsArtifactPaneOpen;
        var overlay = open && width - sidebar < 900;
        PreviewColumn.Width = new GridLength(open && !overlay ? 370 : 0);
        Grid.SetColumn(PreviewPane, overlay ? 1 : 2);
        PreviewPane.Width = overlay ? Math.Min(390, Math.Max(280, width - sidebar)) : double.NaN;
        PreviewPane.HorizontalAlignment = overlay ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Panel.SetZIndex(PreviewPane, overlay ? 20 : 0);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _viewModel is { CanSwitchConversation: true } && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths && _viewModel is not null)
            await _viewModel.AddAttachmentsAsync(paths);
        e.Handled = true;
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 中文候选词的 Enter 应由输入法处理，而非发送消息。
        if (_isComposing || e.Key == Key.ImeProcessed || e.Key is not (Key.Enter or Key.Return)) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0)
        {
            var start = InputBox.SelectionStart;
            InputBox.SelectedText = Environment.NewLine;
            InputBox.CaretIndex = start + Environment.NewLine.Length;
        }
        else if (_viewModel is { CanSend: true })
        {
            _followLatest = true;
            _viewModel.SendCommand.Execute(null);
        }
        e.Handled = true;
    }

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel is { IsArtifactPaneOpen: true }) { _viewModel.IsArtifactPaneOpen = false; e.Handled = true; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N && _viewModel is { CanSwitchConversation: true })
        { _viewModel.NewConversationCommand.Execute(null); InputBox.Focus(); e.Handled = true; }
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnRenameVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox box && box.IsVisible) Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    private void OnRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: AiConversation conversation }) return;
        if (e.Key == Key.Enter) { _viewModel?.CommitRenameCommand.Execute(conversation); e.Handled = true; }
        if (e.Key == Key.Escape) { _viewModel?.CancelRenameCommand.Execute(conversation); e.Handled = true; }
    }

    private void OnConfigureKeyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = new AiKeySettingsWindow { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() == true) _viewModel?.ReloadModels();
        }
        catch (Exception ex) { MessageBox.Show("打开设置窗口失败：" + ex.Message, "AI 服务设置", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T target) return target;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
