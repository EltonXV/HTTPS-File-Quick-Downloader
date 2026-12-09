using System.Net;
using System.Text.Json;

namespace BaiduQuickDownloader;

public sealed class BaiduApiClient : IDownloadSource, IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string _appKey = "";
    private string _secretKey = "";
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt;

    public bool IsAuthenticated => !string.IsNullOrEmpty(_accessToken);

    public void SetApplication(string appKey, string secretKey)
    {
        if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(secretKey))
            throw new ArgumentException("请填写开放平台应用的 AppKey 和 SecretKey。");
        _appKey = appKey.Trim();
        _secretKey = secretKey.Trim();
        _accessToken = null;
        _refreshToken = null;
    }

    public async Task<DeviceCode> BeginLoginAsync(CancellationToken cancellationToken)
    {
        var url = OAuthUrl("device/code", new Dictionary<string, string>
        {
            ["response_type"] = "device_code", ["openapi"] = "xpansdk",
            ["client_id"] = _appKey, ["scope"] = "basic,netdisk"
        });
        using var json = await GetJsonAsync(url, cancellationToken);
        var root = json.RootElement;
        CheckOAuthError(root);
        return new DeviceCode(
            RequiredString(root, "device_code"), RequiredString(root, "user_code"),
            GetString(root, "verification_url") ?? GetString(root, "verification_uri")
                ?? throw new BaiduApiException("授权接口没有返回验证地址。"),
            GetInt(root, "expires_in", 300), Math.Max(3, GetInt(root, "interval", 5)));
    }

    public async Task WaitForLoginAsync(DeviceCode device, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(device.ExpiresIn);
        var interval = device.Interval;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken);
            var url = OAuthUrl("token", new Dictionary<string, string>
            {
                ["grant_type"] = "device_token", ["openapi"] = "xpansdk",
                ["code"] = device.Code, ["client_id"] = _appKey, ["client_secret"] = _secretKey
            });
            using var json = await GetJsonAsync(url, cancellationToken);
            var root = json.RootElement;
            var error = GetString(root, "error");
            if (error is "authorization_pending" or "authorization_waiting") continue;
            if (error is "slow_down") { interval += 5; continue; }
            CheckOAuthError(root);
            SetToken(root);
            return;
        }
        throw new BaiduApiException("授权码已过期，请重新授权。");
    }

    public async Task<IReadOnlyList<RemoteFile>> ListDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        var result = new List<RemoteFile>();
        const int pageSize = 1000;
        for (var start = 0; ; start += pageSize)
        {
            var root = await GetPanJsonAsync("/rest/2.0/xpan/file", new Dictionary<string, string>
            {
                ["method"] = "list", ["dir"] = directory, ["start"] = start.ToString(),
                ["limit"] = pageSize.ToString()
            }, cancellationToken);
            if (!root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new BaiduApiException("文件列表响应格式不正确。");
            var count = 0;
            foreach (var entry in list.EnumerateArray())
            {
                count++;
                result.Add(new RemoteFile(
                    GetLong(entry, "fs_id"), RequiredString(entry, "path"),
                    RequiredString(entry, "server_filename"), GetLong(entry, "size"),
                    GetInt(entry, "isdir") == 1, GetString(entry, "md5")));
            }
            if (count < pageSize) return result;
            if (start > 1_000_000) throw new BaiduApiException("目录文件过多，已停止继续读取。");
        }
    }

    public async Task<FileMeta> GetMetaAsync(long fsId, CancellationToken cancellationToken)
    {
        var root = await GetPanJsonAsync("/rest/2.0/xpan/multimedia", new Dictionary<string, string>
        {
            ["method"] = "filemetas", ["dlink"] = "1", ["fsids"] = $"[{fsId}]"
        }, cancellationToken);
        if (!root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new BaiduApiException("未找到文件或下载链接。");
        var file = list[0];
        return new FileMeta(GetLong(file, "fs_id"), GetString(file, "filename") ?? "download",
            GetLong(file, "size"), GetString(file, "md5"), RequiredString(file, "dlink"));
    }

    public async Task<Uri> GetDownloadUriAsync(string dlink, CancellationToken cancellationToken)
    {
        await EnsureTokenAsync(cancellationToken);
        if (!Uri.TryCreate(dlink, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new BaiduApiException("下载接口返回了无效地址。");
        if (uri.Query.Contains("access_token=", StringComparison.OrdinalIgnoreCase)) return uri;
        var builder = new UriBuilder(uri);
        builder.Query = uri.Query.TrimStart('?') + (string.IsNullOrEmpty(uri.Query) ? "" : "&")
            + "access_token=" + Uri.EscapeDataString(_accessToken!);
        return builder.Uri;
    }

    private async Task<JsonElement> GetPanJsonAsync(string path, Dictionary<string, string> parameters, CancellationToken ct)
    {
        await EnsureTokenAsync(ct);
        parameters["access_token"] = _accessToken!;
        using var json = await GetJsonAsync("https://pan.baidu.com" + path + "?" + Query(parameters), ct);
        var root = json.RootElement;
        var errno = GetInt(root, "errno");
        if (errno != 0)
            throw new BaiduApiException(errno switch
            {
                20016 or 20017 => "授权已失效，请重新登录。",
                31034 => "请求过于频繁，请稍后重试。",
                -6 => "当前账号或应用没有访问该文件的权限。",
                _ => $"百度网盘接口返回错误码 {errno}。"
            }, errno);
        return root.Clone();
    }

    private async Task EnsureTokenAsync(CancellationToken ct)
    {
        if (_accessToken is null) throw new BaiduApiException("请先完成百度网盘授权。");
        if (DateTimeOffset.UtcNow < _expiresAt.AddMinutes(-2)) return;
        await _refreshGate.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow < _expiresAt.AddMinutes(-2)) return;
            if (string.IsNullOrEmpty(_refreshToken)) throw new BaiduApiException("授权已过期，请重新登录。");
            var url = OAuthUrl("token", new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["openapi"] = "xpansdk",
                ["refresh_token"] = _refreshToken, ["client_id"] = _appKey, ["client_secret"] = _secretKey
            });
            using var json = await GetJsonAsync(url, ct);
            CheckOAuthError(json.RootElement);
            SetToken(json.RootElement);
        }
        finally { _refreshGate.Release(); }
    }

    private void SetToken(JsonElement root)
    {
        _accessToken = RequiredString(root, "access_token");
        _refreshToken = GetString(root, "refresh_token");
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(GetInt(root, "expires_in", 3600));
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new BaiduApiException("请求过于频繁，请稍后重试。", 31034);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!response.IsSuccessStatusCode && GetString(json.RootElement, "error") is null)
            {
                json.Dispose();
                throw new BaiduApiException($"百度网盘接口返回 HTTP {(int)response.StatusCode}。");
            }
            return json;
        }
        catch (HttpRequestException) { throw new BaiduApiException("连接百度网盘失败，请检查网络连接。"); }
        catch (JsonException) { throw new BaiduApiException("百度网盘接口返回了无法解析的数据。"); }
    }

    private static void CheckOAuthError(JsonElement root)
    {
        var error = GetString(root, "error");
        if (error is not null) throw new BaiduApiException("百度授权失败：" + error);
    }

    private static string OAuthUrl(string operation, Dictionary<string, string> parameters) =>
        "https://openapi.baidu.com/oauth/2.0/" + operation + "?" + Query(parameters);

    private static string Query(Dictionary<string, string> parameters) => string.Join("&",
        parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    private static string? GetString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string RequiredString(JsonElement value, string key) =>
        GetString(value, key) ?? throw new BaiduApiException($"百度网盘接口缺少 {key} 字段。");

    private static int GetInt(JsonElement value, string key, int fallback = 0) =>
        value.TryGetProperty(key, out var item) && item.TryGetInt32(out var number) ? number : fallback;

    private static long GetLong(JsonElement value, string key) =>
        value.TryGetProperty(key, out var item) && item.TryGetInt64(out var number) ? number : 0;

    public void Dispose()
    {
        _http.Dispose();
        _refreshGate.Dispose();
    }
}
