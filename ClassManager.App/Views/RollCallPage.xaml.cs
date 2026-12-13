using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
using ClassManager.App.ViewModels;
using ClassManager.App.Models;
using ClassManager.App.Services;

namespace ClassManager.App.Views;

/// <summary>点名系统页（DataContext 由 NavigationPageProvider 注入）。</summary>
public partial class RollCallPage : Page
{
    private RollCallViewModel? _viewModel;
    private Window? _resultWindow;
    public RollCallPage()
    {
        InitializeComponent();

        // NavigationView 不给 Page 限高，这里把页面钉到宿主高度（详见 PageHeightBinder）
        Loaded += (_, _) => PageHeightBinder.Attach(this, Root);
        Loaded += (_, _) =>
        {
            _viewModel = DataContext as RollCallViewModel;
            if (_viewModel is not null) _viewModel.ResultRevealed += OnResultRevealed;
        };
        Unloaded += (_, _) =>
        {
            if (_viewModel is not null) { _viewModel.CancelAnimation(); _viewModel.ResultRevealed -= OnResultRevealed; }
            _viewModel = null;
            _resultWindow?.Close(); _resultWindow = null;
        };
    }

    private void OnResultRevealed(object? sender, EventArgs e)
    {
        if (_viewModel is null) return;
        if (_viewModel.FollowResult && _viewModel.CurrentStudent is not null) StudentList.ScrollIntoView(_viewModel.CurrentStudent);
        if (_viewModel.EffectMode != RollEffectMode.None) UiMotion.Reveal(ResultPanel, _viewModel.EffectMode == RollEffectMode.Lively);
    }

    private void OnEnlargeClick(object sender, RoutedEventArgs e)
    {
        if (_resultWindow is { IsVisible: true }) { _resultWindow.Activate(); return; }
        var window = new RollResultWindow { Owner = Window.GetWindow(this), DataContext = DataContext };
        _resultWindow = window;
        window.Closed += (_, _) => _resultWindow = null;
        window.Show();
    }
}
