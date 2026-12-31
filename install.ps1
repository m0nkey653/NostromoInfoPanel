<#
Installs (or updates) the panel and the CPU sensor service. Use -Uninstall to remove both.
Builds as you, then asks Windows for admin rights to install them in Program Files,
where programs without admin rights can't replace them.

Other programs can change this script and the build while Windows waits for your approval. So the admin
step doesn't run this file: its code is passed on the command line, with the hash of the build it may install.
#>
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

# Runs as admin, with $zip and $hash set in front of it. An empty $zip means uninstall.
# Keep it short: the encoded command line has a limit of about 32,000 characters.
$adminStep = {
$ErrorActionPreference = 'Stop'
$name = 'NostromoSensorService'
# Ask Windows for these paths: environment variables can be set without admin rights.
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'NostromoInfoPanel'
$sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
$service = Join-Path $root 'SensorService'
$panel = Join-Path $root 'Panel'
$staging = Join-Path $root "staging-$([guid]::NewGuid())"
try {
    try {
        # Its files are locked while it runs. Find out before removing anything.
        if (Get-Process NostromoInfoPanel -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$panel\*" }) {
            throw 'The installed panel is open. Close it, then run this again.'
        }
        if ($zip) {
            # Check a copy that only admins can change, never the original.
            New-Item -ItemType Directory -Path $staging -Force | Out-Null
            $copy = Join-Path $staging 'build.zip'
            Copy-Item -LiteralPath $zip -Destination $copy
            if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $hash) {
                throw 'The build was changed after it was made. Nothing was installed.'
            }
        }
        if (Get-Service $name -ErrorAction SilentlyContinue) {
            Stop-Service $name -Force
            & $sc delete $name | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not remove the old service (sc.exe exit code $LASTEXITCODE)." }
            for ($i = 0; $i -lt 20 -and (Get-Service $name -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
        }
        foreach ($old in $service, $panel) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force } }
        if ($zip) {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory($copy, $root)
            New-Service -Name $name -BinaryPathName "`"$service\NostromoSensorService.exe`"" -DisplayName 'Nostromo Sensor Service' `
                -Description 'Sends CPU temperature and power to NostromoInfoPanel. Accepts no commands.' -StartupType Automatic | Out-Null
            # Drop every privilege of LocalSystem except the harmless one all programs have. Then make the service
            # write-restricted: Windows only lets it change what is open to everyone or to this service by name.
            foreach ($limit in @('privs', 'SeChangeNotifyPrivilege'), @('sidtype', 'restricted')) {
                & $sc $limit[0] $name $limit[1] | Out-Null
                if ($LASTEXITCODE -ne 0) {
                    $code = $LASTEXITCODE
                    & $sc delete $name | Out-Null # or it would start unrestricted at the next boot
                    throw "Could not restrict the service (sc.exe $($limit[0]) exit code $code)."
                }
            }
            Start-Service $name
        } elseif (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    } finally {
        if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction Continue }
    }
} catch {
    Write-Host $_ -ForegroundColor Red
    Read-Host 'Press Enter to close'
    exit 1
}
}

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if ($admin -and -not $Uninstall) { throw 'Run this from a normal, non-admin PowerShell window.' }

$zip = ''
$hash = ''
try {
    if (-not $Uninstall) {
        $out = Join-Path $PSScriptRoot 'bin\publish'
        $zip = Join-Path $PSScriptRoot 'bin\build.zip'
        # Publishing doesn't empty its output folder, so files left there would be installed too.
        foreach ($old in $out, $zip) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force } }
        foreach ($part in @{ Project = 'sensor-service'; Folder = 'SensorService' }, @{ Project = 'host'; Folder = 'Panel' }) {
            & "$env:ProgramFiles\dotnet\dotnet.exe" publish (Join-Path $PSScriptRoot $part.Project) -c Release `
                -p:RestoreLockedMode=true -o (Join-Path $out $part.Folder) -v q --nologo
            if ($LASTEXITCODE -ne 0) { throw "Building $($part.Project) failed." }
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($out, $zip)
        $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    }

    # The module path comes first, so nothing is loaded from the user's Documents folder.
    $code = @(
        '$env:PSModulePath = "$PSHOME\Modules"'
        "`$zip = '$([Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($zip))'"
        "`$hash = '$hash'"
        $adminStep
    ) -join "`n"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $p = Start-Process $powershell -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile -EncodedCommand $encoded"
    if ($p.ExitCode -ne 0) { throw "The admin step failed with exit code $($p.ExitCode)." }
} finally {
    if ($zip -and (Test-Path -LiteralPath $zip)) { Remove-Item -LiteralPath $zip -Force }
}
if ($Uninstall) { 'Panel and sensor service removed.' }
else {
    Get-Service NostromoSensorService
    "Panel: $env:ProgramFiles\NostromoInfoPanel\Panel\NostromoInfoPanel.exe"
}
