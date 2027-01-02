using System;
using Avalonia.Controls;
using Avalonia.Threading;
using TenantManager.App.ViewModels;

namespace TenantManager.App.Views;

public partial class ExpenseConfirmationWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public ExpenseConfirmationWindow()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => ViewModel?.Update();
    }

    public ExpenseConfirmationWindow(ExpenseConfirmationViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += Close;
    }

    private ExpenseConfirmationViewModel? ViewModel => DataContext as ExpenseConfirmationViewModel;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        CancelButton.Focus();
        _timer.Start();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The user must see how the save ends, but closing the application is never blocked:
        // the save then ends by itself or SQLite undoes it.
        if (ViewModel is { IsSaving: true } && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)
            e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        ViewModel?.Reject();
        base.OnClosed(e);
    }
}
