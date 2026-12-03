param(
    [string]$ServerHost,
    [string]$SecretKey
)

$ErrorActionPreference = "Stop"

# Ensure running as Administrator
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Please run this script as an Administrator."
    exit 1
}

# Ensure TLS 1.2+ on Windows PowerShell 5.1
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }

# Prompt for server hostname and secret key if not passed as parameters
if ([string]::IsNullOrWhiteSpace($ServerHost)) {
    $ServerHost = Read-Host "Enter server hostname or URL (e.g. pc.rusys.lt or https://pc.rusys.lt)"
}
$ServerHost = $ServerHost.Trim().TrimEnd('/')
if ([string]::IsNullOrWhiteSpace($ServerHost)) {
    throw "Server hostname is required."
}
if ($ServerHost -notmatch '^https?://') {
    $ServerHost = "https://$ServerHost"
}

if ([string]::IsNullOrWhiteSpace($SecretKey)) {
    $secureSecret = Read-Host "Enter server secret key (X-API-Key)" -AsSecureString
    if ($null -ne $secureSecret) {
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureSecret)
        try {
            $SecretKey = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        } finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
            $secureSecret.Dispose()
        }
    }
}
$SecretKey = if ($null -ne $SecretKey) { $SecretKey.Trim() } else { "" }
if ([string]::IsNullOrWhiteSpace($SecretKey)) {
    throw "Server secret key is required."
}

$headers = @{ "X-API-Key" = $SecretKey }

Write-Host "[1/7] Fetching configuration from $ServerHost/api/config ..." -ForegroundColor Cyan
try {
    $cfg = Invoke-RestMethod -Uri "$ServerHost/api/config" -Headers $headers -Method Get -TimeoutSec 15 -ErrorAction Stop
} catch {
    throw "Failed to fetch configuration from '$ServerHost/api/config': $($_.Exception.Message)"
}

$serviceName = if (-not [string]::IsNullOrWhiteSpace($cfg.serviceName)) { $cfg.serviceName.Trim() } else { "WinProfService" }
$serviceDisplayName = if (-not [string]::IsNullOrWhiteSpace($cfg.serviceDisplayName)) { $cfg.serviceDisplayName.Trim() } else { "Windows Profile Service" }
$destPath = if (-not [string]::IsNullOrWhiteSpace($cfg.servicePath)) { $cfg.servicePath.Trim() } else { "C:\Program Files\ProfileService\ProfileService.exe" }
$laikoDestPath = if (-not [string]::IsNullOrWhiteSpace($cfg.toastPath)) { $cfg.toastPath.Trim() } else { "C:\Program Files\ProfileService\LaikoLimitas.exe" }

$destDir = Split-Path -Path $destPath -Parent
$laikoDestDir = Split-Path -Path $laikoDestPath -Parent

if ([string]::IsNullOrWhiteSpace($destDir) -or [string]::IsNullOrWhiteSpace($laikoDestDir)) {
    throw "Invalid ServicePath ('$destPath') or ToastPath ('$laikoDestPath') returned by server."
}

Write-Host "  Service Name : $serviceName ($serviceDisplayName)" -ForegroundColor Gray
Write-Host "  Service Path : $destPath" -ForegroundColor Gray
Write-Host "  Toast Path   : $laikoDestPath" -ForegroundColor Gray

$sourcePath = Join-Path $PSScriptRoot "ProfileService.exe"
$laikoSourcePath = Join-Path $PSScriptRoot "LaikoLimitas.exe"

Write-Host "[2/7] Checking installation directories..." -ForegroundColor Cyan
if (-not (Test-Path $destDir)) {
    New-Item -ItemType Directory -Path $destDir -Force -ErrorAction Stop | Out-Null
}
if (-not (Test-Path $laikoDestDir)) {
    New-Item -ItemType Directory -Path $laikoDestDir -Force -ErrorAction Stop | Out-Null
}

Write-Host "[3/7] Stopping existing service and Toast agent if running..." -ForegroundColor Cyan
$existingService = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($existingService -and $existingService.Status -ne 'Stopped') {
    Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
    try { $existingService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15)) } catch { }
}

$RegistryPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
$ApprovedPath = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
$ValueName = "LaikoLimitasAgent"

$toastPathsToStop = @($laikoDestPath)
$existingRunValue = (Get-ItemProperty -Path $RegistryPath -Name $ValueName -ErrorAction SilentlyContinue).$ValueName
if (-not [string]::IsNullOrWhiteSpace($existingRunValue)) {
    $cleanPrevPath = $existingRunValue.Trim().Trim('"')
    if ($cleanPrevPath -and ($toastPathsToStop -notcontains $cleanPrevPath)) {
        $toastPathsToStop += $cleanPrevPath
    }
}

Get-Process -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and ($toastPathsToStop -contains $_.Path)
} | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

