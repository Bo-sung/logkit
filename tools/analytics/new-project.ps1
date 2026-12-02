# LogKit analytics provisioning: create, register, deploy, verify a game analytics backend.
# Default is a dry run that prints the plan without modifying files, ACLs, locks, processes, or firewall rules.
# Add -Apply to execute. Windows PowerShell 5.1 compatible.
# Keys are written only to protected secrets/deploy config files, never printed and never committed to git.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Name,
    [string]$Template = '',
    [string]$ReposRoot = '',
    [string]$DeployRoot = '',
    [string]$IngestDir = '',
    [int]$IngestPort = 0,
    [string]$IngestHost = '',
    [string]$RegistryPath = '',
    [string]$SecretsDir = '',
    [string]$OpsConfig = '',
    [string]$StopHook = '',
    [switch]$ReuseExistingKeys,
    [switch]$Apply,
    [switch]$RefreshSecrets
)

$ErrorActionPreference = 'Stop'
$Utf8 = New-Object System.Text.UTF8Encoding($false)

Import-Module (Join-Path (Split-Path -Parent $PSScriptRoot) 'LogKitOps.psm1') -Force

function Write-Step([string]$text) { Write-Host ('== ' + $text) -ForegroundColor Cyan }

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

function Read-Json([string]$path) {
    $raw = [System.IO.File]::ReadAllText($path, $Utf8)
    return ($raw.TrimStart([char]0xFEFF) | ConvertFrom-Json)
}

function Write-AtomicBytes([string]$path, [byte[]]$bytes) {
    $fullPath = [System.IO.Path]::GetFullPath($path)
    $parentDir = [System.IO.Path]::GetDirectoryName($fullPath)
    if ([string]::IsNullOrWhiteSpace($parentDir) -or -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
        throw ('Target parent directory does not exist: ' + $parentDir)
    }

    $tmpPath = $fullPath + '.' + $PID + '.' + ([guid]::NewGuid().ToString('N')) + '.tmp'
    try {
        $fs = New-Object System.IO.FileStream(
            $tmpPath,
            [System.IO.FileMode]::CreateNew,
            [System.IO.FileAccess]::Write,
            [System.IO.FileShare]::None
        )
        try {
            if ($null -ne $bytes -and $bytes.Length -gt 0) {
                $fs.Write($bytes, 0, $bytes.Length)
            }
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

function Invoke-NativeCommandResult {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @()
    )

    $cmd = Get-Command -Name $FilePath -CommandType Application -ErrorAction Stop | Select-Object -First 1

    # Temporarily allow native stderr progress output (e.g., git/dotnet/netsh) without PS 5.1 aborting on exit code 0.
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $global:LASTEXITCODE = 0
        $rawOutput = & $cmd.Source @Arguments 2>&1
        $exitCode = [int]$LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }

    $lines = New-Object System.Collections.Generic.List[string]
    foreach ($item in @($rawOutput)) {
        if ($null -eq $item) { continue }
        if ($item -is [System.Management.Automation.ErrorRecord]) {
            $text = [string]$item.Exception.Message
            if (-not [string]::IsNullOrWhiteSpace($text)) { $lines.Add($text) }
        } else {
            $text = [string]$item
            if (-not [string]::IsNullOrWhiteSpace($text)) { $lines.Add($text) }
        }
    }

    return @{
        ExitCode = $exitCode
        Lines    = $lines.ToArray()
    }
}

function Invoke-NativeCommand {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$FailureMessage = ''
    )

    $res = Invoke-NativeCommandResult -FilePath $FilePath -Arguments $Arguments
    if ($res.ExitCode -ne 0) {
        $msg = if (-not [string]::IsNullOrWhiteSpace($FailureMessage)) { $FailureMessage } else { ($FilePath + ' failed') }
        $detail = ($res.Lines -join ' | ').Trim()
        if ($detail.Length -gt 400) {
            $detail = $detail.Substring(0, 400) + '...'
        }
        if (-not [string]::IsNullOrWhiteSpace($detail)) {
            throw ($msg + ' (exit code ' + $res.ExitCode + '): ' + $detail)
        }
        throw ($msg + ' (exit code ' + $res.ExitCode + ')')
    }

    return ,$res.Lines
}

function Test-FirewallRuleExists([string]$ruleName) {
    $res = Invoke-NativeCommandResult -FilePath 'netsh' -Arguments @(
        'advfirewall', 'firewall', 'show', 'rule', ('name=' + $ruleName)
    )
    return ($res.ExitCode -eq 0)
}

function Test-PortListening([int]$port) {
    return [bool](Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
}

function Select-NextAnalyticsPort([int]$ingestPort, $projects) {
    $usedPorts = New-Object 'System.Collections.Generic.HashSet[int]'
    foreach ($p in @($projects)) {
        if ($null -ne $p -and $null -ne $p.port) {
            $parsed = 0
            if ([int]::TryParse(([string]$p.port), [ref]$parsed)) {
                [void]$usedPorts.Add($parsed)
            }
        }
    }

    $candidate = $ingestPort + 1
    while ($candidate -le 65535) {
        if (-not $usedPorts.Contains($candidate) -and -not (Test-PortListening $candidate)) {
            return $candidate
        }
        $candidate++
    }

    throw ('No free TCP port available above ingest port ' + $ingestPort + ' (exceeded 65535).')
}

function Start-Launcher([string]$dir) {
    $vbs = Join-Path $dir 'launch.vbs'
    if (-not (Test-Path -LiteralPath $vbs -PathType Leaf)) {
        throw ('launcher not found: ' + $vbs)
    }
    Start-Process -FilePath 'wscript.exe' -ArgumentList @('//B', ('"' + $vbs + '"')) | Out-Null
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

function Wait-HttpHealth([int]$port, [int]$timeoutSeconds = 60) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri ('http://localhost:' + $port + '/health') -UseBasicParsing -TimeoutSec 4
            if ([int]$resp.StatusCode -eq 200 -and $resp.Content -match 'ok') {
                return $true
            }
        } catch {
        }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Wait-Json([string]$url, [hashtable]$headers, [int]$seconds, [scriptblock]$ok) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $body = Invoke-RestMethod -Uri $url -Headers $headers -TimeoutSec 4
            if (& $ok $body) { return $body }
        } catch {
        }
        Start-Sleep -Seconds 2
    }
    return $null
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

