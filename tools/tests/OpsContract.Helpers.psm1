# Dual-compatible Pester 3.4 / Pester 5 helper module for LogKit ops contract tests.
# Exporting shared paths, helpers, and assertions from a module keeps them available across
# Pester 3.4 (Windows PowerShell 5.1 default) and Pester 5 (GitHub Actions windows-latest).

$script:TestsDir = $PSScriptRoot
$script:RepoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Get-OpsContractEnv {
    return [pscustomobject]@{
        RepoRoot          = $script:RepoRoot
        OpsModulePath     = Join-Path $script:RepoRoot 'tools\LogKitOps.psm1'
        ProjectKeysScript = Join-Path $script:RepoRoot 'tools\project-keys.ps1'
        StopConsoleScript = Join-Path $script:RepoRoot 'tools\Stop-LogKitConsole.ps1'
        NewProjectScript  = Join-Path $script:RepoRoot 'tools\analytics\new-project.ps1'
        RegTemplatePath   = Join-Path $script:RepoRoot 'server\deploy\logserver-autostart.reg'
        VbsTemplatePath   = Join-Path $script:RepoRoot 'server\deploy\launch.vbs'
        Utf8NoBom         = $script:Utf8NoBom
    }
}

function New-IsolatedRoot {
    param([Parameter(Mandatory = $true)][string]$Prefix)

    $driveRoot = (Resolve-Path -LiteralPath 'TestDrive:\').ProviderPath
    $root = Join-Path $driveRoot ($Prefix + '-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    return $root
}

function Write-JsonFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Content
    )

    $text = if ($Content -is [string]) { [string]$Content } else { $Content | ConvertTo-Json -Depth 10 }
    [System.IO.File]::WriteAllText($Path, $text, $script:Utf8NoBom)
}

function Get-TextFile {
    param([Parameter(Mandatory = $true)][string]$Path)

    return [System.IO.File]::ReadAllText($Path, $script:Utf8NoBom)
}

function Get-TreeSnapshot {
    param([Parameter(Mandatory = $true)][string]$Root)

    $fullRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\')
    $lines = New-Object System.Collections.Generic.List[string]
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        foreach ($item in @(Get-ChildItem -LiteralPath $fullRoot -Recurse -Force -ErrorAction SilentlyContinue | Sort-Object FullName)) {
            if ($item.PSIsContainer) {
                $lines.Add('D|' + $item.FullName.Substring($fullRoot.Length))
            } else {
                $stream = [System.IO.File]::OpenRead($item.FullName)
                try {
                    $hash = ([System.BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '')
                } finally {
                    $stream.Dispose()
                }
                $lines.Add('F|' + $item.FullName.Substring($fullRoot.Length) + '|' + $hash + '|' + [string]$item.Length)
            }
        }
    } finally {
        $sha.Dispose()
    }
    return ($lines -join "`n")
}

function Invoke-ScriptLogged {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [hashtable]$Parameters = @{},
        [Parameter(Mandatory = $true)][string]$LogFile
    )

    & $ScriptPath @Parameters *> $LogFile
}

function Assert-NoTreeMutations {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Before
    )

    $after = Get-TreeSnapshot -Root $Root
    if ($after -ne $Before) {
        throw '드라이런이 파일을 변경했습니다. 변경 전후 스냅샷이 다릅니다.'
    }
}

function Assert-NoSideChannelFiles {
    param([Parameter(Mandatory = $true)][string]$Root)

    $locks = @(Get-ChildItem -LiteralPath $Root -Recurse -Force -Filter '.logkit-ops.lock' -ErrorAction SilentlyContinue)
    $temps = @(Get-ChildItem -LiteralPath $Root -Recurse -Force -Filter '*.tmp' -ErrorAction SilentlyContinue)
    if ($locks.Count -ne 0) {
        throw ('드라이런이 락 파일을 만들었습니다: ' + (($locks | ForEach-Object { $_.FullName }) -join ', '))
    }
    if ($temps.Count -ne 0) {
        throw ('드라이런이 .tmp 잔유물을 만들었습니다: ' + (($temps | ForEach-Object { $_.FullName }) -join ', '))
    }
}

function Assert-Equal {
    param(
        [Parameter(Position = 0)]$Actual,
        [Parameter(Position = 1)]$Expected,
        [string]$Message
    )

    $equal = if ($Actual -is [string] -and $Expected -is [string]) {
        [string]::Equals($Actual, $Expected, [System.StringComparison]::OrdinalIgnoreCase)
    } else {
        $Actual -eq $Expected
    }

    if (-not $equal) {
        $detail = if ($Message) { $Message + ' — ' } else { '' }
        throw ("${detail}Expected '$Expected', but got '$Actual'.")
    }
}

function Assert-Match {
    param(
        [Parameter(Position = 0)][AllowNull()][string]$Actual,
        [Parameter(Position = 1)][string]$Pattern,
        [string]$Message
    )

    if ($null -eq $Actual -or -not ($Actual -match $Pattern)) {
        $detail = if ($Message) { $Message + ' — ' } else { '' }
        throw ("${detail}Expected value to match pattern '$Pattern'.")
    }
}

function Assert-NotNullOrEmpty {
    param(
        [Parameter(Position = 0)]$Actual,
        [string]$Message
    )

    $empty = ($null -eq $Actual) -or (($Actual -is [string]) -and [string]::IsNullOrEmpty($Actual))
    if ($empty) {
        $detail = if ($Message) { $Message + ' — ' } else { '' }
        throw ("${detail}Expected a non-null, non-empty value.")
    }
}

function Assert-Throws {
    param(
        [Parameter(Position = 0, Mandatory = $true)][scriptblock]$Action,
        [string]$Message
    )

    $threw = $false
    try {
        & $Action | Out-Null
    } catch {
        $threw = $true
    }

    if (-not $threw) {
        $detail = if ($Message) { $Message + ' — ' } else { '' }
        throw ("${detail}Expected scriptblock to throw, but it completed without throwing.")
    }
}

function Assert-NoThrow {
    param(
        [Parameter(Position = 0, Mandatory = $true)][scriptblock]$Action,
        [string]$Message
    )

    try {
        & $Action | Out-Null
    } catch {
        $detail = if ($Message) { $Message + ' — ' } else { '' }
        throw ("${detail}Expected scriptblock not to throw, but threw: $($_.Exception.Message)")
    }
}

Export-ModuleMember -Function `
    Get-OpsContractEnv, `
    New-IsolatedRoot, `
    Write-JsonFile, `
    Get-TextFile, `
    Get-TreeSnapshot, `
    Invoke-ScriptLogged, `
    Assert-NoTreeMutations, `
    Assert-NoSideChannelFiles, `
    Assert-Equal, `
    Assert-Match, `
    Assert-NotNullOrEmpty, `
    Assert-Throws, `
    Assert-NoThrow
