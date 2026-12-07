<#
.SYNOPSIS
    Reads inventory and live status from one or more Milestone XProtect management servers and writes ONE
    snapshot file that the Milestone Overview Dashboard reads (its "SnapshotFolder").

.DESCRIPTION
    READ-ONLY. This script only uses MilestonePSTools "Connect-", "Get-" and "Disconnect-" commands. It never
    calls Set-, Add-, Remove- or any other command that changes Milestone configuration.

    For each management server in the list it:
      1. Connects with Connect-ManagementServer (Windows/AD authentication as the account running the script,
         unless -Credential is given).
      2. Reads the management server (Get-VmsManagementServer), the recording servers (Get-VmsRecordingServer),
         the enabled hardware on each recording server (Get-VmsHardware) and the enabled cameras on each
         hardware device (Get-VmsCamera).
      3. Reads live status from the Event Server (Get-ItemState). A camera is online when its state is
         "Responding".
      4. Disconnects (Disconnect-ManagementServer).

    It then writes snapshot-yyyy-MM-dd-HHmm.json.gz (or .json with -NoCompress) to -OutputFolder, and deletes
    snapshot files in that folder older than -RetentionDays.

    If a management server can't be reached, it is written as offline, and its recording servers and cameras are
    copied unchanged from its last successful run (kept in -StateFolder), so the dashboard does not report thousands
    of cameras as "removed" because of one failed login.

    5. After all management servers: reads CPU, RAM, disk and uptime of every online management and recording
       server from the same Windows performance counters that Milestone's System Monitor uses (Get-Counter),
       plus total memory and Windows version (Get-CimInstance). Read-only. If a server can't be read, its values
       are left empty and the run continues. Turn off with -SkipServerHealth.

    Fields the dashboard can show but this script does NOT fill (left empty/null): device pack, recording server
    version, camera resolution, and the camera status "unstable". MAC address and firmware are only filled with -IncludeHardwareDetails (slower).

    Requirements: Windows PowerShell 5.1, .NET Framework 4.7.2, the MilestonePSTools module, and an account
    with read access in Milestone. UNTESTED against a real Milestone system at the time of writing; run it by hand
    first (see README-WINDOWS-SERVER.md, "Connecting to your Milestone system").

