using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BaiduQuickDownloader;

var own = BaiduLinkParser.Parse("https://pan.baidu.com/disk/main#/index?category=all&path=%2Fdemo%2Ffiles");
Check(own.Kind == LinkKind.OwnDrive && own.Path == "/demo/files", "own link path");
var share = BaiduLinkParser.Parse("链接：https://pan.baidu.com/s/1abc 提取码：a1b2");
Check(share.Kind == LinkKind.Share && share.ExtractionCode == "a1b2", "share link code");
var shareWithQuery = BaiduLinkParser.Parse("https://pan.baidu.com/s/1abc?pwd=2b3c");
Check(shareWithQuery.ExtractionCode == "2b3c", "share link query code");

await RunDownloadCaseAsync(ignoreRange: false, badRange: false);
await RunDownloadCaseAsync(ignoreRange: true, badRange: false);
await RunDownloadCaseAsync(ignoreRange: false, badRange: true);
await RunEmptyFileCaseAsync();
await RunDirectCaseAsync("fresh");
await RunDirectCaseAsync("resume");
await RunDirectCaseAsync("ignored-range");
await RunDirectCaseAsync("bad-range");
await RunDirectCaseAsync("bad-end");
await RunDirectCaseAsync("html");
await RunDirectCaseAsync("bad-hash");
await RunDirectRedirectCaseAsync();
await RunStaleCompletePartCaseAsync();
await RunIdleTimeoutCaseAsync();
await RunSegmentedCaseAsync("success");
await RunSegmentedCaseAsync("fallback");
await RunSegmentedCaseAsync("segment-ignored");
await RunSegmentedCaseAsync("bad-range");
await RunSegmentedCaseAsync("bad-hash");
await RunSegmentedCaseAsync("resume");
await RunSegmentedCaseAsync("changed-etag");
Console.WriteLine("Smoke checks passed: parser, Baidu engine, direct download, segmented download, resume validation, URL redaction, stale complete part, idle timeout, HTML rejection, SHA-256, redirect.");

