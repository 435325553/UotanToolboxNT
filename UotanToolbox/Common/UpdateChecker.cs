using System;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace UotanToolbox.Common;

/// <summary>从本项目 GitHub Release 取到的版本信息。</summary>
internal sealed class UpdateReleaseInfo
{
    public string Version { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string Url { get; init; } = UpdateChecker.ReleasesPage;

    public bool IsNewerThanCurrent => UpdateChecker.IsNewerVersion(Version, Global.currentVersion);
}

/// <summary>
/// 更新检查：数据源为本项目自己的 GitHub Release，
/// 且只有远端版本严格大于本地版本才算「有新版本」（原实现只比较字符串是否相等，会把更低版本也当成更新）。
/// </summary>
internal static class UpdateChecker
{
    public const string LatestReleaseApi = "https://api.github.com/repos/435325553/UotanToolboxNT/releases/latest";

    public const string ReleasesPage = "https://github.com/435325553/UotanToolboxNT/releases";

    public static async Task<UpdateReleaseInfo?> GetLatestAsync()
    {
        using HttpClient client = new()
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("UotanToolboxNT-UpdateChecker");

        using HttpResponseMessage response = await client.GetAsync(LatestReleaseApi);
        _ = response.EnsureSuccessStatusCode();
        string responseBody = await response.Content.ReadAsStringAsync();

        dynamic? body = JsonConvert.DeserializeObject<dynamic>(responseBody);
        if (body == null)
        {
            return null;
        }

        return new UpdateReleaseInfo
        {
            Version = (string?)body.tag_name ?? string.Empty,
            Body = body.body == null ? string.Empty : (string)body.body,
            Url = (string?)body.html_url ?? ReleasesPage
        };
    }

    /// <summary>远端的 tag 与本地版本比较，支持 v3.7.6 / 3.7.6 / 3.8.0-beta1 这类写法。</summary>
    public static bool IsNewerVersion(string? remoteVersion, string? localVersion)
    {
        Version? remote = ParseVersion(remoteVersion);
        Version? local = ParseVersion(localVersion);
        return remote != null && local != null && remote > local;
    }

    private static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string text = value.Trim().TrimStart('v', 'V');
        int cut = text.IndexOfAny(['-', '+', ' ', '\r', '\n']);
        if (cut >= 0)
        {
            text = text[..cut];
        }
        return Version.TryParse(text, out Version? version) ? version : null;
    }
}