.PARAMETER ConfigPath
    JSON file listing the management servers, e.g. servers.json:
      [ { "address": "http://mgmt01.domain.local", "name": "MGMT-01" }, ... ]
    "name" is optional (used only if the server can't be reached; otherwise the name in Milestone is used).

.PARAMETER ManagementServer
    Alternative to -ConfigPath: one or more management server addresses, e.g. http://mgmt01.domain.local

.PARAMETER OutputFolder
    Folder the dashboard reads (its SnapshotFolder). Created if missing.

.PARAMETER RetentionDays
    Snapshot files older than this many days are deleted from OutputFolder. Default 7. 0 = never delete.
    Keep the number of files modest until the dashboard has a database: today it loads every snapshot file into
    memory (measured: 96 snapshots of 13,000 cameras used about 1.1 GB RAM). Hourly runs x 7 days = 168 files.

.PARAMETER Credential
    Optional. Windows/AD credential for manual tests. Normally omit it and run the script as the AD service
    account (scheduled task), so no password is stored anywhere.

.PARAMETER SecureOnly
    Require HTTPS to the management server (XProtect 2021 R1 or newer).

.PARAMETER IncludeHardwareDetails
    Also read MAC address and firmware for each hardware device (Get-HardwareSetting). One extra call per
    hardware device, so much slower on large systems.

.PARAMETER SkipServerHealth
    Don't read CPU, RAM, disk and uptime from the servers.

.PARAMETER ServerHealthTimeoutSeconds
    Maximum time for reading CPU/RAM/disk/uptime from all servers together. Default 180. Servers not read in time
    are left empty for that run (servers are read in random order, so a different set is missed each time).

.PARAMETER NoCompress
    Write plain .json instead of .json.gz.

.PARAMETER LogFolder
    Where the daily log file is written. Default: a "logs" folder next to this script.

.PARAMETER StateFolder
    Where the last good result per management server is kept (used when a server is unreachable).
    Default: a "state" folder next to this script.

.EXAMPLE
    .\Export-MilestoneSnapshot.ps1 -ConfigPath .\servers.json -OutputFolder C:\MilestoneDashboard\snapshots
#>
[CmdletBinding()]
param(
    [string]   $ConfigPath,
    [string[]] $ManagementServer,
    [Parameter(Mandatory = $true)]
    [string]   $OutputFolder,
    [int]      $RetentionDays = 7,
    [System.Management.Automation.PSCredential] $Credential,
    [switch]   $SecureOnly,
    [switch]   $IncludeHardwareDetails,
    [switch]   $SkipServerHealth,
    [int]      $ServerHealthTimeoutSeconds = 180,
    [switch]   $NoCompress,
    [string]   $LogFolder,
    [string]   $StateFolder
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# ---------- logging
if (-not $LogFolder) { $LogFolder = Join-Path $PSScriptRoot 'logs' }
New-Item -ItemType Directory -Path $LogFolder -Force | Out-Null
$logFile = Join-Path $LogFolder ("collector-{0}.log" -f (Get-Date -Format 'yyyy-MM-dd'))
function Write-Log([string] $Level, [string] $Message) {
    $line = "{0} [{1}] {2}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Add-Content -Path $logFile -Value $line -Encoding UTF8
    if ($Level -eq 'ERROR') { Write-Warning $Message } else { Write-Host $line }
}

# ---------- helpers
function Get-Prop($Object, [string] $Name) {
    # Returns a property value, or $null if the object doesn't have that property.
    if ($null -eq $Object) { return $null }
    $p = $Object.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}
function ConvertTo-IdString($Value) {
    if ($null -eq $Value) { return $null }
    return ([string]$Value).Trim().ToLowerInvariant()
}
function Get-HostFromAddress([string] $Address) {
    try { return ([Uri]$Address).Host.ToLowerInvariant() } catch { return $Address.ToLowerInvariant() }
}
function Test-Responding($State) {
    # Event Server states for cameras/servers, e.g. "Responding", "Server Responding", "Not Responding".
    if ($null -eq $State) { return $false }
    $s = [string]$State
    return ($s -match 'Responding' -and $s -notmatch 'Not\s*Responding')
}
function Add-JsonValue([System.Text.StringBuilder] $Sb, $Value) {
    # Small JSON writer (faster than ConvertTo-Json for many thousands of cameras, and no size limits in PS 5.1).
    if ($null -eq $Value) { [void]$Sb.Append('null'); return }
    if ($Value -is [bool]) { [void]$Sb.Append($(if ($Value) { 'true' } else { 'false' })); return }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
        [void]$Sb.Append(([double]$Value).ToString('R', [Globalization.CultureInfo]::InvariantCulture)); return
    }
    if ($Value -is [System.Collections.IDictionary]) {
        [void]$Sb.Append('{'); $first = $true
        foreach ($k in $Value.Keys) {
            if (-not $first) { [void]$Sb.Append(',') }; $first = $false
            Add-JsonValue $Sb ([string]$k); [void]$Sb.Append(':'); Add-JsonValue $Sb $Value[$k]
        }
        [void]$Sb.Append('}'); return
    }
    if ($Value -is [System.Collections.IEnumerable] -and $Value -isnot [string]) {
        [void]$Sb.Append('['); $first = $true
        foreach ($item in $Value) {
            if (-not $first) { [void]$Sb.Append(',') }; $first = $false
            Add-JsonValue $Sb $item
        }
        [void]$Sb.Append(']'); return
    }
    $str = [string]$Value
    [void]$Sb.Append('"')
    if ($str -notmatch '[\\"\x00-\x1f]') { [void]$Sb.Append($str); [void]$Sb.Append('"'); return }
    foreach ($ch in $str.ToCharArray()) {
        switch ($ch) {
            '"'  { [void]$Sb.Append('\"'); continue }
            '\'  { [void]$Sb.Append('\\'); continue }
            "`n" { [void]$Sb.Append('\n'); continue }
            "`r" { [void]$Sb.Append('\r'); continue }
            "`t" { [void]$Sb.Append('\t'); continue }
            default {
                if ([int]$ch -lt 32) { [void]$Sb.Append(('\u{0:x4}' -f [int]$ch)) } else { [void]$Sb.Append($ch) }
            }
        }
    }
    [void]$Sb.Append('"')
}

# ---------- which servers (Bjørn-Ove's fix: read the JSON into a variable first, so Windows PowerShell 5.1
# enumerates the array of servers instead of treating the whole array as one entry)
$servers = New-Object System.Collections.Generic.List[object]
if ($ConfigPath) {
    $config = Get-Content -Path $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($entry in @($config)) {
        $addr = [string](Get-Prop $entry 'address')
        if ([string]::IsNullOrWhiteSpace($addr)) { continue }
        $servers.Add([pscustomobject]@{ Address = $addr.Trim(); Name = [string](Get-Prop $entry 'name') })
    }
}
foreach ($addr in @($ManagementServer)) {
    if (-not [string]::IsNullOrWhiteSpace($addr)) { $servers.Add([pscustomobject]@{ Address = $addr.Trim(); Name = $null }) }
}
if ($servers.Count -eq 0) { throw 'No management servers given. Use -ConfigPath servers.json or -ManagementServer http://server' }

# ---------- MilestonePSTools (skipped if the commands are already available)
if (-not (Get-Command Connect-ManagementServer -ErrorAction SilentlyContinue)) {
    Import-Module MilestonePSTools -ErrorAction Stop
}

New-Item -ItemType Directory -Path $OutputFolder -Force | Out-Null
if (-not $StateFolder) { $StateFolder = Join-Path $PSScriptRoot 'state' }
New-Item -ItemType Directory -Path $StateFolder -Force | Out-Null
$takenAt = Get-Date
$started = Get-Date
Write-Log 'INFO' ("Run started for {0} management server(s), output {1}" -f $servers.Count, $OutputFolder)

$mgmtList = New-Object System.Collections.Generic.List[object]
$recList  = New-Object System.Collections.Generic.List[object]
$camList  = New-Object System.Collections.Generic.List[object]
$seen     = New-Object 'System.Collections.Generic.HashSet[string]'
$failed   = New-Object System.Collections.Generic.List[object]

foreach ($srv in $servers) {
    # The dashboard's id for a management server is its host name as written in the list, so it stays the same
    # even when the server is unreachable. Recording servers and cameras use their Milestone ids (GUIDs).
    $mgmtId = Get-HostFromAddress $srv.Address
    $t0 = Get-Date
    try {
        $connect = @{ ServerAddress = [Uri]$srv.Address; Force = $true; ErrorAction = 'Stop' }
        if ($Credential) { $connect.Credential = $Credential }
        if ($SecureOnly) { $connect.SecureOnly = $true }
        Connect-ManagementServer @connect

        $ms = Get-VmsManagementServer
        $msName = [string](Get-Prop $ms 'Name')
        if ([string]::IsNullOrWhiteSpace($msName)) { $msName = if ($srv.Name) { $srv.Name } else { $mgmtId } }
        $msVersion = Get-Prop $ms 'Version'
        $mgmtList.Add([ordered]@{
            id       = $mgmtId
            name     = $msName
            version  = if ($null -ne $msVersion) { [string]$msVersion } else { $null }
            online   = $true
            hostName = [string](Get-Prop $ms 'ComputerName')
        })

        # Live status from the Event Server: object id -> state text.
        $states = @{}
        $haveStates = $true
        try {
            foreach ($st in @(Get-ItemState)) {
                $fqid = Get-Prop $st 'FQID'
                $oid = ConvertTo-IdString (Get-Prop $fqid 'ObjectId')
                if ($oid) { $states[$oid] = [string](Get-Prop $st 'State') }
            }
        } catch {
            $haveStates = $false
            Write-Log 'ERROR' ("{0}: could not read live status (Get-ItemState): {1}. Cameras on this server are written as online=false." -f $mgmtId, $_.Exception.Message)
        }

        $recCount = 0; $camCount = 0
        foreach ($rec in @(Get-VmsRecordingServer)) {
            $recId = ConvertTo-IdString (Get-Prop $rec 'Id')
            if (-not $recId -or -not $seen.Add("rec|$recId")) { continue }
            $recCams = New-Object System.Collections.Generic.List[object]

            foreach ($hw in @(Get-VmsHardware -RecordingServer $rec -EnableFilter Enabled)) {
                $hwAddress = [string](Get-Prop $hw 'Address')
                $ip = $null
                if ($hwAddress) { try { $ip = ([Uri]$hwAddress).Host } catch { $ip = $null } }
                $mac = $null; $firmware = $null
                if ($IncludeHardwareDetails) {
                    try {
                        $hs = Get-HardwareSetting -Hardware $hw
                        $mac = [string](Get-Prop $hs 'MacAddress')
                        if ($mac -match '^[0-9A-Fa-f]{12}$') { $mac = ($mac.ToUpperInvariant() -split '(..)' | Where-Object { $_ }) -join ':' }
                        $firmware = Get-Prop $hs 'FirmwareVersion'
                    } catch {
                        Write-Log 'WARN' ("{0}: no hardware settings for {1}: {2}" -f $mgmtId, (Get-Prop $hw 'Name'), $_.Exception.Message)
                    }
                }
                foreach ($cam in @(Get-VmsCamera -Hardware $hw -EnableFilter Enabled)) {
                    $camId = ConvertTo-IdString (Get-Prop $cam 'Id')
                    if (-not $camId -or -not $seen.Add("cam|$camId")) { continue }
                    $online = $false
                    if ($haveStates -and $states.ContainsKey($camId)) { $online = Test-Responding $states[$camId] }
                    $recCams.Add([ordered]@{
                        id                 = $camId
                        name               = [string](Get-Prop $cam 'Name')
                        recordingServerId  = $recId
                        managementServerId = $mgmtId
                        online             = [bool]$online
                        model              = [string](Get-Prop $hw 'Model')
                        ipAddress          = $ip
                        macAddress         = if ($mac) { [string]$mac } else { $null }
                        firmware           = if ($firmware) { [string]$firmware } else { $null }
                    })
                }
            }

            # Recording server online: its own Event Server state if reported, otherwise "any camera responds".
            if ($haveStates -and $states.ContainsKey($recId)) { $recOnline = Test-Responding $states[$recId] }
            else { $recOnline = @($recCams | Where-Object { $_.online }).Count -gt 0 }

            $recList.Add([ordered]@{
                id                 = $recId
                name               = [string](Get-Prop $rec 'Name')
                managementServerId = $mgmtId
                online             = [bool]$recOnline
                hostName           = [string](Get-Prop $rec 'HostName')
            })
            foreach ($c in $recCams) { $camList.Add($c) }
            $recCount++; $camCount += $recCams.Count
        }
        # Remember this server's result, for runs where it can't be reached.
        $stateRecs = @($recList | Where-Object { $_['managementServerId'] -eq $mgmtId })
        $stateCams = @($camList | Where-Object { $_['managementServerId'] -eq $mgmtId })
        $stateMgmt = @($mgmtList | Where-Object { $_['id'] -eq $mgmtId })[0]
        Export-Clixml -InputObject @{ Management = $stateMgmt; RecordingServers = $stateRecs; Cameras = $stateCams } `
            -Path (Join-Path $StateFolder ("{0}.xml" -f ($mgmtId -replace '[^a-z0-9.\-]', '_'))) -Depth 4
        Write-Log 'INFO' ("{0}: {1} recording servers, {2} cameras in {3:n0} s" -f $mgmtId, $recCount, $camCount, ((Get-Date) - $t0).TotalSeconds)
    } catch {
        Write-Log 'ERROR' ("{0}: failed ({1}). Written as offline; previous data kept." -f $mgmtId, $_.Exception.Message)
        $failed.Add($srv)
    } finally {
        try { Disconnect-ManagementServer -ErrorAction SilentlyContinue } catch { }
    }
}

# ---------- unreachable servers: offline, keep their last known recording servers and cameras
foreach ($srv in $failed) {
    $mgmtId = Get-HostFromAddress $srv.Address
    $name = if ($srv.Name) { $srv.Name } else { $mgmtId }
    $version = $null
    $stateFile = Join-Path $StateFolder ("{0}.xml" -f ($mgmtId -replace '[^a-z0-9.\-]', '_'))
    if (Test-Path -LiteralPath $stateFile) {
        try {
            $state = Import-Clixml -Path $stateFile
            if ($state.Management) { $name = $state.Management['name']; $version = $state.Management['version'] }
            foreach ($r in @($state.RecordingServers)) { if ($r -and $seen.Add("rec|$($r['id'])")) { $recList.Add($r) } }
            foreach ($c in @($state.Cameras)) { if ($c -and $seen.Add("cam|$($c['id'])")) { $camList.Add($c) } }
        } catch {
            Write-Log 'ERROR' ("{0}: could not read last known state: {1}" -f $mgmtId, $_.Exception.Message)
        }
    } else {
        Write-Log 'WARN' ("{0}: no earlier successful run, so no recording servers/cameras to keep" -f $mgmtId)
    }
    $mgmtList.Add([ordered]@{ id = $mgmtId; name = $name; version = $version; online = $false })
}

# ---------- CPU, RAM, disk and uptime from the servers' performance counters (the source Milestone's System
# Monitor uses; Milestone has no API for these). Read-only. Runs in a background job with a time limit, so one
# slow or unreachable server can't hold up the snapshot. Needs: the account running this can read performance
# counters remotely (member of "Performance Monitor Users" on each server, Remote Registry running, firewall
# open for remote performance monitoring) and, for total memory/Windows version, WMI/CIM access.
if (-not $SkipServerHealth) {
    $healthTargets = New-Object System.Collections.Generic.List[object]
    foreach ($x in $mgmtList) { if ($x['online'] -and $x['hostName']) { $healthTargets.Add($x) } }
    foreach ($x in $recList) { if ($x['online'] -and $x['hostName']) { $healthTargets.Add($x) } }
    $hosts = @($healthTargets | ForEach-Object { ([string]$_['hostName']).ToLowerInvariant() } | Sort-Object -Unique)
    if ($hosts.Count -gt 0) {
        $tHealth = Get-Date
        # The job writes each value as soon as it has it, so values read before a timeout are still used.
        $job = Start-Job -ArgumentList (, $hosts) -ScriptBlock {
            param([string[]] $Hosts)
            function Out-Value($HostName, $Key, $Value) { [pscustomobject]@{ Host = $HostName; Key = $Key; Value = $Value } }
            function Find-Host([string] $Name) {
                $n = $Name.ToLowerInvariant()
                @($Hosts | Where-Object { $_ -eq $n -or $_.Split('.')[0] -eq $n.Split('.')[0] })[0]
            }
            # 1. Total memory, boot time and Windows version: one CIM call for all servers (runs in parallel).
            try {
                foreach ($os in @(Get-CimInstance -ClassName Win32_OperatingSystem -ComputerName $Hosts -OperationTimeoutSec 20 -ErrorAction SilentlyContinue -ErrorVariable cimErrs)) {
                    $h = Find-Host ([string]$os.PSComputerName); if (-not $h) { continue }
                    Out-Value $h 'totalMB' ([double]$os.TotalVisibleMemorySize / 1024)
                    Out-Value $h 'caption' ([string]$os.Caption)
                    Out-Value $h 'boot' $os.LastBootUpTime
                }
                foreach ($e in @($cimErrs | Select-Object -First 3)) { Out-Value '' 'error' ("CIM: " + [string]$e) }
            } catch { Out-Value '' 'error' ("CIM: " + [string]$_) }
            # 2. Performance counters, one server at a time, so one unreachable server can't break the others.
            $paths = '\Processor(_Total)\% Processor Time', '\Memory\Available MBytes',
                     '\LogicalDisk(_Total)\% Free Space', '\System\System Up Time'
            $errCount = 0
            foreach ($h in @($Hosts | Get-Random -Count $Hosts.Count)) {
                try {
                    $set = Get-Counter -ComputerName $h -Counter $paths -MaxSamples 1 -ErrorAction Stop
                    foreach ($cs in @($set.CounterSamples)) {
                        $c = ([string]$cs.Path).ToLowerInvariant()
                        if ($c -like '*\processor(*') { Out-Value $h 'cpu' ([double]$cs.CookedValue) }
                        elseif ($c -like '*\memory\*') { Out-Value $h 'availMB' ([double]$cs.CookedValue) }
                        elseif ($c -like '*\logicaldisk(*') { Out-Value $h 'diskFree' ([double]$cs.CookedValue) }
                        elseif ($c -like '*\system\*') { Out-Value $h 'upSeconds' ([double]$cs.CookedValue) }
                    }
                } catch {
                    $errCount++
                    if ($errCount -le 3) { Out-Value '' 'error' ("Counters on {0}: {1}" -f $h, $_.Exception.Message) }
                }
            }
        }
        $done = Wait-Job -Job $job -Timeout $ServerHealthTimeoutSeconds
        if (-not $done) {
            Stop-Job -Job $job
            Write-Log 'WARN' ("Server health: not finished after {0} s; using what was read so far" -f $ServerHealthTimeoutSeconds)
        }
        $vals = @{}
        foreach ($o in @(Receive-Job -Job $job -ErrorAction SilentlyContinue)) {
            if ($null -eq $o -or $null -eq $o.PSObject.Properties['Key']) { continue }
            if ($o.Key -eq 'error') { Write-Log 'WARN' ("Server health: {0}" -f $o.Value); continue }
            if (-not $vals.ContainsKey($o.Host)) { $vals[$o.Host] = @{} }
            $vals[$o.Host][$o.Key] = $o.Value
        }
        $read = 0
        foreach ($t in $healthTargets) {
            $h = ([string]$t['hostName']).ToLowerInvariant()
            if (-not $vals.ContainsKey($h)) { continue }
            $v = $vals[$h]
            if ($v.ContainsKey('cpu')) { $t['cpu'] = [math]::Round([math]::Min(100.0, [math]::Max(0.0, [double]$v['cpu'])), 1) }
            if ($v.ContainsKey('diskFree')) { $t['disk'] = [math]::Round(100 - [double]$v['diskFree'], 1) }
            if ($v.ContainsKey('availMB') -and $v.ContainsKey('totalMB') -and [double]$v['totalMB'] -gt 0) {
                $t['ram'] = [math]::Round(100 * (1 - [double]$v['availMB'] / [double]$v['totalMB']), 1)
            }
            if ($v.ContainsKey('boot') -and $v['boot']) { $t['bootTime'] = ([datetime]$v['boot']).ToString('yyyy-MM-ddTHH:mm:sszzz') }
            elseif ($v.ContainsKey('upSeconds')) { $t['bootTime'] = $takenAt.AddSeconds(-[double]$v['upSeconds']).ToString('yyyy-MM-ddTHH:mm:sszzz') }
            if ($v.ContainsKey('caption') -and $v['caption']) { $t['windowsVersion'] = ([string]$v['caption'] -replace '^Microsoft\s+', '') }
            $read++
        }
        Write-Log 'INFO' ("Server health: read {0} of {1} servers in {2:n0} s" -f $read, $hosts.Count, ((Get-Date) - $tHealth).TotalSeconds)
        Remove-Job -Job $job -Force -ErrorAction SilentlyContinue
    }
}

# ---------- write the snapshot (temp name first, so the dashboard never reads a half-written file)
$snapshot = [ordered]@{
    takenAt          = $takenAt.ToString('yyyy-MM-ddTHH:mm:sszzz')
    managementServers = $mgmtList
    recordingServers = $recList
    cameras          = $camList
}
$sb = New-Object System.Text.StringBuilder (1MB)
Add-JsonValue $sb $snapshot
$json = $sb.ToString()
$baseName = 'snapshot-{0}.json' -f $takenAt.ToString('yyyy-MM-dd-HHmm')
$finalName = if ($NoCompress) { $baseName } else { "$baseName.gz" }
$tempPath = Join-Path $OutputFolder ".partial-$finalName"
$finalPath = Join-Path $OutputFolder $finalName
$bytes = (New-Object Text.UTF8Encoding($false)).GetBytes($json)
if ($NoCompress) {
    [IO.File]::WriteAllBytes($tempPath, $bytes)
} else {
    $fs = [IO.File]::Create($tempPath)
    try {
        $gz = New-Object IO.Compression.GZipStream($fs, [IO.Compression.CompressionMode]::Compress)
        $gz.Write($bytes, 0, $bytes.Length)
        $gz.Dispose()
    } finally { $fs.Dispose() }
}
Move-Item -Path $tempPath -Destination $finalPath -Force
Write-Log 'INFO' ("Wrote {0}: {1} management, {2} recording servers, {3} cameras ({4} unreachable) in {5:n0} s" -f `
    $finalName, $mgmtList.Count, $recList.Count, $camList.Count, $failed.Count, ((Get-Date) - $started).TotalSeconds)

# ---------- retention: delete old snapshot files in OutputFolder only
if ($RetentionDays -gt 0) {
    $cutoff = (Get-Date).AddDays(-$RetentionDays)
    $old = @(Get-ChildItem -Path $OutputFolder -File |
        Where-Object { ($_.Name -like 'snapshot-*.json' -or $_.Name -like 'snapshot-*.json.gz') -and $_.LastWriteTime -lt $cutoff })
    foreach ($f in $old) { Remove-Item -LiteralPath $f.FullName -Force }
    if ($old.Count -gt 0) { Write-Log 'INFO' ("Retention: deleted {0} snapshot file(s) older than {1} days" -f $old.Count, $RetentionDays) }
}

if ($failed.Count -gt 0) { exit 1 } else { exit 0 }
