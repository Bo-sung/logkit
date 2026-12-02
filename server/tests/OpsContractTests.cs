using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// 운영 계약 회귀 테스트: Windows PowerShell 5.1 + Pester 로 tools\tests\OpsContract.Tests.ps1 을 실행해
/// LogKitOps(설정 우선순위·원자 쓰기·ACL·락), project-keys/new-project 드라이런 불변,
/// 정상 종료 훅의 신원 검증, 자동 시작 템플릿(.reg/launch.vbs) 계약을 확인한다.
///
/// Windows 가 아니면 WindowsPowerShellFactAttribute 때문에 <b>Skipped</b> 로 남아 미실시가 통과로 보이지 않는다.
/// 실패하면 Pester 출력 전체(실패 It 의 메시지와 스택 포함)를 예외 문구에 그대로 붙인다.
/// 테스트용 값은 contract- 접두사 더미만 쓰고, 운영에서 쓰는 키·주소·프로젝트 별명은 넣지 않는다.
/// </summary>
public sealed class OpsContractTests
{
    /// <summary>Pester 실행 대기 상한(초). 미설정 시 600초.</summary>
    private const string TimeoutVariable = "LOGKIT_PESTER_TIMEOUT_SECONDS";

    private const int DefaultTimeoutSeconds = 600;

    /// <summary>Pester 스크립트. 이 파일과 같은 저장소의 tools\tests 에 있다.</summary>
    private const string PesterScriptPath = "tools/tests/OpsContract.Tests.ps1";

    /// <summary>스크립트가 stdout 으로 내보내는 결과 마커(ASCII 고정).</summary>
    private const string PassedMarker = "PESTER_PASSED=";

    private const string FailedMarker = "PESTER_FAILED=";

    /// <summary>Pester 스위트 전체가 실패 0건, 통과 1건 이상이어야 함을 확인한다.</summary>
    [WindowsPowerShellFact]
    public void PesterOpsContractSuite_ReportsNoFailuresAndRanSomething()
    {
        string repositoryRoot = RepositoryRoot();
        string scriptPath = Path.Combine(repositoryRoot, PesterScriptPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(scriptPath), "Pester 스크립트가 없다: " + scriptPath);

        string helpersPath = Path.Combine(repositoryRoot, "tools", "tests", "OpsContract.Helpers.psm1");
        Assert.True(File.Exists(helpersPath), "Pester 보조 모듈이 없다: " + helpersPath);

        string command =
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
            "$ProgressPreference = 'SilentlyContinue'; " +
            "$ErrorActionPreference = 'Stop'; " +
            "Import-Module '" + helpersPath.Replace("'", "''") + "' -Force -Global; " +
            "Import-Module Pester; " +
            "$pesterMajor = (Get-Module Pester | Sort-Object Version -Descending | Select-Object -First 1).Version.Major; " +
            "$r = if ($pesterMajor -ge 5) { Invoke-Pester -Path '" + scriptPath.Replace("'", "''") + "' -PassThru } else { Invoke-Pester -Script '" + scriptPath.Replace("'", "''") + "' -PassThru }; " +
            "'" + PassedMarker + "' + $r.PassedCount; " +
            "'" + FailedMarker + "' + $r.FailedCount";

        ProcessStartInfo startInfo = new("powershell.exe")
        {
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);

        using Process process = new();
        process.StartInfo = startInfo;
        if (!process.Start())
        {
            Assert.Fail("powershell.exe 를 시작하지 못했다.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();

        if (!process.WaitForExit(TimeSpan.FromSeconds(TimeoutSeconds())))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 이미 종료된 경우 무시.
            }

            Assert.Fail("Pester 실행이 " + TimeoutSeconds().ToString(CultureInfo.InvariantCulture) + "초를 넘겼다.");
        }

        process.WaitForExit(); // 리다이렉트 버퍼가 모두 flush 되도록 보장.
        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        string fullOutput =
            "--- powershell stdout ---" + Environment.NewLine + stdout +
            Environment.NewLine + "--- powershell stderr ---" + Environment.NewLine + stderr;

        Match passedMatch = Regex.Match(stdout, Regex.Escape(PassedMarker) + @"(\d+)", RegexOptions.CultureInvariant);
        Match failedMatch = Regex.Match(stdout, Regex.Escape(FailedMarker) + @"(\d+)", RegexOptions.CultureInvariant);
        Assert.True(passedMatch.Success && failedMatch.Success,
            "Pester 결과 마커를 찾지 못했다(Pester 미설치/Invoke-Pester 실패 의심)." + Environment.NewLine + fullOutput);

        int passedCount = int.Parse(passedMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        int failedCount = int.Parse(failedMatch.Groups[1].Value, CultureInfo.InvariantCulture);

        Assert.True(failedCount == 0,
            "Pester 실패 " + failedCount.ToString(CultureInfo.InvariantCulture) + "건." + Environment.NewLine + fullOutput);
        Assert.True(passedCount > 0,
            "Pester 통과 0건 — 스위트가 실행되지 않았을 수 있다." + Environment.NewLine + fullOutput);
    }

    // -----------------------------------------------------------------------------------------------
    // 소스·환경 읽기 보조
    // -----------------------------------------------------------------------------------------------

    /// <summary>저장소 루트(LogKit.sln 과 package/package.json 를 함께 가진 폴더). bin 경로에서 거슬러 올라간다.</summary>
    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LogKit.sln"))
                && File.Exists(Path.Combine(directory.FullName, "package", "package.json")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "LogKit 저장소 루트를 찾지 못했다(package/package.json 와 LogKit.sln 을 가진 폴더): " + AppContext.BaseDirectory);
    }

    private static int TimeoutSeconds()
    {
        string raw = (Environment.GetEnvironmentVariable(TimeoutVariable) ?? string.Empty).Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) && seconds > 0
            ? seconds
            : DefaultTimeoutSeconds;
    }
}

/// <summary>
/// Windows PowerShell 이 있는 Windows 에서만 도는 Fact. 그 외에는 Skip 이유를 채워 <b>Skipped</b> 로 남긴다.
/// Assert.Skip(xUnit 2.9.2 에 없음) 대신 쓴다.
/// </summary>
internal sealed class WindowsPowerShellFactAttribute : FactAttribute
{
    public WindowsPowerShellFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "운영 계약 Pester 스위트는 Windows PowerShell 5.1 전용이라 Windows 이외에서는 건너뛴다.";
            return;
        }

        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string powershell = Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
        {
            Skip = "Windows PowerShell(powershell.exe)을 찾지 못했다: " + powershell;
        }
    }
}
