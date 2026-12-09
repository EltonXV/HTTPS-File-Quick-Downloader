# HTTPS 高速直链下载器

Windows 图形界面下载器，面向能够直接返回文件内容的 HTTPS 链接。支持批量导入、每次最多 4 个文件并发、显示已下载字节和平均速度、暂停后续传，以及可选的 SHA-256 校验。**百度网盘分享页不是文件直链，不能用本程序直接下载。**

## 直接下载使用（Windows x64）

1. 打开 [最新版本 Releases](https://github.com/EltonXV/HTTPS-File-Quick-Downloader/releases/latest)，下载 `HTTPS-File-Quick-Downloader-win-x64.zip`。GitHub 页面上的“Source code (zip)”只有源码，不能直接运行。
2. 解压 ZIP，双击 `HTTPSFileQuickDownloader.exe`。该包自带运行时，无需另装 .NET。
3. 粘贴可直接下载的 HTTPS 文件链接，选择保存目录，加入队列并开始下载。

Release 同时提供 `SHA256SUMS.txt`，可用 `Get-FileHash .\HTTPS-File-Quick-Downloader-win-x64.zip -Algorithm SHA256` 核对压缩包。此程序尚未签名；请从本项目的 Releases 页面取得安装包。

## 从源码运行

开发者需要 Windows 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。在项目目录执行：

```powershell
dotnet run --project src/BaiduQuickDownloader/BaiduQuickDownloader.csproj -c Release
```

重新构建：

```powershell
dotnet build BaiduQuickDownloader.slnx -c Release
```

普通 `dotnet build` 的输出仍依赖本机 .NET Desktop Runtime；供普通用户下载的自包含 EXE 由 `dotnet publish` 和 GitHub Release 工作流生成。

## 使用

1. 粘贴 `https://` 文件直链。程序会从 URL 路径推测文件名；如有需要，修改文件名。
2. 如果文件提供方给出了 SHA-256，可填入 64 位十六进制摘要以校验下载内容；没有则留空。
3. 选择保存目录，点击“加入队列”。也可以点击“批量导入链接”，每行粘贴一条 HTTPS 直链。批量导入会跳过无效链接和同名文件；需要自定义文件名或 SHA-256 时，使用单条加入。
4. 选择 1–4 个并发文件任务，点击“开始 / 继续”。“暂停全部”会保留尚未完成的 `.part` 文件；重新开始时，仅在服务器提供强 ETag 或最后修改时间等可验证信息、并正确响应 Range 的情况下从断点继续，否则安全地从头下载。

下载器会在连接或读取数据长时间停滞时重试；已有完整长度的 `.part` 文件也会先向服务器重新确认版本，再提交为目标文件。

已完成的文件不会被再次加入本轮下载。若目标文件已存在，任务会报错，不会覆盖。队列仅保存在本次程序运行期间；重启后可重新加入同一链接和文件名，程序会读取保存目录中的 `.part` 与 `.part.json` 尝试续传。

## 限制与安全

- 每个文件使用一个下载连接；多个文件可并发。当前没有单文件分片并发，也没有经过真实外网测速，因此不保证比浏览器或其他下载器更快。
- 只接受不含账号信息的 HTTPS URL，不会抓取分享网页或读取浏览器 Cookie。需要登录后才能访问的链接通常会返回网页或 HTTP 错误，不能作为直链使用。
- 下载先写 `.part`；有可用文件长度时检查长度，用户提供 SHA-256 时进一步校验摘要，成功后才生成目标文件。未提供摘要时，不能证明文件内容与发布方原件一致。
- `.part.json` 仅保存 URL 的 SHA-256 摘要和续传所需元数据，不保存完整下载链接；旧版本的续传记录会在读取时改写。
- 项目仍保留此前的百度开放平台实验代码与测试，但当前图形界面不使用它们，也不需要百度应用凭据。

## 本机测试

```powershell
dotnet run --project tests/BaiduQuickDownloader.Smoke/BaiduQuickDownloader.Smoke.csproj -c Release
```

测试用本机回环 HTTP 服务模拟文件响应，检查普通下载、续传、Range 回退、错误 Range、HTML 拒绝和 SHA-256 校验。测试专用的回环 HTTP 例外不会允许正式界面下载普通 HTTP 地址。
