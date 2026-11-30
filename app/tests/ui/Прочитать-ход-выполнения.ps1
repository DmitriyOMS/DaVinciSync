# Ручная UI-проверка DaVinciSync через UI Automation.
# Запускает ОТДЕЛЬНУЮ тестовую копию программы (своя папка данных в %TEMP%,
# переменная DAVINCISYNC_DATA), рабочие проекты не трогает. Нужна сборка Release:
#   dotnet build app\DaVinciSync.slnx -c Release
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]; $S = [System.Windows.Automation.TreeScope]
$p = Get-Process DaVinciSync
$wins = $A::RootElement.FindAll($S::Children, (New-Object System.Windows.Automation.PropertyCondition ($A::ProcessIdProperty, $p.Id)))
$textCond = New-Object System.Windows.Automation.PropertyCondition ($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
foreach ($w in $wins) {
  $all = @($w) + @($w.FindAll($S::Descendants, (New-Object System.Windows.Automation.PropertyCondition ($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window))))
  foreach ($x in $all) {
    if ($x.Current.Name -ne "Выполнение проектов") { continue }
    (Get-Date -Format "HH:mm:ss") + " | " + (($x.FindAll($S::Descendants, $textCond) | ForEach-Object { $_.Current.Name } | Where-Object { $_ -match "%|файл|МБ|ГБ|Копир|Провер|Готово|Сохран" }) -join " | ")
  }
}
