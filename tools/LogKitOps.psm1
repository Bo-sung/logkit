# LogKit operational helper module shared by tools\project-keys.ps1 and tools\analytics\new-project.ps1.
# Windows PowerShell 5.1 compatible.

$script:LogKitUtf8NoBom = New-Object System.Text.UTF8Encoding($false)
$script:LogKitOpsFields = @(
    'IngestDir',
    'IngestPort',
    'IngestHost',
    'IngestTask',
    'SecretsDir',
    'Template',
    'ReposRoot',
    'DeployRoot',
    'RegistryPath',
    'StopHook'
)

if (-not ('LogKitOps.FileLockHandle' -as [type])) {
    Add-Type -Language CSharp -TypeDefinition @'
using System;
using System.IO;
using System.Threading;

namespace LogKitOps
{
    public sealed class FileLockHandle : IDisposable
    {
        private FileStream _stream;
        private readonly string _path;
        private int _disposed;

        public FileLockHandle(FileStream stream, string path)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }
            _stream = stream;
            _path = path ?? string.Empty;
        }

        public string LockPath
        {
            get { return _path; }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            FileStream stream = _stream;
            _stream = null;
            if (stream != null)
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }

            if (_path.Length > 0)
            {
                try
                {
                    if (File.Exists(_path))
                    {
                        File.Delete(_path);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
'@
}

function Get-DictionaryValueCaseInsensitive {
    param(
        [System.Collections.IDictionary]$Dictionary,
        [string]$Key
    )

    if ($null -eq $Dictionary) {
        return @{ Found = $false; Value = $null }
    }

    foreach ($k in $Dictionary.Keys) {
        if ([string]::Equals([string]$k, $Key, [System.StringComparison]::OrdinalIgnoreCase)) {
            return @{ Found = $true; Value = $Dictionary[$k] }
        }
    }

    return @{ Found = $false; Value = $null }
}

function Get-ObjectPropertyCaseInsensitive {
    param(
        $Object,
        [string]$Name
    )

    if ($null -eq $Object) {
        return @{ Found = $false; Value = $null }
    }

    if ($Object -is [System.Collections.IDictionary]) {
        return Get-DictionaryValueCaseInsensitive -Dictionary $Object -Key $Name
    }

    foreach ($prop in $Object.PSObject.Properties) {
        if ([string]::Equals($prop.Name, $Name, [System.StringComparison]::OrdinalIgnoreCase)) {
            return @{ Found = $true; Value = $prop.Value }
        }
    }

    return @{ Found = $false; Value = $null }
}

function Resolve-ProcessExecutablePath {
    param(
        [Parameter(Mandatory = $true)][int]$ProcessId
    )

    $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $proc) {
        return @{ Exists = $false; Path = '' }
    }

    $exePath = ''
    try {
        if (-not [string]::IsNullOrWhiteSpace($proc.Path)) {
            $exePath = [string]$proc.Path
        }
    } catch {
        $exePath = ''
    }

    if ([string]::IsNullOrWhiteSpace($exePath)) {
        try {
            $cim = Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId = ' + $ProcessId) -ErrorAction SilentlyContinue
            if ($cim -and -not [string]::IsNullOrWhiteSpace($cim.ExecutablePath)) {
                $exePath = [string]$cim.ExecutablePath
            }
        } catch {
            $exePath = ''
        }
    }

    return @{ Exists = $true; Path = $exePath }
}

function Get-LogKitOpsConfig {
    [CmdletBinding()]
    param(
        [string]$Path = '',
        [System.Collections.IDictionary]$Overrides = @{}
    )

    $defaults = [ordered]@{
        IngestDir    = ''
        IngestPort   = 5000
        IngestHost   = ''
        IngestTask   = ''
        SecretsDir   = ''
        Template     = ''
        ReposRoot    = ''
        DeployRoot   = ''
        RegistryPath = ''
        StopHook     = (Join-Path $PSScriptRoot 'Stop-LogKitConsole.ps1')
    }

    $explicitPath = -not [string]::IsNullOrWhiteSpace($Path)
    $configPath = if ($explicitPath) { $Path } else { Join-Path $PSScriptRoot 'ops.local.json' }

    $fileData = $null
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $raw = [System.IO.File]::ReadAllText($configPath, $script:LogKitUtf8NoBom)
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $fileData = $raw.TrimStart([char]0xFEFF) | ConvertFrom-Json
        }
    } elseif ($explicitPath) {
        throw ('LogKit ops config file not found: ' + $configPath)
    }

    $result = [ordered]@{}
    foreach ($field in $script:LogKitOpsFields) {
        $value = $defaults[$field]

        if ($null -ne $fileData) {
            $fromFile = Get-ObjectPropertyCaseInsensitive -Object $fileData -Name $field
            if ($fromFile.Found -and $null -ne $fromFile.Value) {
                if ($field -eq 'IngestPort') {
                    $filePortStr = [string]$fromFile.Value
                    if (-not [string]::IsNullOrWhiteSpace($filePortStr)) {
                        $parsedPort = 0
                        if (-not [int]::TryParse($filePortStr.Trim(), [ref]$parsedPort) -or $parsedPort -lt 1 -or $parsedPort -gt 65535) {
                            throw ('Invalid IngestPort in ' + $configPath + ': ' + $filePortStr)
                        }
                        $value = $parsedPort
                    }
                } else {
                    $fileStr = [string]$fromFile.Value
                    if (-not [string]::IsNullOrWhiteSpace($fileStr)) {
                        $value = $fileStr.Trim()
                    }
                }
            }
        }

        $fromOverride = Get-DictionaryValueCaseInsensitive -Dictionary $Overrides -Key $field
        if ($fromOverride.Found -and $null -ne $fromOverride.Value) {
            if ($field -eq 'IngestPort') {
                $overridePortStr = [string]$fromOverride.Value
                if (-not [string]::IsNullOrWhiteSpace($overridePortStr)) {
                    $parsedOverridePort = 0
                    if (-not [int]::TryParse($overridePortStr.Trim(), [ref]$parsedOverridePort)) {
                        throw ('Invalid IngestPort override: ' + $overridePortStr)
                    }
                    if ($parsedOverridePort -ne 0) {
                        if ($parsedOverridePort -lt 1 -or $parsedOverridePort -gt 65535) {
                            throw ('Invalid IngestPort override (must be 1..65535): ' + $parsedOverridePort)
                        }
                        $value = $parsedOverridePort
                    }
                }
            } else {
                $overrideStr = [string]$fromOverride.Value
                if (-not [string]::IsNullOrWhiteSpace($overrideStr)) {
                    $value = $overrideStr.Trim()
                }
            }
        }

        $result[$field] = $value
    }

    return [PSCustomObject]$result
}

