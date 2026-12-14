param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [string]$LogPath = '',
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$ServiceName = 'GhostDeckSensors'
$OldTask = 'GhostDeckAgentElevated'
$RuleName = 'GhostDeck'
if (-not $LogPath) { $LogPath = Join-Path $AppDir 'setup.log' }

function Log([string]$msg) {
    if ($LogPath) { Add-Content -Path $LogPath -Value ("{0:HH:mm:ss} {1}" -f (Get-Date), $msg) }
}


function Get-AgentPort {
    foreach ($dir in @((Join-Path $env:LOCALAPPDATA 'GhostDeck\data'), (Join-Path $AppDir 'data'))) {
        $file = Join-Path $dir 'agent.config.json'
        if (Test-Path $file) {
            $cfg = Get-Content $file -Raw | ConvertFrom-Json
            if ($cfg.httpPort) { return [int]$cfg.httpPort }
        }
    }
    return 5189
}

if ($Uninstall) {
    $ErrorActionPreference = 'SilentlyContinue'
    Stop-Service -Name $ServiceName -Force
    & sc.exe delete $ServiceName | Out-Null
    & netsh.exe http delete urlacl "url=http://+:$(Get-AgentPort)/" | Out-Null
    Remove-NetFirewallRule -DisplayName $RuleName
    exit 0
}

try {
    $dataDir = Join-Path $AppDir 'data'
    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

    # 1) Migrate config/layouts from a previous install (e.g. a dev build) on fresh installs.
    if (-not (Test-Path (Join-Path $dataDir 'agent.config.json'))) {
        $task = Get-ScheduledTask -TaskName 'GhostDeckAgentElevated' -ErrorAction SilentlyContinue
        if ($task) {
            $oldDir = $task.Actions[0].WorkingDirectory
            if (-not $oldDir) { $oldDir = Split-Path $task.Actions[0].Execute -Parent }
            if ($oldDir -and ($oldDir -ne $AppDir)) {
                $oldData = Join-Path $oldDir 'data'
                if (Test-Path (Join-Path $oldData 'agent.config.json')) {
                    # Copy the CONTENTS of $oldData into $dataDir (not the folder itself),
                    # otherwise PowerShell nests it as $dataDir\data when $dataDir exists.
                    Copy-Item (Join-Path $oldData '*') $dataDir -Recurse -Force
                    Log "migrated data from $oldData"
                }
            }
        }
    }

    # 2) Safety net: if there is still no config, seed one with the token the firmware
    #    hardcodes, so a fresh install still authenticates the deck.
    if (-not (Test-Path (Join-Path $dataDir 'agent.config.json'))) {
        $seed = @{ apiToken = '7163241b22894c13ea24980c9e681c8e' } | ConvertTo-Json -Compress
        Set-Content -Path (Join-Path $dataDir 'agent.config.json') -Value $seed -Encoding UTF8
        Log "seeded default agent.config.json with known apiToken"
    }

    # 3) Drop the old elevated logon task.
    if (Get-ScheduledTask -TaskName $OldTask -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $OldTask -Confirm:$false
        Log "removed scheduled task $OldTask"
    }

    # 4) Sensor service (LocalSystem): the only privileged component.
    $svcExe = Join-Path $AppDir 'GhostDeck.Sensors.exe'
    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        New-Service -Name $ServiceName -DisplayName 'GhostDeck Sensors' -BinaryPathName "`"$svcExe`"" -StartupType Automatic | Out-Null
    }
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    # Re-assert auto start (an existing service keeps whatever it had), then
    # verify that it starts AND stays up: a failure must not pass silently.
    # Delayed auto start: at early boot the SuperIO chip may not be readable yet
    # (fans stuck at 0, controls at 100). PowerShell 5.1 cannot set this, sc.exe can.
    & sc.exe config $ServiceName start= delayed-auto | Out-Null
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    Start-Sleep -Seconds 5
    $state = (Get-Service -Name $ServiceName).Status
    if ($state -ne 'Running') { throw "service $ServiceName is $state after start" }
    Log "service $ServiceName running"

    # 5) Let a non-elevated agent listen on the LAN (SDDL: interactive users).
    $port = Get-AgentPort
    & netsh.exe http delete urlacl "url=http://+:$port/" | Out-Null
    & netsh.exe http add urlacl "url=http://+:$port/" 'sddl=D:(A;;GX;;;IU)' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "urlacl reservation failed ($LASTEXITCODE)" }

    # 6) Firewall: local subnet only, not on public networks. UDP = deck discovery.
    Remove-NetFirewallRule -DisplayName $RuleName -ErrorAction SilentlyContinue
    foreach ($proto in 'TCP', 'UDP') {
        New-NetFirewallRule -DisplayName $RuleName -Direction Inbound -Action Allow -Protocol $proto -LocalPort $port -Profile Private,Domain -RemoteAddress LocalSubnet | Out-Null
    }
}
catch {
    Log "ERROR: $($_.Exception.Message)"
    throw
}
