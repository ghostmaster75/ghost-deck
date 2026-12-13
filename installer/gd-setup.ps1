param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [string]$TaskName = 'GhostDeckAgentElevated',
    [string]$LogPath = ''
)
$ErrorActionPreference = 'Stop'

function Log([string]$msg) {
    if ($LogPath) { Add-Content -Path $LogPath -Value ("{0:HH:mm:ss} {1}" -f (Get-Date), $msg) }
}

try {
    $exe = Join-Path $AppDir 'GhostDeck.Agent.exe'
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

    # 3) Register the elevated auto-start task: runs at logon with highest privileges,
    #    so the agent never shows a UAC prompt at boot.
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $action = New-ScheduledTaskAction -Execute $exe -Argument '--no-elevate' -WorkingDirectory $AppDir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew
    $settings.ExecutionTimeLimit = 'PT0S'
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    Log "task $TaskName registered -> $exe"

    # 4) Stop any running agent/helper (old build) so the new one can bind the port/COM,
    #    then start the freshly registered task.
    Get-Process -Name 'GhostDeck.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-Process -Name 'ghost-deck-helper' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
    Start-ScheduledTask -TaskName $TaskName
    Start-Sleep -Seconds 2
    $running = Get-Process -Name 'GhostDeck.Agent' -ErrorAction SilentlyContinue
    if ($running) { Log "agent started (pid $($running.Id))" } else { Log "WARNING: agent process not found after start" }
}
catch {
    Log "ERROR: $($_.Exception.Message)"
    throw
}