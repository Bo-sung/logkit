using System.Text;
using LogServer;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// 역할별 API 키(ApiKeys)와 인증 미들웨어(ApiKeyAuth)의 권한 판단을 확인하는 회귀 테스트.
/// 키 충돌 시 예외 메시지에 실제 키가 드러나면 안 된다. 미들웨어는 DefaultHttpContext로 직접 호출한다.
/// </summary>
public sealed class ApiKeysTests
{
    private const string AdminKey = "test-admin-key";
    private const string ReadKey = "test-read-key";
    private const string UploadKey = "test-upload-key";
    private const string AlphaUploadKey = "test-upload-alpha";
    private const string BetaReadKey = "test-read-beta";
    private const string WrongKey = "test-unknown-key";
    private const string Alpha = TempStore.ProjectAlpha;
    private const string Beta = TempStore.ProjectBeta;

    /// <summary>역할 키와 프로젝트 업로드·열람 키를 모두 설정한 키 묶음.</summary>
    private static ApiKeys Matrix() => new(AdminKey, ReadKey, UploadKey, UploadKeys(AlphaUploadKey), ReadKeys(BetaReadKey));

    private static Dictionary<string, string> UploadKeys(string alphaKey, string? betaKey = null)
    {
        Dictionary<string, string> keys = new() { [Alpha] = alphaKey };
        if (betaKey is not null)
        {
            keys[Beta] = betaKey;
        }

        return keys;
    }

    private static Dictionary<string, string> ReadKeys(string betaKey, string? alphaKey = null)
    {
        Dictionary<string, string> keys = new() { [Beta] = betaKey };
        if (alphaKey is not null)
        {
            keys[Alpha] = alphaKey;
        }

        return keys;
    }

