using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LogServer;

/// <summary>
/// API 호출 권한. 업로드는 게임 클라이언트가, 열람은 GM 툴과 분석 서버가, 관리(삭제·복원)는 운영자가 쓴다.
/// </summary>
public enum ApiRole
{
    /// <summary>GET·HEAD 등 조회와 내보내기.</summary>
    Read,

    /// <summary>POST /api/logs 업로드 전용.</summary>
    Upload,

    /// <summary>삭제·복원·맵 등록처럼 데이터를 바꾸는 호출. 관리 키는 모든 역할을 처리한다.</summary>
    Admin,
}

/// <summary>
/// 역할별 API 키 묶음. 읽기·업로드 키를 설정에서 비우면 관리 키로 대신한다(예전 단일 ApiKey 설정과 같은 동작).
/// 프로젝트마다 업로드 키와 열람 키를 따로 둘 수 있다. 프로젝트 열람 키는 그 프로젝트 세션만 조회한다.
/// 키가 역할에 맞지 않으면 403, 어떤 키와도 맞지 않으면 401로 구분한다.
/// </summary>
public sealed class ApiKeys
{
    private static readonly Regex _projectName = new(@"^[a-z0-9][a-z0-9_-]{0,31}\z", RegexOptions.Compiled);

    private readonly byte[] _adminDigest;
    private readonly byte[] _readDigest;
    private readonly byte[] _uploadDigest;
    private readonly List<(byte[] Digest, string Project, ApiRole Role)> _projectKeys = new();

    private readonly record struct KeyMatch(bool Admin, bool Read, bool Upload, string? UploadProject, string? ReadScope)
    {
        public bool Known => Admin || Read || Upload || UploadProject is not null || ReadScope is not null;
    }

    /// <summary>
    /// 역할별 키를 만든다. admin은 필수이며 비어 있으면 어떤 호출도 허용하지 않는다.
    /// read·upload가 비어 있으면 admin 키를 그 역할에도 쓴다.
    /// projects는 프로젝트 이름 → 업로드 키 매핑이다. 이름은 소문자·숫자·_·-만 쓰고, 키는 비어 있으면 안 된다.
    /// projectReadKeys는 프로젝트 이름 → 열람 키 매핑이다. 다른 어떤 키와도 같으면 안 된다(권한이 섞이지 않게).
    /// </summary>
    public ApiKeys(
        string admin,
        string? read = null,
        string? upload = null,
        IEnumerable<KeyValuePair<string, string>>? projects = null,
        IEnumerable<KeyValuePair<string, string>>? projectReadKeys = null)
    {
        Admin = admin ?? string.Empty;
        Read = string.IsNullOrEmpty(read) ? Admin : read;
        Upload = string.IsNullOrEmpty(upload) ? Admin : upload;

        _adminDigest = Digest(Admin);
        _readDigest = Digest(Read);
        _uploadDigest = Digest(Upload);
        RegisterProjects(projects, ApiRole.Upload);
        RegisterProjects(projectReadKeys, ApiRole.Read);
    }

    private void RegisterProjects(IEnumerable<KeyValuePair<string, string>>? keys, ApiRole role)
    {
        if (keys is null)
        {
            return;
        }

        foreach ((string name, string key) in keys)
        {
            if (string.IsNullOrEmpty(name) || !_projectName.IsMatch(name))
            {
                throw new ArgumentException("프로젝트 이름이 잘못되었습니다(소문자·숫자·_·- 32자 이내)");
            }

            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("프로젝트 키가 비어 있습니다");
            }

            byte[] digest = Digest(key);
            if (MatchDigest(digest).Known)
            {
                throw new ArgumentException("프로젝트 키가 다른 키와 중복됩니다");
            }

            _projectKeys.Add((digest, name, role));
        }
    }

    /// <summary>관리 키. 모든 역할을 처리한다.</summary>
    public string Admin { get; }

    /// <summary>열람 키. 조회와 내보내기만 허용한다.</summary>
    public string Read { get; }

    /// <summary>업로드 키. POST /api/logs만 허용한다.</summary>
    public string Upload { get; }

    /// <summary>provided 키가 role에 필요한 권한을 갖는지 본다.</summary>
    public bool IsAllowed(string? provided, ApiRole role)
    {
        KeyMatch match = Match(provided);
        return role switch
        {
            ApiRole.Read => match.Admin || match.Read || match.ReadScope is not null,
            ApiRole.Upload => match.Admin || match.Upload || match.UploadProject is not null,
            _ => match.Admin,
        };
    }

    /// <summary>
    /// 업로드 키에 해당하는 프로젝트 이름을 돌려준다. 프로젝트 키가 아니면 null이다.
    /// 공용 업로드 키나 관리 키로 온 요청은 프로젝트가 없다.
    /// </summary>
    public string? ProjectFor(string? provided) => Match(provided).UploadProject;

    /// <summary>
    /// 프로젝트 열람 키면 조회를 제한할 프로젝트 이름을, 아니면 null을 돌려준다.
    /// 관리 키와 공용 열람 키는 제한이 없으므로 null이다.
    /// </summary>
    public string? ReadScopeFor(string? provided) => Match(provided).ReadScope;

    /// <summary>provided 키가 어떤 역할의 키로든 쓰이는지 본다(권한 부족과 잘못된 키를 구분할 때 쓴다).</summary>
    public bool IsKnown(string? provided) => Match(provided).Known;

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private KeyMatch Match(string? provided)
    {
        return Admin.Length == 0 || string.IsNullOrEmpty(provided) ? default : MatchDigest(Digest(provided));
    }

    private KeyMatch MatchDigest(byte[] provided)
    {
        string? uploadProject = null;
        string? readScope = null;
        foreach (var key in _projectKeys)
        {
            if (CryptographicOperations.FixedTimeEquals(provided, key.Digest))
            {
                if (key.Role == ApiRole.Read)
                {
                    readScope = key.Project;
                }
                else
                {
                    uploadProject = key.Project;
                }
            }
        }

        return new KeyMatch(
            CryptographicOperations.FixedTimeEquals(provided, _adminDigest),
            CryptographicOperations.FixedTimeEquals(provided, _readDigest),
            CryptographicOperations.FixedTimeEquals(provided, _uploadDigest),
            uploadProject, readScope);
    }
}
