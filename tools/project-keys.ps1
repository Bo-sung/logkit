# LogKit project keys: give each project an upload key and a project read key, then write its hand-off file.
# Runs on the ingest server PC. Default is a dry run that prints the plan. Add -Apply to execute.
# Windows PowerShell 5.1 compatible. Key values are never printed; they go only to the ingest config and the secrets folder.
#
#   .\project-keys.ps1 -Name sample-game                      # plan (dry run)
#   .\project-keys.ps1 -Name sample-game,another-game -Apply  # issue keys and publish hand-off files
#   .\project-keys.ps1 -Name sample-game -RotateRead -Apply   # rotate read key (old read key stops working)
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string[]]$Name,
    [string]$IngestDir = '',
    [int]$IngestPort = 0,
    [string]$IngestHost = '',
    [string]$IngestTask = '',
    [string]$SecretsDir = '',
    [string]$OpsConfig = '',
    [string]$StopHook = '',
    [switch]$RotateRead,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
$Utf8 = New-Object System.Text.UTF8Encoding($false)

Import-Module (Join-Path $PSScriptRoot 'LogKitOps.psm1') -Force

function New-Key {
    $bytes = New-Object byte[] 24
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    } finally {
        $rng.Dispose()
    }
    return ([Convert]::ToBase64String($bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function New-UniqueKey([System.Collections.Generic.HashSet[string]]$usedKeys) {
    for ($attempt = 0; $attempt -lt 32; $attempt++) {
        $candidate = New-Key
        if ($usedKeys.Add($candidate)) {
            return $candidate
        }
    }
    throw 'Failed to generate a unique API key.'
}

function Get-Prop($obj, [string]$prop) {
    if ($null -eq $obj) { return $null }
    $p = $obj.PSObject.Properties[$prop]
    if ($p) { return $p.Value } else { return $null }
}

function Set-Prop($obj, [string]$prop, $value) {
    if ($obj.PSObject.Properties[$prop]) { $obj.$prop = $value }
    else { Add-Member -InputObject $obj -NotePropertyName $prop -NotePropertyValue $value }
}

function Test-PortListening([int]$port) {
    return [bool](Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
}

function Write-AtomicBytes([string]$path, [byte[]]$bytes) {
    $fullPath = [System.IO.Path]::GetFullPath($path)
    $tmpPath = $fullPath + '.' + $PID + '.' + ([guid]::NewGuid().ToString('N')) + '.tmp'
    try {
        $fs = New-Object System.IO.FileStream(
            $tmpPath,
            [System.IO.FileMode]::CreateNew,
            [System.IO.FileAccess]::Write,
            [System.IO.FileShare]::None
        )
        try {
            $fs.Write($bytes, 0, $bytes.Length)
            $fs.Flush($true)
        } finally {
            $fs.Dispose()
        }

        if ([System.IO.File]::Exists($fullPath)) {
            [System.IO.File]::Replace($tmpPath, $fullPath, [NullString]::Value, $true)
        } else {
            [System.IO.File]::Move($tmpPath, $fullPath)
        }
    } catch {
        if ([System.IO.File]::Exists($tmpPath)) {
            try { [System.IO.File]::Delete($tmpPath) } catch { }
        }
        throw
    }
}

function New-BackupPath([string]$basePath) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $candidate = $basePath + '.bak-' + $stamp
    $suffix = 1
    while (Test-Path -LiteralPath $candidate) {
        $candidate = $basePath + '.bak-' + $stamp + '-' + $suffix
        $suffix++
    }
    return $candidate
}

function Prune-Backups([string]$directory, [string]$pattern, [int]$keepCount, [string]$alwaysKeepPath = '') {
    $backups = @(Get-ChildItem -LiteralPath $directory -Filter $pattern -File -ErrorAction SilentlyContinue |
        Sort-Object -Property LastWriteTimeUtc, Name -Descending)
    if ($backups.Count -le $keepCount) {
        return
    }

    $kept = 0
    foreach ($item in $backups) {
        $isPinned = (-not [string]::IsNullOrWhiteSpace($alwaysKeepPath)) -and
            [string]::Equals($item.FullName, $alwaysKeepPath, [System.StringComparison]::OrdinalIgnoreCase)
        if ($isPinned -or $kept -lt $keepCount) {
            $kept++
            continue
        }
        try {
            Remove-Item -LiteralPath $item.FullName -Force -ErrorAction Stop
        } catch {
            Write-Warning ('Failed to prune old backup: ' + $item.FullName)
        }
    }
}

function Get-GlobalKeys($cfg) {
    $globals = New-Object System.Collections.Generic.List[string]
    foreach ($field in @('ApiKey', 'ReadApiKey', 'UploadApiKey')) {
        $val = [string](Get-Prop $cfg $field)
        if (-not [string]::IsNullOrEmpty($val)) {
            $globals.Add($val)
        }
    }
    return $globals
}

function Test-KeyMatchesAny([string]$candidate, [System.Collections.Generic.List[string]]$list) {
    if ([string]::IsNullOrEmpty($candidate)) { return $false }
    foreach ($item in $list) {
        if ($candidate -ceq $item) { return $true }
    }
    return $false
}

function Get-AllUsedKeys($cfg) {
    $used = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    foreach ($field in @('ApiKey', 'ReadApiKey', 'UploadApiKey')) {
        $val = [string](Get-Prop $cfg $field)
        if (-not [string]::IsNullOrEmpty($val)) { [void]$used.Add($val) }
    }
    foreach ($sectionName in @('Projects', 'ProjectReadKeys')) {
        $section = Get-Prop $cfg $sectionName
        if ($null -ne $section) {
            foreach ($p in $section.PSObject.Properties) {
                $v = [string]$p.Value
                if (-not [string]::IsNullOrEmpty($v)) { [void]$used.Add($v) }
            }
        }
    }
    return $used
}

function Assert-NoKeyConflicts($cfg, [string[]]$projectNames, [bool]$rotatingRead) {
    $globalKeys = Get-GlobalKeys $cfg
    $projectsObj = Get-Prop $cfg 'Projects'
    $readObj = Get-Prop $cfg 'ProjectReadKeys'

    foreach ($n in $projectNames) {
        $upload = [string](Get-Prop $projectsObj $n)
        if (-not [string]::IsNullOrEmpty($upload) -and (Test-KeyMatchesAny $upload $globalKeys)) {
            throw ('Project "' + $n + '" has an existing upload key that collides with a global key (ApiKey/ReadApiKey/UploadApiKey). Replace the conflicting key in appsettings.json before running this script.')
        }

        if (-not $rotatingRead) {
            $read = [string](Get-Prop $readObj $n)
            if (-not [string]::IsNullOrEmpty($read)) {
                if (Test-KeyMatchesAny $read $globalKeys) {
                    throw ('Project "' + $n + '" has an existing read key that collides with a global key (ApiKey/ReadApiKey/UploadApiKey). Re-run with -RotateRead to issue a separate project read key.')
                }
                if (-not [string]::IsNullOrEmpty($upload) -and ($read -ceq $upload)) {
                    throw ('Project "' + $n + '" has an existing read key identical to its upload key. Re-run with -RotateRead to issue a separate project read key.')
                }
            }
        }
    }
}

function Start-IngestHost([string]$ingestDir, [string]$ingestTask) {
    if (-not [string]::IsNullOrWhiteSpace($ingestTask) -and (Get-ScheduledTask -TaskName $ingestTask -ErrorAction SilentlyContinue)) {
        Start-ScheduledTask -TaskName $ingestTask
        return
    }

    $vbs = Join-Path $ingestDir 'launch.vbs'
    if (-not (Test-Path -LiteralPath $vbs -PathType Leaf)) {
        throw ('Ingest launcher not found: scheduled task "' + $ingestTask + '" was not found and "' + $vbs + '" does not exist.')
    }
    Start-Process -FilePath 'wscript.exe' -ArgumentList @('//B', ('"' + $vbs + '"')) | Out-Null
}

function Wait-IngestHealth([int]$port, [int]$timeoutSeconds = 60) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri ('http://localhost:' + $port + '/health') -UseBasicParsing -TimeoutSec 3
            if ($resp.StatusCode -eq 200 -and $resp.Content -match 'ok') {
                return $true
            }
        } catch {
        }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Get-HttpStatus([int]$port, [string]$path, [string]$key = '') {
    $headers = @{}
    if (-not [string]::IsNullOrEmpty($key)) {
        $headers['X-Api-Key'] = $key
    }
    try {
        $resp = Invoke-WebRequest -Uri ('http://localhost:' + $port + $path) -Headers $headers -UseBasicParsing -TimeoutSec 10
        return [int]$resp.StatusCode
    } catch {
        if ($_.Exception -and $_.Exception.Response) {
            return [int]$_.Exception.Response.StatusCode
        }
        return 0
    }
}

# Sets KEY=value in the hand-off file, keeping every other line (including ANALYTICS_KEY and custom lines).
function Set-SecretLine([System.Collections.Generic.List[string]]$lines, [string]$key, [string]$value, [string]$comment) {
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -cmatch ('^' + [regex]::Escape($key) + '=')) {
            $lines[$i] = $key + '=' + $value
            if ($i -gt 0 -and $lines[$i - 1] -match ('^# (' + [regex]::Escape($key) + '|READ):')) {
                $lines[$i - 1] = $comment
            } elseif ($i -eq 0 -or -not $lines[$i - 1].StartsWith('#')) {
                $lines.Insert($i, $comment)
            }
            return
        }
    }

    $insertAt = $lines.Count
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^## Unity setup' -or $lines[$i] -match '^## Where to type what') {
            $insertAt = $i
            while ($insertAt -gt 0 -and $lines[$insertAt - 1] -eq '') {
                $insertAt--
            }
            break
        }
    }
    $lines.Insert($insertAt, $comment)
    $lines.Insert($insertAt + 1, ($key + '=' + $value))
}

