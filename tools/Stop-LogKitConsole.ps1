# Graceful Ctrl+C shutdown hook for a LogKit console host running in its own dedicated console.
# Windows PowerShell 5.1 compatible.
# Verifies process identity and dedicated console ownership before sending CTRL_C_EVENT
# from an isolated hidden child process. Never broadcasts to shared consoles and never force-kills.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$ExecutablePath,
    [int]$TimeoutSeconds = 15
)

$ErrorActionPreference = 'Stop'

if ($ProcessId -le 0) {
    throw ('Invalid ProcessId: ' + $ProcessId)
}
if ($ProcessId -eq $PID) {
    throw 'Refusing to send shutdown signal to the current PowerShell process.'
}
if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
    throw 'ExecutablePath must not be empty.'
}
if ($TimeoutSeconds -lt 1) {
    $TimeoutSeconds = 1
}

function Get-VerifiedProcessPath {
    param(
        [Parameter(Mandatory = $true)][int]$TargetPid
    )

    $proc = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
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
            $cim = Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId = ' + $TargetPid) -ErrorAction SilentlyContinue
            if ($cim -and -not [string]::IsNullOrWhiteSpace($cim.ExecutablePath)) {
                $exePath = [string]$cim.ExecutablePath
            }
        } catch {
            $exePath = ''
        }
    }

    return @{ Exists = $true; Path = $exePath }
}

$expectedExe = [System.IO.Path]::GetFullPath($ExecutablePath)
$procInfo = Get-VerifiedProcessPath -TargetPid $ProcessId
if (-not $procInfo.Exists) {
    return
}
if ([string]::IsNullOrWhiteSpace($procInfo.Path)) {
    throw ('Unable to verify executable path for PID ' + $ProcessId + '; refusing to send console Ctrl+C.')
}

$actualExe = [System.IO.Path]::GetFullPath($procInfo.Path)
if (-not [string]::Equals($actualExe, $expectedExe, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw ('PID ' + $ProcessId + ' executable mismatch: found "' + $actualExe + '", expected "' + $expectedExe + '". Refusing to stop it.')
}

# Build isolated helper script that detaches from any inherited console, attaches to the target
# process console, verifies exclusive ownership, and delivers CTRL_C_EVENT.
$expectedBase64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($expectedExe))

$consoleControlCSharp = @'
using System;
using System.Runtime.InteropServices;

namespace LogKitOps
{
    public static class ConsoleControl
    {
        public const uint CTRL_C_EVENT = 0;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);
    }
}
'@

$csharpBase64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($consoleControlCSharp))

$helperScript = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$targetPid = __TARGET_PID__
$expectedExe = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__EXPECTED_EXE_B64__'))
$csharpSource = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__CSHARP_B64__'))

Add-Type -Language CSharp -TypeDefinition $csharpSource

function Get-TargetExePath([int]$target) {
    $p = Get-Process -Id $target -ErrorAction SilentlyContinue
    if ($null -eq $p) {
        return @{ Exists = $false; Path = '' }
    }
    $path = ''
    try {
        if (-not [string]::IsNullOrWhiteSpace($p.Path)) { $path = [string]$p.Path }
    } catch {
        $path = ''
    }
    if ([string]::IsNullOrWhiteSpace($path)) {
        try {
            $c = Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId = ' + $target) -ErrorAction SilentlyContinue
            if ($c -and -not [string]::IsNullOrWhiteSpace($c.ExecutablePath)) { $path = [string]$c.ExecutablePath }
        } catch {
            $path = ''
        }
    }
    return @{ Exists = $true; Path = $path }
}

$check = Get-TargetExePath $targetPid
if (-not $check.Exists) {
    exit 0
}
if ([string]::IsNullOrWhiteSpace($check.Path)) {
    [Console]::Error.WriteLine(('Unable to verify executable path for PID ' + $targetPid + ' inside shutdown helper.'))
    exit 2
}
$actualPath = [System.IO.Path]::GetFullPath($check.Path)
if (-not [string]::Equals($actualPath, $expectedExe, [System.StringComparison]::OrdinalIgnoreCase)) {
    [Console]::Error.WriteLine(('PID ' + $targetPid + ' executable changed to "' + $actualPath + '" (expected "' + $expectedExe + '").'))
    exit 3
}

# Detach from any inherited console before attaching to the target process console.
[void][LogKitOps.ConsoleControl]::FreeConsole()

$attached = [LogKitOps.ConsoleControl]::AttachConsole([uint32]$targetPid)
if (-not $attached) {
    $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {
        exit 0
    }
    [Console]::Error.WriteLine(('Cannot attach to console for PID ' + $targetPid + ' (Win32 error ' + $err + '). The process may be running as a Windows service or non-console host; configure a site-specific StopHook in tools\ops.local.json or via -StopHook.'))
    exit 10
}

