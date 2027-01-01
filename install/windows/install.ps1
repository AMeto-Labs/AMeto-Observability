#Requires -RunAsAdministrator
#Requires -Version 7
<#
.SYNOPSIS
    Install, upgrade or uninstall Ameto as a Windows Service.

    An upgrade keeps config.yml and goes on with the data where it is.

.PARAMETER BinaryPath
    Path to the Ameto.Server.exe binary.
    Defaults to .\Ameto.Server.exe (same directory as this script or its parent).

.PARAMETER InstallDir
    Directory where the service files will be placed.
    Defaults to where the service runs from, and to C:\Program Files\Ameto where there is none.

.PARAMETER DataDirectory
    Directory for log data storage. Defaults to C:\ProgramData\Ameto\data on a new install.
    Refused while the install that is here has its data in another directory.

.PARAMETER HttpPort
    HTTP port for the server to listen on. Default: 5341. On an upgrade it changes config.yml.

.PARAMETER ServiceName
    Windows Service name. Default: Ameto.

.PARAMETER Uninstall
    Remove the service, and its data only after a yes.

.EXAMPLE
    .\install.ps1
    .\install.ps1 -BinaryPath .\Ameto.Server.exe -HttpPort 5341 -DataDirectory D:\Ameto
    .\install.ps1 -Uninstall
#>
param(
    [string]$BinaryPath,
    [string]$InstallDir,
    [string]$DataDirectory,
    [ValidateRange(1, 65535)]
    [int]   $HttpPort,
    [string]$ServiceName   = "Ameto",
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"

function Write-Step([string]$msg) { Write-Host "  >> $msg" -ForegroundColor Cyan }
function Write-Ok([string]$msg)   { Write-Host "     $msg" -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host "     $msg" -ForegroundColor Yellow }
function Stop-WithError([string[]]$msg) {
    Write-Host "  ERROR: $($msg[0])" -ForegroundColor Red
    $msg | Select-Object -Skip 1 | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
    Write-Host ""
    exit 1
}

# ── What the server reads ─────────────────────────────────────────────────────
# config.yml, over it Ameto__<key> in the environment, and over both the arguments of the service
# (--Ameto:<key>=), as in Program.cs.

# The first line that this script does not read, and nothing where it reads them all. `Ameto:` has to stand
# once, on a line of its own, with its keys indented under it: in another form its keys would be passed over,
# and the server would go on with an empty directory.
function Get-UnreadLine([string]$Path) {
    $inside = $false; $level = 0; $seen = $false; $found = $false; $number = 0
    foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
        $number++
        if ($line -match '^\s*(#|$)|^%') { continue }
        if ($line -match '^(---|\.\.\.)') {
            if ($seen -or $line -notmatch '^(---|\.\.\.)\s*(#.*)?$') { return $number }
            continue
        }
        if ($line -match '^[^ ]') {
            if ($line -match '^[\t{[&*!?]') { return $number }
            $seen = $true; $level = 0
            $inside = ($line -replace '["''\s]', '') -like 'Ameto:*'
            if ($inside -and ($found -or ($line -split ':', 2)[1] -notmatch '^\s*(#.*)?$')) { return $number }
            if ($inside) { $found = $true }
            continue
        }
        if (-not $seen) { return $number }
        if (-not $inside) { continue }
        $rest = $line.TrimStart(' '); $indent = $line.Length - $rest.Length
        if (-not $level) { $level = $indent; if ($rest -match '^[\t{[&*!|>-]') { return $number } }
        if ($indent -eq $level -and $rest -match '^(<<|\?)') { return $number }
    }
}

# The line of a key directly under `Ameto:`, and what stands after its colon.
function Find-ConfigLine([string[]]$Lines, [string]$Key) {
    $inside = $false; $level = 0; $section = $null
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -notmatch '^( *)(["'']?)([^"''#:\s][^"'':]*)\2\s*:(.*)$') { continue }
        $indent = $Matches[1].Length; $name = $Matches[3].Trim(); $value = $Matches[4]
        if ($indent -eq 0) { $inside = $name -eq 'Ameto'; $level = 0; if ($inside) { $section = $i }; continue }
        if (-not $inside) { continue }
        if (-not $level) { $level = $indent }
        if ($indent -eq $level -and $name -eq $Key) { return @{ Index = $i; Indent = $indent; Value = $value } }
    }
    if ($null -ne $section) { return @{ Index = -1; Section = $section } }
}

# $null where the key is not there. Throws on a value that is empty, and on one written in a way this
# script does not read: better no answer than a wrong directory.
function Get-ConfigValue([string]$Path, [string]$Key) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    if ($unread = Get-UnreadLine $Path) { throw "$Path cannot be read at line $unread" }
    $line = Find-ConfigLine ([System.IO.File]::ReadAllLines($Path)) $Key
    if (-not $line -or $line.Index -lt 0) { return $null }
    $value = switch -Regex ($line.Value.Trim()) {
        "^'((?:[^']|'')*)'"   { $Matches[1] -replace "''", "'"; break }
        '^"([^"\\]*)"'        { $Matches[1]; break }
        '^(~$|[''"|>&*!{\[#])' { ''; break }
        default               { ($_ -replace '\s#.*$', '').Trim() }
    }
    if (-not $value) { throw "$Key in $Path cannot be read" }
    return $value
}