function Write-Handoff([string]$secretsDir, [string]$ingestHost, [int]$ingestPort, [string]$project, [string]$uploadKey, [string]$readKey) {
    $path = Join-Path $secretsDir ($project + '.txt')
    $ingest = 'http://' + $ingestHost + ':' + $ingestPort

    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $bakPath = New-BackupPath -BasePath $path
        [System.IO.File]::Copy($path, $bakPath, $false)
        Protect-LogKitSecretPath -Path $bakPath
        Prune-Backups -Directory $secretsDir -Pattern ($project + '.txt.bak-*') -KeepCount 5 -AlwaysKeepPath $bakPath

        $lines = New-Object System.Collections.Generic.List[string]
        foreach ($line in [System.IO.File]::ReadAllLines($path, $Utf8)) {
            if ($line -match '^# No (dedicated )?analytics server') { continue }
            $lines.Add($line)
        }
    } else {
        $lines = New-Object System.Collections.Generic.List[string]
        $lines.Add('# ' + $project + ' - LogKit addresses and keys (give to the project team; do not commit)')
        $lines.Add('')
        $lines.Add('## Addresses')
        $lines.Add('GM tool (session logs)          : ' + $ingest + '/dashboard')
        $lines.Add('Game log upload (GameLogger)    : ' + $ingest + '/api/logs')
        $lines.Add('Ingest health                   : ' + $ingest + '/health')
        $lines.Add('')
        $lines.Add('## Keys')
    }

    Set-SecretLine $lines 'UPLOAD_KEY' $uploadKey '# UPLOAD_KEY: build CI env LOGKIT_UPLOAD_KEY / Editor GameLogger ApiKey. Upload only; the GM tool rejects it (403).'
    Set-SecretLine $lines 'READ_KEY' $readKey ('# READ_KEY: GM tool "API 키" box. Shows only ' + $project + ' sessions. Cannot delete.')

    # Replace existing "## Unity setup..." section (up to the next "## " section or EOF) so other sections are preserved.
    $setupStart = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^## Unity setup') {
            $setupStart = $i
            break
        }
    }

    $setupLines = @(
        '## Unity setup',
        '# Player build (CI / local build): set build environment variables LOGKIT_SERVER_URL and LOGKIT_UPLOAD_KEY.',
        ('# PowerShell example (build agent / player build):'),
        ('$env:LOGKIT_SERVER_URL = ''' + $ingest + '/api/logs'''),
        ('$env:LOGKIT_UPLOAD_KEY = ''' + $uploadKey + ''''),
        '# Editor Play mode: build environment variables are not read; configure GameLogger in the Inspector or call GameLogger.Configure(...) before init.',
        ('# GM tool: open ' + $ingest + '/dashboard and enter READ_KEY in the "API 키" box.')
    )

    if ($setupStart -ge 0) {
        $setupEnd = $setupStart + 1
        while ($setupEnd -lt $lines.Count -and -not ($lines[$setupEnd] -match '^## ')) {
            $setupEnd++
        }
        $removeCount = $setupEnd - $setupStart
        for ($r = 0; $r -lt $removeCount; $r++) {
            $lines.RemoveAt($setupStart)
        }
        $insertPos = $setupStart
        foreach ($sLine in $setupLines) {
            $lines.Insert($insertPos, $sLine)
            $insertPos++
        }
        if ($insertPos -lt $lines.Count -and $lines[$insertPos] -ne '') {
            $lines.Insert($insertPos, '')
        }
    } else {
        if ($lines.Count -gt 0 -and $lines[$lines.Count - 1] -ne '') {
            $lines.Add('')
        }
        foreach ($sLine in $setupLines) {
            $lines.Add($sLine)
        }
    }

    Write-LogKitAtomicText -Path $path -Text (($lines -join "`r`n") + "`r`n")
    Protect-LogKitSecretPath -Path $path
    return $path
}

function Test-AnalyticsServerExists($ops, [string]$project, [string]$handoffPath) {
    $detectedLocations = New-Object System.Collections.Generic.List[string]

    if (-not [string]::IsNullOrWhiteSpace($ops.RegistryPath) -and (Test-Path -LiteralPath $ops.RegistryPath -PathType Leaf)) {
        try {
            $reg = [System.IO.File]::ReadAllText($ops.RegistryPath, $Utf8).TrimStart([char]0xFEFF) | ConvertFrom-Json
            foreach ($entry in @($reg.projects)) {
                if ($null -ne $entry -and [string]$entry.name -ceq $project) {
                    $deployLoc = if ($entry.deploy) { [string]$entry.deploy } else { $ops.RegistryPath }
                    $detectedLocations.Add($deployLoc)
                }
            }
        } catch {
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($ops.DeployRoot)) {
        $deployDir = Join-Path $ops.DeployRoot $project
        if (Test-Path -LiteralPath $deployDir -PathType Container) {
            $detectedLocations.Add($deployDir)
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($handoffPath) -and (Test-Path -LiteralPath $handoffPath -PathType Leaf)) {
        try {
            foreach ($line in [System.IO.File]::ReadAllLines($handoffPath, $Utf8)) {
                if ($line -cmatch '^ANALYTICS_KEY=.+') {
                    $detectedLocations.Add('ANALYTICS_KEY in handoff file')
                    break
                }
            }
        } catch {
        }
    }

    return @($detectedLocations | Select-Object -Unique)
}

# ---------- Resolve config & validate inputs ----------
$overrides = @{}
foreach ($paramName in @('IngestDir', 'IngestPort', 'IngestHost', 'IngestTask', 'SecretsDir', 'StopHook')) {
    if ($PSBoundParameters.ContainsKey($paramName)) {
        $overrides[$paramName] = $PSBoundParameters[$paramName]
    }
}

$ops = Get-LogKitOpsConfig -Path $OpsConfig -Overrides $overrides
Assert-LogKitRequiredConfig -Config $ops -Fields @('IngestDir', 'IngestPort', 'IngestHost', 'SecretsDir')

$resolvedIngestDir = $ops.IngestDir
$resolvedIngestPort = [int]$ops.IngestPort
$resolvedIngestHost = $ops.IngestHost
$resolvedIngestTask = $ops.IngestTask
$resolvedSecretsDir = $ops.SecretsDir
$resolvedStopHook = $ops.StopHook
$ingestExe = Join-Path $resolvedIngestDir 'LogServer.exe'

$projectNames = New-Object System.Collections.Generic.List[string]
$seenNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
foreach ($n in $Name) {
    if ($n -cnotmatch '^[a-z0-9][a-z0-9_-]{0,31}$') {
        throw ('Bad project name (lowercase letters, digits, _ or -, up to 32 chars): ' + $n)
    }
    if ($seenNames.Add($n)) {
        $projectNames.Add($n)
    }
}

$cfgPath = Join-Path $resolvedIngestDir 'appsettings.json'
if (-not (Test-Path -LiteralPath $cfgPath -PathType Leaf)) {
    throw ('Ingest appsettings.json not found: ' + $cfgPath)
}

# ---------- Plan (read-only) ----------
$previewCfg = [System.IO.File]::ReadAllText($cfgPath, $Utf8).TrimStart([char]0xFEFF) | ConvertFrom-Json
Assert-NoKeyConflicts -cfg $previewCfg -projectNames $projectNames.ToArray() -rotatingRead ([bool]$RotateRead)

$previewProjects = Get-Prop $previewCfg 'Projects'
$previewReads = Get-Prop $previewCfg 'ProjectReadKeys'
$previewChanged = $false
$plan = @()

foreach ($n in $projectNames) {
    $upload = [string](Get-Prop $previewProjects $n)
    $read = [string](Get-Prop $previewReads $n)
    $uploadAction = if (-not [string]::IsNullOrEmpty($upload)) { 'keep' } else { 'new' }
    $readAction = if ([string]::IsNullOrEmpty($read)) { 'new' } elseif ($RotateRead) { 'rotate' } else { 'keep' }
    if ($uploadAction -ne 'keep' -or $readAction -ne 'keep') {
        $previewChanged = $true
    }
    $plan += [PSCustomObject]@{
        Project     = $n
        UploadKey   = $uploadAction
        ReadKey     = $readAction
        HandoffFile = (Join-Path $resolvedSecretsDir ($n + '.txt'))
    }
}

$plan | Format-Table -AutoSize | Out-String | Write-Host
if ($previewChanged) {
    Write-Host 'Ingest config changes, so the ingest server will be restarted gracefully (uploads pause briefly; clients retry).'
} else {
    Write-Host 'Ingest config already has these keys. Only verification and hand-off file updates will run.'
}
if ($RotateRead) {
    Write-Host 'Note: -RotateRead rotates project read key(s). Any existing analytics server for a rotated project must sync IngestApiKey and restart.' -ForegroundColor Yellow
}

if (-not $Apply) {
    Write-Host 'Dry run. Add -Apply to execute.' -ForegroundColor Yellow
    return
}

# ---------- Apply (under exclusive lock) ----------
$lock = Enter-LogKitOpsLock -IngestDir $resolvedIngestDir
try {
    # Re-read appsettings.json inside the lock to prevent stale plans and capture exact bytes for rollback.
    $originalBytes = [System.IO.File]::ReadAllBytes($cfgPath)
    $cfg = [System.Text.Encoding]::UTF8.GetString($originalBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    if (-not (Get-Prop $cfg 'Projects')) { Set-Prop $cfg 'Projects' (New-Object PSObject) }
    if (-not (Get-Prop $cfg 'ProjectReadKeys')) { Set-Prop $cfg 'ProjectReadKeys' (New-Object PSObject) }

    Assert-NoKeyConflicts -cfg $cfg -projectNames $projectNames.ToArray() -rotatingRead ([bool]$RotateRead)

    $usedKeys = Get-AllUsedKeys $cfg
    $changed = $false
    $rotatedProjects = New-Object System.Collections.Generic.List[string]
    $rotatedOldReadKeys = @{}

    foreach ($n in $projectNames) {
        $existingUpload = [string](Get-Prop $cfg.Projects $n)
        $existingRead = [string](Get-Prop $cfg.ProjectReadKeys $n)

        if ([string]::IsNullOrEmpty($existingUpload)) {
            $newUpload = New-UniqueKey -usedKeys $usedKeys
            Set-Prop $cfg.Projects $n $newUpload
            $changed = $true
        }

        if ([string]::IsNullOrEmpty($existingRead)) {
            $newRead = New-UniqueKey -usedKeys $usedKeys
            Set-Prop $cfg.ProjectReadKeys $n $newRead
            $changed = $true
        } elseif ($RotateRead) {
            $rotatedProjects.Add($n)
            $rotatedOldReadKeys[$n] = $existingRead
            $newRead = New-UniqueKey -usedKeys $usedKeys
            Set-Prop $cfg.ProjectReadKeys $n $newRead
            $changed = $true
        }
    }

    $wasRunning = Test-PortListening $resolvedIngestPort
    $backup = ''
    $configWritten = $false
    $ingestStartedByUs = $false
    $verificationResults = @()

    try {
        if ($changed) {
            $backup = New-BackupPath -BasePath $cfgPath
            [System.IO.File]::WriteAllBytes($backup, $originalBytes)
            Protect-LogKitSecretPath -Path $backup
            Prune-Backups -Directory $resolvedIngestDir -Pattern 'appsettings.json.bak-*' -KeepCount 5 -AlwaysKeepPath $backup

            Write-LogKitAtomicText -Path $cfgPath -Text ($cfg | ConvertTo-Json -Depth 10)
            $configWritten = $true

            $stopped = Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15
            if ($stopped) {
                $wasRunning = $true
            }

            Start-IngestHost -ingestDir $resolvedIngestDir -ingestTask $resolvedIngestTask
            $ingestStartedByUs = $true

            if (-not (Wait-IngestHealth -port $resolvedIngestPort -timeoutSeconds 60)) {
                throw 'Ingest server did not become healthy (/health) within 60s after restart.'
            }
            Write-Host ('Ingest restarted (config backup: ' + $backup + ')')
        }

        # Verify ALL requested projects before writing any hand-off file.
        $unauthStatus = Get-HttpStatus -port $resolvedIngestPort -path '/api/projects'
        $verificationErrors = New-Object System.Collections.Generic.List[string]
        if ($unauthStatus -ne 401) {
            $verificationErrors.Add('unauthenticated /api/projects returned ' + $unauthStatus + ' (expected 401)')
        }

        foreach ($n in $projectNames) {
            $upload = [string](Get-Prop $cfg.Projects $n)
            $read = [string](Get-Prop $cfg.ProjectReadKeys $n)

            $scope = ''
            $readError = ''
            try {
                $respObj = Invoke-RestMethod -Uri ('http://localhost:' + $resolvedIngestPort + '/api/projects') -Headers @{ 'X-Api-Key' = $read } -TimeoutSec 10
                $scope = [string](Get-Prop $respObj 'scope')
            } catch {
                $readError = $_.Exception.Message
            }

            $uploadStatus = Get-HttpStatus -port $resolvedIngestPort -path '/api/projects' -key $upload
            $oldReadStatus = $null
            if ($rotatedOldReadKeys.ContainsKey($n)) {
                $oldReadStatus = Get-HttpStatus -port $resolvedIngestPort -path '/api/projects' -key $rotatedOldReadKeys[$n]
            }

            $scopeOk = [string]::IsNullOrEmpty($readError) -and ($scope -ceq $n)
            $uploadOk = ($uploadStatus -eq 403)
            $oldReadOk = ($null -eq $oldReadStatus) -or ($oldReadStatus -eq 401)
            $ok = $scopeOk -and $uploadOk -and $oldReadOk

            if (-not $ok) {
                $detail = $n + ': scope=' + ($(if ($readError) { 'error(' + $readError + ')' } else { $scope })) + ', uploadOnRead=' + $uploadStatus
                if ($null -ne $oldReadStatus) {
                    $detail += ', oldReadOnRead=' + $oldReadStatus
                }
                $verificationErrors.Add($detail)
            }

            $verificationResults += [PSCustomObject]@{
                Project       = $n
                Scope         = $scope
                UploadStatus  = $uploadStatus
                UnauthStatus  = $unauthStatus
                OldReadStatus = $oldReadStatus
                Ok            = $ok
            }
        }

        if ($verificationErrors.Count -gt 0) {
            throw ('Key verification failed: ' + ($verificationErrors -join '; '))
        }
    } catch {
        $originalError = $_.Exception.Message
        if ($configWritten) {
            Write-Host 'Restart or verification failed; restoring appsettings.json byte-for-byte from backup...' -ForegroundColor Yellow
            Write-AtomicBytes -path $cfgPath -bytes $originalBytes

            $rollbackNote = ''
            try {
                if ($wasRunning) {
                    if (Test-PortListening $resolvedIngestPort) {
                        [void](Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15)
                    }
                    Start-IngestHost -ingestDir $resolvedIngestDir -ingestTask $resolvedIngestTask
                    $healthy = Wait-IngestHealth -port $resolvedIngestPort -timeoutSeconds 60
                    $rollbackNote = 'ingest restored healthy: ' + $healthy
                } else {
                    if ($ingestStartedByUs -and (Test-PortListening $resolvedIngestPort)) {
                        [void](Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15)
                    }
                    $rollbackNote = 'original stopped state restored (listening: ' + (Test-PortListening $resolvedIngestPort) + ')'
                }
            } catch {
                $rollbackNote = 'state recovery error: ' + $_.Exception.Message
            }

            throw ($originalError + ' Config restored byte-for-byte from ' + $backup + ' (' + $rollbackNote + '); previous hand-off files preserved.')
        }
        throw
    }

    # Publish hand-off files ONLY after all verifications have succeeded.
    if (-not (Test-Path -LiteralPath $resolvedSecretsDir -PathType Container)) {
        New-Item -ItemType Directory -Path $resolvedSecretsDir -Force | Out-Null
    }
    Protect-LogKitSecretPath -Path $resolvedSecretsDir

    foreach ($v in $verificationResults) {
        $n = $v.Project
        $upload = [string](Get-Prop $cfg.Projects $n)
        $read = [string](Get-Prop $cfg.ProjectReadKeys $n)
        $file = Write-Handoff -secretsDir $resolvedSecretsDir -ingestHost $resolvedIngestHost -ingestPort $resolvedIngestPort -project $n -uploadKey $upload -readKey $read
        $oldInfo = if ($null -ne $v.OldReadStatus) { ', oldRead=' + $v.OldReadStatus } else { '' }
        Write-Host ('{0}: scope={1}, uploadOnRead={2}, unauth={3}{4} -> ok; hand-off file {5}' -f $n, $v.Scope, $v.UploadStatus, $v.UnauthStatus, $oldInfo, $file)
    }

    if ($RotateRead -and $rotatedProjects.Count -gt 0) {
        foreach ($n in $rotatedProjects) {
            $handoffPath = Join-Path $resolvedSecretsDir ($n + '.txt')
            $analyticsLocations = Test-AnalyticsServerExists -ops $ops -project $n -handoffPath $handoffPath
            if ($analyticsLocations.Count -gt 0) {
                Write-Host ('ACTION REQUIRED for "' + $n + '": existing analytics server detected (' + ($analyticsLocations -join ', ') + '). Sync its appsettings.json IngestApiKey with the new READ_KEY in the hand-off file and restart the analytics server.') -ForegroundColor Yellow
            } else {
                Write-Host ('Reminder for "' + $n + '": if an analytics server exists for this project, sync its IngestApiKey with the new READ_KEY in the hand-off file and restart it.') -ForegroundColor Yellow
            }
        }
    }
} finally {
    $lock.Dispose()
}

