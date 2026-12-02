using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogKit.Tests;

/// <summary>
/// ServerProcess.StartAsync 에 넘기는 자식 서버 설정. appsettings.json 에 그대로 적는 값이며
/// 키와 본문 상한만 테스트가 바꾼다. DataPath 는 문자열 그대로 자식 설정에 들어가므로
/// "data" 처럼 상대 경로를 주면 자식의 작업 디렉터리(임시 루트) 기준으로 해석된다.
/// </summary>
internal sealed class ServerSettings
{
    /// <summary>자식 설정에 줄 DataPath. null 이면 임시 루트 아래의 절대 경로, 값을 주면 그 문자열 그대로 쓴다.</summary>
    public string? DataPath { get; init; }

    /// <summary>관리 키(ApiKey). 빈 문자열로 두면 /api 경로가 전부 401 이 되는 설정을 만든다.</summary>
    public string ApiKey { get; init; } = ServerProcess.AdminKey;

    /// <summary>공용 열람 키.</summary>
    public string ReadApiKey { get; init; } = ServerProcess.ReadKey;

    /// <summary>공용 업로드 키.</summary>
    public string UploadApiKey { get; init; } = ServerProcess.UploadKey;

    /// <summary>POST /api/logs 본문 상한(바이트). 413을 확인하는 테스트만 작게 바꾼다.</summary>
    public long MaxBodyBytes { get; init; } = 1048576L;

    /// <summary>수신함 처리 간격(초). 백그라운드 처리를 기다리는 테스트가 기본값을 짧게 둔다.</summary>
    public double InboxProcessIntervalSeconds { get; init; } = 0.2;

    /// <summary>프로젝트별 업로드 키.</summary>
    public Dictionary<string, string> Projects { get; init; } = ProjectUploadKeys();

    /// <summary>프로젝트별 열람 키.</summary>
    public Dictionary<string, string> ProjectReadKeys { get; init; } = ProjectReadKeyMap();

    /// <summary>테스트 전용 프로젝트 업로드 키 묶음.</summary>
    public static Dictionary<string, string> ProjectUploadKeys() => new()
    {
        [ServerProcess.ProjectAlpha] = ServerProcess.AlphaUploadKey,
        [ServerProcess.ProjectBeta] = ServerProcess.BetaUploadKey,
    };

    /// <summary>테스트 전용 프로젝트 열람 키 묶음.</summary>
    public static Dictionary<string, string> ProjectReadKeyMap() => new()
    {
        [ServerProcess.ProjectAlpha] = ServerProcess.AlphaReadKey,
        [ServerProcess.ProjectBeta] = ServerProcess.BetaReadKey,
    };
}

/// <summary>
/// LogServer.dll 을 자식 프로세스로 띄운 실제 수신 서버. HTTP 규약(상태코드·헤더·본문)을 그대로 봐야 하는 테스트가 쓴다.
/// 기동 순서는 ① 테스트 전용 GUID 임시 루트 생성 ② 그 루트에 자식 전용 appsettings.json 기록
/// ③ 작업 디렉터리를 그 루트로 두고 <c>dotnet &lt;LogServer.dll 절대경로&gt; --urls http://127.0.0.1:0 --contentRoot &lt;루트&gt;</c> 실행
/// ④ stdout 의 "Now listening on: http://..." 을 파싱해 할당 포트 확보 ⑤ /health 의 200 대기.
/// 부모 테스트 프로세스의 현재 디렉터리와 환경변수는 바꾸지 않는다. URL·환경을 덮어쓰는 변수는
/// 시작 정보의 복사본에서만 걷어낸다. DisposeAsync 은 프로세스 트리 종료, HttpClient 해제, 임시 루트 삭제를 한다.
/// 테스트 전용 키와 프로젝트 이름은 운영에서 쓰지 않는 값만 쓴다.
/// </summary>
internal sealed class ServerProcess : IAsyncDisposable
{
    /// <summary>테스트 전용 관리 키.</summary>
    public const string AdminKey = "test-admin-key";

    /// <summary>테스트 전용 공용 열람 키.</summary>
    public const string ReadKey = "test-read-key";

    /// <summary>테스트 전용 공용 업로드 키.</summary>
    public const string UploadKey = "test-upload-key";

    /// <summary>어떤 역할의 키와도 맞지 않는 값(401 확인용).</summary>
    public const string UnknownKey = "test-unknown-key";

    /// <summary>proj_alpha 의 업로드 키.</summary>
    public const string AlphaUploadKey = "test-upload-alpha";

    /// <summary>proj_alpha 의 열람 키.</summary>
    public const string AlphaReadKey = "test-read-alpha";

    /// <summary>proj_beta 의 업로드 키.</summary>
    public const string BetaUploadKey = "test-upload-beta";

    /// <summary>proj_beta 의 열람 키.</summary>
    public const string BetaReadKey = "test-read-beta";

    /// <summary>테스트 전용 프로젝트 이름(주 프로젝트).</summary>
    public const string ProjectAlpha = "proj_alpha";

