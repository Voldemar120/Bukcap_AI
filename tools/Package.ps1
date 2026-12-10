<#
.SYNOPSIS
    Собирает пакет для установки на другой компьютер: publish + подпись + zip.

.DESCRIPTION
    Создаёт:
        artifacts\dist\UEBackupAgent-<версия>\app\...       опубликованные файлы
        artifacts\dist\UEBackupAgent-<версия>\Install.ps1   установщик
        artifacts\dist\UEBackupAgent-<версия>\README-INSTALL.txt
        artifacts\dist\UEBackupAgent-<версия>-win-x64.zip   готовый архив для переноса

    Сборка framework-dependent: на целевой машине нужны .NET Desktop Runtime 10 и
    ASP.NET Core Runtime 10. Self-contained publish требует скачивания runtime-пакетов,
    что в закрытом контуре недоступно.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Package.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Package.ps1 -SkipSign
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipSign
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\UeBackupAgent.App\UeBackupAgent.App.csproj'
$distRoot = Join-Path $root 'artifacts\dist'
$signScript = Join-Path $PSScriptRoot 'Sign-Local.ps1'
$installer = Join-Path $PSScriptRoot 'Install.ps1'

$version = '1.0.0'
if (Test-Path -LiteralPath $project) {
    $match = [regex]::Match((Get-Content -LiteralPath $project -Raw), '<Version>([^<]+)</Version>')
    if ($match.Success) { $version = $match.Groups[1].Value }
}

$packageName = "UEBackupAgent-$version"
$packageDir = Join-Path $distRoot $packageName
$stageDir = Join-Path $packageDir 'app'

Write-Host "Пакет $packageName"
Remove-Item -Recurse -Force $packageDir -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Write-Host 'Публикация...'
& dotnet publish $project -c $Configuration -o $stageDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish завершился с кодом $LASTEXITCODE"
}

$exe = Join-Path $stageDir 'UeBackupAgent.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "После публикации не найден $exe"
}

# Отладочные символы в пакет не нужны.
Get-ChildItem -LiteralPath $stageDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

if (-not $SkipSign) {
    Write-Host 'Подпись...'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $signScript -ExePath $exe
    if ($LASTEXITCODE -ne 0) {
        Write-Warning 'Подпись не выполнена; пакет собран без неё (используйте -SkipSign, чтобы не пытаться).'
    }
} else {
    Write-Host 'Подпись пропущена (-SkipSign).'
}

Copy-Item -LiteralPath $installer -Destination (Join-Path $packageDir 'Install.ps1') -Force

$readme = @"
UE Backup Agent $version - установка

Требования
  - Windows 10/11 (x64)
  - .NET Desktop Runtime 10.0  и  ASP.NET Core Runtime 10.0
    (оба ставятся отдельными установщиками Microsoft; без них приложение не запустится)

Установка
  1. Распакуйте архив в любую папку.
  2. Запустите PowerShell и выполните:

       powershell -ExecutionPolicy Bypass -File .\Install.ps1

     По умолчанию: C:\Program Files\UEBackupAgent (нужны права администратора),
     данные и логи - %LOCALAPPDATA%\UEBackupAgent.
     Без прав администратора установка идёт в %LOCALAPPDATA%\Programs\UEBackupAgent.

  3. Ярлык «UE Backup Agent» появится на рабочем столе и в меню «Пуск».

Полезные ключи
  -PerUser          установка только для текущего пользователя (без UAC)
  -NoShortcuts      не создавать ярлыки
  -NoRunAsAdmin     ярлык без «Запуск от имени администратора»
  -InstallDir PATH  свой каталог установки
  -DataDir PATH     свой каталог данных
  -Force            установить даже если не найдены компоненты .NET
  -Uninstall        удалить приложение (данные сохраняются)
  -RemoveData       при удалении удалить и данные

Проверка после установки
  & "C:\Program Files\UEBackupAgent\UeBackupAgent.exe" --diagnose
"@

Set-Content -LiteralPath (Join-Path $packageDir 'README-INSTALL.txt') -Value $readme -Encoding UTF8

$zipPath = Join-Path $distRoot "$packageName-win-x64.zip"
Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
Compress-Archive -Path $packageDir -DestinationPath $zipPath -CompressionLevel Optimal

$zip = Get-Item -LiteralPath $zipPath
Write-Host ''
Write-Host ('Готово: ' + $zip.FullName) -ForegroundColor Green
Write-Host ('Размер: ' + [math]::Round($zip.Length / 1MB, 2) + ' МБ')
Write-Host ('Одной строкой: PowerShell -ExecutionPolicy Bypass -File Install.ps1')