try {
    $buffer = New-Object uint32[] 32
    $count = [LogKitOps.ConsoleControl]::GetConsoleProcessList($buffer, [uint32]$buffer.Length)
    if ($count -gt $buffer.Length) {
        $buffer = New-Object uint32[] $count
        $count = [LogKitOps.ConsoleControl]::GetConsoleProcessList($buffer, $count)
    }

    if ($count -eq 0) {
        $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        [Console]::Error.WriteLine(('Failed to inspect console process list for PID ' + $targetPid + ' (Win32 error ' + $err + '). Refusing to broadcast Ctrl+C; configure a site-specific StopHook.'))
        exit 11
    }

    $selfPid = [uint32]$PID
    $targetUint = [uint32]$targetPid
    $foundTarget = $false
    $otherPids = New-Object System.Collections.Generic.List[uint32]

    for ($i = 0; $i -lt $count; $i++) {
        $entryPid = $buffer[$i]
        if ($entryPid -eq $targetUint) {
            $foundTarget = $true
        } elseif ($entryPid -ne $selfPid) {
            $otherPids.Add($entryPid)
        }
    }

    if (-not $foundTarget) {
        [Console]::Error.WriteLine(('Target PID ' + $targetPid + ' was not found in the attached console process list. Refusing to broadcast Ctrl+C; configure a site-specific StopHook.'))
        exit 12
    }

    if ($otherPids.Count -gt 0) {
        [Console]::Error.WriteLine(('PID ' + $targetPid + ' shares its console with other process(es) [' + ($otherPids -join ', ') + ']. Refusing to broadcast Ctrl+C to a shared console; run the host in its own console or configure a site-specific StopHook.'))
        exit 13
    }

    if (-not [LogKitOps.ConsoleControl]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)) {
        $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        [Console]::Error.WriteLine(('SetConsoleCtrlHandler failed (Win32 error ' + $err + ').'))
        exit 14
    }

    if (-not [LogKitOps.ConsoleControl]::GenerateConsoleCtrlEvent([LogKitOps.ConsoleControl]::CTRL_C_EVENT, 0)) {
        $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        [Console]::Error.WriteLine(('GenerateConsoleCtrlEvent failed for PID ' + $targetPid + ' (Win32 error ' + $err + ').'))
        exit 15
    }

    Start-Sleep -Milliseconds 100
    exit 0
} finally {
    [void][LogKitOps.ConsoleControl]::FreeConsole()
}
'@

$helperScript = $helperScript.Replace('__TARGET_PID__', [string]$ProcessId).Replace('__EXPECTED_EXE_B64__', $expectedBase64).Replace('__CSHARP_B64__', $csharpBase64)
$encodedCommand = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($helperScript))

$psExe = Join-Path $PSHOME 'powershell.exe'
if (-not (Test-Path -LiteralPath $psExe -PathType Leaf)) {
    $psExe = 'powershell.exe'
}

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $psExe
$psi.Arguments = '-NoProfile -NonInteractive -OutputFormat Text -ExecutionPolicy Bypass -EncodedCommand ' + $encodedCommand
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$child = New-Object System.Diagnostics.Process
$child.StartInfo = $psi

try {
    if (-not $child.Start()) {
        throw 'Failed to start isolated PowerShell helper for graceful console shutdown.'
    }

    $stdoutTask = $child.StandardOutput.ReadToEndAsync()
    $stderrTask = $child.StandardError.ReadToEndAsync()

    $helperTimeoutMs = [Math]::Max(15, $TimeoutSeconds) * 1000
    if (-not $child.WaitForExit($helperTimeoutMs)) {
        throw ('Graceful console shutdown helper timed out while signaling PID ' + $ProcessId + '. Configure a site-specific StopHook if the host does not respond to console Ctrl+C.')
    }

    $stdoutText = $stdoutTask.GetAwaiter().GetResult()
    $stderrText = $stderrTask.GetAwaiter().GetResult()

    if ($child.ExitCode -ne 0) {
        $detail = if (-not [string]::IsNullOrWhiteSpace($stderrText)) {
            $stderrText.Trim()
        } elseif (-not [string]::IsNullOrWhiteSpace($stdoutText)) {
            $stdoutText.Trim()
        } else {
            'ExitCode=' + $child.ExitCode
        }
        throw ('Graceful console shutdown failed for PID ' + $ProcessId + ': ' + $detail)
    }
} finally {
    $child.Dispose()
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ($true) {
    if (-not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
        return
    }
    if ((Get-Date) -ge $deadline) {
        throw ('Process PID ' + $ProcessId + ' ("' + $expectedExe + '") did not exit within ' + $TimeoutSeconds + 's after Ctrl+C. Configure a site-specific StopHook or inspect the host logs.')
    }
    Start-Sleep -Milliseconds 200
}
