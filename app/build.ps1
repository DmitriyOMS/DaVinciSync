# Сборка DaVinciSync: тесты, публикация и инсталлятор.
# Запуск: двойной щелчок по build.cmd. Журнал пишется в build.log.
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Set-Location $PSScriptRoot
$log = Join-Path $PSScriptRoot 'build.log'
"DaVinciSync build $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')" | Out-File $log -Encoding utf8

function Step([string]$name, [scriptblock]$cmd) {
    Write-Host ""
    Write-Host "==> $name" -ForegroundColor Cyan
    "`n==> $name" | Out-File $log -Append -Encoding utf8
    & $cmd 2>&1 | Tee-Object -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) {
        "`nОШИБКА на шаге: $name (код $LASTEXITCODE)" | Out-File $log -Append -Encoding utf8
        Write-Host "Ошибка на шаге «$name». Журнал: $log" -ForegroundColor Red
        Read-Host "Нажмите Enter для выхода"
        exit 1
    }
}

Step 'Версия .NET SDK' { dotnet --version }
Step 'Сборка (Release)' { dotnet build DaVinciSync.slnx -c Release -nologo }
Step 'Тесты ядра' { dotnet test tests\DaVinciSync.Core.Tests\DaVinciSync.Core.Tests.csproj -c Release --no-build -nologo --logger "console;verbosity=normal" }
if (Test-Path artifacts\publish) { Remove-Item artifacts\publish -Recurse -Force }
Step 'Публикация (самодостаточная, win-x64)' { dotnet publish src\DaVinciSync.App\DaVinciSync.App.csproj -c Release -r win-x64 --self-contained true -o artifacts\publish -nologo }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
          "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
          "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    "`nInno Setup не найден" | Out-File $log -Append -Encoding utf8
    Write-Host "Inno Setup не найден — инсталлятор не собран." -ForegroundColor Red
    Read-Host "Нажмите Enter для выхода"; exit 1
}
Step 'Инсталлятор (Inno Setup)' { & $iscc installer\DaVinciSync.iss }

$setup = Get-ChildItem artifacts\installer\*.exe | Sort-Object LastWriteTime -Descending | Select-Object -First 1
"`nГОТОВО: $($setup.FullName)" | Out-File $log -Append -Encoding utf8
Write-Host ""
Write-Host "Готово. Инсталлятор: $($setup.FullName)" -ForegroundColor Green
Read-Host "Нажмите Enter для выхода"