function Assert-LogKitRequiredConfig {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]$Config,
        [Parameter(Mandatory = $true)][string[]]$Fields
    )

    $missing = New-Object System.Collections.Generic.List[string]
    foreach ($field in $Fields) {
        $entry = Get-ObjectPropertyCaseInsensitive -Object $Config -Name $field
        if (-not $entry.Found -or $null -eq $entry.Value) {
            $missing.Add($field)
            continue
        }

        if ($field -eq 'IngestPort') {
            $parsedPort = 0
            if (-not [int]::TryParse(([string]$entry.Value).Trim(), [ref]$parsedPort) -or $parsedPort -lt 1 -or $parsedPort -gt 65535) {
                $missing.Add($field)
            }
            continue
        }

        if ([string]::IsNullOrWhiteSpace([string]$entry.Value)) {
            $missing.Add($field)
        }
    }

    if ($missing.Count -gt 0) {
        throw ('Missing required LogKit ops configuration field(s): ' + ($missing -join ', ') + '. Supply them via parameters or tools\ops.local.json.')
    }
}

function Enter-LogKitOpsLock {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$IngestDir,
        [int]$TimeoutSeconds = 30
    )

    if ([string]::IsNullOrWhiteSpace($IngestDir)) {
        throw 'IngestDir must not be empty when acquiring LogKit ops lock.'
    }

    $fullDir = [System.IO.Path]::GetFullPath($IngestDir)
    if (-not (Test-Path -LiteralPath $fullDir -PathType Container)) {
        throw ('IngestDir does not exist: ' + $fullDir)
    }

    if ($TimeoutSeconds -lt 0) {
        $TimeoutSeconds = 0
    }

    $lockPath = Join-Path $fullDir '.logkit-ops.lock'
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)

    while ($true) {
        try {
            $stream = New-Object System.IO.FileStream(
                $lockPath,
                [System.IO.FileMode]::OpenOrCreate,
                [System.IO.FileAccess]::ReadWrite,
                [System.IO.FileShare]::None
            )
            try {
                $meta = ('pid=' + $PID + ';utc=' + (Get-Date).ToUniversalTime().ToString('o') + [Environment]::NewLine)
                $bytes = $script:LogKitUtf8NoBom.GetBytes($meta)
                $stream.SetLength(0)
                $stream.Write($bytes, 0, $bytes.Length)
                $stream.Flush($true)
            } catch {
                $stream.Dispose()
                throw
            }

            return (New-Object LogKitOps.FileLockHandle($stream, $lockPath))
        } catch [System.IO.IOException] {
            if ((Get-Date) -ge $deadline) {
                throw ('Timed out after ' + $TimeoutSeconds + 's waiting for LogKit ops lock: ' + $lockPath)
            }
            Start-Sleep -Milliseconds 200
        }
    }
}

