# Снимки окон DaVinciSync для руководства пользователя (docs\Руководство\img).
# Запускает ОТДЕЛЬНУЮ тестовую копию программы с демонстрационными проектами
# (папка данных в %TEMP%, рабочие проекты не трогает) и снимает окна через
# PrintWindow — работает и при заблокированном экране.
# Нужна сборка Release: dotnet build app\DaVinciSync.slnx -c Release
param([string]$Out = (Join-Path $PSScriptRoot "..\docs\Руководство\img"))

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot "..\app\src\DaVinciSync.App\bin\Release\net10.0-windows\DaVinciSync.exe"
$root = Join-Path $env:TEMP "davincisync-shots"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Snap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
  public struct RECT { public int L, T, R, B; }
}
"@

New-Item -ItemType Directory -Force $Out | Out-Null
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force "$root\data", "$root\demo\Работа\Отчёты", "$root\demo\Фото", "$root\demo\NAS\Документы", "$root\demo\NAS\Фото" | Out-Null
# Короткие пути на снимках: демонстрационная папка видна как диск (subst), после съёмки диск убирается.
$drive = @('Z:', 'Y:', 'X:', 'W:') | Where-Object { -not (Test-Path "$_\") } | Select-Object -First 1
subst $drive "$root\demo"
$demo = $drive
"квартальный отчёт" | Set-Content "$demo\Работа\Отчёты\Q4.xlsx"
"смета" | Set-Content "$demo\Работа\смета.docx"
$buf = New-Object byte[] (64MB); [System.Random]::new(7).NextBytes($buf)
$fs = [System.IO.File]::Create("$demo\Фото\отпуск.mp4"); for ($i = 0; $i -lt 40; $i++) { $fs.Write($buf, 0, $buf.Length) }; $fs.Close()

@{ StartWithWindows = $true; CloseAction = "Ask"; CloseToTray = $true; Projects = @(
  @{ Id = "p1"; Name = "Документы"; Enabled = $true
     Sources = @(@{ Id = "s1"; Path = "$demo\Работа"; Enabled = $true; Kind = "Folder" })
     Destinations = @(@{ Id = "d1"; Path = "$demo\NAS\Документы"; Kind = "Local"; Enabled = $true; Account = "" },
                      @{ Id = "d2"; Path = "/Архив"; Kind = "Yandex"; Enabled = $false; Account = "my.login" })
     Schedule = @{ Kind = "Daily"; EveryHours = 0; Time = "22:00"; Weekdays = @() } },
  @{ Id = "p2"; Name = "Фото"; Enabled = $true
     Sources = @(@{ Id = "s2"; Path = "$demo\Фото"; Enabled = $true; Kind = "Folder" })
     Destinations = @(@{ Id = "d3"; Path = "$demo\NAS\Фото"; Kind = "Local"; Enabled = $true; Account = "" })
     Schedule = @{ Kind = "Weekdays"; EveryHours = 0; Time = "09:30"; Weekdays = @("Monday", "Friday") } }
) } | ConvertTo-Json -Depth 6 | Set-Content "$root\data\settings.json" -Encoding utf8

$A = [System.Windows.Automation.AutomationElement]; $S = [System.Windows.Automation.TreeScope]
function Cond($prop, $val) { New-Object System.Windows.Automation.PropertyCondition ($prop, $val) }
function ByName($el, $name) { $el.FindFirst($S::Descendants, (Cond $A::NameProperty $name)) }
function Invoke($el) { $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Tab($main, $name) {
  $t = $main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::TabItem))) |
       Where-Object { ($_.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name }) -contains $name }
  $t.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Shot($el, $file) {
  $h = [IntPtr]$el.Current.NativeWindowHandle
  $r = New-Object Snap+RECT
  [void][Snap]::DwmGetWindowAttribute($h, 9, [ref]$r, 16)   # видимые границы без тени
  $w0 = New-Object Snap+RECT; [void][Snap]::GetWindowRect($h, [ref]$w0)
  $bmp = New-Object System.Drawing.Bitmap ($w0.R - $w0.L), ($w0.B - $w0.T)
  $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
  [void][Snap]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc); $g.Dispose()
  $crop = New-Object System.Drawing.Rectangle ($r.L - $w0.L), ($r.T - $w0.T), ($r.R - $r.L), ($r.B - $r.T)
  $bmp.Clone($crop, $bmp.PixelFormat).Save((Join-Path $Out $file)); $bmp.Dispose()
  "  $file"
}
function Dialog($pid0, $title) {
  for ($i = 0; $i -lt 20; $i++) {
    $d = $A::RootElement.FindAll($S::Descendants, (Cond $A::ProcessIdProperty $pid0)) | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window -and $_.Current.Name -eq $title } | Select-Object -First 1
    if ($d) { return $d }; Start-Sleep -Milliseconds 300 }
}

$env:DAVINCISYNC_DATA = "$root\data"
try {
  $p = Start-Process $exe -PassThru
  Start-Sleep 5
  $main = $A::RootElement.FindFirst($S::Children, (Cond $A::ProcessIdProperty $p.Id))
  [void][Snap]::SetWindowPos([IntPtr]$main.Current.NativeWindowHandle, [IntPtr]::Zero, 40, 40, 1180, 760, 0x14)
  Start-Sleep 1
  Shot $main "01-проекты.png"

  # расписание
  Invoke (ByName $main "Изменить")
  $d = Dialog $p.Id "Расписание проекта"; if ($d) { Start-Sleep 1; Shot $d "02-расписание.png"; Invoke (ByName $d "Отмена") }

  # выполнение: запуск проекта «Фото» (2,5 ГБ)
  $list = $main.FindFirst($S::Descendants, (Cond $A::AutomationIdProperty "ProjectList"))
  ($list.FindAll($S::Children, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem)))[1]).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep 1
  Invoke (ByName $main "Запустить проект")
  Start-Sleep 4
  Shot $main "03-выполнение.png"
  for ($i = 0; $i -lt 60; $i++) { Start-Sleep 1; if (ByName $main "Все проекты обработаны") { break }; if ((ByName $main "Остановить").Current.IsEnabled -eq $false) { break } }
  Start-Sleep 1

  Tab $main "Журнал"; Start-Sleep 1; Shot $main "04-журнал.png"
  Tab $main "Настройки"; Start-Sleep 1; Shot $main "05-настройки.png"
  Tab $main "Проекты"; Start-Sleep 1

  # вопрос при закрытии
  $main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
  $d = Dialog $p.Id "Закрыть окно?"; if ($d) { Start-Sleep 1; Shot $d "06-закрытие.png"; Invoke (ByName $d "Отмена") }
} finally {
  Get-Process DaVinciSync -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Resolve-Path $exe).Path } | Stop-Process -Force
  Start-Sleep 1
  if ($drive) { subst $drive /D }
  Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item Env:DAVINCISYNC_DATA -ErrorAction SilentlyContinue
}