function Test-KeyInList([string]$candidate, [System.Collections.Generic.List[string]]$list) {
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

function Get-OtherProjectKeys($cfg, [string]$projectName) {
    $otherKeys = New-Object System.Collections.Generic.List[string]
    foreach ($sectionName in @('Projects', 'ProjectReadKeys')) {
        $section = Get-Prop $cfg $sectionName
        if ($null -ne $section) {
            foreach ($p in $section.PSObject.Properties) {
                if ($p.Name -ceq $projectName) { continue }
                $v = [string]$p.Value
                if (-not [string]::IsNullOrEmpty($v)) {
                    $otherKeys.Add($v)
                }
            }
        }
    }
    return $otherKeys
}

function Assert-ProjectKeySeparation {
    param(
        $IngestCfg,
        [Parameter(Mandatory = $true)][string]$ProjectName,
        [string]$UploadKey = '',
        [string]$ReadKey = '',
        [string]$AnalyticsKey = ''
    )

    $globalKeys = Get-GlobalKeys $IngestCfg
    $otherProjectKeys = Get-OtherProjectKeys $IngestCfg $ProjectName

    if (-not [string]::IsNullOrEmpty($UploadKey)) {
        if (Test-KeyInList $UploadKey $globalKeys) {
            throw ('Project "' + $ProjectName + '" upload key collides with a global ingest key (ApiKey/ReadApiKey/UploadApiKey).')
        }
        if (Test-KeyInList $UploadKey $otherProjectKeys) {
            throw ('Project "' + $ProjectName + '" upload key collides with another project key in ingest config.')
        }
    }

    if (-not [string]::IsNullOrEmpty($ReadKey)) {
        if (Test-KeyInList $ReadKey $globalKeys) {
            throw ('Project "' + $ProjectName + '" read key collides with a global ingest key (ApiKey/ReadApiKey/UploadApiKey).')
        }
        if (Test-KeyInList $ReadKey $otherProjectKeys) {
            throw ('Project "' + $ProjectName + '" read key collides with another project key in ingest config.')
        }
    }

    if (-not [string]::IsNullOrEmpty($UploadKey) -and -not [string]::IsNullOrEmpty($ReadKey) -and ($UploadKey -ceq $ReadKey)) {
        throw ('Project "' + $ProjectName + '" upload key and read key must not be identical.')
    }

    if (-not [string]::IsNullOrEmpty($AnalyticsKey)) {
        if (Test-KeyInList $AnalyticsKey $globalKeys) {
            throw ('Project "' + $ProjectName + '" analytics key collides with a global ingest key (ApiKey/ReadApiKey/UploadApiKey).')
        }
        if (Test-KeyInList $AnalyticsKey $otherProjectKeys) {
            throw ('Project "' + $ProjectName + '" analytics key collides with another project key in ingest config.')
        }
        if (-not [string]::IsNullOrEmpty($UploadKey) -and ($AnalyticsKey -ceq $UploadKey)) {
            throw ('Project "' + $ProjectName + '" analytics key collides with its upload key.')
        }
        if (-not [string]::IsNullOrEmpty($ReadKey) -and ($AnalyticsKey -ceq $ReadKey)) {
            throw ('Project "' + $ProjectName + '" analytics key collides with its read key.')
        }
    }
}

function Resolve-ProvisionKeyPlan {
    param(
        $IngestCfg,
        [Parameter(Mandatory = $true)][string]$ProjectName,
        [bool]$ReuseExistingKeys
    )

    $projectsObj = Get-Prop $IngestCfg 'Projects'
    $readObj = Get-Prop $IngestCfg 'ProjectReadKeys'

    $hasUploadProp = ($null -ne $projectsObj) -and ($null -ne $projectsObj.PSObject.Properties[$ProjectName])
    $hasReadProp = ($null -ne $readObj) -and ($null -ne $readObj.PSObject.Properties[$ProjectName])
    $existingUpload = if ($hasUploadProp) { [string]$projectsObj.$ProjectName } else { '' }
    $existingRead = if ($hasReadProp) { [string]$readObj.$ProjectName } else { '' }

    if (-not $ReuseExistingKeys) {
        if ($hasUploadProp -or $hasReadProp) {
            throw ('ingest already has project ' + $ProjectName + ' (pass -ReuseExistingKeys to preserve existing ingest keys)')
        }
        return @{
            ExistingUpload      = ''
            ExistingRead        = ''
            UploadAction        = 'new'
            ReadAction          = 'new'
            IngestConfigChanged = $true
        }
    }

    Assert-ProjectKeySeparation -IngestCfg $IngestCfg -ProjectName $ProjectName -UploadKey $existingUpload -ReadKey $existingRead

    $uploadAction = if (-not [string]::IsNullOrEmpty($existingUpload)) { 'keep' } else { 'new' }
    $readAction = if (-not [string]::IsNullOrEmpty($existingRead)) { 'keep' } else { 'new' }
    $ingestChanged = ($uploadAction -eq 'new') -or ($readAction -eq 'new')

    return @{
        ExistingUpload      = $existingUpload
        ExistingRead        = $existingRead
        UploadAction        = $uploadAction
        ReadAction          = $readAction
        IngestConfigChanged = $ingestChanged
    }
}

function Resolve-RefreshSecretsState {
    param(
        $RegistryProjects,
        $IngestCfg,
        [Parameter(Mandatory = $true)][string]$ProjectName,
        [Parameter(Mandatory = $true)][string]$SecretsFile,
        [string]$FallbackDeployRoot = ''
    )

    $entry = @($RegistryProjects) | Where-Object { $null -ne $_ -and [string]$_.name -ceq $ProjectName } | Select-Object -First 1
    if (-not $entry) {
        throw ('not registered: ' + $ProjectName)
    }

    $registeredPort = 0
    if (-not [int]::TryParse(([string]$entry.port), [ref]$registeredPort) -or $registeredPort -lt 1 -or $registeredPort -gt 65535) {
        throw ('invalid registered port for project ' + $ProjectName + ': ' + $entry.port)
    }

    if (-not (Test-Path -LiteralPath $SecretsFile -PathType Leaf)) {
        throw ('secrets file not found: ' + $SecretsFile)
    }

    $oldKeys = @{}
    foreach ($line in [System.IO.File]::ReadAllLines($SecretsFile, $Utf8)) {
        if ($line -cmatch '^(ANALYTICS_KEY|UPLOAD_KEY)=(.*)$') {
            $oldKeys[$matches[1]] = $matches[2]
        }
    }

    $analyticsKey = if ($oldKeys.ContainsKey('ANALYTICS_KEY')) { [string]$oldKeys['ANALYTICS_KEY'] } else { '' }
    $fileUploadKey = if ($oldKeys.ContainsKey('UPLOAD_KEY')) { [string]$oldKeys['UPLOAD_KEY'] } else { '' }
    if ([string]::IsNullOrEmpty($analyticsKey) -or [string]::IsNullOrEmpty($fileUploadKey)) {
        throw 'existing keys not found in the secrets file; refusing to rewrite'
    }

    $projectsObj = Get-Prop $IngestCfg 'Projects'
    $readObj = Get-Prop $IngestCfg 'ProjectReadKeys'
    $ingestUploadKey = [string](Get-Prop $projectsObj $ProjectName)
    $readKey = [string](Get-Prop $readObj $ProjectName)

    if ([string]::IsNullOrEmpty($ingestUploadKey)) {
        throw ('no project upload key for ' + $ProjectName + ' in the ingest config')
    }
    if ($fileUploadKey -cne $ingestUploadKey) {
        throw ('existing UPLOAD_KEY in secrets file does not match ingest config for ' + $ProjectName + '; refusing to rewrite')
    }
    if ([string]::IsNullOrEmpty($readKey)) {
        throw ('no project read key for ' + $ProjectName + ' in the ingest config; run tools\project-keys.ps1 -Name ' + $ProjectName + ' -Apply first')
    }

    $deployDir = [string](Get-Prop $entry 'deploy')
    if ([string]::IsNullOrWhiteSpace($deployDir) -and -not [string]::IsNullOrWhiteSpace($FallbackDeployRoot)) {
        $deployDir = Join-Path $FallbackDeployRoot $ProjectName
    }
    if (-not [string]::IsNullOrWhiteSpace($deployDir)) {
        $deployCfgPath = Join-Path $deployDir 'appsettings.json'
        if (Test-Path -LiteralPath $deployCfgPath -PathType Leaf) {
            $deployCfg = Read-Json $deployCfgPath
            $deployApiKey = [string](Get-Prop $deployCfg 'ApiKey')
            if (-not [string]::IsNullOrEmpty($deployApiKey) -and ($analyticsKey -cne $deployApiKey)) {
                throw ('existing ANALYTICS_KEY in secrets file does not match deployed analytics config for ' + $ProjectName + '; refusing to rewrite')
            }
        }
    }

    Assert-ProjectKeySeparation -IngestCfg $IngestCfg -ProjectName $ProjectName -UploadKey $ingestUploadKey -ReadKey $readKey -AnalyticsKey $analyticsKey

    return @{
        Entry        = $entry
        Port         = $registeredPort
        AnalyticsKey = $analyticsKey
        UploadKey    = $ingestUploadKey
        ReadKey      = $readKey
        DeployDir    = $deployDir
        RepoDir      = [string](Get-Prop $entry 'repo')
    }
}

# Formats the secrets hand-off file: every address and key a user needs for LogKit, with where each key goes.
# Lines starting with KEY= are machine-readable (used by -RefreshSecrets and project-keys.ps1); keep them exact.
function Format-SecretsContent([string]$projectName, [int]$analyticsPort, [string]$ingestHost, [int]$ingestPort, [string]$analyticsKey, [string]$uploadKey, [string]$readKey) {
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add('# ' + $projectName + ' analytics - addresses and keys (do not share, do not commit)')
    $lines.Add('')
    $lines.Add('## Addresses')
    $lines.Add('GM tool (session logs)          : http://' + $ingestHost + ':' + $ingestPort + '/dashboard')
    $lines.Add('Analytics page (' + $projectName + ')  : http://' + $ingestHost + ':' + $analyticsPort + '/analytics')
    $lines.Add('Game log upload (GameLogger)    : http://' + $ingestHost + ':' + $ingestPort + '/api/logs')
    $lines.Add('Ingest health                   : http://' + $ingestHost + ':' + $ingestPort + '/health')
    $lines.Add('Analytics health                : http://' + $ingestHost + ':' + $analyticsPort + '/health')
    $lines.Add('')
    $lines.Add('## Keys (value on the line after the label; the KEY= lines are read by tooling)')
    $lines.Add('# READ: GM tool "API 키" box. Shows only this project. Cannot delete. The analytics server also uses it to copy logs.')
    $lines.Add('READ_KEY=' + $readKey)
    $lines.Add('# ANALYTICS_KEY: this project''s analytics page "API 키" box only. Not accepted by the GM tool.')
    $lines.Add('ANALYTICS_KEY=' + $analyticsKey)
    $lines.Add('# UPLOAD_KEY: game build GameLogger "Api Key" only. Cannot view anything.')
    $lines.Add('UPLOAD_KEY=' + $uploadKey)
    $lines.Add('')
    $lines.Add('## Where to type what')
    $lines.Add('- GameLogger (game build)      -> UPLOAD_KEY')
    $lines.Add('- GM tool login                -> READ_KEY')
    $lines.Add('- ' + $projectName + ' analytics page login -> ANALYTICS_KEY')
    return (($lines -join "`r`n") + "`r`n")
}

function Remove-DirectoryWithRetry {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [switch]$ClearReadOnly,
        [int]$Attempts = 10
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $lastError = $null
    for ($i = 0; $i -lt $Attempts; $i++) {
        try {
            if ($ClearReadOnly) {
                $normalAttr = [System.IO.FileAttributes]::Normal
                foreach ($item in (Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue)) {
                    try {
                        if (-not $item.PSIsContainer -and (($item.Attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0)) {
                            [System.IO.File]::SetAttributes($item.FullName, $normalAttr)
                        }
                    } catch {
                    }
                }
            }
            Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            if (-not (Test-Path -LiteralPath $Path)) {
                return
            }
        } catch {
            $lastError = $_
        }
        Start-Sleep -Milliseconds 300
    }

    if ($null -ne $lastError) {
        throw $lastError.Exception
    }
    if (Test-Path -LiteralPath $Path) {
        throw ('Directory still exists after cleanup attempts: ' + $Path)
    }
}

function Protect-ErrorText([string]$text, [System.Collections.Generic.List[string]]$secrets) {
    if ([string]::IsNullOrEmpty($text) -or $null -eq $secrets) {
        return $text
    }

    $sanitized = $text
    foreach ($secret in $secrets) {
        if (-not [string]::IsNullOrEmpty($secret) -and $sanitized.Contains($secret)) {
            $sanitized = $sanitized.Replace($secret, '[REDACTED]')
        }
    }
    return $sanitized
}

# ---------- 1. Resolve config & Plan (strictly read-only) ----------
# -cnotmatch: case-sensitive. The ingest server accepts lowercase names only.
if ($Name -cnotmatch '^[a-z0-9][a-z0-9_-]{0,31}$') {
    throw 'Name must be lowercase letters, digits, _ or -, up to 32 characters.'
}

$overrides = @{}
foreach ($paramName in @('Template', 'ReposRoot', 'DeployRoot', 'IngestDir', 'IngestPort', 'IngestHost', 'RegistryPath', 'SecretsDir', 'StopHook')) {
    if ($PSBoundParameters.ContainsKey($paramName)) {
        $overrides[$paramName] = $PSBoundParameters[$paramName]
    }
}

$ops = Get-LogKitOpsConfig -Path $OpsConfig -Overrides $overrides
$requiredFields = if ($RefreshSecrets) {
    @('IngestDir', 'IngestPort', 'IngestHost', 'RegistryPath', 'SecretsDir')
} else {
    @('Template', 'ReposRoot', 'DeployRoot', 'IngestDir', 'IngestPort', 'IngestHost', 'RegistryPath', 'SecretsDir')
}
Assert-LogKitRequiredConfig -Config $ops -Fields $requiredFields

$resolvedTemplate = $ops.Template
$resolvedReposRoot = $ops.ReposRoot
$resolvedDeployRoot = $ops.DeployRoot
$resolvedIngestDir = $ops.IngestDir
$resolvedIngestPort = [int]$ops.IngestPort
$resolvedIngestHost = $ops.IngestHost
$resolvedIngestTask = $ops.IngestTask
$resolvedRegistryPath = $ops.RegistryPath
$resolvedSecretsDir = $ops.SecretsDir
$resolvedStopHook = $ops.StopHook
$ingestExe = Join-Path $resolvedIngestDir 'LogServer.exe'
$ingestCfgPath = Join-Path $resolvedIngestDir 'appsettings.json'

if (-not (Test-Path -LiteralPath $ingestCfgPath -PathType Leaf)) {
    throw ('Ingest appsettings.json not found: ' + $ingestCfgPath)
}

$previewIngestCfg = Read-Json $ingestCfgPath
$previewRegistry = if (Test-Path -LiteralPath $resolvedRegistryPath -PathType Leaf) {
    Read-Json $resolvedRegistryPath
} else {
    [PSCustomObject]@{ ingest = [PSCustomObject]@{ port = $resolvedIngestPort; dir = $resolvedIngestDir }; projects = @() }
}
$previewProjects = @($previewRegistry.projects | Where-Object { $null -ne $_ })
$secretsFile = Join-Path $resolvedSecretsDir ($Name + '.txt')

if ($RefreshSecrets) {
    $refreshPlan = Resolve-RefreshSecretsState `
        -RegistryProjects $previewProjects `
        -IngestCfg $previewIngestCfg `
        -ProjectName $Name `
        -SecretsFile $secretsFile `
        -FallbackDeployRoot $resolvedDeployRoot

    Write-Host ''
    Write-Host 'Mode         : RefreshSecrets (rewrite protected hand-off file only)'
    Write-Host ('Project      : ' + $Name)
    Write-Host ('Port         : ' + $refreshPlan.Port + ' (registered)')
    if (-not [string]::IsNullOrWhiteSpace($refreshPlan.RepoDir)) {
        Write-Host ('Repo         : ' + $refreshPlan.RepoDir)
    }
    if (-not [string]::IsNullOrWhiteSpace($refreshPlan.DeployDir)) {
        Write-Host ('Deploy       : ' + $refreshPlan.DeployDir)
    }
    Write-Host ('Ingest       : ' + $resolvedIngestDir + ' port ' + $resolvedIngestPort + ' (read-only)')
    Write-Host ('Analytics URL: http://' + $resolvedIngestHost + ':' + $refreshPlan.Port + '/analytics')
    Write-Host ('Secrets      : ' + $secretsFile + ' (keep verified ANALYTICS_KEY/UPLOAD_KEY/READ_KEY)')
    Write-Host ('Registry     : ' + $resolvedRegistryPath + ' (read-only)')
    Write-Host ''

    if (-not $Apply) {
        Write-Host 'Dry run. Add -Apply to execute.' -ForegroundColor Yellow
        return
    }

    $refreshLock = Enter-LogKitOpsLock -IngestDir $resolvedIngestDir
    try {
        if (-not (Test-Path -LiteralPath $resolvedRegistryPath -PathType Leaf)) {
            throw ('Registry file not found: ' + $resolvedRegistryPath)
        }
        $lockedRegistry = Read-Json $resolvedRegistryPath
        $lockedProjects = @($lockedRegistry.projects | Where-Object { $null -ne $_ })
        $lockedIngestCfg = Read-Json $ingestCfgPath

        $refreshState = Resolve-RefreshSecretsState `
            -RegistryProjects $lockedProjects `
            -IngestCfg $lockedIngestCfg `
            -ProjectName $Name `
            -SecretsFile $secretsFile `
            -FallbackDeployRoot $resolvedDeployRoot

        $refreshSecretsList = New-Object System.Collections.Generic.List[string]
        foreach ($gk in (Get-GlobalKeys $lockedIngestCfg)) { $refreshSecretsList.Add($gk) }
        $refreshSecretsList.Add($refreshState.AnalyticsKey)
        $refreshSecretsList.Add($refreshState.UploadKey)
        $refreshSecretsList.Add($refreshState.ReadKey)

        $origSecretsBytes = [System.IO.File]::ReadAllBytes($secretsFile)
        $secretsWritten = $false
        try {
            Protect-LogKitSecretPath -Path $resolvedSecretsDir
            $secretsContent = Format-SecretsContent $Name $refreshState.Port $resolvedIngestHost $resolvedIngestPort $refreshState.AnalyticsKey $refreshState.UploadKey $refreshState.ReadKey
            Write-LogKitAtomicText -Path $secretsFile -Text $secretsContent
            $secretsWritten = $true
            Protect-LogKitSecretPath -Path $secretsFile
        } catch {
            $errMsg = Protect-ErrorText $_.Exception.Message $refreshSecretsList
            if ($secretsWritten) {
                try {
                    Write-AtomicBytes -Path $secretsFile -Bytes $origSecretsBytes
                    Protect-LogKitSecretPath -Path $secretsFile
                } catch {
                    $rbErr = Protect-ErrorText $_.Exception.Message $refreshSecretsList
                    throw ($errMsg + ' (secrets restore failed: ' + $rbErr + ')')
                }
                throw ($errMsg + ' (previous secrets file restored byte-for-byte)')
            }
            throw $errMsg
        }

        Write-Host ('secrets file rewritten (keys kept): ' + $secretsFile) -ForegroundColor Green
        return
    } finally {
        $refreshLock.Dispose()
    }
}

if ($previewProjects | Where-Object { [string]$_.name -ceq $Name }) {
    throw ('project already registered: ' + $Name + ' (use -RefreshSecrets to rewrite its secrets file)')
}

$port = Select-NextAnalyticsPort -IngestPort $resolvedIngestPort -Projects $previewProjects
$repo = Join-Path $resolvedReposRoot ('logkit-analytics-' + $Name)
$deploy = Join-Path $resolvedDeployRoot $Name
if (Test-Path -LiteralPath $repo) { throw ('repo folder already exists: ' + $repo) }
if (Test-Path -LiteralPath $deploy) { throw ('deploy folder already exists: ' + $deploy) }

$previewKeyPlan = Resolve-ProvisionKeyPlan -IngestCfg $previewIngestCfg -ProjectName $Name -ReuseExistingKeys ([bool]$ReuseExistingKeys)
$ingestPlanNote = if ($previewKeyPlan.IngestConfigChanged) {
    'update keys (UploadKey=' + $previewKeyPlan.UploadAction + ', ReadKey=' + $previewKeyPlan.ReadAction + ') and restart gracefully'
} else {
    'preserve existing UploadKey and ReadKey (no ingest config rewrite)'
}

Write-Host ''
Write-Host ('Project      : ' + $Name)
Write-Host ('Port         : ' + $port)
Write-Host ('Repo         : ' + $repo + '  (from ' + $resolvedTemplate + ', core included)')
Write-Host ('Deploy       : ' + $deploy)
Write-Host ('Ingest       : ' + $resolvedIngestDir + ' port ' + $resolvedIngestPort + ' (' + $ingestPlanNote + ')')
Write-Host ('Keys         : UploadKey=' + $previewKeyPlan.UploadAction + ', ReadKey=' + $previewKeyPlan.ReadAction + ', AnalyticsKey=new')
Write-Host ('Analytics URL: http://' + $resolvedIngestHost + ':' + $port + '/analytics')
Write-Host ('Secrets      : ' + $secretsFile)
Write-Host ('Registry     : ' + $resolvedRegistryPath)
Write-Host ''

if (-not $Apply) {
    Write-Host 'Dry run. Add -Apply to execute.' -ForegroundColor Yellow
    return
}

# ---------- 2. Transactional Apply (under single exclusive ops lock) ----------
$lock = Enter-LogKitOpsLock -IngestDir $resolvedIngestDir
$knownSecrets = New-Object System.Collections.Generic.List[string]
$ledger = $null

try {
    # Re-read registry and ingest config inside the lock to eliminate TOCTOU races.
    $registryExisted = Test-Path -LiteralPath $resolvedRegistryPath -PathType Leaf
    $registryOriginalBytes = if ($registryExisted) { [System.IO.File]::ReadAllBytes($resolvedRegistryPath) } else { $null }
    $registry = if ($registryExisted) {
        [System.Text.Encoding]::UTF8.GetString($registryOriginalBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    } else {
        [PSCustomObject]@{ ingest = [PSCustomObject]@{ port = $resolvedIngestPort; dir = $resolvedIngestDir }; projects = @() }
    }
    $projects = @($registry.projects | Where-Object { $null -ne $_ })
    if ($projects | Where-Object { [string]$_.name -ceq $Name }) {
        throw ('project already registered: ' + $Name + ' (use -RefreshSecrets to rewrite its secrets file)')
    }

    $port = Select-NextAnalyticsPort -IngestPort $resolvedIngestPort -Projects $projects
    if (Test-Path -LiteralPath $repo) { throw ('repo folder already exists: ' + $repo) }
    if (Test-Path -LiteralPath $deploy) { throw ('deploy folder already exists: ' + $deploy) }

    $originalIngestBytes = [System.IO.File]::ReadAllBytes($ingestCfgPath)
    $ingestCfg = [System.Text.Encoding]::UTF8.GetString($originalIngestBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    foreach ($gk in (Get-GlobalKeys $ingestCfg)) { $knownSecrets.Add($gk) }

    $keyPlan = Resolve-ProvisionKeyPlan -IngestCfg $ingestCfg -ProjectName $Name -ReuseExistingKeys ([bool]$ReuseExistingKeys)
    $usedKeys = Get-AllUsedKeys $ingestCfg

    $uploadKey = if ($keyPlan.UploadAction -eq 'keep') { $keyPlan.ExistingUpload } else { New-UniqueKey -usedKeys $usedKeys }
    $readKey = if ($keyPlan.ReadAction -eq 'keep') { $keyPlan.ExistingRead } else { New-UniqueKey -usedKeys $usedKeys }
    $analyticsKey = New-UniqueKey -usedKeys $usedKeys

    $knownSecrets.Add($uploadKey)
    $knownSecrets.Add($readKey)
    $knownSecrets.Add($analyticsKey)

    Assert-ProjectKeySeparation -IngestCfg $ingestCfg -ProjectName $Name -UploadKey $uploadKey -ReadKey $readKey -AnalyticsKey $analyticsKey

    $secretsFileExisted = Test-Path -LiteralPath $secretsFile -PathType Leaf
    $secretsOriginalBytes = if ($secretsFileExisted) { [System.IO.File]::ReadAllBytes($secretsFile) } else { $null }
    $ingestWasRunning = Test-PortListening $resolvedIngestPort

    $ledger = [ordered]@{
        LocationPushed        = $false
        RepoPath              = $repo
        RepoCreated           = $false
        DeployPath            = $deploy
        DeployCreated         = $false
        IngestCfgPath         = $ingestCfgPath
        IngestOriginalBytes   = $originalIngestBytes
        IngestBackupPath      = ''
        IngestConfigModified  = $false
        IngestWasRunning      = $ingestWasRunning
        IngestStoppedByUs     = $false
        IngestStartedByUs     = $false
        AnalyticsPort         = $port
        AnalyticsExePath      = (Join-Path $deploy 'AnalyticsServer.exe')
        AnalyticsStarted      = $false
        FirewallRuleName      = ''
        FirewallRulePort      = $port
        FirewallRuleAdded     = $false
        SecretsDirPath        = $resolvedSecretsDir
        SecretsDirCreated     = $false
        SecretsFilePath       = $secretsFile
        SecretsFileExisted    = $secretsFileExisted
        SecretsOriginalBytes  = $secretsOriginalBytes
        SecretsFileModified   = $false
        RegistryPath          = $resolvedRegistryPath
        RegistryDirCreated    = $false
        RegistryExisted       = $registryExisted
        RegistryOriginalBytes = $registryOriginalBytes
        RegistryModified      = $false
    }

    try {
        # ---------- 2. Repository ----------
        Write-Step 'create repository from template'
        $ledger.RepoCreated = $true
        Invoke-NativeCommand -FilePath 'git' -Arguments @('clone', '-q', '--recurse-submodules', $resolvedTemplate, $repo) -FailureMessage 'git clone failed' | Out-Null
        Push-Location -LiteralPath $repo
        $ledger.LocationPushed = $true

        # ---------- 3. Keys ----------
        Write-Step ('prepare keys (UploadKey=' + $keyPlan.UploadAction + ', ReadKey=' + $keyPlan.ReadAction + ', AnalyticsKey=new)')

        # ---------- 4. Analytics config and publish ----------
        Write-Step 'publish analytics server'
        $ledger.DeployCreated = $true
        New-Item -ItemType Directory -Path $deploy | Out-Null
        Invoke-NativeCommand -FilePath 'dotnet' -Arguments @(
            'publish', (Join-Path $repo 'AnalyticsServer.csproj'), '-c', 'Release', '-nologo', '-v', 'q', '-o', $deploy
        ) -FailureMessage 'dotnet publish failed' | Out-Null

        $analyticsCfg = [ordered]@{
            Urls                 = 'http://0.0.0.0:' + $port
            ApiKey               = $analyticsKey
            IngestUrl            = 'http://localhost:' + $resolvedIngestPort
            IngestApiKey         = $readKey
            Project              = $Name
            GmToolUrl            = 'http://' + $resolvedIngestHost + ':' + $resolvedIngestPort + '/dashboard'
            SyncIntervalSeconds  = 60
            IngestTimeoutSeconds = 120
            DataPath             = (Join-Path $deploy 'data')
            KeepRawJsonl         = $false
        }
        $analyticsCfgPath = Join-Path $deploy 'appsettings.json'
        Write-LogKitAtomicText -Path $analyticsCfgPath -Text ($analyticsCfg | ConvertTo-Json -Depth 10)
        Protect-LogKitSecretPath -Path $analyticsCfgPath

        $vbsLines = @(
            ("' " + $Name + ' analytics server (hidden launcher)'),
            'Set sh = CreateObject("WScript.Shell")',
            ('sh.CurrentDirectory = "' + $deploy + '"'),
            ('sh.Run """' + (Join-Path $deploy 'AnalyticsServer.exe') + '""", 0, False')
        )
        $vbsBytes = [System.Text.Encoding]::ASCII.GetBytes(($vbsLines -join "`r`n") + "`r`n")
        Write-AtomicBytes -Path (Join-Path $deploy 'launch.vbs') -Bytes $vbsBytes

        # ---------- 5. Register in the ingest server ----------
        Write-Step 'register project in ingest server'
        if ($keyPlan.IngestConfigChanged) {
            if (-not (Get-Prop $ingestCfg 'Projects')) {
                Set-Prop $ingestCfg 'Projects' (New-Object PSObject)
            }
            if (-not (Get-Prop $ingestCfg 'ProjectReadKeys')) {
                Set-Prop $ingestCfg 'ProjectReadKeys' (New-Object PSObject)
            }
            Set-Prop $ingestCfg.Projects $Name $uploadKey
            Set-Prop $ingestCfg.ProjectReadKeys $Name $readKey

            $backup = New-BackupPath -BasePath $ingestCfgPath
            [System.IO.File]::WriteAllBytes($backup, $originalIngestBytes)
            Protect-LogKitSecretPath -Path $backup
            Prune-Backups -Directory $resolvedIngestDir -Pattern 'appsettings.json.bak-*' -KeepCount 5 -AlwaysKeepPath $backup
            $ledger.IngestBackupPath = $backup

            Write-LogKitAtomicText -Path $ingestCfgPath -Text ($ingestCfg | ConvertTo-Json -Depth 10)
            $ledger.IngestConfigModified = $true

            $stoppedIngest = Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15
            if ($stoppedIngest) {
                $ledger.IngestWasRunning = $true
                $ledger.IngestStoppedByUs = $true
            }

            Start-IngestHost -IngestDir $resolvedIngestDir -IngestTask $resolvedIngestTask
            $ledger.IngestStartedByUs = $true

            if (-not (Wait-HttpHealth -Port $resolvedIngestPort -TimeoutSeconds 60)) {
                throw 'Ingest server did not become healthy (/health) within 60s after restart.'
            }
            Write-Host ('Ingest restarted (config backup: ' + $backup + ')')
        } else {
            if (-not $ledger.IngestWasRunning) {
                Start-IngestHost -IngestDir $resolvedIngestDir -IngestTask $resolvedIngestTask
                $ledger.IngestStartedByUs = $true
                if (-not (Wait-HttpHealth -Port $resolvedIngestPort -TimeoutSeconds 60)) {
                    throw 'Ingest server did not become healthy (/health) within 60s after start.'
                }
            } elseif (-not (Wait-HttpHealth -Port $resolvedIngestPort -TimeoutSeconds 15)) {
                throw ('Ingest server on port ' + $resolvedIngestPort + ' is listening but failed /health check.')
            }
            Write-Host 'Ingest config preserved (existing UploadKey and ReadKey reused).'
        }

        # ---------- 6. Start analytics and verify (health, mirror sync, unauth 401) ----------
        Write-Step 'start analytics server and verify'
        Start-Launcher $deploy
        $ledger.AnalyticsStarted = $true

        if (-not (Wait-HttpHealth -Port $port -TimeoutSeconds 60)) {
            throw ('analytics server did not become healthy (/health) on port ' + $port)
        }

        $mirror = Wait-Json -Url ('http://localhost:' + $port + '/api/mirror/status') -Headers @{ 'X-Api-Key' = $analyticsKey } -Seconds 90 -Ok { param($b) $null -ne $b -and $b.ok -eq $true }
        if (-not $mirror) {
            throw 'analytics mirror did not sync (check IngestUrl and project read key)'
        }

        $unauth = Get-HttpStatus -Port $port -Path '/api/mirror/status'
        if ($unauth -ne 401) {
            throw ('analytics API accepted a request without a key (status ' + $unauth + ', expected 401)')
        }

        # ---------- 7. Firewall, secrets, registry, commit ----------
        Write-Step 'firewall rule'
        $baseRuleName = 'LogKit Analytics ' + $Name
        $ruleToAdd = $null
        if (-not (Test-FirewallRuleExists -RuleName $baseRuleName)) {
            $ruleToAdd = $baseRuleName
        } else {
            $portRuleName = $baseRuleName + ' (TCP ' + $port + ')'
            if (-not (Test-FirewallRuleExists -RuleName $portRuleName)) {
                $ruleToAdd = $portRuleName
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($ruleToAdd)) {
            Invoke-NativeCommand -FilePath 'netsh' -Arguments @(
                'advfirewall', 'firewall', 'add', 'rule',
                ('name=' + $ruleToAdd),
                'dir=in',
                'action=allow',
                'protocol=TCP',
                ('localport=' + $port)
            ) -FailureMessage ('failed to add firewall rule "' + $ruleToAdd + '" for port ' + $port) | Out-Null
            $ledger.FirewallRuleName = $ruleToAdd
            $ledger.FirewallRulePort = $port
            $ledger.FirewallRuleAdded = $true
        } else {
            Write-Host ('Existing firewall rule preserved for ' + $Name + ' on port ' + $port)
        }

        Write-Step 'save secrets and registry'
        if (-not (Test-Path -LiteralPath $resolvedSecretsDir -PathType Container)) {
            New-Item -ItemType Directory -Path $resolvedSecretsDir -Force | Out-Null
            $ledger.SecretsDirCreated = $true
        }
        Protect-LogKitSecretPath -Path $resolvedSecretsDir

        $secretsText = Format-SecretsContent $Name $port $resolvedIngestHost $resolvedIngestPort $analyticsKey $uploadKey $readKey
        Write-LogKitAtomicText -Path $secretsFile -Text $secretsText
        $ledger.SecretsFileModified = $true
        Protect-LogKitSecretPath -Path $secretsFile

        $regParentDir = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($resolvedRegistryPath))
        if (-not [string]::IsNullOrWhiteSpace($regParentDir) -and -not (Test-Path -LiteralPath $regParentDir -PathType Container)) {
            New-Item -ItemType Directory -Path $regParentDir -Force | Out-Null
            $ledger.RegistryDirCreated = $true
        }
        $entry = [ordered]@{
            name       = $Name
            port       = $port
            repo       = $repo
            deploy     = $deploy
            secrets    = $secretsFile
            createdUtc = (Get-Date).ToUniversalTime().ToString('o')
        }
        $registry.projects = @($projects) + @([PSCustomObject]$entry)
        Write-LogKitAtomicText -Path $resolvedRegistryPath -Text ($registry | ConvertTo-Json -Depth 10)
        $ledger.RegistryModified = $true

        Write-Step 'commit repository'
        Invoke-NativeCommand -FilePath 'git' -Arguments @('add', '-A') -FailureMessage 'git add failed' | Out-Null
        $gitStatus = Invoke-NativeCommand -FilePath 'git' -Arguments @('status', '--porcelain') -FailureMessage 'git status failed'
        if (@($gitStatus).Count -gt 0) {
            Invoke-NativeCommand -FilePath 'git' -Arguments @(
                'commit', '-q', '-m', ('chore: ' + $Name + ' 분석 서버 생성 (템플릿 기반)')
            ) -FailureMessage 'git commit failed' | Out-Null
            Write-Host ('repo committed (not pushed): ' + $repo)
        } else {
            Write-Host 'repo has no changes to commit (template state)'
        }
    } catch {
        $cause = Protect-ErrorText $_.Exception.Message $knownSecrets
        $recoveryLog = New-Object System.Collections.Generic.List[string]
        $recoveryErrors = New-Object System.Collections.Generic.List[string]

        Write-Host ('Provisioning failed (' + $cause + '). Rolling back completed steps in reverse order...') -ForegroundColor Yellow

        # Release repo working directory handle before any folder removal.
        if ($ledger.LocationPushed) {
            try {
                Pop-Location
                $ledger.LocationPushed = $false
            } catch {
                $recoveryErrors.Add('Pop-Location failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 1: Restore or remove registry and secrets hand-off file changes from this run.
        if ($ledger.RegistryModified) {
            try {
                if ($ledger.RegistryExisted) {
                    Write-AtomicBytes -Path $ledger.RegistryPath -Bytes $ledger.RegistryOriginalBytes
                    $recoveryLog.Add('registry restored')
                } elseif (Test-Path -LiteralPath $ledger.RegistryPath -PathType Leaf) {
                    Remove-Item -LiteralPath $ledger.RegistryPath -Force -ErrorAction Stop
                    $recoveryLog.Add('new registry removed')
                }
                if ($ledger.RegistryDirCreated) {
                    $rbRegDir = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($ledger.RegistryPath))
                    if (-not [string]::IsNullOrWhiteSpace($rbRegDir) -and (Test-Path -LiteralPath $rbRegDir -PathType Container) -and @(Get-ChildItem -LiteralPath $rbRegDir -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                        Remove-Item -LiteralPath $rbRegDir -Force -ErrorAction Stop
                        $recoveryLog.Add('new registry directory removed')
                    }
                }
            } catch {
                $recoveryErrors.Add('registry rollback failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        if ($ledger.SecretsFileModified) {
            try {
                if ($ledger.SecretsFileExisted) {
                    Write-AtomicBytes -Path $ledger.SecretsFilePath -Bytes $ledger.SecretsOriginalBytes
                    Protect-LogKitSecretPath -Path $ledger.SecretsFilePath
                    $recoveryLog.Add('secrets file restored')
                } elseif (Test-Path -LiteralPath $ledger.SecretsFilePath -PathType Leaf) {
                    Remove-Item -LiteralPath $ledger.SecretsFilePath -Force -ErrorAction Stop
                    $recoveryLog.Add('new secrets file removed')
                }
            } catch {
                $recoveryErrors.Add('secrets file rollback failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        if ($ledger.SecretsDirCreated) {
            try {
                if ((Test-Path -LiteralPath $ledger.SecretsDirPath -PathType Container) -and @(Get-ChildItem -LiteralPath $ledger.SecretsDirPath -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                    Remove-Item -LiteralPath $ledger.SecretsDirPath -Force -ErrorAction Stop
                    $recoveryLog.Add('new secrets directory removed')
                }
            } catch {
                $recoveryErrors.Add('secrets directory rollback failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 2: Remove only the exact firewall rule added by this invocation.
        if ($ledger.FirewallRuleAdded) {
            try {
                Invoke-NativeCommand -FilePath 'netsh' -Arguments @(
                    'advfirewall', 'firewall', 'delete', 'rule',
                    ('name=' + $ledger.FirewallRuleName),
                    'dir=in',
                    'protocol=TCP',
                    ('localport=' + $ledger.FirewallRulePort)
                ) -FailureMessage ('failed to delete firewall rule "' + $ledger.FirewallRuleName + '"') | Out-Null
                $recoveryLog.Add('firewall rule removed (' + $ledger.FirewallRuleName + ')')
            } catch {
                $recoveryErrors.Add('firewall rollback failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 3: Gracefully stop analytics server started by this invocation.
        if ($ledger.AnalyticsStarted) {
            try {
                if (Test-PortListening $ledger.AnalyticsPort) {
                    $stoppedAnalytics = Stop-LogKitHost -Port $ledger.AnalyticsPort -ExecutablePath $ledger.AnalyticsExePath -StopHook $resolvedStopHook -TimeoutSeconds 15
                    $recoveryLog.Add('analytics server stopped (' + $stoppedAnalytics + ')')
                } else {
                    $recoveryLog.Add('analytics server already stopped')
                }
            } catch {
                $recoveryErrors.Add('analytics server stop failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 4: Restore ingest appsettings.json byte-for-byte and restore original running/stopped state + health.
        if ($ledger.IngestConfigModified -or $ledger.IngestStartedByUs -or $ledger.IngestStoppedByUs) {
            if ($ledger.IngestConfigModified) {
                try {
                    $restoreBytes = $ledger.IngestOriginalBytes
                    if (-not [string]::IsNullOrWhiteSpace($ledger.IngestBackupPath) -and (Test-Path -LiteralPath $ledger.IngestBackupPath -PathType Leaf)) {
                        $restoreBytes = [System.IO.File]::ReadAllBytes($ledger.IngestBackupPath)
                    }
                    Write-AtomicBytes -Path $ledger.IngestCfgPath -Bytes $restoreBytes
                    $bakInfo = if (-not [string]::IsNullOrWhiteSpace($ledger.IngestBackupPath)) { ' from ' + $ledger.IngestBackupPath } else { '' }
                    $recoveryLog.Add('ingest appsettings.json restored byte-for-byte' + $bakInfo)
                } catch {
                    $recoveryErrors.Add('ingest appsettings.json restore failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
                }
            }

            try {
                if ($ledger.IngestWasRunning) {
                    if ($ledger.IngestConfigModified -or -not (Test-PortListening $resolvedIngestPort)) {
                        if (Test-PortListening $resolvedIngestPort) {
                            [void](Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15)
                        }
                        Start-IngestHost -IngestDir $resolvedIngestDir -IngestTask $resolvedIngestTask
                        $ingestHealthy = Wait-HttpHealth -Port $resolvedIngestPort -TimeoutSeconds 60
                        $recoveryLog.Add('ingest restored running (healthy: ' + $ingestHealthy + ')')
                        if (-not $ingestHealthy) {
                            $recoveryErrors.Add('ingest health check failed after rollback restore')
                        }
                    }
                } else {
                    if ($ledger.IngestStartedByUs -and (Test-PortListening $resolvedIngestPort)) {
                        [void](Stop-LogKitHost -Port $resolvedIngestPort -ExecutablePath $ingestExe -StopHook $resolvedStopHook -TimeoutSeconds 15)
                    }
                    $stillListening = Test-PortListening $resolvedIngestPort
                    $recoveryLog.Add('ingest original stopped state restored (listening: ' + $stillListening + ')')
                    if ($stillListening) {
                        $recoveryErrors.Add('ingest port still listening after stopping host started during failed run')
                    }
                }
            } catch {
                $recoveryErrors.Add('ingest host recovery failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 5: Clean up deploy folder created by this invocation.
        if ($ledger.DeployCreated) {
            try {
                if (Test-Path -LiteralPath $ledger.DeployPath) {
                    Remove-DirectoryWithRetry -Path $ledger.DeployPath
                    $recoveryLog.Add('deploy folder removed')
                }
            } catch {
                $recoveryErrors.Add('deploy folder cleanup failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        # Rollback 6: Clean up repo folder created by this invocation (lock released in finally).
        if ($ledger.RepoCreated) {
            try {
                if (Test-Path -LiteralPath $ledger.RepoPath) {
                    Remove-DirectoryWithRetry -Path $ledger.RepoPath -ClearReadOnly
                    $recoveryLog.Add('repo folder removed')
                }
            } catch {
                $recoveryErrors.Add('repo folder cleanup failed: ' + (Protect-ErrorText $_.Exception.Message $knownSecrets))
            }
        }

        $summaryParts = New-Object System.Collections.Generic.List[string]
        if ($recoveryLog.Count -gt 0) {
            $summaryParts.Add('recovered: ' + ($recoveryLog -join '; '))
        } else {
            $summaryParts.Add('recovered: no prior mutations needed rollback')
        }
        if ($recoveryErrors.Count -gt 0) {
            $summaryParts.Add('rollback errors: ' + ($recoveryErrors -join '; '))
        }

        $finalMessage = Protect-ErrorText ('Provisioning failed: ' + $cause + ' | ' + ($summaryParts -join ' | ')) $knownSecrets
        throw $finalMessage
    }
} finally {
    if ($null -ne $ledger -and $ledger.LocationPushed) {
        try {
            Pop-Location
            $ledger.LocationPushed = $false
        } catch {
        }
    }
    $lock.Dispose()
}

Write-Host ''
Write-Host ('Done. Analytics page: http://' + $resolvedIngestHost + ':' + $port + '/analytics') -ForegroundColor Green
Write-Host ('Keys are in ' + $secretsFile + ' (ANALYTICS_KEY for the page, UPLOAD_KEY for the game build, READ_KEY for the GM tool). Give this file to the project team.')
