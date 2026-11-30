# DaVinciSync: установка средств разработки и сборки инсталлятора.
# Запуск: двойной щелчок по install-dev-tools.cmd (или из PowerShell).
# Всё ставится через winget из официальных источников. Окна разрешений
# Windows (UAC) подтверждайте сами.

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Step($text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor Cyan }

if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
    Write-Host "winget не найден. Установите «Установщик приложений» (App Installer) из Microsoft Store и запустите скрипт снова." -ForegroundColor Red
    Read-Host "Нажмите Enter для выхода"
    exit 1
}

$packages = @(
    @{ Id = 'Microsoft.DotNet.SDK.10';          Name = '.NET 10 SDK' },
    @{ Id = 'Git.Git';                          Name = 'Git' },
    @{ Id = 'Python.Python.3.13';               Name = 'Python 3.13' },
    @{ Id = 'JRSoftware.InnoSetup';             Name = 'Inno Setup' },
    @{ Id = 'Microsoft.VisualStudio.Community'; Name = 'Visual Studio 2026 Community';
       Override = '--wait --passive --norestart --add Microsoft.VisualStudio.Workload.ManagedDesktop --includeRecommended' }
)

$results = @()
foreach ($p in $packages) {
    Step "$($p.Name) ($($p.Id))"
    $installed = winget list --id $p.Id -e --accept-source-agreements 2>$null | Select-String -SimpleMatch $p.Id
    if ($installed) {
        Write-Host "Уже установлено — пропускаю." -ForegroundColor Green
        $results += [pscustomobject]@{ Компонент = $p.Name; Итог = 'уже был' }
        continue
    }
    $wgArgs = @('install', '--id', $p.Id, '-e', '--source', 'winget',
              '--accept-package-agreements', '--accept-source-agreements')
    if ($p.Override) { $wgArgs += @('--override', $p.Override) }
    if ($p.Id -eq 'Microsoft.VisualStudio.Community') {
        Write-Host "Это самый большой компонент (~8-10 ГБ), установка может занять 20-60 минут." -ForegroundColor Yellow
    }
    & winget @wgArgs
    $ok = ($LASTEXITCODE -eq 0)
    $results += [pscustomobject]@{ Компонент = $p.Name; Итог = $(if ($ok) { 'установлено' } else { "ошибка $LASTEXITCODE" }) }
}

# Обновить PATH в этом окне, чтобы найти только что установленные программы
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')

Step "pytest для тестов прототипа"
$py = Get-Command py -ErrorAction SilentlyContinue
if ($py) { py -3.13 -m pip install --upgrade pytest } else { python -m pip install --upgrade pytest }

Step "Проверка"
$check = @()
$dotnet = (dotnet --list-sdks 2>$null) -join '; '
$check += [pscustomobject]@{ Что = '.NET SDK';    Версия = $(if ($dotnet) { $dotnet } else { 'не найден' }) }
$check += [pscustomobject]@{ Что = 'Git';         Версия = $(try { git --version } catch { 'не найден' }) }
$check += [pscustomobject]@{ Что = 'Python';      Версия = $(try { py -3.13 --version } catch { try { python --version } catch { 'не найден' } }) }
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
          "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
$check += [pscustomobject]@{ Что = 'Inno Setup';  Версия = $(if ($iscc) { $iscc } else { 'не найден' }) }
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = if (Test-Path $vswhere) { & $vswhere -latest -requires Microsoft.VisualStudio.Workload.ManagedDesktop -property displayName } else { $null }
$check += [pscustomobject]@{ Что = 'Visual Studio + .NET desktop'; Версия = $(if ($vs) { $vs } else { 'не найдено' }) }

$results | Format-Table -AutoSize
$check | Format-Table -AutoSize

$log = Join-Path $PSScriptRoot 'install-dev-tools.log'
($results | Format-Table -AutoSize | Out-String) + ($check | Format-Table -AutoSize | Out-String) |
    Out-File -FilePath $log -Encoding utf8
Write-Host "Итог сохранён в $log" -ForegroundColor Green
Read-Host "Нажмите Enter для выхода"
