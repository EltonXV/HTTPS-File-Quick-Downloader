using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaiduQuickDownloader;

public sealed record DirectDownloadProgress(long Completed, long? Total);

public sealed partial class DirectDownloadService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _allowLocalHttp;
    private readonly TimeSpan _idleTimeout;

    public DirectDownloadService(bool allowLocalHttp = false, TimeSpan? idleTimeout = null)
    {
        _allowLocalHttp = allowLocalHttp;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        if (_idleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task DownloadAsync(Uri url, string destination, string? expectedSha256, IProgress<DirectDownloadProgress>? progress,
        CancellationToken ct, int segments = 1)
    {
        if (segments is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(segments));
        ValidateUrl(url);
        if (expectedSha256 is not null && (expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit)))
            throw new ArgumentException("SHA-256 应为 64 位十六进制字符。");
        if (File.Exists(destination)) throw new IOException("目标文件已存在，请改用其他文件名。");
        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(directory)) throw new ArgumentException("请选择有效的保存目录。");
        Directory.CreateDirectory(directory);
        var part = destination + ".part";
        var statePath = destination + ".part.json";
        var segmentDirectory = destination + ".parts";
        var state = await ReadStateAsync(statePath, ct);
        if (File.Exists(part) && state is null)
            throw new IOException("发现无法确认来源的 .part 文件，请先将其移走。");
        var urlHash = HashUrl(url);
        if (state is not null && state.UrlHash != urlHash && state.Url != url.AbsoluteUri)
            throw new IOException("现有 .part 文件属于其他链接，请改用文件名或移走旧文件。");
        if (state?.Url is not null)
        {
            state = state with { UrlHash = urlHash, Url = null };
            await SaveStateAsync(statePath, state, ct);
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                state = await ReadStateAsync(statePath, ct);
                var completePart = state?.Total is long expected && File.Exists(part) && new FileInfo(part).Length == expected;
                var unchanged = completePart && await IsUnchangedAsync(url, state!, ct);
                if (!unchanged)
                {
                    var segmented = !File.Exists(part) && (segments > 1 || Directory.Exists(segmentDirectory)) &&
                        await TryTransferSegmentedAsync(url, part, statePath, segmentDirectory, progress, ct, segments);
                    if (!segmented)
                        await TransferOnceAsync(url, part, statePath, progress, ct, forceRestart: completePart);
                }
                if (expectedSha256 is not null)
                {
                    await using var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read,
                        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
                    if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        await input.DisposeAsync();
                        File.Delete(part);
                        File.Delete(statePath);
                        if (Directory.Exists(segmentDirectory)) DeleteSegmentDirectory(segmentDirectory);
                        throw new IOException("SHA-256 校验失败，已移除错误的临时文件；可重新下载。");
                    }
                }
                File.Move(part, destination);
                File.Delete(statePath);
                if (Directory.Exists(segmentDirectory))
                {
                    try { DeleteSegmentDirectory(segmentDirectory); }
                    catch (IOException) { /* The completed target is valid; stale segments can be removed later. */ }
                    catch (UnauthorizedAccessException) { /* Do not report a completed download as failed. */ }
                }
                return;
            }
            catch (Exception ex) when (attempt < 3 && ex is HttpRequestException or HttpIOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
        }
    }

    private async Task TransferOnceAsync(Uri url, string part, string statePath,
        IProgress<DirectDownloadProgress>? progress, CancellationToken ct, bool forceRestart = false)
    {
        var state = await ReadStateAsync(statePath, ct);
        var offset = !forceRestart && File.Exists(part) ? new FileInfo(part).Length : 0;
        if (offset > 0 && state is null) throw new IOException("续传记录缺失，请移走 .part 文件。");
        if (state?.Total is long priorTotal && offset > priorTotal)
            throw new IOException("现有 .part 文件超过记录的文件大小，请移走它。");

        var validator = state?.StrongEtag is { } etag
            ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(etag))
            : state?.LastModified is { } modified
                ? new RangeConditionHeaderValue(DateTimeOffset.Parse(modified))
                : null;
        var resume = offset > 0 && validator is not null;
        using var response = await SendWithRedirectsAsync(url, resume ? offset : null, validator, ct);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException($"服务器返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType?.Equals("text/html", StringComparison.OrdinalIgnoreCase) == true)
            throw new IOException("链接返回了网页，而不是文件；请使用可直接下载的 HTTPS 链接。");

        long? total;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (!resume || range?.From != offset || range.Length is null || range.To != range.Length - 1 ||
                (response.Content.Headers.ContentLength is long bodyLength && bodyLength != range.Length - offset) ||
                (state?.Total is long expected && range.Length != expected) ||
                (state?.StrongEtag is { } oldEtag && response.Headers.ETag?.ToString() != oldEtag) ||
                (state?.LastModified is { } oldModified &&
                 response.Content.Headers.LastModified?.ToString("R") != oldModified))
                throw new IOException("服务器返回的续传范围或文件身份不匹配，已停止写入。");
            total = range.Length;
        }
        else
        {
            offset = 0; // No validator, or server ignored If-Range: start from byte zero.
            total = response.Content.Headers.ContentLength;
        }

        var newState = new PartialState(HashUrl(url), null, total,
            response.Headers.ETag is { IsWeak: false } strong ? strong.ToString() : null,
            response.Content.Headers.LastModified?.ToString("R"));
        await using var output = new FileStream(part, offset == 0 ? FileMode.Create : FileMode.Open,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        output.Position = offset;
        await SaveStateAsync(statePath, newState, ct);
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[128 * 1024];
        var completed = offset;
        progress?.Report(new DirectDownloadProgress(completed, total));
        while (true)
        {
            int read;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(_idleTimeout);
                try { read = await input.ReadAsync(buffer, idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new HttpRequestException("下载连接长时间没有收到数据，可重试。"); }
            }
            if (read == 0) break;
            if (total is long size && completed + read > size)
                throw new IOException("服务器返回的数据超过声明的文件大小，已停止写入。");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            completed += read;
            progress?.Report(new DirectDownloadProgress(completed, total));
        }
        await output.FlushAsync(ct);
        if (total is long length && completed != length)
            throw new HttpIOException(HttpRequestError.ResponseEnded, "下载数据不完整，可重新开始以续传。");
    }

    private static async Task<PartialState?> ReadStateAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? JsonSerializer.Deserialize<PartialState>(await File.ReadAllTextAsync(path, ct)) : null;

    private static async Task SaveStateAsync(string path, PartialState state, CancellationToken ct)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        }), ct);
        File.Move(temporary, path, true);
    }

    private static string HashUrl(Uri url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));

    private async Task<bool> IsUnchangedAsync(Uri url, PartialState state, CancellationToken ct)
    {
        if (state.StrongEtag is null && state.LastModified is null) return false;
        using var response = await SendWithRedirectsAsync(url, null, null, ct, state);
        if (response.StatusCode == HttpStatusCode.NotModified) return true;
        if (response.StatusCode == HttpStatusCode.OK) return false;
        throw new HttpRequestException($"文件重新验证时服务器返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(Uri url, long? offset,
        RangeConditionHeaderValue? validator, CancellationToken ct, PartialState? conditional = null, long? end = null)
    {
        for (var hop = 0; hop <= 5; hop++)
        {
            ValidateUrl(url);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset is long start)
            {
                request.Headers.Range = new RangeHeaderValue(start, end);
                request.Headers.IfRange = validator;
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            }
            if (conditional?.StrongEtag is { } etag)
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
            else if (conditional?.LastModified is { } modified)
                request.Headers.IfModifiedSince = DateTimeOffset.Parse(modified);
            HttpResponseMessage response;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(_idleTimeout);
                try { response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new HttpRequestException("下载服务器长时间没有响应，可重试。"); }
            }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new HttpRequestException("服务器重定向时没有提供目标地址。");
            url = location.IsAbsoluteUri ? location : new Uri(url, location);
        }
        throw new HttpRequestException("服务器重定向次数过多。");
    }

    private void ValidateUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || !string.IsNullOrEmpty(url.UserInfo) ||
            (url.Scheme != Uri.UriSchemeHttps &&
             !(_allowLocalHttp && url.Scheme == Uri.UriSchemeHttp && IPAddress.TryParse(url.Host, out var ip) && IPAddress.IsLoopback(ip))))
            throw new ArgumentException("请输入不含账号信息的 HTTPS 直链。");
    }

    private sealed record PartialState(string? UrlHash, string? Url, long? Total, string? StrongEtag, string? LastModified);

    public void Dispose() => _http.Dispose();
}
