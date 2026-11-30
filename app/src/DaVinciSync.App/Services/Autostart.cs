using Microsoft.Win32;

namespace DaVinciSync.App.Services;

/// <summary>«Запускать при запуске Windows»: запись в автозагрузке текущего пользователя.
/// При автозапуске программа стартует свёрнутой в трей (ключ --tray).</summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "DaVinciSync";
    public const string TrayArg = "--tray";

    static string Command => $"\"{Environment.ProcessPath}\" {TrayArg}";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(ValueName) is string;
    }

    /// <summary>Тестовая копия (своя папка данных, DAVINCISYNC_DATA) автозагрузку Windows не трогает:
    /// иначе она перезаписала бы настройку установленной программы.</summary>
    static bool IsTestCopy => Environment.GetEnvironmentVariable("DAVINCISYNC_DATA") is { Length: > 0 };

    public static void Set(bool enabled)
    {
        if (IsTestCopy) return;
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            // Путь обновляется, если программу переустановили в другую папку.
            if (k.GetValue(ValueName) as string != Command) k.SetValue(ValueName, Command);
        }
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
