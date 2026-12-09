using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BaiduQuickDownloader;

public sealed class DownloadService : IDisposable
{
    private readonly IDownloadSource _api;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public DownloadService(IDownloadSource api) => _api = api;

    public async Task DownloadAsync(RemoteFile file, string destination, IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (file.IsDirectory) throw new ArgumentException("不能把目录作为单个文件下载。");
        if (File.Exists(destination)) throw new IOException("目标文件已存在，请选择其他位置或先移走旧文件。");
        Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? throw new ArgumentException("无效保存路径。"));
        var part = destination + ".part";
        var statePath = destination + ".part.json";

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var meta = await _api.GetMetaAsync(file.FsId, cancellationToken);
                if (meta.FsId != file.FsId || meta.Size != file.Size ||
                    (!string.IsNullOrEmpty(file.Md5) && !string.IsNullOrEmpty(meta.Md5)
                     && !file.Md5.Equals(meta.Md5, StringComparison.OrdinalIgnoreCase)))
                    throw new BaiduApiException("网盘中的文件已变化，请重新读取文件列表。");

                var expected = new PartialState(file.FsId, meta.Size, meta.Md5);
                if (File.Exists(part))
                {
                    if (!File.Exists(statePath)) throw new IOException("发现无法确认来源的 .part 文件，请先将其移走。");
                    var existing = JsonSerializer.Deserialize<PartialState>(await File.ReadAllTextAsync(statePath, cancellationToken));
                    if (existing != expected) throw new IOException("现有 .part 文件属于其他版本，请先将其移走。");
                }
                else
                {
                    await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(expected), cancellationToken);
                }

                if (meta.Size == 0 && !File.Exists(part))
                    await File.WriteAllBytesAsync(part, [], cancellationToken);

                var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (offset > meta.Size) throw new IOException("现有 .part 文件比远端文件大，请先将其移走。");
                if (offset < meta.Size)
                {
                    await TransferAsync(meta, part, offset, file.Name, progress, cancellationToken);
                }
                if (new FileInfo(part).Length != meta.Size)
                    throw new IOException("下载长度不完整，将尝试从已完成位置继续。");

                if (!string.IsNullOrEmpty(meta.Md5) && meta.Md5.Length == 32)
                {
                    await using var stream = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read,
                        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var md5 = Convert.ToHexString(await MD5.HashDataAsync(stream, cancellationToken));
                    if (!md5.Equals(meta.Md5, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("文件校验失败，已保留 .part 文件供检查。");
                }
                File.Move(part, destination);
                File.Delete(statePath);
                progress?.Report(new DownloadProgress(file.Name, meta.Size, meta.Size));
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (attempt < 3 && IsRetryable(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken);
            }
            catch (HttpRequestException) { throw new BaiduApiException("连接下载服务器失败，请检查网络后重试。"); }
        }
    }

    private async Task TransferAsync(FileMeta meta, string part, long offset, string name,
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var uri = await _api.GetDownloadUriAsync(meta.DownloadUrl, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("pan.baidu.com");
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new BaiduApiException("下载链接或授权已失效，请重新登录后重试。", (int)response.StatusCode);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new BaiduApiException("下载请求过于频繁，稍后重试。", 429);
        if (!response.IsSuccessStatusCode)
            throw new BaiduApiException($"下载服务器返回 HTTP {(int)response.StatusCode}。");

        if (offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.From != offset || range.Length != meta.Size)
                throw new BaiduApiException("下载服务器返回了错误的 Content-Range，已停止写入。");
        }
        else if (offset > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            offset = 0; // Server ignored Range; restart safely from byte zero.
        }
        else if (offset > 0)
        {
            throw new BaiduApiException("下载服务器不支持当前续传请求。");
        }

        await using var output = new FileStream(part, offset == 0 ? FileMode.Create : FileMode.Open,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        if (offset > 0) output.Position = offset;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[128 * 1024];
        var completed = offset;
        progress?.Report(new DownloadProgress(name, completed, meta.Size));
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (completed + read > meta.Size) throw new BaiduApiException("服务器返回的数据超过文件大小，已停止写入。");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            completed += read;
            progress?.Report(new DownloadProgress(name, completed, meta.Size));
        }
        await output.FlushAsync(ct);
    }

    private static bool IsRetryable(Exception ex) => ex switch
    {
        HttpRequestException => true,
        HttpIOException => true,
        IOException io when (io.HResult & 0xFFFF) != 112 && io.Message.Contains("下载长度不完整") => true,
        BaiduApiException { ErrorCode: 429 or 31034 or 403 } => true,
        _ => false
    };

    internal sealed record PartialState(long FsId, long Size, string? Md5);

    public void Dispose() => _http.Dispose();
}