    /// <summary>테스트 전용 프로젝트 이름(격리 확인용).</summary>
    public const string ProjectBeta = "proj_beta";

    /// <summary>테스트 전용 프로젝트 이름(예전 라벨). 최신 요약 행에서는 사라진다.</summary>
    public const string ProjectOld = "proj_old";

    /// <summary>DataPath 를 상대 경로로 둘 때의 값. 자식의 작업 디렉터리(임시 루트) 기준으로 풀린다.</summary>
    public const string RelativeDataPath = "data";

    /// <summary>기동 대기 상한(초). 포트 할당 로그를 읽고 /health 가 200 이 될까지 기다린다.</summary>
    private const int StartLimitSeconds = 15;

    /// <summary>Kestrel 이 포트 할당 뒤에 남기는 기동 로그. 콘솔 색 코드(\x1b)는 URL 에 섞이지 않도록 제외한다.</summary>
    private static readonly Regex _listeningUrl = new(@"Now listening on: (http://[^\s\x1b]+)", RegexOptions.Compiled);

    private readonly Process _process;
    private readonly StringBuilder _standardOutput = new();
    private readonly StringBuilder _standardError = new();
    private readonly object _logGate = new();
    private string? _baseUrl;

    private ServerProcess(string rootPath, string dataPath, Process process)
    {
        RootPath = rootPath;
        DataPath = dataPath;
        _process = process;
        // 루프백 전용이므로 시스템 프록시를 타지 않고, 리다이렉트는 테스트 대상이 아니므로 따라가지 않는다.
        Http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    }

    /// <summary>자식 프로세스의 작업 디렉터리이자 contentRoot. 자식 전용 appsettings.json 이 여기 있다.</summary>
    public string RootPath { get; }

    /// <summary>자식이 실제로 쓰는 data 루트의 절대 경로. 상대 DataPath 도 임시 루트 기준으로 풀어 준다.</summary>
    public string DataPath { get; }

    /// <summary>테스트가 요청을 보내는 HttpClient. BaseUrl 과 함께 절대 URL 을 조립해 쓴다.</summary>
    public HttpClient Http { get; }

    /// <summary>stdout 에서 확보한 서버 주소(끝 슬래시 제거). 기동을 마친 뒤의 값이다.</summary>
    public string BaseUrl => _baseUrl ?? throw new InvalidOperationException("서버 기동이 완료되지 않았습니다.");