    /// <summary>충돌하는 키로 키 묶음을 만들 때 ArgumentException이 나고 메시지에 키가 남지 않는지 본다.</summary>
    private static void AssertCollisionThrows(Func<ApiKeys> factory, string secret)
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(factory);
        Assert.DoesNotContain(secret, ex.Message);
    }

    public static TheoryData<string, bool, bool, bool, bool> RoleMatrix => new()
    {
        { "admin", true, true, true, true },
        { "read", true, false, false, true },
        { "upload", false, true, false, true },
        { "projectUpload", false, true, false, true },
        { "projectRead", true, false, false, true },
        { "unknown", false, false, false, false },
        { "empty", false, false, false, false },
        { "null", false, false, false, false },
    };

    private static string? MatrixKey(string keyCase) => keyCase switch
    {
        "admin" => AdminKey,
        "read" => ReadKey,
        "upload" => UploadKey,
        "projectUpload" => AlphaUploadKey,
        "projectRead" => BetaReadKey,
        "unknown" => WrongKey,
        "empty" => string.Empty,
        _ => null,
    };

    /// <summary>key × role 행렬. 프로젝트 키는 자기 역할만, 모르면 401 대상(Known false)이다.</summary>
    [Theory]
    [MemberData(nameof(RoleMatrix))]
    public void IsAllowed_MatchesRoleMatrix(string keyCase, bool expectRead, bool expectUpload, bool expectAdmin, bool expectKnown)
    {
        ApiKeys keys = Matrix();
        string? provided = MatrixKey(keyCase);

        Assert.Equal(expectRead, keys.IsAllowed(provided, ApiRole.Read));
        Assert.Equal(expectUpload, keys.IsAllowed(provided, ApiRole.Upload));
        Assert.Equal(expectAdmin, keys.IsAllowed(provided, ApiRole.Admin));
        Assert.Equal(expectKnown, keys.IsKnown(provided));
    }

    /// <summary>프로젝트 키는 자기 프로젝트 이름만 걸러 준다. 공용·관리 키는 프로젝트가 없다.</summary>
    [Theory]
    [InlineData(AlphaUploadKey, Alpha)]
    [InlineData(BetaReadKey, null)]
    [InlineData(AdminKey, null)]
    [InlineData(UploadKey, null)]
    [InlineData(WrongKey, null)]
    public void ProjectFor_OnlyProjectUploadKey(string provided, string? expectedProject)
    {
        Assert.Equal(expectedProject, Matrix().ProjectFor(provided));
    }

    /// <summary>프로젝트 열람 키는 조회 제한 대상 프로젝트를, 그 밖의 키는 null을 돌려준다.</summary>
    [Theory]
    [InlineData(BetaReadKey, Beta)]
    [InlineData(AdminKey, null)]
    [InlineData(ReadKey, null)]
    [InlineData(AlphaUploadKey, null)]
    public void ReadScopeFor_OnlyProjectReadKey(string provided, string? expectedScope)
    {
        Assert.Equal(expectedScope, Matrix().ReadScopeFor(provided));
    }

    /// <summary>read·upload를 비우면 관리 키로 대신한다(예전 단일 ApiKey 설정과 같은 동작).</summary>
    [Fact]
    public void MissingReadAndUploadKeys_FallBackToAdminKey()
    {
        ApiKeys single = new(AdminKey);
        Assert.Equal(AdminKey, single.Read);
        Assert.Equal(AdminKey, single.Upload);
        Assert.True(single.IsAllowed(AdminKey, ApiRole.Read));
        Assert.True(single.IsAllowed(AdminKey, ApiRole.Upload));
        Assert.True(single.IsAllowed(AdminKey, ApiRole.Admin));

        ApiKeys readOnly = new(AdminKey, ReadKey);
        Assert.Equal(AdminKey, readOnly.Upload);
        Assert.True(readOnly.IsAllowed(ReadKey, ApiRole.Read));
        Assert.False(readOnly.IsAllowed(ReadKey, ApiRole.Upload));
        Assert.True(readOnly.IsAllowed(AdminKey, ApiRole.Upload));

        ApiKeys uploadOnly = new(AdminKey, upload: UploadKey);
        Assert.Equal(AdminKey, uploadOnly.Read);
        Assert.True(uploadOnly.IsAllowed(UploadKey, ApiRole.Upload));
        Assert.False(uploadOnly.IsAllowed(UploadKey, ApiRole.Read));
        Assert.True(uploadOnly.IsAllowed(AdminKey, ApiRole.Read));
    }

    /// <summary>관리 키가 비어 있으면(빈 문자열 또는 null) 다른 키가 설정돼 있어도 아무도 통과하지 못한다.</summary>
    [Fact]
    public void EmptyAdminKey_DeniesEveryInput()
    {
        string? nullAdmin = null;
        AssertAllDenied(new ApiKeys(string.Empty, ReadKey, UploadKey, UploadKeys(AlphaUploadKey), ReadKeys(BetaReadKey)));
        AssertAllDenied(new ApiKeys(nullAdmin!, ReadKey, UploadKey, UploadKeys(AlphaUploadKey), ReadKeys(BetaReadKey)));
    }

    /// <summary>입력 가능한 모든 키에 대해 허용·인지·프로젝트 판정이 전부 비는지 확인한다.</summary>
    private static void AssertAllDenied(ApiKeys keys)
    {
        string?[] inputs = { string.Empty, null, AdminKey, ReadKey, UploadKey, AlphaUploadKey, BetaReadKey, WrongKey };
        ApiRole[] roles = { ApiRole.Read, ApiRole.Upload, ApiRole.Admin };
        foreach (string? input in inputs)
        {
            foreach (ApiRole role in roles)
            {
                Assert.False(keys.IsAllowed(input, role));
            }

            Assert.False(keys.IsKnown(input));
            Assert.Null(keys.ProjectFor(input));
            Assert.Null(keys.ReadScopeFor(input));
        }
    }

    /// <summary>프로젝트 업로드 키가 관리·열람·업로드 키와 같으면 거부한다.</summary>
    [Fact]
    public void ProjectUploadKey_CollidesWithRoleKey_Throws()
    {
        AssertCollisionThrows(() => new ApiKeys(AlphaUploadKey, ReadKey, UploadKey, UploadKeys(AlphaUploadKey)), AlphaUploadKey);
        AssertCollisionThrows(() => new ApiKeys(AdminKey, AlphaUploadKey, UploadKey, UploadKeys(AlphaUploadKey)), AlphaUploadKey);
        AssertCollisionThrows(() => new ApiKeys(AdminKey, ReadKey, AlphaUploadKey, UploadKeys(AlphaUploadKey)), AlphaUploadKey);
    }

    /// <summary>프로젝트 업로드 키가 다른 프로젝트의 업로드 키나 프로젝트 열람 키와 같아도 거부한다.</summary>
    [Fact]
    public void ProjectUploadKey_CollidesWithAnotherProjectKey_Throws()
    {
        AssertCollisionThrows(
            () => new ApiKeys(AdminKey, ReadKey, UploadKey, UploadKeys(AlphaUploadKey, AlphaUploadKey)),
            AlphaUploadKey);
        AssertCollisionThrows(
            () => new ApiKeys(AdminKey, ReadKey, UploadKey, UploadKeys(AlphaUploadKey), ReadKeys(AlphaUploadKey)),
            AlphaUploadKey);
    }

    /// <summary>프로젝트 열람 키가 기존 어떤 키와도 같으면 거부한다(권한이 섞이지 않게).</summary>
    [Fact]
    public void ProjectReadKey_CollidesWithAnyKey_Throws()
    {
        AssertCollisionThrows(() => new ApiKeys(BetaReadKey, ReadKey, UploadKey, null, ReadKeys(BetaReadKey)), BetaReadKey);
        AssertCollisionThrows(() => new ApiKeys(AdminKey, BetaReadKey, UploadKey, null, ReadKeys(BetaReadKey)), BetaReadKey);
        AssertCollisionThrows(() => new ApiKeys(AdminKey, ReadKey, BetaReadKey, null, ReadKeys(BetaReadKey)), BetaReadKey);
        AssertCollisionThrows(
            () => new ApiKeys(AdminKey, ReadKey, UploadKey, null, ReadKeys(BetaReadKey, BetaReadKey)),
            BetaReadKey);
        AssertCollisionThrows(
            () => new ApiKeys(AdminKey, ReadKey, UploadKey, UploadKeys(BetaReadKey), ReadKeys(BetaReadKey)),
            BetaReadKey);
    }

    /// <summary>다른 프로젝트의 키끼리는 중복이 아니므로 정상 생성된다.</summary>
    [Fact]
    public void DistinctProjectKeys_AreAccepted()
    {
        ApiKeys keys = new(AdminKey, ReadKey, UploadKey, UploadKeys("test-upload-alpha", "test-upload-beta"), ReadKeys("test-read-gamma"));
        Assert.Equal(Alpha, keys.ProjectFor(AlphaUploadKey));
        Assert.Equal(Beta, keys.ProjectFor("test-upload-beta"));
        Assert.Equal(Beta, keys.ReadScopeFor("test-read-gamma"));
    }

    private static async Task<Probe> CallAsync(ApiKeys keys, string method, string path, string? apiKey)
    {
        bool reached = false;
        DefaultHttpContext context = new();
        using MemoryStream body = new();
        context.Response.Body = body;
        context.Request.Method = method;
        context.Request.Path = path;
        if (apiKey is not null)
        {
            context.Request.Headers["X-Api-Key"] = apiKey;
        }

        await new ApiKeyAuth(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        }, keys).InvokeAsync(context);

        return new Probe(context, reached, Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>미들웨어 호출 결과. 응답 코드와 다음 미들웨어 도달 여부, 응답 본문, HttpContext를 묶는다.</summary>
    internal sealed record Probe(DefaultHttpContext Context, bool ReachedPipeline, string Body)
    {
        public int StatusCode => Context.Response.StatusCode;
    }

    /// <summary>/health는 /api가 아니므로 키 없이도 다음 단계로 지나간다.</summary>
    [Fact]
    public async Task HealthPath_IsPublicWithoutKey()
    {
        Probe probe = await CallAsync(Matrix(), "GET", "/health", apiKey: null);

        Assert.True(probe.ReachedPipeline);
        Assert.Equal(200, probe.StatusCode);
        Assert.Equal(string.Empty, probe.Body);
    }

    /// <summary>관리 키가 비어 있으면 열람 키가 있어도 /api/months는 401이다.</summary>
    [Fact]
    public async Task EmptyAdminKey_ApiRequestIs401()
    {
        ApiKeys keys = new(string.Empty, ReadKey, UploadKey, UploadKeys(AlphaUploadKey), ReadKeys(BetaReadKey));

        Probe probe = await CallAsync(keys, "GET", "/api/months", ReadKey);

        Assert.False(probe.ReachedPipeline);
        Assert.Equal(401, probe.StatusCode);
        Assert.Equal("unauthorized", probe.Body);
    }

    /// <summary>어떤 역할의 키와도 맞지 않는 값은 401(권한 부족과 구분한다).</summary>
    [Theory]
    [InlineData("GET", "/api/months")]
    [InlineData("POST", "/api/logs")]
    public async Task UnknownKey_Is401(string method, string path)
    {
        Probe probe = await CallAsync(Matrix(), method, path, WrongKey);

        Assert.False(probe.ReachedPipeline);
        Assert.Equal(401, probe.StatusCode);
        Assert.Equal("unauthorized", probe.Body);
    }

    /// <summary>키는 맞지만 역할이 모자라면 403.</summary>
    [Theory]
    [InlineData("GET", "/api/months", UploadKey)]
    [InlineData("GET", "/api/sessions/any", UploadKey)]
    [InlineData("POST", "/api/logs", ReadKey)]
    [InlineData("DELETE", "/api/sessions/any", ReadKey)]
    public async Task KnownKeyWithInsufficientRole_Is403(string method, string path, string apiKey)
    {
        Probe probe = await CallAsync(Matrix(), method, path, apiKey);

        Assert.False(probe.ReachedPipeline);
        Assert.Equal(403, probe.StatusCode);
        Assert.Equal("forbidden", probe.Body);
    }

    /// <summary>프로젝트 업로드 키로 POST /api/logs가 통과하면 HttpContext.Items에 프로젝트 이름이 들어간다.</summary>
    [Fact]
    public async Task ProjectUploadKey_StowsProjectInContext()
    {
        Probe probe = await CallAsync(Matrix(), "POST", "/api/logs", AlphaUploadKey);

        Assert.True(probe.ReachedPipeline);
        Assert.Equal(200, probe.StatusCode);
        Assert.Equal(Alpha, probe.Context.Items[ApiKeyAuth.ProjectItem] as string);
        Assert.False(probe.Context.Items.ContainsKey(ApiKeyAuth.ReadScopeItem));
    }

    /// <summary>프로젝트 열람 키로 조회하면 HttpContext.Items에 조회 제한 프로젝트가 들어간다.</summary>
    [Fact]
    public async Task ProjectReadKey_StowsReadScopeInContext()
    {
        Probe probe = await CallAsync(Matrix(), "GET", "/api/months", BetaReadKey);

        Assert.True(probe.ReachedPipeline);
        Assert.Equal(200, probe.StatusCode);
        Assert.Equal(Beta, probe.Context.Items[ApiKeyAuth.ReadScopeItem] as string);
        Assert.Equal(Beta, ApiKeyAuth.ReadScopeOf(probe.Context));
        Assert.False(probe.Context.Items.ContainsKey(ApiKeyAuth.ProjectItem));
    }

    /// <summary>관리 키·공용 열람 키로 온 조회는 제한이 없으므로 Items에 아무것도 들어가지 않는다.</summary>
    [Theory]
    [InlineData(AdminKey)]
    [InlineData(ReadKey)]
    public async Task UnscopedKeys_LeaveContextItemsEmpty(string apiKey)
    {
        Probe probe = await CallAsync(Matrix(), "GET", "/api/months", apiKey);

        Assert.True(probe.ReachedPipeline);
        Assert.False(probe.Context.Items.ContainsKey(ApiKeyAuth.ProjectItem));
        Assert.False(probe.Context.Items.ContainsKey(ApiKeyAuth.ReadScopeItem));
        Assert.Null(ApiKeyAuth.ReadScopeOf(probe.Context));
    }

    /// <summary>gzip 해제 상한 기본값은 64 MiB.</summary>
    [Fact]
    public void MaxDecompressedBytes_DefaultsTo64MiB()
    {
        Assert.Equal(67_108_864L, new ServerOptions().MaxDecompressedBytes);
    }

    /// <summary>gzip 해제 상한에 0이나 음수를 넣으면 거부되고 기존 값은 그대로다.</summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void MaxDecompressedBytes_RejectsNonPositive(long value)
    {
        ServerOptions options = new();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            options.MaxDecompressedBytes = value;
        });

        Assert.Equal(67_108_864L, options.MaxDecompressedBytes);
    }
}
