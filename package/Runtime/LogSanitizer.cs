using System;
using System.Text.RegularExpressions;

namespace LogKit
{
    /// <summary>
    /// 로그 메시지·구조화 데이터·스택트레이스에 포함될 수 있는 개인정보(사용자 경로·Steam ID·IP·이메일)와
    /// 인증 민감 정보(API 키·Bearer 토큰·비밀번호 등)를 마스킹한다.
    /// 일반 게임플레이 로그에서는 경량 문자열 검사를 먼저 통과시켜 불필요한 정규식 비용을 피한다.
    /// </summary>
    internal static class LogSanitizer
    {
        // Windows(C:\Users\<name>\, C:/Users/<name>/) 및 macOS/Linux(/Users/<name>/, /home/<name>/) 사용자명 경로
        private static readonly Regex WindowsUserPathRegex = new Regex(
            @"(?i)([A-Za-z]:[\\/]+Users[\\/]+)([^\\/\r\n""']+)",
            RegexOptions.Compiled);
        private static readonly Regex UnixUserPathRegex = new Regex(
            @"(/(?:Users|home)/)([^/\r\n""']+)",
            RegexOptions.Compiled);

        // PostHog 토큰(phc_/phx_)
        private static readonly Regex PostHogTokenRegex = new Regex(
            @"\bph[cx]_[A-Za-z0-9_\-]{8,}\b",
            RegexOptions.Compiled);

        // Authorization Bearer 토큰
        private static readonly Regex BearerTokenRegex = new Regex(
            @"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*",
            RegexOptions.Compiled);

        // JSON 문자열 내 민감 키 값 ("apiKey":"...", "password":"..." 등)
        private static readonly Regex JsonSecretFieldRegex = new Regex(
            @"(?i)(""(?:apiKey|api_key|uploadKey|upload_key|readKey|read_key|posthogApiKey|posthog_api_key|accessToken|access_token|refreshToken|refresh_token|authToken|auth_token|secret|secretKey|secret_key|password|passwd|authorization)""\s*:\s*"")([^""]*)("")",
            RegexOptions.Compiled);

        // 헤더·환경변수·키-값 표기 (X-Api-Key: ..., UPLOAD_KEY=..., password=...)
        private static readonly Regex KeyValueSecretRegex = new Regex(
            @"(?i)((?:x-api-key|api[_-]?key|upload[_-]?key|read[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|secret[_-]?key|password|passwd|pwd)\s*[:=]\s*[""']?)([^\s""',;}\]]+)",
            RegexOptions.Compiled);

        // URL 쿼리 민감 파라미터 (?key=..., &token=...)
        private static readonly Regex QuerySecretRegex = new Regex(
            @"(?i)([?&](?:api_?key|key|token|secret|password|auth)=)([^&\s""']+)",
            RegexOptions.Compiled);

        // SteamID64 (7656119 + 10자리) 및 steam_id=... 표기
        private static readonly Regex SteamId64Regex = new Regex(
            @"\b7656119\d{10}\b",
            RegexOptions.Compiled);
        private static readonly Regex LabeledSteamIdRegex = new Regex(
            @"(?i)(steam[_-]?id""?\s*[:=]\s*[""']?)([^\s""',;}\]]+)",
            RegexOptions.Compiled);

        // IPv4 주소 (어셈블리 Version=1.0.0.0 표기는 보존)
        private static readonly Regex Ipv4Regex = new Regex(
            @"(?i)(?<!version=)(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\w.])",
            RegexOptions.Compiled);

        // 이메일 주소 (스택트레이스 @File.cs 등 소스/파일 확장자 제외)
        private static readonly Regex EmailRegex = new Regex(
            @"(?<![\w./\\])[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.(?!(?:cs|js|ts|py|cpp|hpp|dll|exe|so|json|jsonl|xml|txt|log|png|jpg|meta|unity|prefab|asset|shader)\b)[A-Za-z]{2,}\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string UserProfilePath = ReadUserProfilePath();

        private static string ReadUserProfilePath()
        {
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(profile) && profile.Length >= 4)
                    return profile.TrimEnd('\\', '/');
            }
            catch
            {
                // 프로필 경로를 읽을 수 없는 환경은 무시한다.
            }
            return string.Empty;
        }

