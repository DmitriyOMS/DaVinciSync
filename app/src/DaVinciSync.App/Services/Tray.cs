using System.Windows;
using Forms = System.Windows.Forms;

namespace DaVinciSync.App.Services;

/// <summary>Значок в системном трее: меню «Открыть окно / Запустить все / Выйти»,
/// подсказка с ходом выполнения и уведомления Windows.</summary>
public sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon _icon;

    public event Action? Clicked;
    public event Action? OpenRequested;
    public event Action? RunAllRequested;
    public event Action? ExitRequested;

    public Tray()
    {
        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Открыть окно", null, (_, _) => OpenRequested?.Invoke());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add(open);
        menu.Items.Add("Запустить все", null, (_, _) => RunAllRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выйти", null, (_, _) => ExitRequested?.Invoke());

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "DaVinciSync",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Clicked?.Invoke(); };
        _icon.BalloonTipClicked += (_, _) => Clicked?.Invoke();
    }

    static System.Drawing.Icon LoadIcon()
    {
        var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        using var s = res!.Stream;
        return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
    }

    /// <summary>Подсказка значка: ход выполнения или просто имя программы.</summary>
    public void SetStatus(string? text)
    {
        var t = string.IsNullOrEmpty(text) ? "DaVinciSync" : "DaVinciSync · " + text;
        _icon.Text = t.Length > 63 ? t[..62] + "…" : t;
    }

    /// <summary>Уведомление Windows.</summary>
    public void Notify(string title, string text, bool warning = true) =>
        _icon.ShowBalloonTip(8000, title, string.IsNullOrEmpty(text) ? " " : text,
                             warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