static async Task RunSegmentedCaseAsync(string mode)
{
    Console.WriteLine("Segmented test: " + mode);
    const int size = 8 * 1024 * 1024;
    var bytes = Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var url = new Uri($"http://127.0.0.1:{port}/segments.bin");
    var folder = Path.Combine(Path.GetTempPath(), "segmented-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "segments.bin");
    if (mode is "resume" or "changed-etag")
    {
        var segmentDirectory = target + ".parts";
        Directory.CreateDirectory(segmentDirectory);
        await File.WriteAllTextAsync(Path.Combine(segmentDirectory, "manifest.json"), JsonSerializer.Serialize(new
        {
            UrlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri))),
            Total = (long)size, StrongEtag = "\"v1\"", Count = 2
        }));
        await File.WriteAllBytesAsync(Path.Combine(segmentDirectory, "0.bin"), bytes[..(size / 2)]);
    }
    var requestCount = mode switch
    {
        "fallback" or "resume" => 2,
        "changed-etag" => 1,
        "segment-ignored" => 4,
        _ => 3
    };
    var bothSegmentsArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var segmentRequests = 0;
    var server = Task.Run(async () =>
    {
        var handlers = new List<Task>();
        for (var i = 0; i < requestCount; i++)
        {
            var context = await listener.GetContextAsync();
            handlers.Add(Task.Run(async () =>
            {
                var requested = context.Request.Headers["Range"];
                context.Response.Headers.Add("ETag", mode == "changed-etag" ? "\"v2\"" : "\"v1\"");
                if (requested == "bytes=0-0")
                {
                    context.Response.StatusCode = mode == "fallback" ? 200 : 206;
                    if (mode != "fallback") context.Response.Headers.Add("Content-Range", $"bytes 0-0/{size}");
                    context.Response.ContentLength64 = mode == "fallback" ? 0 : 1;
                    if (mode != "fallback") await context.Response.OutputStream.WriteAsync(bytes.AsMemory(0, 1));
                }
                else if (requested is null)
                {
                    Check(mode is "fallback" or "segment-ignored", "segmented fallback request");
                    context.Response.StatusCode = 200;
                    context.Response.ContentLength64 = size;
                    await context.Response.OutputStream.WriteAsync(bytes);
                }
                else
                {
                    if (mode == "success" && Interlocked.Increment(ref segmentRequests) == 2)
                        bothSegmentsArrived.TrySetResult();
                    if (mode == "success") await bothSegmentsArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(context.Request.Headers["If-Range"] == "\"v1\"", "segmented If-Range");
                    var first = requested == $"bytes=0-{size / 2 - 1}";
                    var second = requested == $"bytes={size / 2}-{size - 1}";
                    Check(first || second, "segmented requested range");
                    Check(mode != "resume" || second, "segmented completed piece reused");
                    var from = first ? 0 : size / 2;
                    var to = first ? size / 2 - 1 : size - 1;
                    context.Response.StatusCode = mode == "segment-ignored" ? 200 : 206;
                    if (mode != "segment-ignored") context.Response.Headers.Add("Content-Range", mode == "bad-range"
                        ? $"bytes {from + 1}-{to}/{size}" : $"bytes {from}-{to}/{size}");
                    context.Response.ContentLength64 = mode is "bad-range" or "segment-ignored" ? 0 : to - from + 1;
                    if (mode is not ("bad-range" or "segment-ignored"))
                        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(from, to - from + 1));
                }
                context.Response.Close();
            }));
        }
        await Task.WhenAll(handlers);
    });
    try
    {
        using var downloader = new DirectDownloadService(allowLocalHttp: true);
        if (mode is "bad-range" or "bad-hash" or "changed-etag")
        {
            try
            {
                await downloader.DownloadAsync(url, target, mode == "bad-hash" ? new string('0', 64) : null,
                        null, CancellationToken.None, segments: 2)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                throw new Exception("bad segmented range accepted");
            }
            catch (IOException)
            {
                Check(!File.Exists(target), "bad segmented response not published");
                if (mode == "changed-etag") Check(Directory.Exists(target + ".parts"), "changed identity keeps segments");
                if (mode == "bad-hash") Check(!Directory.Exists(target + ".parts"), "bad hash removes segments");
            }
        }
        else
        {
            await downloader.DownloadAsync(url, target, Convert.ToHexString(SHA256.HashData(bytes)), null,
                CancellationToken.None, segments: 2).WaitAsync(TimeSpan.FromSeconds(20));
            Check((await File.ReadAllBytesAsync(target)).SequenceEqual(bytes), "segmented bytes");
            Check(!Directory.Exists(target + ".parts"), "segment cleanup");
        }
        await server.WaitAsync(TimeSpan.FromSeconds(10));
    }
    finally
    {
        listener.Stop();
        Directory.Delete(folder, true);
    }
}