# One line of config.yml changes, the rest of the file stays as it is, and its encoding too.
function Set-ConfigValue([string]$Path, [string]$Key, [string]$Value) {
    $reader  = [System.IO.StreamReader]::new($Path, [System.Text.UTF8Encoding]::new($false), $true)
    try { $text = $reader.ReadToEnd(); $encoding = $reader.CurrentEncoding } finally { $reader.Dispose() }
    $newLine = $text.Contains("`r`n") ? "`r`n" : "`n"
    $lines   = [System.Collections.Generic.List[string]]($text -split "`r?`n")
    $line    = Find-ConfigLine $lines $Key
    if (-not $line)               { $lines.InsertRange(0, [string[]]('Ameto:', "  ${Key}: $Value")) }
    elseif ($line.Index -lt 0)    { $lines.Insert($line.Section + 1, "  ${Key}: $Value") }
    else                          { $lines[$line.Index] = (' ' * $line.Indent) + "${Key}: $Value" }
    $new = "$Path.$([System.IO.Path]::GetRandomFileName())"      # no name that a file of the owner's can have
    try {
        [System.IO.File]::WriteAllText($new, ($lines -join $newLine), $encoding)
        Move-Item -LiteralPath $new -Destination $Path -Force
    }
    finally { Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue }
}

