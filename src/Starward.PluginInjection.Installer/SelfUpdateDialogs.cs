using System.Runtime.InteropServices;

namespace Starward.PluginInjection.Installer;

internal static class SelfUpdateFlow
{
    private static readonly SemaphoreSlim PromptGate = new(1, 1);

    public static bool IsPreviewChannelEnabled()
    {
        return new SelfUpdateStateStore().Load().PreviewChannel;
    }

    public static bool TogglePreviewChannel()
    {
        var store = new SelfUpdateStateStore();
        SelfUpdateStateUpdateResult outcome = store.TryMutate(state =>
        {
            state.PreviewChannel = !state.PreviewChannel;
            state.ETag = null;
            state.LastFeedJson = null;
            state.CacheSource = null;
            state.CachedWebsiteRelease = null;
            state.FallbackETag = null;
            state.LastFailureMessage = null;
            state.NextCheckAt = null;
            state.ConsecutiveFailures = 0;
            state.SkippedVersion = null;
            return state.PreviewChannel;
        }, out _);
        return outcome == SelfUpdateStateUpdateResult.Committed;
    }

    public static async Task HandleMainFormShownAsync(InstallerForm form, string[] args)
    {
        SelfUpdateReadiness.TrySignal(args);
        try
        {
            new SelfUpdateStorage().CleanupStaleDirectories(TimeSpan.FromHours(24));
        }
        catch (Exception)
        {
        }
        if (args.Any(x => x.Equals("--updated", StringComparison.OrdinalIgnoreCase)))
        {
            await InjectorServiceSync.HandleUpdatedStartupAsync(form);
            return;
        }
        if (args.Any(x => x.Equals("--skip-update-check", StringComparison.OrdinalIgnoreCase) || x.Equals("--elevated-run", StringComparison.OrdinalIgnoreCase) || x.Equals("--silent", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        await CheckAndPromptAsync(form, ignoreCache: false);
    }

    public static async Task CheckAndPromptAsync(InstallerForm form, bool ignoreCache)
    {
        UpdateRequestContext context = form.CaptureUpdateRequest();
        bool acquired = false;
        try
        {
            await PromptGate.WaitAsync(context.CancellationToken);
            acquired = true;
            if (form.IsBusy || !form.IsUpdateRequestCurrent(context))
            {
                return;
            }
            await CheckAndPromptCoreAsync(form, ignoreCache, context);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (acquired)
            {
                PromptGate.Release();
            }
        }
    }

    private static async Task CheckAndPromptCoreAsync(InstallerForm form, bool ignoreCache, UpdateRequestContext context)
    {
        if (form.IsBusy || !form.IsUpdateRequestCurrent(context))
        {
            return;
        }
        try
        {
            form.SetUpdateStatus("正在检查更新…", null);
            bool preview = IsPreviewChannelEnabled();
            using var client = new SelfUpdateClient(new SelfUpdateOptions
            {
                Channel = preview ? SelfUpdateChannel.Preview : SelfUpdateChannel.Stable,
            });
            System.Reflection.Assembly installerAssembly = typeof(InstallerForm).Assembly;
            string? informationalVersion = installerAssembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            SelfUpdateVersion current = SelfUpdateService.ResolveCurrentVersion(informationalVersion, installerAssembly.GetName().Version);
            UpdateCheckResult result = await client.CheckForUpdateAsync(current, ignoreCache, context.CancellationToken);
            if (!form.IsUpdateRequestCurrent(context))
            {
                return;
            }
            if (result.Status == UpdateCheckStatus.Superseded)
            {
                form.SetUpdateStatus("", null);
                return;
            }
            if (form.IsBusy)
            {
                form.SetUpdateStatus("", null);
                return;
            }
            if (result.Status == UpdateCheckStatus.Failed)
            {
                form.SetUpdateStatus("检查更新失败，点击重试", () => _ = CheckAndPromptAsync(form, ignoreCache: true));
                return;
            }
            form.SetUpdateStatus(result.StatePersisted ? "" : "检查结果未能保存，下次启动会重新检查", null);
            if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Release is null)
            {
                return;
            }
            UpdateRelease release = result.Release;
            using (var available = new UpdateAvailableDialog(current.ToVersion(), release))
            {
                if (available.ShowDialog(form) != DialogResult.OK)
                {
                    if (available.SkipRequested && !client.SkipVersion(release))
                    {
                        MessageBox.Show(form, "未能保存“跳过此版本”设置，下次启动时可能再次提示。\n\n请检查本地状态目录的写入权限或磁盘空间。", "深渊安装器更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }
            }
            if (form.IsBusy || !form.IsUpdateRequestCurrent(context))
            {
                return;
            }
            using var progress = new UpdateProgressDialog(client, release);
            if (progress.ShowDialog(form) != DialogResult.OK || string.IsNullOrWhiteSpace(progress.DownloadedPath))
            {
                if (!string.IsNullOrWhiteSpace(progress.DownloadedPath))
                {
                    client.DiscardDownloadedUpdate(progress.DownloadedPath);
                }
                return;
            }
            try
            {
                InstallerUpdateLauncher.LaunchAndExit(progress.DownloadedPath, release);
                form.CloseAfterUpdateHandoff();
            }
            catch (Exception ex)
            {
                client.DiscardDownloadedUpdate(progress.DownloadedPath);
                form.SetUpdateStatus("自动更新未能启动，当前版本未被修改", () => _ = CheckAndPromptAsync(form, ignoreCache: true));
                MessageBox.Show(form, $"无法启动自动更新：{ex.Message}\n\n当前安装器未被修改，可继续使用当前版本。", "深渊安装器更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (form.IsUpdateRequestCurrent(context))
            {
                form.SetUpdateStatus("检查更新失败，点击重试", () => _ = CheckAndPromptAsync(form, ignoreCache: true));
            }
        }
    }
}

internal sealed class UpdateAvailableDialog : Form
{
    public UpdateAvailableDialog(Version current, UpdateRelease release)
    {
        Text = "发现新版本";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = AbyssTheme.Background;
        ForeColor = AbyssTheme.Text;
        Font = AbyssTheme.Font(9.5f);
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = true;
        ClientSize = new Size(560, 584);
        Load += (_, _) =>
        {
            Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        };
        var logo = new AbyssLogoBadge { Location = new Point(28, 15), Size = new Size(42, 42) };
        var title = new Label { Text = "发现新版本", Font = AbyssTheme.Font(13f), ForeColor = AbyssTheme.Text, BackColor = AbyssTheme.Background, AutoSize = true, Location = new Point(86, 23) };
        var close = new AbyssWindowButton { Location = new Point(560 - 56, 15), Size = new Size(40, 34) };
        close.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        var divider = new Panel { Location = new Point(28, 70), Size = new Size(504, 1), BackColor = Color.FromArgb(48, 52, 60) };
        Controls.AddRange([logo, title, close, divider]);
        foreach (Control draggable in new Control[] { this, logo, title })
        {
            draggable.MouseDown += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
                }
            };
        }
        Controls.Add(Label("深渊安装器有新版本可用", 14f, AbyssTheme.Text, 32, 88));
        string suffix = release.IsPrerelease ? "（预发布版本，请确认已选择预览通道）" : "";
        Controls.Add(Label($"当前版本 v{current.ToString(3)}    →    最新版本 v{release.VersionText}{suffix}", 10.5f, AbyssTheme.Accent, 32, 120));
        Controls.Add(Label(release.Title, 9.3f, AbyssTheme.TextSecondary, 32, 150, 496, 22));
        var notesPanel = new AbyssRoundedPanel { Location = new Point(32, 184), Size = new Size(496, 244), FillColor = Color.FromArgb(38, 42, 48), BorderColor = AbyssTheme.Border, CornerRadius = 12 };
        string notes = string.IsNullOrWhiteSpace(release.Notes) ? "此版本未提供更新说明。" : release.Notes.Trim();
        if (notes.Length > 5000)
        {
            notes = notes[..5000] + "\n…";
        }
        var textBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(38, 42, 48),
            ForeColor = AbyssTheme.TextSecondary,
            Font = AbyssTheme.Font(9f),
            Location = new Point(14, 12),
            Size = new Size(notesPanel.Width - 28, notesPanel.Height - 24),
            Text = notes.Replace("\n", Environment.NewLine),
            TabStop = true,
        };
        textBox.HandleCreated += (_, _) =>
        {
            try { SetWindowTheme(textBox.Handle, "DarkMode_Explorer", null); } catch (Exception) { }
        };
        notesPanel.Controls.Add(textBox);
        Controls.Add(notesPanel);
        Controls.Add(Label("点击“立即更新”后会测速并选择可用镜像下载，校验 SHA-256 后先备份旧版，再替换安装器。新版未能正常启动时会尝试恢复旧版。此过程只更新安装器本体，注入组件会在新版启动后单独检查。", 8.8f, AbyssTheme.Muted, 32, 442, 496, 68));
        var skip = new AbyssButton { Text = "跳过此版本", Location = new Point(148, 520), Size = new Size(112, 38) };
        skip.Click += (_, _) => { SkipRequested = true; DialogResult = DialogResult.Cancel; Close(); };
        var later = new AbyssButton { Text = "暂不更新", Location = new Point(272, 520), Size = new Size(112, 38) };
        later.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        var accept = new AbyssButton { Text = "立即更新", Primary = true, Location = new Point(396, 520), Size = new Size(132, 38) };
        accept.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        Controls.Add(skip);
        Controls.Add(later);
        Controls.Add(accept);
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
    }

    public bool SkipRequested { get; private set; }

    private static Label Label(string text, float size, Color color, int x, int y, int width = 0, int height = 0)
    {
        var label = new Label { Text = text, Font = AbyssTheme.Font(size), ForeColor = color, BackColor = AbyssTheme.Background, Location = new Point(x, y), AutoSize = width == 0 };
        if (width > 0)
        {
            label.AutoSize = false;
            label.Size = new Size(width, height);
        }
        return label;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int preference = 2; DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int)); } catch (Exception) { }
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

internal sealed class UpdateProgressDialog : Form
{
    private readonly SelfUpdateClient _client;
    private readonly UpdateRelease _release;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Label _headline;
    private readonly Label _detail;
    private readonly Label _percent;
    private readonly Label _foot;
    private readonly AbyssProgressBar _bar;
    private readonly AbyssButton _cancelButton;
    private bool _running;

    public UpdateProgressDialog(SelfUpdateClient client, UpdateRelease release)
    {
        _client = client;
        _release = release;
        Text = "正在更新深渊安装器";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = AbyssTheme.Background;
        ForeColor = AbyssTheme.Text;
        Font = AbyssTheme.Font(9.5f);
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        ShowInTaskbar = true;
        ClientSize = new Size(560, 360);
        Load += (_, _) =>
        {
            Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        };
        Controls.Add(new AbyssLogoBadge { Location = new Point(28, 15), Size = new Size(42, 42) });
        Controls.Add(new System.Windows.Forms.Label { Text = "正在更新深渊安装器", Font = AbyssTheme.Font(13f), ForeColor = AbyssTheme.Text, BackColor = AbyssTheme.Background, AutoSize = true, Location = new Point(86, 23) });
        Controls.Add(new Panel { Location = new Point(28, 70), Size = new Size(504, 1), BackColor = Color.FromArgb(48, 52, 60) });
        Controls.Add(new System.Windows.Forms.Label { Text = $"即将更新到 v{release.VersionText}", Font = AbyssTheme.Font(14f), ForeColor = AbyssTheme.Text, BackColor = AbyssTheme.Background, AutoSize = true, Location = new Point(32, 94) });
        _headline = new System.Windows.Forms.Label { Text = "正在测试更新镜像速度…", Font = AbyssTheme.Font(10f), ForeColor = AbyssTheme.TextSecondary, BackColor = AbyssTheme.Background, Location = new Point(32, 138), Size = new Size(496, 24) };
        Controls.Add(_headline);
        _percent = new System.Windows.Forms.Label { Text = "0%", Font = AbyssTheme.Font(11f), ForeColor = AbyssTheme.Accent, BackColor = AbyssTheme.Background, Location = new Point(448, 170), Size = new Size(80, 22), TextAlign = ContentAlignment.TopRight };
        Controls.Add(_percent);
        _bar = new AbyssProgressBar { Location = new Point(32, 198), Size = new Size(496, 10), Value = 0 };
        Controls.Add(_bar);
        _detail = new System.Windows.Forms.Label { Text = "正在并发测速，请稍候…", Font = AbyssTheme.Font(9f), ForeColor = AbyssTheme.Muted, BackColor = AbyssTheme.Background, Location = new Point(32, 224), Size = new Size(496, 42) };
        Controls.Add(_detail);
        _foot = new System.Windows.Forms.Label { Text = "更新过程中请勿关闭窗口；完成后会自动重启新版本。", Font = AbyssTheme.Font(8.7f), ForeColor = AbyssTheme.Dim, BackColor = AbyssTheme.Background, Location = new Point(32, 322), Size = new Size(360, 22) };
        Controls.Add(_foot);
        _cancelButton = new AbyssButton { Text = "取消更新", Location = new Point(560 - 32 - 112, 304), Size = new Size(112, 36) };
        _cancelButton.Click += (_, _) =>
        {
            _cancel.Cancel();
            if (_running)
            {
                _foot.Text = "正在取消更新…";
                _cancelButton.Enabled = false;
            }
            else
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };
        Controls.Add(_cancelButton);
        Shown += async (_, _) => await RunAsync();
        FormClosing += (_, e) =>
        {
            if (_running)
            {
                _cancel.Cancel();
                e.Cancel = true;
                _foot.Text = "正在取消更新…";
                _cancelButton.Enabled = false;
            }
        };
    }

    public string? DownloadedPath { get; private set; }

    private async Task RunAsync()
    {
        _running = true;
        try
        {
            _headline.Text = "正在同时测试多个 GitHub 镜像的下载速度…";
            _detail.Text = "将探测 " + string.Join("、", SelfUpdateService.Mirrors.Select(x => x.Name)) + "，并选择最快且内容有效的镜像。";
            IReadOnlyList<MirrorSpeedResult> speeds = await _client.BenchmarkMirrorsAsync(_release, _cancel.Token);
            _cancel.Token.ThrowIfCancellationRequested();
            List<MirrorSpeedResult> usable = speeds.Where(x => x.Success).OrderByDescending(x => x.BytesPerSecond).ToList();
            if (usable.Count == 0)
            {
                throw new SelfUpdateException("没有可用镜像通过速度探测。请检查网络连接后重试。");
            }
            MirrorSpeedResult fastest = usable[0];
            string ranking = string.Join("  ·  ", usable.Take(4).Select(x => $"{x.Mirror.Name} {SelfUpdateService.FormatSpeed(x.BytesPerSecond)}"));
            _headline.Text = $"最快镜像：{fastest.Mirror.Name}（{SelfUpdateService.FormatSpeed(fastest.BytesPerSecond)}）";
            _detail.Text = "测速结果：" + ranking + (usable.Count > 4 ? " 等" : "");
            _bar.Value = 1;
            var progress = new Progress<SelfUpdateProgress>(p =>
            {
                _bar.Value = Math.Clamp(p.Percent, 1, 100);
                _percent.Text = $"{p.Percent}%";
                _headline.Text = p.Message;
                if (!string.IsNullOrWhiteSpace(p.Detail))
                {
                    _detail.Text = p.Detail;
                }
            });
            DownloadedPath = await _client.DownloadUpdateAsync(_release, speeds, progress, _cancel.Token);
            _bar.Value = 100;
            _percent.Text = "100%";
            _headline.Text = "更新包已下载并通过 SHA-256 校验";
            _detail.Text = "正在启动更新程序：先备份并校验旧版，再替换安装器。当前窗口即将关闭。";
            _foot.Text = "即将自动重启…";
            _running = false;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
        {
            _running = false;
            DialogResult = DialogResult.Cancel;
            Close();
        }
        catch (Exception ex)
        {
            _running = false;
            _headline.Text = "更新失败";
            _headline.ForeColor = AbyssTheme.Red;
            _detail.Text = ex.Message;
            _foot.Text = "当前安装器尚未被修改，关闭窗口后可继续使用旧版本。";
            _cancelButton.Text = "关闭";
            _cancelButton.Enabled = true;
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int preference = 2; DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int)); } catch (Exception) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cancel.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
