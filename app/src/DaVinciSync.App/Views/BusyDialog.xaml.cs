using System.Windows;

namespace DaVinciSync.App.Views;

/// <summary>Окно ожидания с кнопкой «Отмена» (например, пока идёт вход в браузере).</summary>
public partial class BusyDialog : Window
{
    readonly CancellationTokenSource _cts = new();

    BusyDialog(Window owner, string title, string body)
    {
        InitializeComponent();
        if (owner.IsVisible) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;
        TitleText.Text = title;
        BodyText.Text = body;
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _cts.Cancel();

    /// <summary>Выполняет работу, показывая окно. Отмена — OperationCanceledException.</summary>
    public static async Task<T> RunAsync<T>(Window owner, string title, string body, Func<CancellationToken, Task<T>> work)
    {
        var d = new BusyDialog(owner, title, body);
        d.Closing += (_, _) => d._cts.Cancel();
        var task = work(d._cts.Token);
        _ = task.ContinueWith(_ => d.Dispatcher.BeginInvoke(() => { if (d.IsVisible) d.Close(); }));
        if (!task.IsCompleted) d.ShowDialog();
        return await task;
    }
}