# A path as it can stand in config.yml.
function ConvertTo-YamlPath([string]$Path) {
    $word = $Path -replace '\\', '/'
    if ($word -match '^[A-Za-z]:[A-Za-z0-9/._-]*$') { $word } else { "'$($word -replace "'", "''")'" }
}

# The service as Windows has it: where it runs from, what stands after the program in its command line, and the
# variables of its own. $null where there is none that runs Ameto.Server.exe.
function Read-AmetoService($Registered) {
    if ("$($Registered.PathName)" -notmatch '^\s*(?:"([^"]+\\Ameto\.Server\.exe)"|(.+?\\Ameto\.Server\.exe))(.*)$') { return $null }
    return @{
        Name        = $Registered.Name
        Directory   = Split-Path ($Matches[1] ? $Matches[1] : $Matches[2])
        Arguments   = $Matches[3].TrimEnd()
        Environment = @((Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$($Registered.Name)" -ErrorAction SilentlyContinue).Environment)
    }
}

# What the service gives the server over config.yml: its arguments, its own variables, else those of the machine.
function Get-ServiceValue($Service, [string]$Key) {
    $value = $null
    if ($Service) {
        $words = @([regex]::Matches($Service.Arguments, '(?:[^\s"]|"[^"]*")+') | ForEach-Object { $_.Value -replace '"', '' })
        for ($i = 0; $i -lt $words.Count; $i++) {
            if ($words[$i] -match "^(?:--|/)?Ameto:$Key=(.*)$") { $value = $Matches[1] }
            elseif ($words[$i] -match "^(?:--|/)Ameto:$Key$" -and $i + 1 -lt $words.Count) { $value = $words[$i + 1] }
        }
        if ($value) { return $value }
        $own = $Service.Environment | Where-Object { $_ -like "Ameto__$Key=*" } | Select-Object -Last 1
        if ($own) { return ($own -split '=', 2)[1] }
    }
    return [Environment]::GetEnvironmentVariable("Ameto__$Key", 'Machine')
}

function Get-Setting($Service, [string]$Path, [string]$Key) {
    $value = Get-ServiceValue $Service $Key
    if ($value) { $value } else { Get-ConfigValue $Path $Key }
}

# A data directory as the server resolves it. Windows starts a service in system32, and a relative
# directory counts from there.
function Resolve-DataDirectory([string]$Value) {
    return [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath(($Value ? $Value : 'data'), [Environment]::SystemDirectory))
}
function Get-DataDirectory($Service, [string]$Path) { Resolve-DataDirectory (Get-Setting $Service $Path 'DataDirectory') }

# A service that starts Ameto.Server.exe through another program, as through NSSM or cmd: with the directory it names, or
# none. $null where it names no Ameto.Server.exe.
function Read-WrappedService($Registered) {
    $wrapper = Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$($Registered.Name)\Parameters" -ErrorAction SilentlyContinue
    $says = @($Registered.PathName; $wrapper.Application; $wrapper.AppParameters) -join "`n"
    if ($says -notlike '*Ameto.Server*') { return $null }
    $directory = ($says -match '([A-Za-z]:\\(?:(?![A-Za-z]:\\)[^"\r\n])*?)\\Ameto\.Server') ? $Matches[1] : $wrapper.AppDirectory
    return @{ Name = $Registered.Name; Directory = $directory; Arguments = "$($wrapper.AppParameters)"; Environment = @($wrapper.AppEnvironmentExtra); Wrapped = $true }
}

# The other services that run Ameto.Server.exe, each with its data directory. Unsure: that one may be another, for a
# wrapper can give the server settings that are seen nowhere.
function Get-OtherServices {
    foreach ($registered in Get-CimInstance Win32_Service | Where-Object { $_.Name -ne $ServiceName }) {
        $other = (Read-AmetoService $registered) ?? (Read-WrappedService $registered)
        if (-not $other) { continue }
        $other.Data   = try { $other.Directory ? (Get-DataDirectory $other (Join-Path $other.Directory 'config.yml')) : $null } catch { $null }
        $other.Unsure = $other.Wrapped -or -not $other.Data
        $other
    }
}

# The number of a process that runs the program of this install, whoever started it.
function Get-RunningProgram {
    Get-CimInstance Win32_Process -Filter "Name = 'Ameto.Server.exe'" | Where-Object { $_.ExecutablePath -eq "$InstallDir\Ameto.Server.exe" } |
        Select-Object -First 1 -ExpandProperty ProcessId
}

# The name of another service that runs from a directory or has its data there, or below it.
function Get-UserOf([string]$Path) {
    foreach ($other in $others) {
        foreach ($used in $other.Directory, $other.Data) {
            if ($used -and "$used\".StartsWith("$Path\", [StringComparison]::OrdinalIgnoreCase)) { return $other.Name }
        }
    }
}

function Test-HasFiles([string]$Path) {
    [bool](Get-ChildItem -LiteralPath $Path -Force -ErrorAction SilentlyContinue | Select-Object -First 1)
}

# Directories that hold more than Ameto, whatever a parameter or config.yml says: never deleted.
function Test-SharedDirectory([string]$Path) {
    $Path = [System.IO.Path]::TrimEndingDirectorySeparator($Path)
    $shared = @($env:SystemRoot, [Environment]::SystemDirectory, "$env:SystemRoot\SysWOW64", $env:ProgramFiles, ${env:ProgramFiles(x86)},
                $env:ProgramData, (Split-Path $env:PUBLIC), $env:USERPROFILE)
    return $Path -eq [System.IO.Path]::GetPathRoot($Path) -or $Path -in $shared -or (Split-Path $Path) -eq (Split-Path $env:PUBLIC)
}

# Stops the service, and waits for its process: until it has ended it holds its files.
function Stop-AmetoService($Service, [int]$ProcessId) {
    if ($Service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $Service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
    }
    if ($ProcessId) { Wait-Process -Id $ProcessId -Timeout 15 -ErrorAction SilentlyContinue }
}

Write-Host ""
Write-Host "═══════════════════════════════════════════" -ForegroundColor Cyan
Write-Host "  Ameto  ·  Windows Service Installer" -ForegroundColor Cyan
Write-Host "═══════════════════════════════════════════" -ForegroundColor Cyan
Write-Host ""

# The service that ran before runs again. It may still be on the way to its stop.
function Start-Again {
    Write-Warn "The service '$ServiceName' is started again."
    $existingSvc.Refresh()
    try { if ($existingSvc.Status -eq 'StopPending') { $existingSvc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90)) } } catch { }
    try { Start-Service -Name $ServiceName } catch { Write-Warn "It did not start: $_" }
}

trap {
    Write-Host "  ERROR: $_" -ForegroundColor Red
    exit 1
}

# ── What is here ──────────────────────────────────────────────────────────────
$existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$service     = $null
$runningFrom = $null
$processId   = 0
$others      = @(Get-OtherServices)
if ($existingSvc) {
    $registered = Get-CimInstance Win32_Service -Filter "Name = '$ServiceName'"
    $processId  = $registered.ProcessId
    $service    = Read-AmetoService $registered
    if (-not $service) {
        Stop-WithError "the command line of the service '$ServiceName' does not begin with Ameto.Server.exe.",
            "Nothing was changed. If this is your server and something else starts it, let the service run Ameto.Server.exe itself;",
            "for one more install, give a name and a directory of its own with -ServiceName and -InstallDir."
    }
    $runningFrom = $service.Directory
}
elseif ($Uninstall -and -not $InstallDir -and $ServiceName -ne 'Ameto') {
    Stop-WithError "there is no service '$ServiceName'$($others ? " (Ameto runs here as: $($others.Name -join ', '))" : '').",
        "Nothing was changed: for an install whose service is gone, name its directory with -InstallDir."
}
$givenDir = $InstallDir
if (-not $InstallDir) { $InstallDir = $runningFrom ? $runningFrom : "C:\Program Files\Ameto" }
$InstallDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir)
$InstallDir = [System.IO.Path]::TrimEndingDirectorySeparator($InstallDir)
if (Test-SharedDirectory $InstallDir) { Stop-WithError "$InstallDir holds more than Ameto: give a directory of its own with -InstallDir." }
if ($Uninstall -and $runningFrom -and $InstallDir -ne $runningFrom) {
    Stop-WithError "the service '$ServiceName' runs from $runningFrom, not from $InstallDir.", "Nothing was changed: leave -InstallDir out, or name another service with -ServiceName."
}
if ($InstallDir -ne $runningFrom -and ($other = Get-UserOf $InstallDir)) {
    Stop-WithError "$InstallDir belongs to the service '$other'.", "Nothing was changed: for that one, add -ServiceName '$other'; for one more install, give a directory of its own with -InstallDir."
}
if (-not $existingSvc) {
    if ($process = Get-RunningProgram) {
        Stop-WithError "a server runs from $InstallDir that is not of the service '$ServiceName': process $process.", "Nothing was changed: stop it first, or give another directory with -InstallDir."
    }
    if (-not $Uninstall -and -not $givenDir -and $ServiceName -ne 'Ameto' -and (Test-Path -LiteralPath "$InstallDir\Ameto.Server.exe")) {
        Stop-WithError "there is an install in $InstallDir already.", "Nothing was changed: for one more, give a directory of its own with -InstallDir."
    }
}

# What names this install in the commands that are printed, where it is not the usual one.
$options = ($ServiceName -eq 'Ameto') ? '' : " -ServiceName '$ServiceName'"
if ($options -or $InstallDir -ne "C:\Program Files\Ameto") { $options += " -InstallDir '$InstallDir'" }

# The config.yml the server has: of the directory it runs from, which may be another one than asked for now.
$configPath = Join-Path $InstallDir "config.yml"
$usedConfig = $configPath
if ($runningFrom -and -not (Test-Path -LiteralPath $configPath)) { $usedConfig = Join-Path $runningFrom "config.yml" }

if ($DataDirectory) {
    $DataDirectory = [System.IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DataDirectory))
    if (Test-SharedDirectory $DataDirectory) { Stop-WithError "-DataDirectory takes a directory of its own for the data, not $DataDirectory." }
}
$unread  = (Test-Path -LiteralPath $usedConfig) ? (Get-UnreadLine $usedConfig) : $null
$current = try { Get-DataDirectory $service $usedConfig } catch { $null }