    /// <summary>
    /// 자식 서버를 기동한다. 임시 루트는 여기서 만들고, settings.DataPath 가 null 이면 그 아래의 절대 경로를 쓴다.
    /// settings 를 입력으로 사용하며 기동을 마친 ServerProcess 를 반환하고, 실패하면 자식을 정리한 뒤 예외를 던진다.
    /// </summary>
    public static async Task<ServerProcess> StartAsync(ServerSettings? settings = null)
    {
        ServerSettings config = settings ?? new ServerSettings();
        string root = Path.Combine(Path.GetTempPath(), "logkit-server-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        string serverDll = typeof(LogServer.ExportEndpoints).Assembly.Location;
        if (!File.Exists(serverDll))
        {
            throw new FileNotFoundException("LogServer 어셈블리의 위치를 확인할 수 없습니다.", serverDll);
        }

        // dotnet 은 LogServer.runtimeconfig.json 과 deps.json 을 어셈블리와 같은 출력 폴더에서 읽는다.
        string runtimeConfig = Path.ChangeExtension(serverDll, ".runtimeconfig.json");
        if (!File.Exists(runtimeConfig))
        {
            throw new FileNotFoundException("LogServer.runtimeconfig.json 이 출력 폴더에 없습니다(서버 빌드 산출물이 없거나 복사되지 않았습니다).", runtimeConfig);
        }

        // 상대 DataPath 는 자식의 작업 디렉터리(임시 루트) 기준으로 풀리므로 테스트가 볼 절대 경로를 미리 계산한다.
        string requested = config.DataPath ?? RelativeDataPath;
        string dataPath = Path.IsPathRooted(requested) ? Path.GetFullPath(requested) : Path.Combine(root, requested);
        File.WriteAllText(Path.Combine(root, "appsettings.json"), ConfigJson(config, config.DataPath ?? dataPath), TempStore.PlainUtf8);

        ProcessStartInfo start = new(DotnetHost())
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(serverDll);
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add("http://127.0.0.1:0");
        start.ArgumentList.Add("--contentRoot");
        start.ArgumentList.Add(root);

        // 부모의 환경은 그대로 두고, 시작 정보의 복사본만 URL·환경 덮어쓰기를 걷어낸다.
        foreach (string name in new[] { "ASPNETCORE_URLS", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION" })
        {
            start.Environment.Remove(name);
        }

        start.Environment["DOTNET_NOLOGO"] = "1";

        Process process = new();
        process.StartInfo = start;
        ServerProcess server = new(root, dataPath, process);
        process.OutputDataReceived += (_, e) => server.CaptureLine(server._standardOutput, e.Data);
        process.ErrorDataReceived += (_, e) => server.CaptureLine(server._standardError, e.Data);

        if (!process.Start())
        {
            throw new InvalidOperationException("LogServer 자식 프로세스를 시작하지 못했습니다.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await server.WaitUntilReadyAsync();
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }

        return server;
    }

    /// <summary>appsettings.json 에 쓸 설정 본문. dataPath 는 JSON 규칙으로 이스케이프해 절대 경로의 역슬래시를 그대로 옮긴다.</summary>
    private static string ConfigJson(ServerSettings settings, string dataPath)
    {
        var config = new
        {
            ApiKey = settings.ApiKey,
            ReadApiKey = settings.ReadApiKey,
            UploadApiKey = settings.UploadApiKey,
            Projects = settings.Projects,
            ProjectReadKeys = settings.ProjectReadKeys,
            DataPath = dataPath,
            MaxBodyBytes = settings.MaxBodyBytes,
            KeepRawJsonl = true,
            RawRetentionDays = 90,
            TrashRetentionDays = 7,
            InboxProcessIntervalSeconds = settings.InboxProcessIntervalSeconds,
            Logging = new Dictionary<string, Dictionary<string, string>>
            {
                ["LogLevel"] = new Dictionary<string, string>
                {
                    ["Default"] = "Warning",
                    ["Microsoft.AspNetCore"] = "Warning",
                    ["Microsoft.Hosting.Lifetime"] = "Information",
                },
            },
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 테스트를 띄운 것과 같은 SDK 의 dotnet 실행 파일을 고른다.
    /// DOTNET_HOST_PATH 가 있으면 그 절대 경로, 없으면 PATH 의 dotnet 을 쓴다.
    /// </summary>
    private static string DotnetHost()
    {
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        return !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
    }

    /// <summary>포트 할당 로그를 읽고 /health 가 200 이 될 때까지 기다린다. 실패 원인은 stdout·stderr 와 함께 예외에 담는다.</summary>
    private async Task WaitUntilReadyAsync()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(StartLimitSeconds);
        while (true)
        {
            if (_baseUrl is null)
            {
                Match match = _listeningUrl.Match(CapturedText(_standardOutput));
                if (match.Success)
                {
                    _baseUrl = match.Groups[1].Value.TrimEnd('/');
                }
                else if (_process.HasExited)
                {
                    throw StartFailure("기동 중에 자식 프로세스가 종료했습니다");
                }
            }
            else if (await TryHealthAsync() == 200)
            {
                return;
            }
            else if (_process.HasExited)
            {
                throw StartFailure("/health 에 응답하지 않고 자식 프로세스가 종료했습니다");
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw StartFailure($"기동 대기 {StartLimitSeconds}초를 넘겼습니다");
            }

            await Task.Delay(50);
        }
    }

    /// <summary>
    /// /health 를 한 번 조회해 상태코드를 돌려준다. 소켓 바인딩 직후의 연결 실패는 0 으로 보고 다시 시도하게 한다.
    /// </summary>
    private async Task<int> TryHealthAsync()
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, BaseUrl + "/health");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using HttpResponseMessage response = await Http.SendAsync(request);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>자식 기동 실패를 종료 코드와 stdout·stderr 에 담아 예외로 만든다.</summary>
    private Exception StartFailure(string reason)
    {
        string exit = _process.HasExited ? _process.ExitCode.ToString(CultureInfo.InvariantCulture) : "(실행 중)";
        string url = _baseUrl ?? "(미확보)";
        return new InvalidOperationException(
            $"LogServer 자식 서버 기동 실패: {reason}{Environment.NewLine}" +
            $"root={RootPath} baseUrl={url} exitCode={exit}{Environment.NewLine}" +
            $"--- stdout ---{Environment.NewLine}{CapturedText(_standardOutput)}" +
            $"--- stderr ---{Environment.NewLine}{CapturedText(_standardError)}");
    }

    /// <summary>redirect 된 스트림의 한 줄을 순서대로 보관한다. null 은 스트림 끝이므로 무시한다.</summary>
    private void CaptureLine(StringBuilder target, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_logGate)
        {
            target.AppendLine(line);
        }
    }

    private string CapturedText(StringBuilder target)
    {
        lock (_logGate)
        {
            return target.ToString();
        }
    }

    /// <summary>자식 프로세스를 프로세스 트리째 끝내고 HttpClient 를 해제한 뒤 임시 루트를 지운다.</summary>
    public ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or Win32Exception)
        {
            // 이미 종료된 뒤라면 정리만 하면 된다.
        }
        finally
        {
            Http.Dispose();
            _process.Dispose();
            DeleteRoot();
        }

        return default;
    }

    /// <summary>임시 루트를 지운다. 종료 직후 잠시 잠긴 파일은 여러 번 다시 시도한다.</summary>
    private void DeleteRoot()
    {
        for (int attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(100 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < 10)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }
}