        /// <summary>Windows/Unix 사용자 홈 디렉터리 경로의 계정명을 &lt;redacted&gt;로 치환한다.</summary>
        internal static string ScrubPiiPaths(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            string result = text;
            bool hasUsers = result.IndexOf("users", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasHome = result.IndexOf("/home/", StringComparison.Ordinal) >= 0;
            if (hasUsers)
            {
                result = WindowsUserPathRegex.Replace(result, "$1<redacted>");
                result = UnixUserPathRegex.Replace(result, "$1<redacted>");
            }
            else if (hasHome)
            {
                result = UnixUserPathRegex.Replace(result, "$1<redacted>");
            }

            if (UserProfilePath.Length > 0 && result.IndexOf(UserProfilePath, StringComparison.OrdinalIgnoreCase) >= 0)
                result = ReplaceOrdinalIgnoreCase(result, UserProfilePath, "<user_profile>");

            return result;
        }

        /// <summary>
        /// 로컬 로그용 개인정보·민감 정보 마스킹.
        /// 사용자 경로, API 키/토큰/비밀번호, Steam ID, IPv4, 이메일 주소를 치환한다.
        /// </summary>
        internal static string ScrubSensitiveData(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            string result = ScrubPiiPaths(text);

            if (result.IndexOf("phc_", StringComparison.Ordinal) >= 0 || result.IndexOf("phx_", StringComparison.Ordinal) >= 0)
                result = PostHogTokenRegex.Replace(result, "<redacted_key>");

            if (result.IndexOf("bearer", StringComparison.OrdinalIgnoreCase) >= 0)
                result = BearerTokenRegex.Replace(result, "$1<redacted>");

            if (HasSecretKeyword(result))
            {
                result = JsonSecretFieldRegex.Replace(result, "$1<redacted>$3");
                result = KeyValueSecretRegex.Replace(result, "$1<redacted>");
            }

            if (result.IndexOf('?') >= 0 || result.IndexOf('&') >= 0)
                result = QuerySecretRegex.Replace(result, "$1<redacted>");

            if (result.IndexOf("7656119", StringComparison.Ordinal) >= 0)
                result = SteamId64Regex.Replace(result, "<redacted_steamid>");

            if (result.IndexOf("steam", StringComparison.OrdinalIgnoreCase) >= 0)
                result = LabeledSteamIdRegex.Replace(result, "$1<redacted_steamid>");

            if (MayContainIpv4(result))
                result = Ipv4Regex.Replace(result, "<redacted_ip>");

            if (result.IndexOf('@') >= 0)
                result = EmailRegex.Replace(result, "<redacted_email>");

            return result;
        }

        private static bool HasSecretKeyword(string text)
        {
            return text.IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("pass", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("pwd", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("authorization", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MayContainIpv4(string text)
        {
            int dots = 0;
            bool hasDigit = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '.') dots++;
                else if (c >= '0' && c <= '9') hasDigit = true;
                if (dots >= 3 && hasDigit) return true;
            }
            return false;
        }

        private static string ReplaceOrdinalIgnoreCase(string source, string oldValue, string newValue)
        {
            int index = source.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return source;
            var sb = new System.Text.StringBuilder(source.Length);
            int start = 0;
            while (index >= 0)
            {
                sb.Append(source, start, index - start);
                sb.Append(newValue);
                start = index + oldValue.Length;
                index = source.IndexOf(oldValue, start, StringComparison.OrdinalIgnoreCase);
            }
            sb.Append(source, start, source.Length - start);
            return sb.ToString();
        }
    }
}
