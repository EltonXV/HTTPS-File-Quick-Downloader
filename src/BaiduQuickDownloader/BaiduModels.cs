namespace BaiduQuickDownloader;

public sealed record RemoteFile(long FsId, string Path, string Name, long Size, bool IsDirectory, string? Md5);

public sealed record FileMeta(long FsId, string Name, long Size, string? Md5, string DownloadUrl);

public sealed record DeviceCode(string Code, string UserCode, string VerificationUrl, int ExpiresIn, int Interval);

public sealed record DownloadProgress(string FileName, long Completed, long Total)
{
    public int Percent => Total > 0 ? (int)Math.Clamp(Completed * 100 / Total, 0, 100) : 100;
}

public interface IDownloadSource
{
    Task<FileMeta> GetMetaAsync(long fsId, CancellationToken cancellationToken);
    Task<Uri> GetDownloadUriAsync(string dlink, CancellationToken cancellationToken);
}

public sealed class BaiduApiException(string message, int? errorCode = null) : Exception(message)
{
    public int? ErrorCode { get; } = errorCode;
}
