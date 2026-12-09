using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BaiduQuickDownloader;

public sealed partial class DirectDownloadService
{
    private const long MinimumSegmentedSize = 8L * 1024 * 1024;

    private sealed record SegmentManifest(string UrlHash, long Total, string StrongEtag, int Count);
    private sealed class RangeIgnoredException : Exception;

    private async Task<bool> TryTransferSegmentedAsync(Uri url, string part, string statePath, string segmentDirectory,
        IProgress<DirectDownloadProgress>? progress, CancellationToken ct, int requestedSegments)
    {
        var manifestPath = Path.Combine(segmentDirectory, "manifest.json");
        var existing = Directory.Exists(segmentDirectory);
        SegmentManifest? previous = null;
        if (existing)
        {
            if (new DirectoryInfo(segmentDirectory).Attributes.HasFlag(FileAttributes.ReparsePoint) || !File.Exists(manifestPath))
                throw new IOException("分段续传记录缺失或目录不可验证，请移走 .parts 文件夹后重试。");
            previous = JsonSerializer.Deserialize<SegmentManifest>(await File.ReadAllTextAsync(manifestPath, ct))
                ?? throw new IOException("分段续传记录无效，请移走 .parts 文件夹后重试。");
            if (previous.UrlHash != HashUrl(url) || previous.Count is < 2 or > 4)
                throw new IOException("分段续传记录不属于当前链接，已停止写入。");
        }

        using var probe = await SendWithRedirectsAsync(url, 0, null, ct, end: 0);
        if (probe.StatusCode == HttpStatusCode.OK)
        {
            if (existing) DeleteSegmentDirectory(segmentDirectory);
            return false;
        }
        if (probe.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"分段探测时服务器返回 HTTP {(int)probe.StatusCode}。", null, probe.StatusCode);
        if (probe.Content.Headers.ContentType?.MediaType?.Equals("text/html", StringComparison.OrdinalIgnoreCase) == true)
            throw new IOException("链接返回了网页，而不是文件；请使用可直接下载的 HTTPS 链接。");
        var range = probe.Content.Headers.ContentRange;
        if (range?.From != 0 || range.To != 0 || range.Length is not long total || total < 1 ||
            probe.Content.Headers.ContentLength is not 1)
            throw new IOException("服务器返回了无效的分段探测范围。");
        var etag = probe.Headers.ETag is { IsWeak: false } strong ? strong.ToString() : null;
        if (etag is null)
        {
            if (existing) throw new IOException("服务器不再提供强 ETag，无法确认分段文件身份。");
            return false;
        }
        if (!existing && (total < MinimumSegmentedSize || total < requestedSegments)) return false;

        SegmentManifest manifest;
        if (existing)
        {
            manifest = previous!;
            if (manifest.Total != total || manifest.StrongEtag != etag)
                throw new IOException("分段续传记录与当前文件身份不匹配，已停止写入。");
        }
        else
        {
            manifest = new SegmentManifest(HashUrl(url), total, etag, requestedSegments);
            Directory.CreateDirectory(segmentDirectory);
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest), ct);
        }

        var completed = 0L;
        var pending = new List<(int Index, long Start, long End)>();
        for (var index = 0; index < manifest.Count; index++)
        {
            var start = total * index / manifest.Count;
            var end = total * (index + 1) / manifest.Count - 1;
            var path = Path.Combine(segmentDirectory, $"{index}.bin");
            if (File.Exists(path) && new FileInfo(path).Length == end - start + 1)
                completed += end - start + 1;
            else
                pending.Add((index, start, end));
        }
        progress?.Report(new DirectDownloadProgress(completed, total));
        try
        {
            var tasks = pending.Select(segment => DownloadSegmentAsync(url, segmentDirectory, manifest,
                segment.Index, segment.Start, segment.End,
                bytes => progress?.Report(new DirectDownloadProgress(Interlocked.Add(ref completed, bytes), total)), ct));
            await Task.WhenAll(tasks);
        }
        catch (RangeIgnoredException)
        {
            DeleteSegmentDirectory(segmentDirectory);
            return false;
        }

        var assemble = part + ".assemble";
        await using (var output = new FileStream(assemble, FileMode.Create, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous))
        {
            for (var index = 0; index < manifest.Count; index++)
            {
                var path = Path.Combine(segmentDirectory, $"{index}.bin");
                var expectedLength = total * (index + 1) / manifest.Count - total * index / manifest.Count;
                if (!File.Exists(path) || new FileInfo(path).Length != expectedLength)
                    throw new IOException("分段文件缺失或长度不正确，已停止合并。");
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await input.CopyToAsync(output, ct);
            }
            await output.FlushAsync(ct);
            if (output.Length != total) throw new IOException("合并后的文件长度不正确。");
        }
        await SaveStateAsync(statePath, new PartialState(manifest.UrlHash, null, total, etag, null), ct);
        File.Move(assemble, part, true);
        return true;
    }

    private async Task DownloadSegmentAsync(Uri url, string directory, SegmentManifest manifest, int index,
        long start, long end, Action<int> onBytes, CancellationToken ct)
    {
        var validator = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(manifest.StrongEtag));
        using var response = await SendWithRedirectsAsync(url, start, validator, ct, end: end);
        if (response.StatusCode == HttpStatusCode.OK) throw new RangeIgnoredException();
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"分段下载时服务器返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
        var range = response.Content.Headers.ContentRange;
        var length = end - start + 1;
        if (range?.From != start || range.To != end || range.Length != manifest.Total ||
            response.Content.Headers.ContentLength is long declared && declared != length ||
            response.Headers.ETag?.ToString() != manifest.StrongEtag)
            throw new IOException("服务器返回的分段范围或文件身份不匹配，已停止写入。");

        var temporary = Path.Combine(directory, $"{index}.tmp");
        var destination = Path.Combine(directory, $"{index}.bin");
        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous))
        await using (var input = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[128 * 1024];
            long received = 0;
            while (true)
            {
                int read;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(_idleTimeout);
                    try { read = await input.ReadAsync(buffer, idle.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    { throw new HttpRequestException("分段下载连接长时间没有收到数据，可重试。"); }
                }
                if (read == 0) break;
                if (received + read > length) throw new IOException("服务器返回的数据超过分段长度。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                onBytes(read);
            }
            await output.FlushAsync(ct);
            if (received != length)
                throw new HttpIOException(HttpRequestError.ResponseEnded, "分段下载数据不完整，可重试。");
        }
        File.Move(temporary, destination, true);
    }

    private static void DeleteSegmentDirectory(string directory)
    {
        if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("分段目录不可验证，已停止清理。");
        for (var index = 0; index < 4; index++)
        {
            File.Delete(Path.Combine(directory, $"{index}.bin"));
            File.Delete(Path.Combine(directory, $"{index}.tmp"));
        }
        File.Delete(Path.Combine(directory, "manifest.json"));
        Directory.Delete(directory);
    }
}
