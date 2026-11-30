# Ручная UI-проверка DaVinciSync через UI Automation.
# Запускает ОТДЕЛЬНУЮ тестовую копию программы (своя папка данных в %TEMP%,
# переменная DAVINCISYNC_DATA), рабочие проекты не трогает. Нужна сборка Release:
#   dotnet build app\DaVinciSync.slnx -c Release
$root = Join-Path $env:TEMP "davincisync-cltest"
$exe = Join-Path $PSScriptRoot "..\..\src\DaVinciSync.App\bin\Release\net10.0-windows\DaVinciSync.exe"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force "$root\data" | Out-Null
$A = [System.Windows.Automation.AutomationElement]; $S = [System.Windows.Automation.TreeScope]
function ByName($el, $name) { $el.FindFirst($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($A::NameProperty, $name))) }
function Invoke($el) { $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }

$env:DAVINCISYNC_DATA = "$root\data"
try {
  $p = Start-Process $exe -PassThru
  Start-Sleep 5
  $main = $A::RootElement.FindFirst($S::Children, (New-Object System.Windows.Automation.PropertyCondition ($A::ProcessIdProperty, $p.Id)))
  $main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
  Start-Sleep 2
  $dlg = ByName $main "Закрыть окно?"
  "close question shown: " + ($null -ne $dlg)
  "checkbox: " + ((ByName $main "Сворачивать в трей").GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState)
  Invoke (ByName $main "ОК")
  Start-Sleep 2
  $p.Refresh()
  "process alive after tray: " + (-not $p.HasExited)
  "main window visible: " + ($null -ne $A::RootElement.FindFirst($S::Children, (New-Object System.Windows.Automation.PropertyCondition ($A::ProcessIdProperty, $p.Id))))
  Stop-Process -Id $p.Id -Force; Start-Sleep 1
  # второй сценарий: снять флажок → ОК → программа завершается
  $p = Start-Process $exe -PassThru
  Start-Sleep 5
  $main = $A::RootElement.FindFirst($S::Children, (New-Object System.Windows.Automation.PropertyCondition ($A::ProcessIdProperty, $p.Id)))
  $main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
  Start-Sleep 2
  (ByName $main "Сворачивать в трей").GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
  Invoke (ByName $main "ОК")
  Start-Sleep 3
  $p.Refresh()
  "unchecked + OK -> exited: " + $p.HasExited
  "remembered CloseToTray: " + ((Get-Content "$root\data\settings.json" -Raw | ConvertFrom-Json).CloseToTray)
} finally {
  Get-Process DaVinciSync -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
  Start-Sleep 1
  Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
  Remove-Item Env:DAVINCISYNC_DATA
}
