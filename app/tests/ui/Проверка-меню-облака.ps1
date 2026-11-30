# Ручная UI-проверка DaVinciSync через UI Automation.
# Запускает ОТДЕЛЬНУЮ тестовую копию программы (своя папка данных в %TEMP%,
# переменная DAVINCISYNC_DATA), рабочие проекты не трогает. Нужна сборка Release:
#   dotnet build app\DaVinciSync.slnx -c Release
$root = Join-Path $env:TEMP "davincisync-ctest"
$exe = Join-Path $PSScriptRoot "..\..\src\DaVinciSync.App\bin\Release\net10.0-windows\DaVinciSync.exe"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force "$root\data", "$root\src" | Out-Null
@{ StartWithWindows = $false; Projects = @(@{ Id = "p1"; Name = "Облако"; Enabled = $true
   Sources = @(@{ Id = "s1"; Path = "$root\src"; Enabled = $true; Kind = "Folder" })
   Destinations = @(); Schedule = @{ Kind = "Off"; EveryHours = 0; Time = ""; Weekdays = @() } }) } |
  ConvertTo-Json -Depth 6 | Set-Content "$root\data\settings.json" -Encoding utf8

$env:DAVINCISYNC_DATA = "$root\data"
$p = Start-Process $exe -PassThru
Start-Sleep 5
$A = [System.Windows.Automation.AutomationElement]
$S = [System.Windows.Automation.TreeScope]
function ByName($el, $name) { $el.FindFirst($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($A::NameProperty, $name))) }
$main = $A::RootElement.FindFirst($S::Children, (New-Object System.Windows.Automation.PropertyCondition ($A::ProcessIdProperty, $p.Id)))
(ByName $main "Облако ▾").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep 1
$menuItem = $A::RootElement.FindFirst($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($A::NameProperty, "Яндекс Диск…")))
"menu item found: " + ($null -ne $menuItem)
$menuItem.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep 2
$dlg = ByName $main "Подключение Яндекс Диска"
"registration dialog: " + ($null -ne $dlg)
$texts = $dlg.FindAll($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit))) | ForEach-Object {
  try { $_.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { "" } }
"redirect field: " + ($texts -join " | ")
Stop-Process -Id $p.Id -Force
Remove-Item $root -Recurse -Force
