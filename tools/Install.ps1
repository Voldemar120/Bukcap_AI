<#
.SYNOPSIS
    Установщик UE Backup Agent: копирует файлы, готовит папки данных, создаёт ярлыки и запись
    в «Приложения и возможности». Поддерживает удаление.

.DESCRIPTION
    Пакет содержит:
        Install.ps1        — этот скрипт
        app\               — опубликованные файлы приложения
        README-INSTALL.txt — краткая инструкция

    Установка по умолчанию:
        C:\Program Files\UEBackupAgent           (нужны права администратора)
        %LOCALAPPDATA%\UEBackupAgent\{data,logs} (данные и логи, всегда доступны пользователю)

    Без прав администратора установка идёт в %LOCALAPPDATA%\Programs\UEBackupAgent.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Install.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File 'C:\Program Files\UEBackupAgent\Install.ps1' -Uninstall
#>
[CmdletBinding()]
param(
    [string]$InstallDir,
    [string]$DataDir,
    [string]$SourceDir,
    [switch]$PerUser,
    [switch]$NoShortcuts,
    [switch]$NoRunAsAdmin,
    [switch]$Uninstall,
    [switch]$RemoveData,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$AppName = 'UE Backup Agent'
$AppExe = 'UeBackupAgent.exe'
$UninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\UEBackupAgent'

function Test-IsElevated {
    try {
        return ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Resolve-Source {
    if ($SourceDir) {
        return (Resolve-Path -LiteralPath $SourceDir).Path
    }

    $candidates = @(
        (Join-Path $PSScriptRoot 'app'),
        $PSScriptRoot,
        (Join-Path $PSScriptRoot '..\artifacts\dist\app')
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath (Join-Path $candidate $AppExe))) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    throw "Не найдены файлы приложения ($AppExe). Ожидался каталог app рядом с Install.ps1."
}

function Set-UserEnvironment {
    param([string]$Name, [string]$Value)

    try {
        [Environment]::SetEnvironmentVariable($Name, $Value, 'User')
        return $true
    } catch {
        Write-Warning "Не удалось задать переменную ${Name}: $($_.Exception.Message)"
        Write-Warning 'Задайте её вручную в «Переменные среды» пользователя.'
        return $false
    }
}

function Set-ShortcutRunAsAdmin {
    param([string]$ShortcutPath)

    # Бит 0x20 в байте 0x15 файла .lnk включает «Запуск от имени администратора».
    $bytes = [System.IO.File]::ReadAllBytes($ShortcutPath)
    if ($bytes.Length -lt 0x16) {
        return
    }

    $bytes[0x15] = $bytes[0x15] -bor 0x20
    [System.IO.File]::WriteAllBytes($ShortcutPath, $bytes)
}

function New-Shortcut {
    param(
        [string]$Path,
        [string]$TargetPath,
        [string]$WorkingDirectory,
        [switch]$RunAsAdmin
    )

    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($Path)
    $shortcut.TargetPath = $TargetPath
    $shortcut.WorkingDirectory = $WorkingDirectory
    $shortcut.IconLocation = "$TargetPath,0"
    $shortcut.Description = $AppName
    $shortcut.Save()

    if ($RunAsAdmin) {
        Set-ShortcutRunAsAdmin -ShortcutPath $Path
    }
}

function Get-MissingRuntimes {
    $required = @(
        @{ Name = 'Microsoft.WindowsDesktop.App'; Hint = '.NET Desktop Runtime 10.0 (Windows)'; Found = $false },
        @{ Name = 'Microsoft.AspNetCore.App'; Hint = 'ASP.NET Core Runtime 10.0'; Found = $false }
    )

    try {
        $lines = & dotnet --list-runtimes 2>$null
    } catch {
        $lines = @()
    }

    foreach ($line in $lines) {
        foreach ($runtime in $required) {
            if ($line -match ('^' + [regex]::Escape($runtime.Name) + '\s+10\.')) {
                $runtime.Found = $true
            }
        }
    }

    return $required | Where-Object { -not $_.Found } | ForEach-Object { $_.Hint }
}

function Invoke-Uninstall {
    param([string]$InstallDir, [string]$DataDir, [switch]$RemoveData)

    Write-Host "Удаление $AppName..."

    if (Test-Path -LiteralPath $UninstallKey) {
        Remove-Item -LiteralPath $UninstallKey -Recurse -Force -ErrorAction SilentlyContinue
    }

    foreach ($shortcut in @(
            (Join-Path ([Environment]::GetFolderPath('Desktop')) "$AppName.lnk"),
            (Join-Path ([Environment]::GetFolderPath('StartMenu')) "Programs\$AppName.lnk")
        )) {
        if (Test-Path -LiteralPath $shortcut) {
            Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue
            Write-Host "  удалён ярлык: $shortcut"
        }
    }

    foreach ($name in 'UEBA_DATA_ROOT', 'UEBA_LOG_ROOT') {
        try {
            [Environment]::SetEnvironmentVariable($name, $null, 'User')
        } catch {
            Write-Warning "Не удалось очистить переменную ${name}: $($_.Exception.Message)"
        }
    }
    $targets = @($InstallDir)
    if ($RemoveData -and $DataDir) {
        $targets += $DataDir
    }

    foreach ($target in $targets) {
        if ($target -and (Test-Path -LiteralPath $target)) {
            try {
                Remove-Item -LiteralPath $target -Recurse -Force
                Write-Host "  удалён каталог: $target"
            } catch {
                Write-Warning "Не удалось удалить ${target}: $($_.Exception.Message)"
            }
        }
    }

    if ($RemoveData -and $DataDir) {
        Write-Host 'Готово. Приложение и данные удалены.'
    } else {
        Write-Host 'Готово. Приложение удалено, данные сохранены (удалить их можно с -RemoveData).'
    }
}

# ---------------------------------------------------------------- выполнение --

$source = $null
if (-not $Uninstall) {
    $source = Resolve-Source
} elseif (-not $InstallDir) {
    $InstallDir = Split-Path -Parent $PSScriptRoot
}

if (-not $InstallDir) {
    $InstallDir = if ($PerUser -or -not (Test-IsElevated)) {
        Join-Path $env:LOCALAPPDATA 'Programs\UEBackupAgent'
    } else {
        Join-Path $env:ProgramFiles 'UEBackupAgent'
    }
}

if (-not $DataDir) {
    $DataDir = Join-Path $env:LOCALAPPDATA 'UEBackupAgent'
}

if ($Uninstall) {
    Invoke-Uninstall -InstallDir $InstallDir -DataDir $DataDir -RemoveData:$RemoveData
    return
}

Write-Host "Установка $AppName"
Write-Host "  откуда : $source"
Write-Host "  куда   : $InstallDir"
Write-Host "  данные : $DataDir"

$missing = @(Get-MissingRuntimes)
if ($missing.Count -gt 0) {
    Write-Warning "Не найдены компоненты .NET: $($missing -join '; ')"
    Write-Warning "Установите их до запуска приложения (иначе оно не стартует)."
    if (-not $Force) {
        throw "Не хватает компонентов .NET. Повторите с -Force, чтобы установить файлы всё равно."
    }
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force

# Скрипт установки кладём рядом с приложением: он же служит для удаления.
$selfPath = Join-Path $InstallDir 'Install.ps1'
if ($PSCommandPath -and ($PSCommandPath -ne $selfPath)) {
    Copy-Item -LiteralPath $PSCommandPath -Destination $selfPath -Force
}

New-Item -ItemType Directory -Force -Path (Join-Path $DataDir 'data'), (Join-Path $DataDir 'logs') | Out-Null
$envOk = (Set-UserEnvironment -Name 'UEBA_DATA_ROOT' -Value (Join-Path $DataDir 'data')) -and
         (Set-UserEnvironment -Name 'UEBA_LOG_ROOT' -Value (Join-Path $DataDir 'logs'))
if ($envOk) {
    Write-Host "  переменные UEBA_DATA_ROOT / UEBA_LOG_ROOT заданы для пользователя"
}

$exePath = Join-Path $InstallDir $AppExe
if (-not $NoShortcuts) {
    $runAsAdmin = -not $NoRunAsAdmin
    New-Shortcut -Path (Join-Path ([Environment]::GetFolderPath('Desktop')) "$AppName.lnk") `
        -TargetPath $exePath -WorkingDirectory $InstallDir -RunAsAdmin:$runAsAdmin
    New-Shortcut -Path (Join-Path ([Environment]::GetFolderPath('StartMenu')) "Programs\$AppName.lnk") `
        -TargetPath $exePath -WorkingDirectory $InstallDir -RunAsAdmin:$runAsAdmin
    Write-Host "  созданы ярлыки: рабочий стол и меню «Пуск»"
}

$version = '1.0.0'
if (Test-Path -LiteralPath $exePath) {
    try {
        $version = (Get-Item -LiteralPath $exePath).VersionInfo.ProductVersion
        if (-not $version) { $version = '1.0.0' }
    } catch {
        # оставляем значение по умолчанию
    }
}

New-Item -Path $UninstallKey -Force | Out-Null
Set-ItemProperty -Path $UninstallKey -Name DisplayName -Value $AppName
Set-ItemProperty -Path $UninstallKey -Name DisplayVersion -Value $version
Set-ItemProperty -Path $UninstallKey -Name Publisher -Value 'UE Backup Agent'
Set-ItemProperty -Path $UninstallKey -Name InstallLocation -Value $InstallDir
Set-ItemProperty -Path $UninstallKey -Name DisplayIcon -Value $exePath
Set-ItemProperty -Path $UninstallKey -Name NoModify -Value 1 -Type DWord
Set-ItemProperty -Path $UninstallKey -Name NoRepair -Value 1 -Type DWord
Set-ItemProperty -Path $UninstallKey -Name UninstallString `
    -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$selfPath`" -Uninstall"

Write-Host ''
Write-Host "Готово. Запуск: $exePath" -ForegroundColor Green
Write-Host 'Удалить: «Приложения и возможности» → UE Backup Agent, либо'
Write-Host "  powershell -ExecutionPolicy Bypass -File `"$selfPath`" -Uninstall"
