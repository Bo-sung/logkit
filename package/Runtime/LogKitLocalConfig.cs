using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace LogKit
{
    [Serializable]
    public sealed class LogKitLocalConfig
    {
        public string serverUrl = string.Empty;
        public string apiKey = string.Empty;
        public bool uploadInEditor = true;
        public string releaseBackend = string.Empty;
        public string posthogHost = PostHogClient.DefaultHost;
        public string posthogApiKey = string.Empty;
        public int localRetentionDays = 7;
        public int localMaxSizeMegabytes = 100;

        public static string GetFilePath() =>
            Path.Combine(Directory.GetParent(Application.dataPath).FullName, "UserSettings", "LogKitLocal.json");

        public static LogKitLocalConfig Load()
        {
            try
            {
                using (var stream = new FileStream(GetFilePath(), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string json = reader.ReadToEnd().Trim();
                    if (!json.StartsWith("{", StringComparison.Ordinal) || !json.EndsWith("}", StringComparison.Ordinal))
                        return null;
                    var config = new LogKitLocalConfig();
                    JsonUtility.FromJsonOverwrite(json, config);
                    return config;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void Save(LogKitLocalConfig config)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            string path = GetFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonUtility.ToJson(config, true), new UTF8Encoding(false));
                if (!File.Exists(path))
                {
                    try
                    {
                        File.Move(temp, path);
                        return;
                    }
                    catch (IOException) when (File.Exists(path)) { }
                }
                File.Replace(temp, path, null);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        public static void Delete()
        {
            try { File.Delete(GetFilePath()); }
            catch (DirectoryNotFoundException) { }
        }

        public static bool TryParseHandoffText(string text, out string serverUrl, out string uploadKey)
        {
            serverUrl = uploadKey = string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string fallbackUrl = string.Empty;
            using (var lines = new StringReader(text))
            {
                string line;
                while ((line = lines.ReadLine()) != null)
                {
                    line = line.Trim().TrimStart('\uFEFF');
                    if (line.StartsWith("#", StringComparison.Ordinal))
                        continue;
                    int equals = line.IndexOf('=');
                    if (equals >= 0)
                    {
                        string name = line.Substring(0, equals).Trim();
                        string value = line.Substring(equals + 1).Trim();
                        if (name == "UPLOAD_KEY") uploadKey = value;
                        if ((name == "INGEST_URL" || name == "LOGKIT_SERVER_URL") && IsHttpUrl(value))
                            serverUrl = value;
                    }
                    if (fallbackUrl.Length == 0)
                    {
                        Match url = Regex.Match(line, @"https?://[^\s<>""']+/api/logs/?(?=$|[\s<>""'])", RegexOptions.IgnoreCase);
                        if (url.Success && IsHttpUrl(url.Value))
                            fallbackUrl = url.Value;
                    }
                }
            }
            if (serverUrl.Length == 0) serverUrl = fallbackUrl;
            return serverUrl.Length > 0 && uploadKey.Length > 0;
        }

        private static bool IsHttpUrl(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out Uri uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Length > 0;
    }
}
