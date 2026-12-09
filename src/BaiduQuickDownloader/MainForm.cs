using System.Diagnostics;

namespace BaiduQuickDownloader;

public sealed class MainForm : Form
{
    private readonly TextBox _url = new() { Dock = DockStyle.Fill, PlaceholderText = "https://example.com/files/archive.zip" };
    private readonly TextBox _name = new() { Dock = DockStyle.Fill, PlaceholderText = "从链接推测；可自行修改" };
    private readonly TextBox _sha256 = new() { Dock = DockStyle.Fill, PlaceholderText = "可选：发布方提供的 SHA-256（64 位）" };
    private readonly TextBox _folder = new() { Dock = DockStyle.Fill };
    private readonly ListView _queue = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        MultiSelect = false, HideSelection = false, ShowItemToolTips = true };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Maximum = 100 };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "粘贴可直接返回文件的 HTTPS 链接，加入队列后开始下载。" };
    private readonly NumericUpDown _parallel = new() { Minimum = 1, Maximum = 4, Value = 2, Width = 55 };
    private readonly NumericUpDown _segments = new() { Minimum = 1, Maximum = 4, Value = 1, Width = 55 };
    private readonly Button _start = new() { Text = "开始 / 继续", AutoSize = true };
    private readonly Button _cancel = new() { Text = "暂停全部", AutoSize = true, Enabled = false };
    private readonly Button _add = new() { Text = "加入队列", AutoSize = true };
    private readonly Button _remove = new() { Text = "移除选中", AutoSize = true };
    private readonly Label _queueSummary = new() { AutoSize = true, ForeColor = Color.FromArgb(100, 116, 139), Text = "暂无任务" };
    private static readonly Color Accent = Color.FromArgb(37, 99, 235);
    private static readonly Color Ink = Color.FromArgb(30, 41, 59);
    private static readonly Color Muted = Color.FromArgb(100, 116, 139);
    private static readonly Color Surface = Color.White;
    private static readonly Color Canvas = Color.FromArgb(244, 247, 251);
    private CancellationTokenSource? _operation;
    private bool _closeRequested;

    public MainForm()
    {
        Text = "Windows HTTPS 批量下载管理器";
        Size = new Size(1100, 800);
        MinimumSize = new Size(800, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10);
        BackColor = Canvas;
        ForeColor = Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        _folder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        BuildLayout();
        FormClosing += (_, e) =>
        {
            if (_operation is null) return;
            e.Cancel = true;
            _closeRequested = true;
            _operation.Cancel();
        };
    }

    private void BuildLayout()
    {
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 4 };
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 315));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 145));
        Controls.Add(page);

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        header.Controls.Add(new Label { Text = "Windows HTTPS 批量下载管理器", Font = new Font(Font.FontFamily, 21, FontStyle.Bold),
            ForeColor = Ink, AutoSize = true, Margin = new Padding(0, 0, 0, 0) }, 0, 0);
        header.Controls.Add(new Label { Text = "批量下载 · 断点续传 · 可选 SHA-256 校验",
            ForeColor = Muted, AutoSize = true, Margin = new Padding(1, 0, 0, 0) }, 0, 1);
        page.Controls.Add(header, 0, 0);

        var inputCard = Card();
        var inputLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        inputLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        inputLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        inputLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        inputLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        inputLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        inputCard.Controls.Add(inputLayout);
        inputLayout.Controls.Add(SectionTitle("添加下载任务"), 0, 0);
        inputLayout.Controls.Add(LabeledInput("HTTPS 文件直链", _url), 0, 1);
        var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        details.Controls.Add(LabeledInput("文件名", _name), 0, 0);
        details.Controls.Add(LabeledInput("SHA-256（可选）", _sha256), 1, 0);
        inputLayout.Controls.Add(details, 0, 2);
        var folderRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        folderRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        folderRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        folderRow.Controls.Add(LabeledInput("保存目录", _folder), 0, 0);
        var choose = new Button { Text = "选择", Width = 74, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        StyleButton(choose);
        choose.Font = new Font(Font.FontFamily, 9);
        choose.Padding = Padding.Empty;
        choose.Margin = new Padding(0, 0, 2, 1);
        choose.Click += (_, _) => ChooseFolder();
        folderRow.Controls.Add(choose, 1, 0);
        inputLayout.Controls.Add(folderRow, 0, 3);
        var inputActions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false, AutoScroll = true, Padding = new Padding(0, 7, 0, 0) };
        _add.Click += (_, _) => AddJob();
        StyleButton(_add, primary: true);
        var batch = new Button { Text = "批量导入链接", AutoSize = true };
        StyleButton(batch);
        batch.Click += (_, _) => ImportBatch();
        inputActions.Controls.AddRange([_add, batch, new Label { Text = "仅支持直接返回文件的 HTTPS 链接；分享页和登录页无法直接下载。",
            AutoSize = true, ForeColor = Muted, Margin = new Padding(18, 9, 0, 0) }]);
        inputLayout.Controls.Add(inputActions, 0, 4);
        page.Controls.Add(inputCard, 0, 1);

        var queueCard = Card();
        var queueLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        queueLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        queueLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var queueHeader = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        queueHeader.Controls.Add(SectionTitle("下载任务"));
        _queueSummary.Margin = new Padding(15, 5, 0, 0);
        queueHeader.Controls.Add(_queueSummary);
        queueLayout.Controls.Add(queueHeader, 0, 0);
        _queue.BorderStyle = BorderStyle.None;
        _queue.BackColor = Surface;
        _queue.GridLines = true;
        _queue.Columns.Add("文件名", 220);
        _queue.Columns.Add("状态", 110);
        _queue.Columns.Add("完成与均速", 240);
        _queue.Columns.Add("来源", 340);
        queueLayout.Controls.Add(_queue, 0, 1);
        queueCard.Controls.Add(queueLayout);
        page.Controls.Add(queueCard, 0, 2);

        var footerCard = Card();
        var footerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        footerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        footerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        footerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        footerCard.Controls.Add(footerLayout);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false,
            AutoScroll = true, Margin = Padding.Empty };
        _start.Click += async (_, _) => await StartQueueAsync();
        _cancel.Click += (_, _) => _operation?.Cancel();
        _remove.Click += (_, _) => { if (_queue.SelectedItems.Count > 0) { _queue.Items.Remove(_queue.SelectedItems[0]); UpdateQueueSummary(); } };
        var openFolder = new Button { Text = "打开保存目录", AutoSize = true };
        openFolder.Click += (_, _) => OpenFolder();
        StyleButton(_start, primary: true);
        StyleButton(_cancel);
        StyleButton(_remove);
        StyleButton(openFolder);
        actions.Controls.AddRange([_start, _cancel, _remove, openFolder,
            new Label { Text = "并发任务", AutoSize = true, ForeColor = Muted, Margin = new Padding(20, 9, 2, 0) }, _parallel,
            new Label { Text = "单文件连接", AutoSize = true, ForeColor = Muted, Margin = new Padding(14, 9, 2, 0) }, _segments]);
        footerLayout.Controls.Add(actions, 0, 0);
        _progress.Height = 9;
        footerLayout.Controls.Add(_progress, 0, 1);
        _status.ForeColor = Muted;
        _status.Padding = new Padding(0, 4, 0, 0);
        footerLayout.Controls.Add(_status, 0, 2);
        page.Controls.Add(footerCard, 0, 3);
        _url.Leave += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_name.Text) && Uri.TryCreate(_url.Text.Trim(), UriKind.Absolute, out var uri))
                _name.Text = SuggestName(uri);
        };
    }

    private static Panel Card() => new()
    {
        Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(17), Margin = new Padding(0, 0, 0, 14)
    };

    private static Label SectionTitle(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Ink,
        Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold), Margin = new Padding(0, 0, 0, 5)
    };

    private static Control LabeledInput(string label, TextBox field)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            Padding = new Padding(0, 0, 10, 0), Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.5f), Margin = Padding.Empty }, 0, 0);
        field.BorderStyle = BorderStyle.FixedSingle;
        field.BackColor = Surface;
        field.Margin = new Padding(0, 1, 0, 2);
        layout.Controls.Add(field, 0, 1);
        return layout;
    }

    private static void StyleButton(Button button, bool primary = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.BackColor = primary ? Accent : Surface;
        button.ForeColor = primary ? Color.White : Ink;
        button.Cursor = Cursors.Hand;
        button.Padding = new Padding(12, 5, 12, 5);
        button.Margin = new Padding(0, 0, 8, 0);
    }

    private void AddJob()
    {
        if (!Uri.TryCreate(_url.Text.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(url.UserInfo))
        {
            ShowError("请输入不含账号信息的 HTTPS 文件直链。");
            return;
        }
        var name = string.IsNullOrWhiteSpace(_name.Text) ? SuggestName(url) : _name.Text.Trim();
        if (!ValidFileName(name)) { ShowError("文件名包含 Windows 不允许的字符、结尾或保留名称。"); return; }
        var sha = string.IsNullOrWhiteSpace(_sha256.Text) ? null : _sha256.Text.Trim();
        if (sha is not null && (sha.Length != 64 || !sha.All(Uri.IsHexDigit)))
        {
            ShowError("SHA-256 应为 64 位十六进制字符。");
            return;
        }
        if (!TryAddJob(url, name, sha, out var error)) { ShowError(error); return; }
        _url.Clear(); _name.Clear(); _sha256.Clear();
        _status.Text = $"已加入 {name}。";
    }

    private bool TryAddJob(Uri url, string name, string? sha, out string error)
    {
        if (_queue.Items.Cast<ListViewItem>().Any(item => item.Tag is DownloadJob job &&
            job.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            error = "队列中已有同名文件，请使用不同文件名。";
            return false;
        }
        var row = new ListViewItem(name);
        row.SubItems.Add("待下载");
        row.SubItems.Add("—");
        row.SubItems.Add(url.Host);
        row.Tag = new DownloadJob(url, name, sha, row);
        _queue.Items.Add(row);
        UpdateQueueSummary();
        error = "";
        return true;
    }

    private void UpdateQueueSummary()
    {
        var total = _queue.Items.Count;
        var done = _queue.Items.Cast<ListViewItem>().Count(item => item.SubItems[1].Text == "已完成");
        _queueSummary.Text = total == 0 ? "暂无任务" : $"共 {total} 个 · 已完成 {done} 个";
    }

    private void ImportBatch()
    {
        using var dialog = new Form { Text = "批量导入 HTTPS 直链", Size = new Size(700, 430),
            MinimumSize = new Size(500, 330), StartPosition = FormStartPosition.CenterParent };
        var input = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            PlaceholderText = "每行一条 HTTPS 文件直链" };
        var confirm = new Button { Text = "导入", Dock = DockStyle.Bottom, Height = 42,
            DialogResult = DialogResult.OK };
        dialog.Controls.Add(input);
        dialog.Controls.Add(confirm);
        dialog.AcceptButton = confirm;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var added = 0;
        var skipped = 0;
        foreach (var line in input.Lines.Select(value => value.Trim()).Where(value => value.Length > 0))
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(url.UserInfo) || !ValidFileName(SuggestName(url)) ||
                !TryAddJob(url, SuggestName(url), null, out _))
                skipped++;
            else added++;
        }
        _status.Text = $"已导入 {added} 条，跳过 {skipped} 条无效或同名链接。";
    }

    private async Task StartQueueAsync()
    {
        if (_operation is not null) return;
        var folder = _folder.Text.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            ShowError("请输入完整的保存目录路径，或点击“选择文件夹”选择保存位置。");
            return;
        }
        var jobs = _queue.Items.Cast<ListViewItem>()
            .Where(row => row.SubItems[1].Text != "已完成")
            .Select(row => (DownloadJob)row.Tag!).ToArray();
        if (jobs.Length == 0) { ShowError("请先加入至少一个未完成任务。"); return; }
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowError("无法使用保存目录：" + ex.Message);
            return;
        }
        _operation = new CancellationTokenSource();
        _start.Enabled = _add.Enabled = _remove.Enabled = _parallel.Enabled = _segments.Enabled = false;
        _cancel.Enabled = true;
        _progress.Style = ProgressBarStyle.Marquee;
        _status.Text = $"正在下载 {jobs.Length} 个文件…";
        var completed = 0;
        var failed = 0;
        var reporters = jobs.Select(job => new Progress<DirectDownloadProgress>(p =>
        {
            if (job.Row.SubItems[1].Text is "已完成" or "失败" or "已暂停") return;
            job.Row.SubItems[1].Text = "下载中";
            var seconds = (Stopwatch.GetTimestamp() - job.StartTick) / (double)Stopwatch.Frequency;
            var speed = seconds > 0.2 ? $" · {FormatSize((long)(p.Completed / seconds))}/s" : "";
            job.Row.SubItems[2].Text = (p.Total is long total ? $"{FormatSize(p.Completed)} / {FormatSize(total)}" : FormatSize(p.Completed)) + speed;
        })).ToArray();
        try
        {
            var segmentCount = (int)_segments.Value;
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min((int)_parallel.Value, 8 / segmentCount),
                CancellationToken = _operation.Token
            };
            await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Length), options, async (index, ct) =>
            {
                var job = jobs[index];
                try
                {
                    job.StartTick = Stopwatch.GetTimestamp();
                    Invoke(() =>
                    {
                        job.Row.SubItems[1].Text = "准备中";
                        job.Row.SubItems[2].Text = "—";
                        job.Row.ToolTipText = "";
                    });
                    using var downloader = new DirectDownloadService();
                    await downloader.DownloadAsync(job.Url, Path.Combine(folder, job.Name), job.Sha256, reporters[index], ct,
                        segmentCount);
                    var count = Interlocked.Increment(ref completed);
                    Invoke(() =>
                    {
                        job.Row.SubItems[1].Text = "已完成";
                        job.Row.SubItems[2].Text = "完成";
                        UpdateQueueSummary();
                        _progress.Style = ProgressBarStyle.Continuous;
                        _progress.Value = (int)Math.Clamp((count + Volatile.Read(ref failed)) * 100.0 / jobs.Length, 0, 100);
                        _status.Text = $"已完成：{job.Name}";
                    });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Invoke(() => job.Row.SubItems[1].Text = "已暂停");
                    throw;
                }
                catch (Exception ex)
                {
                    var count = Interlocked.Increment(ref failed);
                    Invoke(() =>
                    {
                        job.Row.SubItems[1].Text = "失败";
                        job.Row.SubItems[2].Text = "错误：" + ex.Message;
                        job.Row.ToolTipText = ex.Message;
                        _progress.Style = ProgressBarStyle.Continuous;
                        _progress.Value = (int)Math.Clamp((completed + count) * 100.0 / jobs.Length, 0, 100);
                        _status.Text = $"{job.Name}：{ex.Message}";
                    });
                }
            });
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
            _status.Text = failed == 0 ? $"本轮完成 {completed} 个。" :
                $"本轮完成 {completed} 个，失败 {failed} 个；将鼠标停在失败任务上可查看原因，修正后可重试。";
        }
        catch (OperationCanceledException)
        {
            _progress.Style = ProgressBarStyle.Continuous;
            _status.Text = $"已暂停。本轮完成 {completed} 个；再次点击开始可继续未完成任务。";
        }
        finally
        {
            _operation.Dispose(); _operation = null;
            _start.Enabled = _add.Enabled = _remove.Enabled = _parallel.Enabled = _segments.Enabled = true;
            _cancel.Enabled = false;
            if (_closeRequested) BeginInvoke(Close);
        }
    }

    private static bool ValidFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.TrimEnd(' ', '.') != name)
            return false;
        var stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9");
    }

    private static string SuggestName(Uri url)
    {
        var value = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
        return string.IsNullOrWhiteSpace(value) ? "download.bin" : value;
    }

    private void ChooseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            SelectedPath = _folder.Text,
            Description = "选择下载保存目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
    }

    private void OpenFolder()
    {
        try
        {
            var folder = _folder.Text.Trim();
            if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("请输入完整的保存目录路径。");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
            NotSupportedException or System.ComponentModel.Win32Exception)
        {
            ShowError("无法打开保存目录：" + ex.Message);
        }
    }

    private void ShowError(string message)
    {
        _status.Text = message;
        MessageBox.Show(this, message, "操作未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F2} MiB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):F1} KiB",
        _ => $"{bytes} B"
    };

    private sealed record DownloadJob(Uri Url, string Name, string? Sha256, ListViewItem Row)
    {
        public long StartTick { get; set; }
    }
}