# ── Uninstall ─────────────────────────────────────────────────────────────────
if ($Uninstall) {
    if (-not $current) {
        Write-Warn "DataDirectory in $usedConfig cannot be read: no data is deleted. Look for it yourself."
    }
    elseif (-not $existingSvc -and -not (Test-Path -LiteralPath $usedConfig)) {
        # Neither the service nor its config.yml is here to say: where an install may have left it.
        $current = @($DataDirectory; $current; "$env:ProgramData\$ServiceName\data") |
            Where-Object { $_ -and (Test-Path -LiteralPath "$_\Ameto.db") -and -not (Get-UserOf $_) } | Select-Object -First 1
    }
    elseif ($DataDirectory -and $DataDirectory -ne $current) {
        Stop-WithError "the data of this server is in $current, not in $DataDirectory.", "Nothing was changed: leave -DataDirectory out."
    }

    # Asked before anything is touched. Without a yes the data stays.
    $answer = ''
    $here   = $current -and (Test-HasFiles $current)
    $away   = $current -and -not $here -and ($existingSvc -or (Test-Path -LiteralPath $usedConfig))      # as of a disk that is not connected
    if ($here) {
        $size = (Get-ChildItem -LiteralPath $current -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        Write-Host "  The data of this server is in $current ($([Math]::Ceiling($size / 1MB)) MB):"
        Write-Host "  logs, traces, metrics, accounts, API keys, alert rules."
        Write-Host ""
        if ((Test-SharedDirectory $current) -or "$InstallDir\".StartsWith("$current\", [StringComparison]::OrdinalIgnoreCase)) {
            Write-Warn "The directory holds more than that, and this script does not delete it."
        }
        elseif ($other = Get-UserOf $current) {
            Write-Warn "The service '$other' has its data there too: this script does not delete it."
        }
        elseif ($other = $others | Where-Object { $_.Unsure } | Select-Object -First 1) {
            Write-Warn "Where the service '$($other.Name)' has its data cannot be read, and it may be there: this script does not delete it."
        }
        elseif ([Console]::IsInputRedirected) {
            Write-Warn "No terminal to answer in: the data stays."
        }
        else {
            try   { $answer = Read-Host "  Delete $current and everything in it, for good? Type yes to delete, Enter to keep it" }
            catch { Write-Warn "No terminal to answer in: the data stays." }
        }
        Write-Host ""
    }

    if ($existingSvc) {
        Write-Step "Stopping service '$ServiceName'..."
        $running = $existingSvc.Status -ne 'Stopped'
        try { Stop-AmetoService $existingSvc $processId; $running = $false }
        finally { if ($running) { Write-Warn "Nothing was removed."; Start-Again } }
        Write-Step "Removing service '$ServiceName'..."
        sc.exe delete $ServiceName | Out-Null
        Write-Ok "Service removed."
    }
    else {
        Write-Warn "Service '$ServiceName' not found — nothing to remove."
    }

    if ($answer -eq 'yes') {
        Write-Step "Deleting $current ..."
        Remove-Item -LiteralPath $current -Recurse -Force -ErrorAction SilentlyContinue
        $here = Test-HasFiles $current
        if ($here) { Write-Warn "Not all of it could be deleted." } else { Write-Ok "Data directory removed." }
    }

    # What named the directory, or the port, may have gone with the service: config.yml says it from now on, for the next install.
    if (($here -or $away) -and $unread) {
        Write-Warn "$usedConfig cannot be read at line $unread, and nothing else names the data:"
        Write-Warn "before the next install write it anew, with 'DataDirectory: $(ConvertTo-YamlPath $current)' under 'Ameto:'."
    }
    elseif (($here -or $away) -and (Test-Path -LiteralPath $usedConfig)) {
        $named = try { Resolve-DataDirectory (Get-ConfigValue $usedConfig 'DataDirectory') } catch { '' }
        if ($named -ne $current) {
            try {
                Set-ConfigValue $usedConfig 'DataDirectory' (ConvertTo-YamlPath $current)
                Write-Ok "config.yml names the directory of the data from now on."
            }
            catch { $options += " -DataDirectory '$current'" }
        }
        $port = Get-ServiceValue $service 'HttpPort'
        if ($port -and $port -ne $(try { Get-ConfigValue $usedConfig 'HttpPort' } catch { '' })) {
            try {
                Set-ConfigValue $usedConfig 'HttpPort' $port
                Write-Ok "config.yml names the port $port from now on."
            }
            catch { $options += " -HttpPort $port" }
        }
    }
    elseif ($here -and $DataDirectory) { $options += " -DataDirectory '$current'" }

    $again = '.\install.ps1'
    if (Test-Path -LiteralPath $InstallDir) {
        if ($PSScriptRoot -ne $InstallDir) { Copy-Item -LiteralPath $PSCommandPath -Destination "$InstallDir\install.ps1" -Force }
        $again = "& '$InstallDir\install.ps1'"
    }

    Write-Host ""
    Write-Ok "Uninstall complete. Kept:"
    if ($here) { Write-Host "    Data:     $current" }
    if ($away) { Write-Host "    Data:     nothing is in $current now. Is it on a disk that is not connected? Then it is kept there." }
    if (Test-Path -LiteralPath $InstallDir) { Write-Host "    Program:  $InstallDir, with config.yml" }
    Write-Host ""
    if ($here) {
        Write-Host "  To go on with the data:   $again$options"
        Write-Host "  To delete it:             $again -Uninstall$options"
        Write-Host ""
    }
    exit 0
}

# ── Locate binary ─────────────────────────────────────────────────────────────
if (-not $BinaryPath) {
    # Look next to this script, then one level up (e.g., if running from install\windows\)
    $up = Split-Path $PSScriptRoot -Parent
    $candidates = @(
        "$PSScriptRoot\Ameto.Server.exe"
        if ($up) { "$up\Ameto.Server.exe"; "$(Split-Path $up -Parent)\publish\Ameto.Server.exe" }
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $BinaryPath = $c; break }
    }
}

