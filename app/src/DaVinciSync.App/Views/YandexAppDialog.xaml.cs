using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using DaVinciSync.App.Services;

namespace DaVinciSync.App.Views;

public partial class YandexAppDialog : Window
{
    public YandexAppDialog(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        RedirectBox.Text = YandexAuth.RedirectUri;
        if (CloudAccounts.YandexApp is { } app)
        {
            IdBox.Text = app.ClientId;
            SecretBox.Password = app.ClientSecret;
        }
        Loaded += (_, _) => IdBox.Focus();
    }

    void Link_Navigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    void CopyRedirect_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(RedirectBox.Text);

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        var id = IdBox.Text.Trim();
        var secret = SecretBox.Password.Trim();
        if (id.Length < 16 || secret.Length < 16)
        {
            ErrorText.Text = "Заполните оба поля: их показывает Яндекс на странице созданного приложения.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        CloudAccounts.YandexApp = new CloudAppConfig { ClientId = id, ClientSecret = secret };
        DialogResult = true;
    }

    /// <summary>True — данные приложения есть (уже были или только что введены).</summary>
    public static bool Ensure(Window owner) =>
        CloudAccounts.YandexApp != null || new YandexAppDialog(owner).ShowDialog() == true;
}
