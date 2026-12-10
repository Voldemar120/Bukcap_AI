<#
.SYNOPSIS
    Собирает единый установщик Setup.exe с окном установки.

.DESCRIPTION
    1. Публикует приложение (framework-dependent) во временный каталог.
    2. Подписывает UeBackupAgent.exe найденным сертификатом (если он есть).
    3. Пакует файлы в payload.zip (корень — app\).
    4. Компилирует installer\Setup.cs встроенным компилятором Windows (csc.exe, .NET Framework 4.8)
       вместе с внедрённым payload.zip.
    5. Подписывает Setup.exe.

    Результат: artifacts\dist\UEBackupAgent-<версия>-Setup.exe — одиночный файл,
    который запускается двойным кликом и не требует PowerShell или .NET SDK.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Build-Setup.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Build-Setup.ps1 -SkipSign
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipSign
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\UeBackupAgent.App\UeBackupAgent.App.csproj'
$sourceFile = Join-Path $root 'installer\Setup.cs'
$manifest = Join-Path $root 'installer\app.manifest'
$icon = Join-Path $root 'src\UeBackupAgent.App\app.ico'
$signScript = Join-Path $PSScriptRoot 'Sign-Local.ps1'
$distRoot = Join-Path $root 'artifacts\dist'
$workRoot = Join-Path $root 'artifacts\setup-build'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw 'Не найден csc.exe (.NET Framework). Установщик собрать нельзя.'
}

$version = '1.0.0'
$match = [regex]::Match((Get-Content -LiteralPath $project -Raw), '<Version>([^<]+)</Version>')
if ($match.Success) { $version = $match.Groups[1].Value }

Write-Host "Сборка установщика UE Backup Agent $version"

Remove-Item -Recurse -Force $workRoot -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $workRoot, $distRoot | Out-Null

$stage = Join-Path $workRoot 'app'
Write-Host '  публикация приложения…'
& dotnet publish $project -c $Configuration -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }

Get-ChildItem -LiteralPath $stage -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

$exe = Join-Path $stage 'UeBackupAgent.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "После публикации не найден $exe" }

if (-not $SkipSign) {
    Write-Host '  подпись приложения…'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $signScript -ExePath $exe
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Приложение не подписано; установщик будет собран без подписи приложения.' }
}

$payload = Join-Path $workRoot 'payload.zip'
Write-Host '  упаковка файлов…'
Compress-Archive -Path $stage -DestinationPath $payload -CompressionLevel Optimal
# Внутри архива нужен каталог app\ с файлами приложения.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($payload, 'Update')
$entries = @($zip.Entries | Where-Object { $_.FullName -notmatch '^app/' })
if ($entries.Count -gt 0) {
    $zip.Dispose()
    $repack = Join-Path $workRoot 'repack'
    New-Item -ItemType Directory -Force -Path $repack | Out-Null
    Copy-Item -Path $stage -Destination (Join-Path $repack 'app') -Recurse -Force
    Remove-Item -LiteralPath $payload -Force
    Compress-Archive -Path (Join-Path $repack 'app') -DestinationPath $payload -CompressionLevel Optimal
} else {
    $zip.Dispose()
}

$setupPath = Join-Path $distRoot "UEBackupAgent-$version-Setup.exe"
Remove-Item -LiteralPath $setupPath -Force -ErrorAction SilentlyContinue

Write-Host '  компиляция Setup.exe…'
$references = @(
    'System.dll',
    'System.Core.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll',
    'System.IO.Compression.dll',
    'System.IO.Compression.FileSystem.dll'
) | ForEach-Object { '/reference:' + $_ }

$arguments = @(
    '/nologo',
    '/target:winexe',
    '/platform:anycpu',
    '/optimize+',
    "/out:$setupPath",
    "/win32icon:$icon",
    "/win32manifest:$manifest",
    "/resource:$payload,Payload"
) + $references + @($sourceFile)

& $csc $arguments
if ($LASTEXITCODE -ne 0) { throw "csc завершился с кодом $LASTEXITCODE" }

if (-not $SkipSign) {
    Write-Host '  подпись установщика…'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $signScript -ExePath $setupPath
}

$setup = Get-Item -LiteralPath $setupPath
$signature = (Get-AuthenticodeSignature $setupPath).Status
Write-Host ''
Write-Host ('Готово: ' + $setup.FullName) -ForegroundColor Green
Write-Host ('Размер: ' + [math]::Round($setup.Length / 1MB, 2) + ' МБ, подпись: ' + $signature)
Write-Host 'Запуск: двойной клик. Ключи: --silent, --target <каталог>, --uninstall.'