if (-not $BinaryPath -or -not (Test-Path $BinaryPath)) {
    Stop-WithError "Ameto.Server.exe not found.", "Specify the path explicitly:", "  .\install.ps1 -BinaryPath <path>\Ameto.Server.exe"
}

$BinaryPath = (Resolve-Path $BinaryPath).ProviderPath
$sourceDir  = Split-Path $BinaryPath -Parent
Write-Ok "Binary: $BinaryPath"

# ── Where the data is and which port ──────────────────────────────────────────
# Settled before anything is touched.
$hadConfig = Test-Path -LiteralPath $usedConfig
if (-not $hadConfig) { $usedConfig = Join-Path $sourceDir "config.yml" }
if (-not (Test-Path -LiteralPath $usedConfig)) { Stop-WithError "there is no config.yml beside $BinaryPath." }
if (-not $hadConfig) { $unread = Get-UnreadLine $usedConfig }
if ($unread) { Stop-WithError "$usedConfig cannot be read at line $unread.", "Nothing was changed: 'Ameto:' has to stand there once, on a line of its own, with its keys indented under it." }
if (-not $current) { Stop-WithError "DataDirectory in $usedConfig cannot be read, so where the data is cannot be told. Nothing was changed." }

foreach ($given in @(@('DataDirectory', $DataDirectory), @('HttpPort', ($HttpPort ? "$HttpPort" : '')))) {
    $set = Get-ServiceValue $service $given[0]
    if ($given[1] -and $set -and $set -ne $given[1]) {
        Stop-WithError "$($given[0]) is set to $set in the environment or the arguments of the service, over config.yml.", "Nothing was changed: change it there, or leave -$($given[0]) out."
    }
}