function Write-LogKitAtomicText {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Text
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'Path must not be empty.'
    }

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $parentDir = [System.IO.Path]::GetDirectoryName($fullPath)
    if ([string]::IsNullOrWhiteSpace($parentDir) -or -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
        throw ('Target parent directory does not exist: ' + $parentDir)
    }

    $tmpPath = $fullPath + '.' + $PID + '.' + ([guid]::NewGuid().ToString('N')) + '.tmp'
    try {
        $bytes = $script:LogKitUtf8NoBom.GetBytes($Text)
        $stream = New-Object System.IO.FileStream(
            $tmpPath,
            [System.IO.FileMode]::CreateNew,
            [System.IO.FileAccess]::Write,
            [System.IO.FileShare]::None
        )
        try {
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Flush($true)
        } finally {
            $stream.Dispose()
        }

        if ([System.IO.File]::Exists($fullPath)) {
            [System.IO.File]::Replace($tmpPath, $fullPath, [NullString]::Value, $true)
        } else {
            [System.IO.File]::Move($tmpPath, $fullPath)
        }
    } catch {
        if ([System.IO.File]::Exists($tmpPath)) {
            try {
                [System.IO.File]::Delete($tmpPath)
            } catch {
            }
        }
        throw
    }
}

function Protect-LogKitSecretPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'Path must not be empty.'
    }

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $isDirectory = [System.IO.Directory]::Exists($fullPath)
    $isFile = [System.IO.File]::Exists($fullPath)
    if (-not $isDirectory -and -not $isFile) {
        throw ('Secret path not found: ' + $fullPath)
    }

    $currentSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $adminsSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)

    $allowedSids = New-Object System.Collections.Generic.List[System.Security.Principal.SecurityIdentifier]
    $allowedSidSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($sid in @($currentSid, $systemSid, $adminsSid)) {
        if ($null -ne $sid -and $allowedSidSet.Add($sid.Value)) {
            $allowedSids.Add($sid)
        }
    }

    # Construct a clean DACL-only security descriptor so Set-Acl replaces only access rules
    # without touching Owner or SACL (which would require SeSecurityPrivilege on re-runs).
    $acl = if ($isDirectory) {
        New-Object System.Security.AccessControl.DirectorySecurity
    } else {
        New-Object System.Security.AccessControl.FileSecurity
    }
    $acl.SetAccessRuleProtection($true, $false)

    $inheritFlags = if ($isDirectory) {
        [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    } else {
        [System.Security.AccessControl.InheritanceFlags]::None
    }
    $propFlags = [System.Security.AccessControl.PropagationFlags]::None

    foreach ($sid in $allowedSids) {
        $accessRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
            $sid,
            [System.Security.AccessControl.FileSystemRights]::FullControl,
            $inheritFlags,
            $propFlags,
            [System.Security.AccessControl.AccessControlType]::Allow
        )
        $acl.AddAccessRule($accessRule)
    }

    if ($isDirectory) {
        [System.IO.Directory]::SetAccessControl($fullPath, $acl)
        $verify = [System.IO.Directory]::GetAccessControl($fullPath, [System.Security.AccessControl.AccessControlSections]::Access)
    } else {
        [System.IO.File]::SetAccessControl($fullPath, $acl)
        $verify = [System.IO.File]::GetAccessControl($fullPath, [System.Security.AccessControl.AccessControlSections]::Access)
    }

    # Re-read and verify that inheritance is blocked and only allowed SIDs have access.
    if (-not $verify.AreAccessRulesProtected) {
        throw ('ACL verification failed (inheritance still enabled) on: ' + $fullPath)
    }

    $verifiedRules = @($verify.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
    if ($verifiedRules.Count -eq 0) {
        throw ('ACL verification failed (no access rules found) on: ' + $fullPath)
    }

    $currentUserHasFull = $false
    foreach ($rule in $verifiedRules) {
        if ($rule.IsInherited) {
            throw ('ACL verification failed (inherited rule remains) on: ' + $fullPath)
        }
        $sidValue = $rule.IdentityReference.Value
        if (-not $allowedSidSet.Contains($sidValue)) {
            throw ('ACL verification failed (unexpected principal ' + $sidValue + ') on: ' + $fullPath)
        }
        if ($rule.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow -and
            [string]::Equals($sidValue, $currentSid.Value, [System.StringComparison]::OrdinalIgnoreCase) -and
            (($rule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::FullControl) -eq [System.Security.AccessControl.FileSystemRights]::FullControl)) {
            $currentUserHasFull = $true
        }
    }

    if (-not $currentUserHasFull) {
        throw ('ACL verification failed (current user FullControl missing) on: ' + $fullPath)
    }
}

