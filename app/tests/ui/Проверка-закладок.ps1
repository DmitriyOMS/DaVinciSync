# Ручная UI-проверка DaVinciSync через UI Automation.
# Запускает ОТДЕЛЬНУЮ тестовую копию программы (своя папка данных в %TEMP%,
# переменная DAVINCISYNC_DATA), рабочие проекты не трогает. Нужна сборка Release:
#   dotnet build app\DaVinciSync.slnx -c Release
$root = Join-Path $env:TEMP "davincisync-tabtest"
$exe = Join-Path $PSScriptRoot "..\..\src\DaVinciSync.App\bin\Release\net10.0-windows\DaVinciSync.exe"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force "$root\data", "$root\src\Видео", "$root\dst" | Out-Null
$buf = New-Object byte[] (64MB); [System.Random]::new(1).NextBytes($buf)
$fs = [System.IO.File]::Create("$root\src\Видео\фильм.mkv"); for ($i = 0; $i -lt 24; $i++) { $fs.Write($buf, 0, $buf.Length) }; $fs.Close()
@{ StartWithWindows = $false; CloseAction = "Ask"; Projects = @(@{ Id = "p1"; Name = "Проверка закладок"; Enabled = $true
   Sources = @(@{ Id = "s1"; Path = "$root\src\Видео"; Enabled = $true; Kind = "Folder" })
   Destinations = @(@{ Id = "d1"; Path = "$root\dst"; Kind = "Local"; Enabled = $true; Account = "" })
   Schedule = @{ Kind = "Off"; EveryHours = 0; Time = ""; Weekdays = @() } }) } |
  ConvertTo-Json -Depth 6 | Set-Content "$root\data\settings.json" -Encoding utf8

$A = [System.Windows.Automation.AutomationElement]; $S = [System.Windows.Automation.TreeScope]
function Cond($prop, $val) { New-Object System.Windows.Automation.PropertyCondition ($prop, $val) }
function ByName($el, $name) { $el.FindFirst($S::Descendants, (Cond $A::NameProperty $name)) }
function Texts($el) { ($el.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name }) }
function Selected($main) { ($main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::TabItem))) | Where-Object { $_.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } | ForEach-Object { (Texts $_) -join " " }) }

$env:DAVINCISYNC_DATA = "$root\data"
try {
  $p = Start-Process $exe -PassThru
  Start-Sleep 5
  $main = $A::RootElement.FindFirst($S::Children, (Cond $A::ProcessIdProperty $p.Id))
  $tabs = $main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::TabItem))) | ForEach-Object { (Texts $_) -join " " }
  "tabs: " + ($tabs -join " | ")
  "selected at start: " + (Selected $main)

  "buttons: " + (($main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button))) | ForEach-Object { $_.Current.Name }) -join ", ")
  "texts: " + ((Texts $main | Select-Object -First 15) -join ", ")
  (ByName $main "Запустить проект").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 1500
  "selected after run: " + (Selected $main)
  "during run: " + ((Texts $main | Where-Object { $_ -match "%|МБ|Копир|Провер" }) -join " | ")
  for ($i = 0; $i -lt 40; $i++) { Start-Sleep 1; if ((Texts $main) -match "Все проекты обработаны") { break } }
  "after run: " + ((Texts $main | Where-Object { $_ -match "Готово|обработаны" }) -join " | ")

  $log = $main.FindFirst($S::Descendants, (Cond $A::NameProperty "Журнал"))
  ($main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::TabItem))) | Where-Object { (Texts $_) -contains "Журнал" }).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep 1
  "log tab: " + ((Texts $main | Where-Object { $_ -match "Готово:|фильм" } | Select-Object -First 2) -join " | ")

  ($main.FindAll($S::Descendants, (Cond $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::TabItem))) | Where-Object { (Texts $_) -contains "Настройки" }).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep 1
  $combo = $main.FindFirst($S::Descendants, (Cond $A::AutomationIdProperty "CloseBox"))
  $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 500
  (ByName $main "Сворачивать в трей").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep 1
  "saved CloseAction: " + ((Get-Content "$root\data\settings.json" -Raw | ConvertFrom-Json).CloseAction)

  try {
    $b = $main.Current.BoundingRectangle
    $bmp = New-Object System.Drawing.Bitmap ([int]$b.Width), ([int]$b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen([int]$b.X, [int]$b.Y, 0, 0, $bmp.Size)
    $bmp.Save((Join-Path $env:TEMP "davincisync-tabs.png"))
    "screenshot ok"
  } catch { "screenshot failed: " + $_.Exception.Message }
} finally {
  Get-Process DaVinciSync -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
  Start-Sleep 1
  Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item Env:DAVINCISYNC_DATA
}