static async Task RunDownloadCaseAsync(bool ignoreRange, bool badRange)
{
    var bytes = Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray();
    var md5 = Convert.ToHexString(MD5.HashData(bytes));
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var server = Task.Run(async () =>
    {
        var context = await listener.GetContextAsync();
        var range = context.Request.Headers["Range"];
        Check(range == "bytes=4096-", "resume request range");
        var from = ignoreRange ? 0 : 4096;
        context.Response.StatusCode = ignoreRange ? 200 : 206;
        if (!ignoreRange)
            context.Response.Headers.Add("Content-Range", $"bytes {(badRange ? 4000 : 4096)}-8191/8192");
        context.Response.ContentLength64 = bytes.Length - from;
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(from));
        context.Response.Close();
    });

    var folder = Path.Combine(Path.GetTempPath(), "bdqd-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "sample.bin");
    await File.WriteAllBytesAsync(target + ".part", bytes[..4096]);
    await File.WriteAllTextAsync(target + ".part.json", JsonSerializer.Serialize(new { FsId = 1L, Size = 8192L, Md5 = md5 }));
    var source = new FakeSource(new Uri($"http://127.0.0.1:{port}/sample"), bytes.Length, md5);
    try
    {
        using var downloader = new DownloadService(source);
        var file = new RemoteFile(1, "/sample.bin", "sample.bin", bytes.Length, false, md5);
        if (badRange)
        {
            try { await downloader.DownloadAsync(file, target, null, CancellationToken.None); throw new Exception("bad Range was accepted"); }
            catch (BaiduApiException) { Check(File.Exists(target + ".part"), "bad Range keeps partial file"); }
        }
        else
        {
            await downloader.DownloadAsync(file, target, null, CancellationToken.None);
            Check((await File.ReadAllBytesAsync(target)).SequenceEqual(bytes), "downloaded bytes");
            Check(!File.Exists(target + ".part.json"), "partial state cleanup");
        }
        await server;
    }
    finally
    {
        listener.Stop();
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static async Task RunEmptyFileCaseAsync()
{
    var folder = Path.Combine(Path.GetTempPath(), "bdqd-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "empty.bin");
    try
    {
        using var downloader = new DownloadService(new FakeSource(new Uri("http://127.0.0.1/unused"), 0,
            Convert.ToHexString(MD5.HashData([]))));
        await downloader.DownloadAsync(new RemoteFile(1, "/empty.bin", "empty.bin", 0, false, null),
            target, null, CancellationToken.None);
        Check(File.Exists(target) && new FileInfo(target).Length == 0, "empty file");
    }
    finally
    {
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static async Task RunDirectCaseAsync(string mode)
{
    Console.WriteLine("Direct test: " + mode);
    var bytes = Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray();
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var url = new Uri($"http://127.0.0.1:{port}/sample.bin");
    var folder = Path.Combine(Path.GetTempPath(), "direct-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "sample.bin");
    if (mode is "resume" or "ignored-range" or "bad-range" or "bad-end")
    {
        await File.WriteAllBytesAsync(target + ".part", bytes[..4096]);
        await File.WriteAllTextAsync(target + ".part.json", JsonSerializer.Serialize(new
        {
            Url = url.AbsoluteUri, Total = (long?)bytes.Length, StrongEtag = "\"version-1\"", LastModified = (string?)null
        }));
    }
    var server = Task.Run(async () =>
    {
        var context = await listener.GetContextAsync();
        var requestedRange = context.Request.Headers["Range"];
        Check(mode is "resume" or "ignored-range" or "bad-range" or "bad-end" ? requestedRange == "bytes=4096-" : requestedRange is null,
            "direct request range");
        context.Response.Headers.Add("ETag", "\"version-1\"");
        if (mode == "html") context.Response.ContentType = "text/html";
        var partial = mode is "resume" or "bad-range" or "bad-end";
        var from = partial ? 4096 : 0;
        context.Response.StatusCode = partial ? 206 : 200;
        if (partial) context.Response.Headers.Add("Content-Range", $"bytes {(mode == "bad-range" ? 4000 : 4096)}-{(mode == "bad-end" ? 7000 : 8191)}/8192");
        context.Response.ContentLength64 = bytes.Length - from;
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(from));
        context.Response.Close();
    });
    try
    {
        using var downloader = new DirectDownloadService(allowLocalHttp: true);
        var hash = mode == "bad-hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes));
        if (mode is "bad-range" or "bad-end" or "html" or "bad-hash")
        {
            try
            {
                await downloader.DownloadAsync(url, target, hash, null, CancellationToken.None);
                throw new Exception($"direct {mode} was accepted");
            }
            catch (IOException)
            {
                Check(!File.Exists(target), "direct failure does not publish target");
                if (mode is "bad-range" or "bad-end")
                {
                    var stateText = await File.ReadAllTextAsync(target + ".part.json");
                    Check(!stateText.Contains(url.AbsoluteUri) && stateText.Contains("UrlHash"), "state does not store URL");
                }
            }
        }
        else
        {
            await downloader.DownloadAsync(url, target, hash, null, CancellationToken.None);
            Check((await File.ReadAllBytesAsync(target)).SequenceEqual(bytes), $"direct {mode} bytes");
            Check(!File.Exists(target + ".part.json"), "direct state cleanup");
        }
        await server;
    }
    finally
    {
        listener.Stop();
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static async Task RunDirectRedirectCaseAsync()
{
    Console.WriteLine("Direct test: redirect");
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var server = Task.Run(async () =>
    {
        var first = await listener.GetContextAsync();
        first.Response.StatusCode = 302;
        first.Response.RedirectLocation = $"http://127.0.0.1:{port}/file.bin";
        first.Response.Close();
        var second = await listener.GetContextAsync();
        Check(second.Request.Url?.AbsolutePath == "/file.bin", "redirect target");
        second.Response.ContentLength64 = 3;
        await second.Response.OutputStream.WriteAsync(new byte[] { 1, 2, 3 });
        second.Response.Close();
    });
    var folder = Path.Combine(Path.GetTempPath(), "direct-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        using var downloader = new DirectDownloadService(allowLocalHttp: true);
        var target = Path.Combine(folder, "redirect.bin");
        await downloader.DownloadAsync(new Uri($"http://127.0.0.1:{port}/start"), target, null, null, CancellationToken.None);
        Check((await File.ReadAllBytesAsync(target)).SequenceEqual(new byte[] { 1, 2, 3 }), "redirect bytes");
        await server;
    }
    finally
    {
        listener.Stop();
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static async Task RunStaleCompletePartCaseAsync()
{
    Console.WriteLine("Direct test: stale complete part");
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var url = new Uri($"http://127.0.0.1:{port}/stale.bin?token=private-value");
    var folder = Path.Combine(Path.GetTempPath(), "direct-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "stale.bin");
    var oldBytes = Enumerable.Repeat((byte)1, 4096).ToArray();
    var newBytes = Enumerable.Repeat((byte)2, 4096).ToArray();
    await File.WriteAllBytesAsync(target + ".part", oldBytes);
    await File.WriteAllTextAsync(target + ".part.json", JsonSerializer.Serialize(new
    {
        Url = url.AbsoluteUri, Total = (long?)4096, StrongEtag = "\"version-1\"", LastModified = (string?)null
    }));
    var server = Task.Run(async () =>
    {
        var check = await listener.GetContextAsync();
        Check(check.Request.Headers["If-None-Match"] == "\"version-1\"", "completed part revalidated");
        check.Response.StatusCode = 200;
        check.Response.Headers.Add("ETag", "\"version-2\"");
        check.Response.ContentLength64 = 0;
        check.Response.Close();
        var download = await listener.GetContextAsync();
        Check(download.Request.Headers["Range"] is null, "stale part restarted");
        download.Response.Headers.Add("ETag", "\"version-2\"");
        download.Response.ContentLength64 = newBytes.Length;
        await download.Response.OutputStream.WriteAsync(newBytes);
        download.Response.Close();
    });
    try
    {
        using var downloader = new DirectDownloadService(allowLocalHttp: true);
        await downloader.DownloadAsync(url, target, null, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
        Check((await File.ReadAllBytesAsync(target)).SequenceEqual(newBytes), "stale part replaced");
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }
    finally
    {
        listener.Stop();
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static async Task RunIdleTimeoutCaseAsync()
{
    Console.WriteLine("Direct test: idle timeout");
    using var portFinder = new TcpListener(IPAddress.Loopback, 0);
    portFinder.Start();
    var port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
    portFinder.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var server = Task.Run(async () =>
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 200;
            context.Response.ContentLength64 = 1;
            await context.Response.OutputStream.FlushAsync();
            await Task.Delay(250);
            context.Response.Abort();
        }
    });
    var folder = Path.Combine(Path.GetTempPath(), "direct-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var target = Path.Combine(folder, "idle.bin");
    try
    {
        using var downloader = new DirectDownloadService(allowLocalHttp: true, idleTimeout: TimeSpan.FromMilliseconds(100));
        try
        {
            await downloader.DownloadAsync(new Uri($"http://127.0.0.1:{port}/idle.bin"), target, null, null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(12));
            throw new Exception("idle timeout was accepted");
        }
        catch (HttpRequestException) { Check(!File.Exists(target), "idle timeout does not publish target"); }
        await server.WaitAsync(TimeSpan.FromSeconds(3));
    }
    finally
    {
        listener.Stop();
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        Directory.Delete(folder);
    }
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("Smoke check failed: " + name);
}

sealed class FakeSource(Uri uri, long size, string md5) : IDownloadSource
{
    public Task<FileMeta> GetMetaAsync(long fsId, CancellationToken cancellationToken) =>
        Task.FromResult(new FileMeta(fsId, "sample.bin", size, md5, uri.ToString()));

    public Task<Uri> GetDownloadUriAsync(string dlink, CancellationToken cancellationToken) => Task.FromResult(uri);
}