# Without the service or a config.yml nothing says that system32\data is Ameto's, but its database does. It may
# be that of another service, and then this is one more install.
$hasData = ($existingSvc -or $hadConfig) ? (Test-HasFiles $current) : ((Test-Path -LiteralPath "$current\Ameto.db") -and -not (Get-UserOf $current))
if ($hasData) {
    if ($DataDirectory -and $DataDirectory -ne $current) {
        # An install goes on with the data it has: another directory is an empty one until the data is in it.
        # Robocopy would write over files of the same name, Ameto.db of another server among them.
        $move = (Test-HasFiles $DataDirectory) ? @("To move it, name a directory that is empty: there are files in $DataDirectory already.")
            : @("To move it, stop the server, move the directory, and run this again:", "",
                "  Stop-Service $ServiceName",
                "  robocopy `"$current`" `"$DataDirectory`" /E /MOVE")
        Stop-WithError (@("this install has its data in $current, and -DataDirectory names $DataDirectory.",
            "Nothing was changed. To go on with the data where it is, leave -DataDirectory out.") + $move)
    }
    $DataDirectory = $current
    if (-not $existingSvc) { Write-Ok "Found the data of an earlier install: $current" }
}
elseif ($DataDirectory) {
    if (Test-HasFiles $DataDirectory) { Write-Ok "Found files in ${DataDirectory}: the server goes on with them." }
}
elseif ($existingSvc) {
    $DataDirectory = $current
    Write-Warn "There is no data in ${current}: the server starts anew there. If you moved it, name its directory with -DataDirectory."
}
else {
    # The relative directory of the bundle would be inside Windows' own.
    $configured    = try { Get-ConfigValue $usedConfig 'DataDirectory' } catch { $null }
    $DataDirectory = ($configured -and [System.IO.Path]::IsPathFullyQualified($configured)) ? [System.IO.Path]::GetFullPath($configured) : "$env:ProgramData\$ServiceName\data"
    if (Test-HasFiles $DataDirectory) { Write-Ok "Found the data of an earlier install: $DataDirectory" }
}

if (-not $existingSvc -and ($other = Get-UserOf $DataDirectory)) {
    Stop-WithError "$DataDirectory has the data of the service '$other', and two servers cannot share it.", "Nothing was changed: give another directory with -DataDirectory."
}

$portWas = try { [int](Get-Setting $service $usedConfig 'HttpPort') } catch { Stop-WithError "HttpPort in $usedConfig cannot be read. Nothing was changed." }
if (-not $portWas)  { $portWas = 5341 }
if (-not $HttpPort) { $HttpPort = $portWas }

# ── Check for existing service ────────────────────────────────────────────────
if ($existingSvc) {
    Write-Warn "Service '$ServiceName' already exists."
    if ($HttpPort -ne $portWas) { Write-Warn "It listens on port $portWas, and would listen on $HttpPort from now on." }
    if ($InstallDir -ne $runningFrom -and $usedConfig -eq $configPath) {
        Write-Warn "It runs from $runningFrom, and would run from $InstallDir with the config.yml that is there:"
        Write-Warn "port $HttpPort, data in $DataDirectory."
    }
    $overwrite = Read-Host "  Update existing installation? [y/N]"
    if ($overwrite -ne 'y' -and $overwrite -ne 'Y') { exit 0 }
}

$work     = Join-Path $InstallDir ".install-$PID"      # the directory of this run, in the program's own
$new      = "$work\program"
$before   = "$work\before"       # the files that the new ones take the place of
$made     = [System.Collections.Generic.List[string]]::new()      # directories that were not there
$stage    = ''                   # what Complete-Run has to do when the script ends here
$running  = $false
$failed   = $false

# What the new files took the place of is there again, and what is new is gone: the program, config.yml and the command line
# of the service. A file that is still in the directory of this run has not been put into its place yet.
function Restore-Program {
    foreach ($entry in $entries) {
        $target = Join-Path $InstallDir $entry
        if (Test-Path -LiteralPath "$before\$entry") { [System.IO.File]::Move("$before\$entry", $target, $true) }
        elseif (-not (Test-Path -LiteralPath "$new\$entry")) { [System.IO.File]::Delete($target) }
    }
    for ($i = $made.Count - 1; $i -ge 0; $i--) { try { [System.IO.Directory]::Delete($made[$i]) } catch { } }
    if (-not (Test-Path -LiteralPath "$work\config.yml")) { Remove-Item -LiteralPath $configPath -ErrorAction SilentlyContinue }
    elseif ((Get-FileHash "$work\config.yml").Hash -ne (Get-FileHash $configPath).Hash) { [System.IO.File]::Copy("$work\config.yml", $configPath, $true) }
    $now = Get-CimInstance Win32_Service -Filter "Name = '$ServiceName'"
    if ($now.PathName -ne $registered.PathName) { $now | Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $registered.PathName } | Out-Null }
}