Write-Host "[4/7] Installing application files..." -ForegroundColor Cyan
if (Test-Path $sourcePath) {
    if (-not [string]::Equals([System.IO.Path]::GetFullPath($sourcePath), [System.IO.Path]::GetFullPath($destPath), [StringComparison]::OrdinalIgnoreCase)) {
        Copy-Item -Path $sourcePath -Destination $destPath -Force -ErrorAction Stop
    }
} else {
    Write-Host "  Downloading ProfileService executable from server..." -ForegroundColor DarkCyan
    Invoke-WebRequest -Uri "$ServerHost/api/download/service" -Headers $headers -OutFile $destPath -UseBasicParsing -ErrorAction Stop
}

if (Test-Path $laikoSourcePath) {
    if (-not [string]::Equals([System.IO.Path]::GetFullPath($laikoSourcePath), [System.IO.Path]::GetFullPath($laikoDestPath), [StringComparison]::OrdinalIgnoreCase)) {
        Copy-Item -Path $laikoSourcePath -Destination $laikoDestPath -Force -ErrorAction Stop
    }
} else {
    Write-Host "  Downloading Toast executable from server..." -ForegroundColor DarkCyan
    Invoke-WebRequest -Uri "$ServerHost/api/download/toast" -Headers $headers -OutFile $laikoDestPath -UseBasicParsing -ErrorAction Stop
}

# Store secret key in Windows LSA Private Data (readable only by SYSTEM and Administrators)
Write-Host "  Storing server secret in Windows LSA secret store..." -ForegroundColor DarkCyan
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $destPath
$psi.Arguments = "--set-secret"
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$proc = [System.Diagnostics.Process]::Start($psi)
if ($null -eq $proc) {
    throw "Failed to launch '$destPath --set-secret'."
}
try {
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $writer = New-Object System.IO.StreamWriter($proc.StandardInput.BaseStream, $utf8NoBom)
    try {
        $writer.Write($SecretKey)
        $writer.Flush()
    } finally {
        $writer.Dispose()
    }

    if (-not $proc.WaitForExit(15000)) {
        try { $proc.Kill() } catch { }
        throw "Timed out storing server secret in Windows LSA secret store."
    }
    $null = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult().Trim()
    if ($proc.ExitCode -ne 0) {
        throw "Failed to store server secret in Windows LSA secret store (exit $($proc.ExitCode)): $stderr"
    }
} finally {
    $proc.Dispose()
}

# Clear secret references now that downloads and LSA storage are complete
$SecretKey = $null
$headers = $null

# Write/update client config.json next to the service executable (without serverSecret)
$cfg | Add-Member -NotePropertyName "serverHost" -NotePropertyValue $ServerHost -Force
$secretProp = $cfg.PSObject.Properties["serverSecret"]
if ($null -ne $secretProp) {
    $cfg.PSObject.Properties.Remove($secretProp.Name)
}
$configDestPath = Join-Path $destDir "config.json"
$configJson = $cfg | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($configDestPath, $configJson, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "[5/7] Registering or updating Windows Service and Toast startup agent..." -ForegroundColor Cyan
if ($existingService) {
    sc.exe config $serviceName binPath= "`"$destPath`"" start= disabled displayname= "$serviceDisplayName" *> $null
} else {
    sc.exe create $serviceName binPath= "`"$destPath`"" start= disabled displayname= "$serviceDisplayName" *> $null
}
if ($LASTEXITCODE -ne 0) { throw "Failed to register Windows service '$serviceName'." }
sc.exe description $serviceName "Monitors active user session profile quality service." *> $null

Set-ItemProperty -Path $RegistryPath -Name $ValueName -Value "`"$laikoDestPath`"" -Force | Out-Null
if (Test-Path $ApprovedPath) {
    $enabledBinary = [byte[]](0x02, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    if (Get-ItemProperty -Path $ApprovedPath -Name $ValueName -ErrorAction SilentlyContinue) {
        Set-ItemProperty -Path $ApprovedPath -Name $ValueName -Value $enabledBinary -Force | Out-Null
    }
}

Write-Host "[6/7] Service and Toast installed/updated successfully." -ForegroundColor Green

$response = Read-Host "[7/7] Do you want to Enable and Start the service now? (y/N)"
if ($response -eq 'y' -or $response -eq 'yes') {
    Write-Host "Enabling and starting service..." -ForegroundColor Cyan
    sc.exe config $serviceName start= auto *> $null
    sc.exe start $serviceName *> $null
    if ($LASTEXITCODE -ne 0) { throw "Failed to start Windows service '$serviceName'." }
    Write-Host "Service enabled and started successfully." -ForegroundColor Green
} else {
    Write-Host "Service left in Disabled state." -ForegroundColor Yellow
}
