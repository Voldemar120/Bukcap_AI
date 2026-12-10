<#
.SYNOPSIS
    Подписывает собранный UeBackupAgent.exe, чтобы SmartScreen показывал издателя вместо
    «Unknown publisher».

.DESCRIPTION
    Два режима:

    1. По умолчанию (локальная разработка): создаётся самоподписанный сертификат подписи кода,
       он добавляется в хранилища «Доверенные корневые центры» и «Доверенные издатели» текущего
       пользователя, затем exe подписывается. SmartScreen перестаёт считать издателя неизвестным
       на этой машине. Для других машин сертификат нужно распространить через GPO.

    2. Корпоративный: укажите -Thumbprint сертификата подписи кода из PKI организации — скрипт
       подпишет им. Это правильный вариант для распространения: издатель будет «Vitebskenergo»
       (или ваше юрлицо), а не «Unknown publisher».

    Скрипт ничего не отключает в системе: он только подписывает файл и добавляет сертификат
    в доверенные хранилища текущего пользователя.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Sign-Local.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Sign-Local.ps1 -Thumbprint 1A2B3C4D5E6F... -TimestampServer http://timestamp.digicert.com
#>
[CmdletBinding()]
param(
    [string]$ExePath,
    [string]$Subject = 'CN=UE Backup Agent (local dev), O=Local development, C=BY',
    [string]$Thumbprint,
    [string]$TimestampServer,
    [switch]$TrustLocalMachine,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot is not available in parameter defaults under Windows PowerShell 5.1.
if (-not $ExePath) {
    $ExePath = Join-Path $PSScriptRoot '..\src\UeBackupAgent.App\bin\Release\net10.0-windows\UeBackupAgent.exe'
}

if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Не найден файл: $ExePath`nСначала соберите проект: dotnet build UeBackupAgent.sln -c Release"
}

$exe = (Resolve-Path -LiteralPath $ExePath).Path

if ($DryRun) {
    Write-Host "[dry-run] Файл: $exe"
    $streams = Get-Item -LiteralPath $exe -Stream * -ErrorAction SilentlyContinue
    $hasMotw = $streams | Where-Object { $_.Stream -eq 'Zone.Identifier' }
    Write-Host "[dry-run] Отметка о загрузке из интернета: $(if ($hasMotw) { 'есть (будет снята)' } else { 'нет' })"

    if ($Thumbprint) {
        $found = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $Thumbprint } | Select-Object -First 1
        Write-Host "[dry-run] Сертификат $Thumbprint : $(if ($found) { 'найден — ' + $found.Subject } else { 'НЕ НАЙДЕН' })"
    } else {
        $existing = Get-ChildItem Cert:\CurrentUser\My -ErrorAction SilentlyContinue |
            Where-Object { $_.Subject -eq $Subject -and $_.HasPrivateKey } | Select-Object -First 1
        Write-Host "[dry-run] Сертификат: $(if ($existing) { 'будет использован существующий ' + $existing.Thumbprint } else { 'будет создан новый: ' + $Subject })"
    }

    Write-Host "[dry-run] Изменения не вносились."
    exit 0
}
Write-Host "Подписываю: $exe"

# 1. Отметка о загрузке из интернета (Mark-of-the-Web) сама по себе вызывает SmartScreen.
try {
    Unblock-File -LiteralPath $exe -ErrorAction SilentlyContinue
} catch {
    Write-Warning "Не удалось снять отметку о загрузке: $($_.Exception.Message)"
}

# 2. Сертификат.
$certificate = $null
if ($Thumbprint) {
    $certificate = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $Thumbprint } |
        Select-Object -First 1

    if (-not $certificate) {
        throw "Сертификат $Thumbprint не найден в хранилищах My текущего пользователя или компьютера."
    }

    if (-not $certificate.HasPrivateKey) {
        throw "У сертификата $Thumbprint нет закрытого ключа — подписать нельзя."
    }

    Write-Host "Использую сертификат организации: $($certificate.Subject)"
} else {
    $certificate = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $Subject -and $_.HasPrivateKey } |
        Select-Object -First 1

    if (-not $certificate) {
        Write-Host "Создаю локальный сертификат подписи кода: $Subject"
        $certificate = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $Subject `
            -CertStoreLocation Cert:\CurrentUser\My `
            -KeyUsage DigitalSignature `
            -KeyExportPolicy Exportable `
            -NotAfter (Get-Date).AddYears(3) `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3')
    }

    $root = if ($TrustLocalMachine) { 'Cert:\LocalMachine\Root' } else { 'Cert:\CurrentUser\Root' }
    $publishers = if ($TrustLocalMachine) { 'Cert:\LocalMachine\TrustedPublisher' } else { 'Cert:\CurrentUser\TrustedPublisher' }

    foreach ($store in @($root, $publishers)) {
        $already = Get-ChildItem $store | Where-Object { $_.Thumbprint -eq $certificate.Thumbprint }
        if (-not $already) {
            try {
                $exported = Join-Path $env:TEMP ("ueba-cert-" + $certificate.Thumbprint + ".cer")
                Export-Certificate -Cert $certificate -FilePath $exported -Force | Out-Null
                Import-Certificate -FilePath $exported -CertStoreLocation $store | Out-Null
                Remove-Item $exported -Force -ErrorAction SilentlyContinue
                Write-Host "Сертификат добавлен в $store"
            } catch {
                Write-Warning "Не удалось добавить сертификат в ${store}: $($_.Exception.Message)"
            }
        }
    }
}

# 3. Подпись.
$signatureArguments = @{
    FilePath    = $exe
    Certificate = $certificate
}

if ($TimestampServer) {
    $signatureArguments.TimestampServer = $TimestampServer
}

$result = Set-AuthenticodeSignature @signatureArguments

Write-Host ""
Write-Host "Статус подписи: $($result.Status)"
Write-Host "Издатель      : $($certificate.Subject)"

if ($result.Status -ne 'Valid') {
    Write-Warning "Подпись недействительна: $($result.StatusMessage)"
    exit 1
}

if (-not $TimestampServer) {
    Write-Host ""
    Write-Host "Совет: для распространения подпишите с меткой времени, например:" -ForegroundColor Yellow
    Write-Host "  powershell -ExecutionPolicy Bypass -File tools\Sign-Local.ps1 -Thumbprint $($certificate.Thumbprint) -TimestampServer http://timestamp.digicert.com"
}

Write-Host ""
Write-Host "Проверка:"
Write-Host "  Get-AuthenticodeSignature '$exe' | Format-List Status, SignerCertificate"
