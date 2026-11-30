using System.Windows;

namespace DaVinciSync.App.Views;

public partial class InputDialog : Window
{
    public InputDialog(Window owner, string title, string value)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        TitleText.Text = title;
        Input.Text = value;
        Loaded += (_, _) => { Input.Focus(); Input.SelectAll(); };
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Input.Text)) return;
        DialogResult = true;
    }

    public static string? Ask(Window owner, string title, string value)
    {
        var d = new InputDialog(owner, title, value);
        return d.ShowDialog() == true ? d.Input.Text.Trim() : null;
    }
}
