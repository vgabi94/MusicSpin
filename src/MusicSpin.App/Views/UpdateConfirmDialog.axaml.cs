using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using MusicSpin.App.ViewModels;

namespace MusicSpin.App.Views;

/// <summary>
/// Update confirmation dialog. Opening focuses Cancel so accidental Enter/Space does not trigger an install;
/// closing restores the previous focus.
/// </summary>
public partial class UpdateConfirmDialog : UserControl
{
    private UpdateConfirmViewModel? _viewModel;
    private IInputElement? _returnFocus;

    public UpdateConfirmDialog() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }

        _viewModel = DataContext as UpdateConfirmViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UpdateConfirmViewModel.IsOpen) || TopLevel.GetTopLevel(this)?.FocusManager is not { } focus)
        {
            return;
        }

        if (_viewModel!.IsOpen)
        {
            _returnFocus = focus.GetFocusedElement();
            Dispatcher.UIThread.Post(() => CancelUpdate.Focus(), DispatcherPriority.Loaded);
            return;
        }

        var back = _returnFocus;
        _returnFocus = null;
        if (back is Visual { IsEffectivelyVisible: true } && back.Focusable)
        {
            back.Focus();
        }
        else
        {
            focus.Focus(null);
        }
    }
}
