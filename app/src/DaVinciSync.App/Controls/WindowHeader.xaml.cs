using System.Windows;
using System.Windows.Controls;

namespace DaVinciSync.App.Controls;

public partial class WindowHeader : UserControl
{
    public static readonly DependencyProperty CaptionProperty =
        DependencyProperty.Register(nameof(Caption), typeof(string), typeof(WindowHeader), new PropertyMetadata("DaVinciSync"));

    public string Caption
    {
        get => (string)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    public WindowHeader() => InitializeComponent();
}