# Whatever ends an upgrade half way, Ctrl-C too, the server that ran before runs again, as it was.
function Complete-Run {
    if ($stage -eq 'changing') {
        $failure = try { Restore-Program } catch { $_ }
        if ($failure) { Write-Warn "The upgrade did not come to its end, and not all could be put back as it was ($failure). Run this script again." }
        else          { Write-Warn "The upgrade did not come to its end: the program, config.yml and the service are put back as they were." }
        if ($running) { Start-Again }
    }
    elseif ($stage -eq 'installed') {
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
        Write-Warn "Ameto is installed. The service '$ServiceName': $((Get-Service -Name $ServiceName).Status)."
    }
    elseif ($stage -ne 'done' -and $existingSvc) { Write-Warn "The server was not stopped, and its files are as they were." }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

# Complete-Run comes after all of this, so it stands inside a try, whose end is the end of this file.
try {
# ── Copy the files beside the ones in use ─────────────────────────────────────
# The server runs until they are all here: on a full disk it goes on as it was.
Write-Step "Copying the program to $InstallDir ..."
Remove-Item "$InstallDir\.install-*" -Recurse -Force -ErrorAction SilentlyContinue      # of a run that was killed
New-Item -ItemType Directory -Path $new, $before -Force | Out-Null

# Everything from the binary's directory (runtime, assets, etc.) but config.yml: the one that is here is the user's.
if ($sourceDir -ne $InstallDir) {
    Write-Ok "Copying from $sourceDir ..."
    foreach ($entry in Get-ChildItem -LiteralPath $sourceDir -Force) {
        if ($entry.Name -eq 'config.yml') { continue }
        # A server that was tried out from the bundle left its data there. Copied, it could overwrite the
        # data of the install.
        if (Test-Path -LiteralPath "$($entry.FullName)\Ameto.db") { Write-Warn "Not copied: $($entry.FullName), the data of a server that ran from there."; continue }
        Copy-Item -LiteralPath $entry.FullName -Destination $new -Recurse -Force
    }
}
if ($PSScriptRoot -ne $InstallDir) { Copy-Item -LiteralPath $PSCommandPath -Destination "$new\install.ps1" -Force }
if (Test-Path -LiteralPath $configPath) { [System.IO.File]::Copy($configPath, "$work\config.yml") }
$entries = @(Get-ChildItem -LiteralPath $new -Recurse -Force -File | ForEach-Object { [System.IO.Path]::GetRelativePath($new, $_.FullName) })
foreach ($directory in Get-ChildItem -LiteralPath $new -Recurse -Force -Directory) {
    New-Item -ItemType Directory -Path "$before\$([System.IO.Path]::GetRelativePath($new, $directory.FullName))" -Force | Out-Null
}

if ($existingSvc) {
    Write-Step "Stopping existing service..."
    $running = $existingSvc.Status -ne 'Stopped'
    $stage   = 'changing'
    Stop-AmetoService $existingSvc $processId
}

# ── Install files ─────────────────────────────────────────────────────────────
foreach ($directory in Get-ChildItem -LiteralPath $new -Recurse -Force -Directory) {
    $target = Join-Path $InstallDir ([System.IO.Path]::GetRelativePath($new, $directory.FullName))
    if (-not (Test-Path -LiteralPath $target)) { $made.Add($target); New-Item -ItemType Directory -Path $target | Out-Null }
}
foreach ($entry in $entries) {
    $target = Join-Path $InstallDir $entry
    if (Test-Path -LiteralPath $target) { [System.IO.File]::Move($target, "$before\$entry") }
    [System.IO.File]::Move("$new\$entry", $target)
}

if ($hadConfig) { Write-Warn "Kept the config.yml that was here." }
if ($usedConfig -ne $configPath) { Copy-Item -LiteralPath $usedConfig -Destination $configPath }

# What was settled above, where config.yml does not say it yet.
if ((Get-DataDirectory $service $configPath) -ne $DataDirectory) { Set-ConfigValue $configPath 'DataDirectory' (ConvertTo-YamlPath $DataDirectory) }
if ("$(Get-Setting $service $configPath 'HttpPort')" -ne "$HttpPort") { Set-ConfigValue $configPath 'HttpPort' $HttpPort }

# ── Create / ensure data directory ────────────────────────────────────────────
Write-Step "Data directory: $DataDirectory"
if ("$DataDirectory\".StartsWith("$env:SystemRoot\", [StringComparison]::OrdinalIgnoreCase)) {
    Write-Warn "It is inside Windows' own directory, where an upgrade of Windows may not keep it. To move it:"
    Write-Warn "run this again with -DataDirectory '$env:ProgramData\$ServiceName\data', and it says how."
}
New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null

# ── Register Windows Service ──────────────────────────────────────────────────
Write-Step "Registering Windows Service '$ServiceName' ..."
$exePath = Join-Path $InstallDir "Ameto.Server.exe"

$svcParams = @{
    Name           = $ServiceName
    BinaryPathName = "`"$exePath`"$($service ? $service.Arguments : '')"
    DisplayName    = "Ameto Server"
    Description    = "High-performance structured log server (Ameto)"
    StartupType    = "Automatic"
}

if ($existingSvc) {
    # Set-Service cannot change the path, and the install directory may be another one this time.
    $pathName = $svcParams.BinaryPathName
    $svcParams.Remove('BinaryPathName')
    Set-Service @svcParams
    $change = Get-CimInstance Win32_Service -Filter "Name = '$ServiceName'" |
        Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $pathName }
    if ($change.ReturnValue -ne 0) { throw "Could not point the service '$ServiceName' at $exePath (Win32_Service.Change answered $($change.ReturnValue))." }
}
else {
    New-Service @svcParams | Out-Null
}

# Allow the service to write to the data directory
$acl = Get-Acl $DataDirectory
$rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
    "NT AUTHORITY\NetworkService", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow"
)
$acl.SetAccessRule($rule)
Set-Acl -Path $DataDirectory -AclObject $acl

# ── Start the service ─────────────────────────────────────────────────────────
Write-Step "Starting service '$ServiceName' ..."
$startedAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss', [cultureinfo]::InvariantCulture)
$stage = 'installed'      # the server may change its data from here on: no way back to the old version
Start-Service -Name $ServiceName
$svc = Get-Service -Name $ServiceName
$svc.WaitForStatus('Running', [TimeSpan]::FromSeconds(15))
Write-Ok "Service is running."

# ── What to sign in with ──────────────────────────────────────────────────────
# The server makes admin's password only where it has no accounts yet, and this run may be over an
# install that has them. Its log says which it was, before the line that it is listening.
$logs = Join-Path $DataDirectory 'logs\ameto-*.log'

$said = ''
foreach ($attempt in 1..20) {
    # Through Get-ChildItem: Select-String stops the script while the folder is not there yet.
    $said = (Get-ChildItem $logs -ErrorAction SilentlyContinue |
        Select-String -Pattern "'admin' account", 'Listening on:' |
        Where-Object { [string]::CompareOrdinal($_.Line, $startedAt) -ge 0 }).Line -join "`n"
    if ($said -match 'Listening on:') { break }
    Start-Sleep -Seconds 1
}
$findPassword = "  Select-String 'RANDOM password' '$logs' | Select-Object -Last 1 -ExpandProperty Line"
$login = switch -Regex ($said) {
    'RANDOM password' {
        "admin, with a password made for this install. It is in the log:", $findPassword,
        "Change it under Settings → Users."
        break
    }
    'from Ameto:Auth:AdminPassword' { "admin, with the password set in Ameto:Auth:AdminPassword."; break }
    'default password \(123123\)' {
        "as before. admin still has the old default password, 123123:", "change it now, under Settings → Users."
        break
    }
    'Listening on:' {
        "as before: the accounts and passwords of this install are kept.",
        "Never signed in yet? The password made at its first start is in the log, while it keeps that day:", $findPassword
        break
    }
    default {
        "the log does not show the server's start yet. A new install makes a password for",
        "admin as it starts, and writes it to the log:", $findPassword,
        "An install that was here before keeps its accounts and passwords."
    }
}

Write-Host ""
Write-Host "═══════════════════════════════════════════" -ForegroundColor Green
Write-Host "  Installation complete!" -ForegroundColor Green
Write-Host "═══════════════════════════════════════════" -ForegroundColor Green
Write-Host ""
$scheme = try { (Get-Setting $service $configPath 'SslCertPath') ? 'https' : 'http' } catch { 'http' }
Write-Host "  UI:      ${scheme}://localhost:$HttpPort" -ForegroundColor Cyan
Write-Host "  Login:   $(@($login)[0])" -ForegroundColor Yellow
@($login) | Select-Object -Skip 1 | ForEach-Object { Write-Host "           $_" -ForegroundColor Yellow }
Write-Host "  Config:  $configPath" -ForegroundColor Cyan
Write-Host "  Data:    $DataDirectory" -ForegroundColor Cyan
Write-Host ""
Write-Host "  Manage:" -ForegroundColor Gray
Write-Host "    Start:     Start-Service $ServiceName" -ForegroundColor Gray
Write-Host "    Stop:      Stop-Service  $ServiceName" -ForegroundColor Gray
Write-Host "    Uninstall: & '$InstallDir\install.ps1' -Uninstall$options" -ForegroundColor Gray
Write-Host ""
$stage = 'done'
}
catch {
    Write-Host "  ERROR: $_" -ForegroundColor Red
    $failed = $true
}
finally { Complete-Run }
if ($failed) { exit 1 }
