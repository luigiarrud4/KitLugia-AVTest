param(
    [string]$ProgramTerm = '7-Zip',
    [ValidateSet('32', '64')][string]$View = '64'
)

$ErrorActionPreference = 'Stop'
$binary = Join-Path $PSScriptRoot '..\target\release\revo-rs-lab.exe'
$binary = [IO.Path]::GetFullPath($binary)
if (-not (Test-Path -LiteralPath $binary)) {
    throw "Compile primeiro: cargo build --release (binário não encontrado: $binary)"
}

$arp = Get-ItemProperty 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -like "*$ProgramTerm*" } |
    Select-Object -First 1 DisplayName, DisplayVersion, InstallLocation, UninstallString

if (-not $arp) { throw "Não encontrei uma entrada ARP para '$ProgramTerm' em HKLM." }

Write-Host "Entrada ARP de referência: $($arp.DisplayName) $($arp.DisplayVersion)"
Write-Host "InstallLocation: $($arp.InstallLocation)"
Write-Host "Registry view: $View"
Write-Host 'Executando scanner em modo somente leitura...'

$scanArgs = @(
    '--hive', 'HKLM', '--path', 'Software\Microsoft\Windows\CurrentVersion\Uninstall',
    '--term', $ProgramTerm, '--view', $View, '--depth', '3', '--max', '200'
)
if ($arp.InstallLocation) { $scanArgs += @('--term', $arp.InstallLocation) }
& $binary @scanArgs
if ($LASTEXITCODE -ne 0) { throw "Scanner terminou com código $LASTEXITCODE" }

Write-Host 'Verificação concluída. Nenhum desinstalador foi iniciado.' -ForegroundColor Green

