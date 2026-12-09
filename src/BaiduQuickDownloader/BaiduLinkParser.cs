using System.Text.RegularExpressions;

namespace BaiduQuickDownloader;

public enum LinkKind { OwnDrive, Share }

public sealed record ParsedLink(LinkKind Kind, Uri Url, string Path, string? ExtractionCode, long? FsId);

public static partial class BaiduLinkParser
{
    [GeneratedRegex(@"https?://(?:pan|yun)\.baidu\.com/[^\s<>\u201d\u201c]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"(?:提取码|访问码|密码)\s*[:：]?\s*([A-Za-z0-9]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex CodePattern();

    public static ParsedLink Parse(string input, string? explicitCode = null)
    {
        var match = UrlPattern().Match(input.Trim());
        if (!match.Success || !Uri.TryCreate(match.Value.TrimEnd('。', '，', ',', '.', ')'), UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || url.Host is not ("pan.baidu.com" or "yun.baidu.com"))
            throw new ArgumentException("请输入有效的百度网盘 HTTPS 链接。");

        var fragment = url.Fragment.TrimStart('#');
        var fragmentQuery = fragment.Contains('?') ? fragment[(fragment.IndexOf('?') + 1)..] : fragment;
        var query = ParseParameters(url.Query + "&" + fragmentQuery);
        var isShare = url.AbsolutePath.StartsWith("/s/", StringComparison.OrdinalIgnoreCase)
            || url.AbsolutePath.StartsWith("/share/", StringComparison.OrdinalIgnoreCase);
        var code = string.IsNullOrWhiteSpace(explicitCode)
            ? (query.GetValueOrDefault("pwd") ?? CodePattern().Match(input).Groups[1].Value)
            : explicitCode.Trim();
        if (!string.IsNullOrEmpty(code) && !Regex.IsMatch(code, "^[A-Za-z0-9]{4}$"))
            throw new ArgumentException("提取码应为 4 位字母或数字。");
        if (isShare)
            return new ParsedLink(LinkKind.Share, url, "/", string.IsNullOrEmpty(code) ? null : code, null);

        if (!url.AbsolutePath.StartsWith("/disk/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("目前仅识别网盘文件页面或分享页面的链接。");

        var path = query.GetValueOrDefault("path") ?? query.GetValueOrDefault("dir") ?? "/";
        if (!path.StartsWith('/')) path = "/" + path;
        long? fsId = long.TryParse(query.GetValueOrDefault("fsid") ?? query.GetValueOrDefault("fs_id"), out var id) && id > 0 ? id : null;
        return new ParsedLink(LinkKind.OwnDrive, url, path, null, fsId);
    }

    private static Dictionary<string, string> ParseParameters(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in value.TrimStart('?', '&').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = piece.Split('=', 2);
            if (parts.Length == 2)
                result[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
        }
        return result;
    }
}