function Stop-LogKitHost {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][int]$Port,
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [string]$StopHook = '',
        [int]$TimeoutSeconds = 15
    )

    if ($Port -lt 1 -or $Port -gt 65535) {
        throw ('Invalid port: ' + $Port)
    }
    if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
        throw 'ExecutablePath must not be empty.'
    }
    if ($TimeoutSeconds -lt 1) {
        $TimeoutSeconds = 1
    }

    $expectedExe = [System.IO.Path]::GetFullPath($ExecutablePath)
    $listeners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)
    $ownerPids = @($listeners | Select-Object -ExpandProperty OwningProcess -Unique | Where-Object { $_ -and [int]$_ -gt 0 })
    if ($ownerPids.Count -eq 0) {
        return $false
    }

    $verifiedPids = New-Object System.Collections.Generic.List[int]
    foreach ($ownerPid in $ownerPids) {
        $pidInt = [int]$ownerPid
        $info = Resolve-ProcessExecutablePath -ProcessId $pidInt
        if (-not $info.Exists) {
            continue
        }
        if ([string]::IsNullOrWhiteSpace($info.Path)) {
            throw ('Unable to verify executable path for PID ' + $pidInt + ' listening on port ' + $Port + '; refusing to stop it.')
        }

        $actualExe = [System.IO.Path]::GetFullPath($info.Path)
        if (-not [string]::Equals($actualExe, $expectedExe, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw ('Port ' + $Port + ' is owned by unexpected process (PID ' + $pidInt + ', "' + $actualExe + '"); expected "' + $expectedExe + '". Refusing to stop it.')
        }

        $verifiedPids.Add($pidInt)
    }

    if ($verifiedPids.Count -eq 0) {
        return $false
    }

    $hookPath = if ([string]::IsNullOrWhiteSpace($StopHook)) {
        Join-Path $PSScriptRoot 'Stop-LogKitConsole.ps1'
    } else {
        $StopHook
    }

    if (-not (Test-Path -LiteralPath $hookPath -PathType Leaf)) {
        throw ('StopHook script not found: ' + $hookPath)
    }

    foreach ($targetPid in $verifiedPids) {
        $global:LASTEXITCODE = 0
        & $hookPath -ProcessId $targetPid -ExecutablePath $expectedExe -TimeoutSeconds $TimeoutSeconds
        if (-not $hookPath.EndsWith('.ps1', [System.StringComparison]::OrdinalIgnoreCase) -and $LASTEXITCODE -ne 0) {
            throw ('StopHook exited with code ' + $LASTEXITCODE + ' for PID ' + $targetPid)
        }
    }

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $stillRunning = @()
        foreach ($targetPid in $verifiedPids) {
            if (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) {
                $stillRunning += $targetPid
            }
        }
        $portStillListening = [bool](Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)

        if ($stillRunning.Count -eq 0 -and -not $portStillListening) {
            return $true
        }

        if ((Get-Date) -ge $deadline) {
            throw ('Timed out after ' + $TimeoutSeconds + 's waiting for host process(es) [' + ($verifiedPids -join ', ') + '] to exit and release port ' + $Port + ' gracefully.')
        }

        Start-Sleep -Milliseconds 250
    }
}

Export-ModuleMember -Function @(
    'Get-LogKitOpsConfig',
    'Assert-LogKitRequiredConfig',
    'Enter-LogKitOpsLock',
    'Write-LogKitAtomicText',
    'Protect-LogKitSecretPath',
    'Stop-LogKitHost'
)
