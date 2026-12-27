using System.Runtime.InteropServices;
using Starward.PluginInjection.Installer.Abyss;

namespace Starward.PluginInjection.Installer;

internal enum InstallerPage
{
    Selection,
    Progress,
    Result,
}

internal readonly record struct UpdateRequestContext(long PageGeneration, long UpdateGeneration, CancellationToken CancellationToken);

internal sealed class InstallerForm : Form
{
    private const int FormWidth = 620;

    private const int TopBarHeight = 72;

    private const int PageSlide = 10;

    private const int LauncherCardSpacing = 12;

    private const int SelectionSectionSpacing = 12;

    private const int PluginLocationPanelHeight = 106;

    private const int SelectionFooterHeight = 90;

    private const int SelectionScrollBottomReserve = 80;

    private const int MinimumSelectionPageHeight = 500;

    private const string StarwardPayloadVersion = "0.19.6";

    private const string MiHoYoPayloadVersion = "1.20.1.392";

    private readonly HashSet<string>? _preselected;

    private readonly bool _autoStart;

    private readonly Panel _pageHost;

    private readonly AbyssWindowButton _closeButton;

    private readonly System.Windows.Forms.Timer _pageAnimTimer = new() { Interval = 15 };

    private AbyssDetection _detection;

    private AbyssCheckBox? _starCheck;

    private AbyssCheckBox? _mihoyoCheck;

    private AbyssCheckBox? _hideCheck;

    private TextBox? _pathBox;

    private Label? _selectionError;

    private Panel? _selectionScroll;

    private AbyssProgressBar? _progressBar;

    private Label? _progressPercent;

    private Label? _progressDetail;

    private readonly Label _updateChannelLabel;

    private readonly Label _updateStatusLabel;

    private readonly FlowLayoutPanel _updateBar;

    private readonly object _updateSync = new();

    private readonly List<CancellationTokenSource> _retiredUpdateCancellations = new();

    private CancellationTokenSource _updateCancellation = new();

    private bool _updateResourcesDisposed;

    private Action? _updateRetryAction;

    private long _pageGeneration;

    private long _updateGeneration;

    private InstallerPage _currentPage = InstallerPage.Selection;

    private long _pageAnimStart;

    private bool _busy;

    private bool _autoStarted;

    private bool _starSelected;

    private bool _mihoyoSelected;

    private LauncherOperation _starAction = LauncherOperation.Install;

    private LauncherOperation _mihoyoAction = LauncherOperation.Install;

    private LauncherOperation _pendingStarAction = LauncherOperation.None;

    private LauncherOperation _pendingMiHoYoAction = LauncherOperation.None;

    private AbyssButton? _primaryActionButton;

    private bool _hidePluginFolder;

    private string _pluginDirectory;

    private string _pendingPluginDirectory = "";

    private bool _pendingHideFolder;

    private int _pageHeight = 568;

    private readonly LauncherOperation? _initialStarAction;

    private readonly LauncherOperation? _initialMiHoYoAction;

    public InstallerForm(AbyssDetection detection, HashSet<string>? preselected = null, bool autoStart = false, string? initialPluginDirectory = null, bool initialHideFolder = true, LauncherOperation? initialStarAction = null, LauncherOperation? initialMiHoYoAction = null)
    {
        _detection = detection;
        _preselected = preselected;
        _autoStart = autoStart;
        _initialStarAction = initialStarAction;
        _initialMiHoYoAction = initialMiHoYoAction;
        _hidePluginFolder = initialHideFolder;
        _pluginDirectory = string.IsNullOrWhiteSpace(initialPluginDirectory) ? PluginBundle.DefaultDestinationDirectory : initialPluginDirectory;
        _pendingPluginDirectory = _pluginDirectory;
        _pendingHideFolder = initialHideFolder;
        Text = "深渊安装器";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = AbyssTheme.Background;
        ForeColor = AbyssTheme.Text;
        Font = AbyssTheme.Font(9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = true;
        MaximizeBox = false;
        MinimizeBox = false;
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch (Exception)
        {
        }
        ClientSize = new Size(FormWidth, TopBarHeight + _pageHeight);

        var logo = new AbyssLogoBadge { Location = new Point(28, 13), Size = new Size(46, 46) };
        var title = new Label
        {
            Text = "深渊安装器",
            Font = AbyssTheme.Font(13.5f, FontStyle.Regular),
            ForeColor = AbyssTheme.Text,
            BackColor = AbyssTheme.Background,
            AutoSize = true,
            Location = new Point(90, 23),
        };
        _closeButton = new AbyssWindowButton { Location = new Point(FormWidth - 56, 15), Size = new Size(40, 34) };
        _closeButton.Click += (_, _) =>
        {
            if (!_busy)
            {
                Close();
            }
        };
        var divider = new Panel
        {
            Location = new Point(28, TopBarHeight - 1),
            Size = new Size(FormWidth - 56, 1),
            BackColor = Color.FromArgb(48, 52, 60),
        };
        Controls.Add(logo);
        Controls.Add(title);
        Controls.Add(_closeButton);
        Controls.Add(divider);
        _updateChannelLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Text = "更新通道：稳定版（点击切换）",
            Font = AbyssTheme.Font(8.2f),
            ForeColor = AbyssTheme.Muted,
            BackColor = AbyssTheme.Background,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 2, 0, 0),
        };
        _updateChannelLabel.Click += (_, _) =>
        {
            if (_busy || _currentPage != InstallerPage.Selection)
            {
                return;
            }
            if (!SelfUpdateFlow.TogglePreviewChannel())
            {
                SetUpdateStatus("更新通道设置未能保存，请检查状态目录权限或磁盘空间", null);
                return;
            }
            SupersedeUpdateRequests();
            RefreshUpdateChannelLabel();
            SetUpdateStatus("正在检查更新…", null);
            _ = SelfUpdateFlow.CheckAndPromptAsync(this, ignoreCache: true);
        };
        _updateStatusLabel = new Label
        {
            AutoSize = true,
            Font = AbyssTheme.Font(8.2f),
            ForeColor = AbyssTheme.Muted,
            BackColor = AbyssTheme.Background,
            Margin = new Padding(0, 2, 8, 0),
        };
        _updateStatusLabel.Click += (_, _) =>
        {
            if (!_busy && _currentPage == InstallerPage.Selection)
            {
                _updateRetryAction?.Invoke();
            }
        };
        _updateBar = new FlowLayoutPanel
        {
            Location = new Point(220, 21),
            Size = new Size(334, 27),
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = AbyssTheme.Background,
            Margin = new Padding(0),
        };
        _updateBar.Controls.Add(_updateChannelLabel);
        _updateBar.Controls.Add(_updateStatusLabel);
        Controls.Add(_updateBar);
        RefreshUpdateChannelLabel();

        _pageHost = new Panel
        {
            Location = new Point(0, TopBarHeight),
            Size = new Size(FormWidth, _pageHeight),
            BackColor = AbyssTheme.Background,
        };
        Controls.Add(_pageHost);

        foreach (Control draggable in new Control[] { this, logo, title })
        {
            draggable.MouseDown += OnDragAreaMouseDown;
        }
        _pageAnimTimer.Tick += OnPageAnimTick;
        Load += (_, _) => CenterOnPrimaryScreen();
        Shown += OnFormShown;
        KeyDown += OnFormKeyDown;
        FormClosing += OnFormClosing;
        ShowSelection();
    }

    public int ExitCode { get; private set; } = InstallerApplication.ExitSuccess;

    public bool IsBusy => _busy;

    public bool TryBeginBackgroundOperation()
    {
        if (IsDisposed || InvokeRequired || _busy || _currentPage != InstallerPage.Selection)
        {
            return false;
        }
        _busy = true;
        _closeButton.Enabled = false;
        return true;
    }

    public void EndBackgroundOperation()
    {
        if (IsDisposed)
        {
            return;
        }
        _busy = false;
        _closeButton.Enabled = true;
    }

    public UpdateRequestContext CaptureUpdateRequest()
    {
        lock (_updateSync)
        {
            return new UpdateRequestContext(_pageGeneration, _updateGeneration, _updateCancellation.Token);
        }
    }

    public bool IsUpdateRequestCurrent(UpdateRequestContext context)
    {
        if (IsDisposed)
        {
            return false;
        }
        lock (_updateSync)
        {
            return context.PageGeneration == _pageGeneration
                && context.UpdateGeneration == _updateGeneration
                && !context.CancellationToken.IsCancellationRequested;
        }
    }

    public bool IsSelectionPage => _currentPage == InstallerPage.Selection && !IsDisposed;

    public void SupersedeUpdateRequests()
    {
        CancellationTokenSource previous;
        lock (_updateSync)
        {
            _updateGeneration++;
            previous = _updateCancellation;
            _updateCancellation = new CancellationTokenSource();
            _retiredUpdateCancellations.Add(previous);
        }
        previous.Cancel();
    }

    private void EnterSelectionPage()
    {
        _currentPage = InstallerPage.Selection;
        _pageGeneration++;
        _updateBar.Visible = true;
        _updateChannelLabel.Visible = true;
    }

    private void LeaveSelectionPage(InstallerPage page)
    {
        _currentPage = page;
        _pageGeneration++;
        _updateBar.Visible = false;
        ClearUpdateStatus();
        SupersedeUpdateRequests();
    }

    private void ClearUpdateStatus()
    {
        _updateRetryAction = null;
        _updateStatusLabel.Text = "";
        _updateStatusLabel.ForeColor = AbyssTheme.Muted;
        _updateStatusLabel.Cursor = Cursors.Default;
    }

    public void SetUpdateStatus(string text, Action? retry)
    {
        if (IsDisposed)
        {
            return;
        }
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() => SetUpdateStatus(text, retry)));
            }
            catch (InvalidOperationException)
            {
            }
            return;
        }
        if (_currentPage != InstallerPage.Selection)
        {
            return;
        }
        _updateRetryAction = retry;
        _updateStatusLabel.Text = text;
        _updateStatusLabel.ForeColor = retry is null ? AbyssTheme.Muted : AbyssTheme.Accent;
        _updateStatusLabel.Cursor = retry is null ? Cursors.Default : Cursors.Hand;
    }

    public void RefreshUpdateChannelLabel()
    {
        if (IsDisposed)
        {
            return;
        }
        if (InvokeRequired)
        {
            BeginInvoke(new Action(RefreshUpdateChannelLabel));
            return;
        }
        _updateChannelLabel.Text = SelfUpdateFlow.IsPreviewChannelEnabled() ? "更新通道：预览版（点击切换）" : "更新通道：稳定版（点击切换）";
    }

    public void CloseAfterUpdateHandoff()
    {
        if (!_busy)
        {
            Close();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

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
        try
        {
            int preference = 2;
            DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int));
        }
        catch (Exception)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pageAnimTimer.Dispose();
            lock (_updateSync)
            {
                if (!_updateResourcesDisposed)
                {
                    _updateResourcesDisposed = true;
                    _updateCancellation.Cancel();
                    _updateCancellation.Dispose();
                    foreach (CancellationTokenSource retired in _retiredUpdateCancellations)
                    {
                        retired.Dispose();
                    }
                    _retiredUpdateCancellations.Clear();
                }
            }
        }
        base.Dispose(disposing);
    }

    private void CenterOnPrimaryScreen()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = area.Left + Math.Max(0, (area.Width - Width) / 2);
        int y = area.Top + Math.Max(0, (area.Height - Height) / 2);
        Location = new Point(x, y);
    }

    private void OnDragAreaMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !_busy)
        {
            ReleaseCapture();
            SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
        }
    }

    private void OnFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape && !_busy)
        {
            Close();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
        }
    }

    private void OnFormShown(object? sender, EventArgs e)
    {
        if (_autoStart && !_autoStarted)
        {
            _autoStarted = true;
            BeginInvoke(new Action(() =>
            {
                bool star = _detection.HasStarward && (_preselected is null || _preselected.Contains(InstallerApplication.StarwardTarget));
                bool mihoyo = _detection.HasMiHoYo && (_preselected is null || _preselected.Contains(InstallerApplication.MiHoYoTarget));
                if (star || mihoyo)
                {
                    BeginInstall(star ? _starAction : LauncherOperation.None, mihoyo ? _mihoyoAction : LauncherOperation.None, _pendingPluginDirectory, _pendingHideFolder);
                }
                else
                {
                    Close();
                }
            }));
        }
    }

    private void StartPageAnimation()
    {
        _pageAnimTimer.Stop();
        _pageAnimStart = Environment.TickCount64;
        _pageHost.Top = TopBarHeight + PageSlide;
        _pageAnimTimer.Start();
    }

    private void OnPageAnimTick(object? sender, EventArgs e)
    {
        double t = Math.Clamp((Environment.TickCount64 - _pageAnimStart) / 190.0, 0, 1);
        double eased = 1 - Math.Pow(1 - t, 3);
        _pageHost.Top = TopBarHeight + (int)Math.Round(PageSlide * (1 - eased));
        if (t >= 1)
        {
            _pageHost.Top = TopBarHeight;
            _pageAnimTimer.Stop();
        }
    }

    private void SetPageHeight(int height)
    {
        _pageHeight = height;
        _pageHost.Size = new Size(FormWidth, height);
        ClientSize = new Size(FormWidth, TopBarHeight + height);
    }

    private int GetMaxFittingPageHeight()
    {
        Rectangle workingArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int dpi = DeviceDpi;
        if (!IsHandleCreated)
        {
            try
            {
                using Graphics graphics = Graphics.FromHwnd(IntPtr.Zero);
                dpi = Math.Max(dpi, (int)Math.Round(graphics.DpiX));
            }
            catch (Exception)
            {
            }
        }
        double scale = Math.Max(1.0, dpi / 96.0);
        int available = (int)Math.Floor(workingArea.Height / scale) - TopBarHeight;
        return Math.Max(200, available);
    }

    private void ClearPage()
    {
        _starCheck = null;
        _mihoyoCheck = null;
        _hideCheck = null;
        _pathBox = null;
        _selectionError = null;
        _selectionScroll = null;
        _progressBar = null;
        _progressPercent = null;
        _progressDetail = null;
        _primaryActionButton = null;
        _pageHost.AutoScroll = false;
        _pageHost.AutoScrollMinSize = Size.Empty;
        _pageHost.AutoScrollPosition = Point.Empty;
        _pageHost.SuspendLayout();
        while (_pageHost.Controls.Count > 0)
        {
            Control control = _pageHost.Controls[0];
            _pageHost.Controls.RemoveAt(0);
            control.Dispose();
        }
        _pageHost.ResumeLayout();
    }

    private static Label MakeLabel(string text, float size, Color color, int x, int y, int width = 0, int height = 0, FontStyle style = FontStyle.Regular, Color? backColor = null)
    {
        var label = new Label
        {
            Text = text,
            Font = AbyssTheme.Font(size, style),
            ForeColor = color,
            BackColor = backColor ?? AbyssTheme.Background,
            Location = new Point(x, y),
            AutoSize = width == 0,
        };
        if (width > 0)
        {
            label.AutoSize = false;
            label.Size = new Size(width, height);
        }
        return label;
    }

    private void ShowSelection()
    {
        ClearPage();
        EnterSelectionPage();
        bool hasStar = _detection.HasStarward;
        bool hasMiHoYo = _detection.HasMiHoYo;
        int minimumHeight = hasStar || hasMiHoYo ? MinimumSelectionPageHeight : 470;
        int pageHeight = Math.Min(minimumHeight, GetMaxFittingPageHeight());
        SetPageHeight(pageHeight);
        _closeButton.Enabled = true;

        var selectionScroll = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(FormWidth, Math.Max(80, pageHeight - SelectionScrollBottomReserve)),
            AutoScroll = true,
            BackColor = AbyssTheme.Background,
        };
        _selectionScroll = selectionScroll;
        _pageHost.Controls.Add(selectionScroll);

        bool anyInjected = (_detection.HasStarward && _detection.StarwardInjection is LauncherInjectionState.Current or LauncherInjectionState.Outdated)
            || (_detection.HasMiHoYo && (_detection.MiHoYoInjection is LauncherInjectionState.Current or LauncherInjectionState.Outdated
                || _detection.MiHoYoSupportedInjection is LauncherInjectionState.Current or LauncherInjectionState.Outdated));
        selectionScroll.Controls.Add(MakeLabel(anyInjected ? "插件注入管理" : "安装插件注入", 20f, AbyssTheme.Text, 32, 4, style: FontStyle.Bold));
        if (!hasStar && !hasMiHoYo)
        {
            BuildEmptyState(pageHeight, selectionScroll);
            StartPageAnimation();
            return;
        }

        int y = 52;
        if (hasStar)
        {
            bool supported = StarwardVersion.Matches(_detection.Starward.Version, StarwardPayloadVersion);
            LauncherInjectionState injection = _detection.StarwardInjection;
            string versionTag = _detection.Starward.Version is { Length: > 0 } v ? "v" + v : "已安装";
            string tag = injection == LauncherInjectionState.Current ? "已安装注入" : injection == LauncherInjectionState.Outdated ? "检测到旧版本" : versionTag;
            Color tagColor = injection == LauncherInjectionState.Current ? AbyssTheme.Green : injection == LauncherInjectionState.Outdated ? AbyssTheme.Accent : supported ? AbyssTheme.Green : AbyssTheme.Accent;
            var card = CreateLauncherCard(
                true,
                "Starward",
                _detection.Starward.InstallDirectory!,
                tag,
                tagColor,
                injection == LauncherInjectionState.Outdated ? "可更新到当前版本" : (!supported ? "将恢复内置增强版" : null),
                _preselected is null || _preselected.Contains(InstallerApplication.StarwardTarget),
                true,
                injection,
                out AbyssCheckBox starCheck,
                y);
            _starCheck = starCheck;
            selectionScroll.Controls.Add(card);
            y = card.Bottom + LauncherCardSpacing;
        }
        if (hasMiHoYo)
        {
            bool supported = MiHoYoLauncherInstaller.IsInstallationSupported(_detection.MiHoYo);
            LauncherInjectionState activeInjection = _detection.MiHoYoInjection;
            bool legacyInjection = !supported && _detection.MiHoYoSupportedInjection is LauncherInjectionState.Current or LauncherInjectionState.Outdated;
            LauncherInjectionState injection = supported ? activeInjection : LauncherInjectionState.Unknown;
            bool injected = supported && injection is LauncherInjectionState.Current or LauncherInjectionState.Outdated;
            string tag;
            Color tagColor;
            if (legacyInjection)
            {
                tag = "旧版注入待卸载";
                tagColor = AbyssTheme.Accent;
            }
            else if (!supported)
            {
                tag = "版本不兼容";
                tagColor = AbyssTheme.Red;
            }
            else
            {
                tag = injection == LauncherInjectionState.Current ? "已安装注入" : injection == LauncherInjectionState.Outdated ? "检测到旧版本" : "v" + _detection.MiHoYo.Version;
                tagColor = injection == LauncherInjectionState.Current ? AbyssTheme.Green : injection == LauncherInjectionState.Outdated ? AbyssTheme.Accent : AbyssTheme.Green;
            }
            bool initiallyChecked = legacyInjection
                ? _preselected is null || _preselected.Contains(InstallerApplication.MiHoYoTarget)
                : supported && (_preselected is null || _preselected.Contains(InstallerApplication.MiHoYoTarget));
            var card = CreateLauncherCard(
                false,
                "米哈游启动器",
                _detection.MiHoYo.InstallDirectory!,
                tag,
                tagColor,
                injected || legacyInjection ? null : supported ? "安装后替换原版启动方式" : $"仅支持 {MiHoYoPayloadVersion}",
                initiallyChecked,
                supported || legacyInjection,
                injection,
                out AbyssCheckBox mihoyoCheck,
                y,
                legacyUninstallOnly: legacyInjection);
            _mihoyoCheck = mihoyoCheck;
            selectionScroll.Controls.Add(card);
            y = card.Bottom + LauncherCardSpacing;
        }

        var shared = new AbyssRoundedPanel
        {
            Location = new Point(32, y),
            Size = new Size(FormWidth - 64, 64),
            FillColor = AbyssTheme.Surface,
            BorderColor = AbyssTheme.Border,
            CornerRadius = 12,
        };
        shared.Controls.Add(MakeLabel("内置插件 · 5 个", 11.5f, AbyssTheme.Text, 18, 8, backColor: AbyssTheme.Surface, style: FontStyle.Bold));
        shared.Controls.Add(MakeLabel("FufuLauncher-Plugin · 显示全队技能CD · 帧数显示 · 自动拾取 · Drop-Plugin", 9.0f, AbyssTheme.TextSecondary, 18, 32, FormWidth - 64 - 28, 22, backColor: AbyssTheme.Surface));
        selectionScroll.Controls.Add(shared);
        y = shared.Bottom + SelectionSectionSpacing;

        BuildPluginLocationPanel(y, selectionScroll);
        int contentBottom = y + PluginLocationPanelHeight;
        int desiredHeight = Math.Max(minimumHeight, contentBottom + SelectionFooterHeight);
        pageHeight = Math.Max(140, Math.Min(desiredHeight, GetMaxFittingPageHeight()));
        SetPageHeight(pageHeight);
        selectionScroll.Size = new Size(FormWidth, Math.Max(80, pageHeight - SelectionScrollBottomReserve));
        selectionScroll.AutoScrollMinSize = new Size(0, contentBottom + 8);

        _selectionError = MakeLabel("", 9.2f, AbyssTheme.Red, 34, pageHeight - 76, 300, 40);
        _selectionError.Visible = false;
        _pageHost.Controls.Add(_selectionError);

        var hint = MakeLabel("点击开始安装后会自动关闭正在运行的启动器", 8.4f, AbyssTheme.Muted, 34, pageHeight - 44, 306, 24);
        _pageHost.Controls.Add(hint);

        var installButton = new AbyssButton
        {
            Text = "开始安装",
            Primary = true,
            Location = new Point(FormWidth - 32 - 140, pageHeight - 68),
            Size = new Size(140, 42),
        };
        installButton.Click += OnInstallClicked;
        _primaryActionButton = installButton;
        _pageHost.Controls.Add(installButton);
        RefreshPrimaryActionText();

        var cancelButton = new AbyssButton
        {
            Text = "取消",
            Location = new Point(FormWidth - 32 - 140 - 12 - 96, pageHeight - 68),
            Size = new Size(96, 42),
        };
        cancelButton.Click += (_, _) => Close();
        _pageHost.Controls.Add(cancelButton);
        StartPageAnimation();
    }

    private void BuildPluginLocationPanel(int y, Control host)
    {
        var panel = new AbyssRoundedPanel
        {
            Location = new Point(32, y),
            Size = new Size(FormWidth - 64, PluginLocationPanelHeight),
            FillColor = AbyssTheme.Surface,
            BorderColor = AbyssTheme.Border,
            CornerRadius = 12,
        };
        panel.Controls.Add(MakeLabel("插件安装位置", 10.5f, AbyssTheme.Accent, 18, 9, backColor: AbyssTheme.Surface));

        var defaultButton = new AbyssButton
        {
            Text = "默认位置",
            Compact = true,
            Location = new Point(panel.Width - 18 - 78, 6),
            Size = new Size(78, 24),
        };
        defaultButton.Click += (_, _) =>
        {
            _pluginDirectory = PluginLocation.DefaultRootPath;
            if (_pathBox is not null)
            {
                _pathBox.Text = _pluginDirectory;
                _pathBox.Focus();
                _pathBox.SelectionStart = _pathBox.TextLength;
            }
            if (_selectionError is not null)
            {
                _selectionError.Visible = false;
            }
        };
        panel.Controls.Add(defaultButton);

        var inputPanel = new AbyssRoundedPanel
        {
            Location = new Point(18, 36),
            Size = new Size(panel.Width - 18 - 88 - 8, 34),
            FillColor = Color.FromArgb(36, 40, 46),
            BorderColor = AbyssTheme.Border,
            CornerRadius = 7,
        };
        var box = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = inputPanel.FillColor,
            ForeColor = AbyssTheme.Text,
            Font = AbyssTheme.Font(9.6f),
            Location = new Point(11, 8),
            Width = inputPanel.Width - 22,
            Text = _pluginDirectory,
        };
        box.TextChanged += (_, _) =>
        {
            _pluginDirectory = box.Text.Trim();
            if (_selectionError is not null)
            {
                _selectionError.Visible = false;
            }
        };
        box.Enter += (_, _) =>
        {
            inputPanel.BorderColor = Color.FromArgb(166, 146, 60);
            inputPanel.Invalidate();
        };
        box.Leave += (_, _) =>
        {
            inputPanel.BorderColor = AbyssTheme.Border;
            inputPanel.Invalidate();
        };
        inputPanel.Controls.Add(box);
        panel.Controls.Add(inputPanel);
        _pathBox = box;

        var browseButton = new AbyssButton
        {
            Text = "浏览…",
            Compact = true,
            Location = new Point(inputPanel.Right + 8, 36),
            Size = new Size(78, 34),
        };
        browseButton.Click += OnBrowsePluginDirectory;
        panel.Controls.Add(browseButton);

        var hideCheck = new AbyssCheckBox
        {
            Location = new Point(18, 78),
            Size = new Size(20, 20),
            Checked = _hidePluginFolder,
        };
        hideCheck.CheckedChanged += (_, _) => _hidePluginFolder = hideCheck.Checked;
        var hideLabel = MakeLabel("隐藏此文件夹", 9.2f, AbyssTheme.Muted, 44, 77, panel.Width - 62, 22, backColor: AbyssTheme.Surface);
        hideLabel.Click += (_, _) => hideCheck.Checked = !hideCheck.Checked;
        panel.Controls.Add(hideCheck);
        panel.Controls.Add(hideLabel);
        _hideCheck = hideCheck;
        host.Controls.Add(panel);
    }

    private void OnBrowsePluginDirectory(object? sender, EventArgs e)
    {
        string initial = _pluginDirectory;
        try
        {
            if (!Path.IsPathFullyQualified(initial))
            {
                initial = PluginLocation.DefaultRootPath;
            }
            while (!string.IsNullOrEmpty(initial) && !Directory.Exists(initial))
            {
                string? parent = Path.GetDirectoryName(initial);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, initial, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                initial = parent;
            }
        }
        catch (Exception)
        {
            initial = PluginLocation.DefaultRootPath;
        }
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择插件安装位置",
            ShowNewFolderButton = true,
            SelectedPath = Directory.Exists(initial) ? initial : "",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _pluginDirectory = dialog.SelectedPath;
            if (_pathBox is not null)
            {
                _pathBox.Text = _pluginDirectory;
            }
            if (_selectionError is not null)
            {
                _selectionError.Visible = false;
            }
        }
    }

    private void BuildEmptyState(int pageHeight, Control scrollHost)
    {
        var panel = new AbyssRoundedPanel
        {
            Location = new Point(32, 98),
            Size = new Size(FormWidth - 64, 168),
            FillColor = AbyssTheme.Surface,
            BorderColor = AbyssTheme.Border,
            CornerRadius = 14,
        };
        var icon = new AbyssStatusIcon { Kind = AbyssStatusKind.Warning, Location = new Point(24, 38), Size = new Size(58, 58) };
        panel.Controls.Add(icon);
        panel.Controls.Add(MakeLabel("未检测到 Starward 或米哈游启动器", 13f, AbyssTheme.Text, 102, 34, backColor: AbyssTheme.Surface));
        panel.Controls.Add(MakeLabel("请先安装至少一个启动器", 9.5f, AbyssTheme.Muted, 102, 68, FormWidth - 64 - 130, 30, backColor: AbyssTheme.Surface));
        scrollHost.Controls.Add(panel);
        var retry = new AbyssButton { Text = "重新检测", Primary = true, Location = new Point(FormWidth - 32 - 140, pageHeight - 68), Size = new Size(140, 42) };
        retry.Click += (_, _) =>
        {
            _detection = InstallerApplication.Detect();
            ShowSelection();
        };
        _pageHost.Controls.Add(retry);
        var exit = new AbyssButton { Text = "退出", Location = new Point(FormWidth - 32 - 140 - 12 - 96, pageHeight - 68), Size = new Size(96, 42) };
        exit.Click += (_, _) => Close();
        _pageHost.Controls.Add(exit);
    }

    private AbyssRoundedPanel CreateLauncherCard(
        bool isStarward,
        string title,
        string path,
        string tag,
        Color tagColor,
        string? note,
        bool initiallyChecked,
        bool enabled,
        LauncherInjectionState injection,
        out AbyssCheckBox check,
        int y,
        bool legacyUninstallOnly = false)
    {
        bool injected = injection is LauncherInjectionState.Current or LauncherInjectionState.Outdated;
        bool actionRow = injected || legacyUninstallOnly;
        int cardHeight = actionRow ? 112 : 100;
        var card = new AbyssRoundedPanel
        {
            Location = new Point(32, y),
            Size = new Size(FormWidth - 64, cardHeight),
            FillColor = AbyssTheme.Surface,
            BorderColor = AbyssTheme.Border,
            CornerRadius = 12,
        };
        AbyssCheckBox box = new()
        {
            Location = new Point(18, actionRow ? 39 : 34),
            Size = new Size(24, 24),
            Enabled = enabled,
            Checked = enabled && initiallyChecked,
        };
        check = box;
        card.Controls.Add(box);
        if (isStarward)
        {
            card.Controls.Add(new AbyssStarwardBadge { Location = new Point(72, actionRow ? 29 : 24), Size = new Size(44, 44) });
        }
        else
        {
            card.Controls.Add(new AbyssLogoBadge { Location = new Point(72, actionRow ? 29 : 24), Size = new Size(44, 44) });
        }
        card.Controls.Add(MakeLabel(title, 11.5f, enabled ? AbyssTheme.Text : AbyssTheme.Muted, 132, actionRow ? 13 : 16, backColor: AbyssTheme.Surface));
        var tagLabel = MakeLabel(tag, 9f, tagColor, FormWidth - 64 - 140, actionRow ? 15 : 19, 122, 20, backColor: AbyssTheme.Surface);
        tagLabel.TextAlign = ContentAlignment.TopRight;
        card.Controls.Add(tagLabel);
        card.Controls.Add(MakeLabel(path, 9.1f, AbyssTheme.Muted, 132, actionRow ? 36 : 42, FormWidth - 64 - 152, 26, backColor: AbyssTheme.Surface));
        if (!string.IsNullOrEmpty(note) && !actionRow)
        {
            card.Controls.Add(MakeLabel(note, 8.7f, enabled ? AbyssTheme.Accent : AbyssTheme.Red, 132, 69, FormWidth - 64 - 152, 22, backColor: AbyssTheme.Surface));
        }
        if (legacyUninstallOnly && !isStarward)
        {
            _mihoyoAction = LauncherOperation.Uninstall;
            var legacyUninstall = new AbyssButton
            {
                Text = "卸载旧版注入",
                Compact = true,
                Location = new Point(132, 64),
                Size = new Size(122, 27),
                Primary = true,
            };
            legacyUninstall.Click += (_, _) =>
            {
                _mihoyoAction = LauncherOperation.Uninstall;
                if (!box.Checked)
                {
                    box.Checked = true;
                }
                RefreshPrimaryActionText();
            };
            card.Controls.Add(legacyUninstall);
        }
        else if (hasInjectionActions(isStarward, injection, enabled))
        {
            LauncherOperation defaultAction = injection == LauncherInjectionState.Outdated ? LauncherOperation.Update : LauncherOperation.Reinstall;
            bool allowUninstall = StarwardInjectionMaintenance.CanDirectUninstall(injection);
            LauncherOperation? initialOverride = isStarward ? _initialStarAction : _initialMiHoYoAction;
            if (initialOverride is LauncherOperation.Update or LauncherOperation.Reinstall
                || (initialOverride == LauncherOperation.Uninstall && allowUninstall))
            {
                defaultAction = initialOverride.Value;
            }
            if (isStarward) _starAction = defaultAction; else _mihoyoAction = defaultAction;
            var primaryOption = new AbyssButton
            {
                Text = injection == LauncherInjectionState.Outdated ? "更新注入" : "重新安装注入",
                Compact = true,
                Location = new Point(132, 64),
                Size = new Size(110, 27),
                Primary = defaultAction != LauncherOperation.Uninstall,
            };
            AbyssButton? uninstallOption = allowUninstall ? new AbyssButton
            {
                Text = "卸载注入",
                Compact = true,
                Location = new Point(250, 64),
                Size = new Size(92, 27),
                Primary = defaultAction == LauncherOperation.Uninstall,
            } : null;
            void SelectAction(LauncherOperation operation)
            {
                if (operation == LauncherOperation.Uninstall && !allowUninstall)
                {
                    operation = LauncherOperation.Update;
                }
                if (isStarward) _starAction = operation; else _mihoyoAction = operation;
                primaryOption.Primary = operation != LauncherOperation.Uninstall;
                if (uninstallOption is not null) uninstallOption.Primary = operation == LauncherOperation.Uninstall;
                primaryOption.Invalidate();
                uninstallOption?.Invalidate();
                if (!box.Checked) box.Checked = true;
                RefreshPrimaryActionText();
            }
            primaryOption.Click += (_, _) => SelectAction(injection == LauncherInjectionState.Outdated ? LauncherOperation.Update : LauncherOperation.Reinstall);
            if (uninstallOption is not null)
            {
                uninstallOption.Click += (_, _) => SelectAction(LauncherOperation.Uninstall);
            }
            card.Controls.Add(primaryOption);
            if (uninstallOption is not null)
            {
                card.Controls.Add(uninstallOption);
            }
        }
        else if (isStarward)
        {
            _starAction = LauncherOperation.Install;
        }
        else
        {
            _mihoyoAction = LauncherOperation.Install;
        }
        void RefreshCard()
        {
            bool active = box.Checked;
            card.BorderColor = active ? Color.FromArgb(112, 100, 44) : AbyssTheme.Border;
            card.Invalidate();
            if (_selectionError is not null)
            {
                _selectionError.Visible = false;
            }
        }
        box.CheckedChanged += (_, _) =>
        {
            if (isStarward)
            {
                _starSelected = box.Checked;
            }
            else
            {
                _mihoyoSelected = box.Checked;
            }
            RefreshCard();
            RefreshPrimaryActionText();
        };
        if (isStarward)
        {
            _starSelected = box.Checked;
        }
        else
        {
            _mihoyoSelected = box.Checked;
        }
        RefreshCard();
        RefreshPrimaryActionText();
        EventHandler toggle = (_, _) =>
        {
            if (enabled)
            {
                box.Checked = !box.Checked;
            }
        };
        card.Click += toggle;
        foreach (Control child in card.Controls)
        {
            if (!ReferenceEquals(child, box) && child is not AbyssButton)
            {
                child.Click += toggle;
            }
        }
        return card;
    }

    private static bool hasInjectionActions(bool isStarward, LauncherInjectionState injection, bool enabled)
    {
        return enabled && injection is LauncherInjectionState.Current or LauncherInjectionState.Outdated;
    }

    private void RefreshPrimaryActionText()
    {
        if (_primaryActionButton is null)
        {
            return;
        }
        var operations = new List<LauncherOperation>();
        if (_detection.HasStarward && _starSelected) operations.Add(_starAction);
        if (_detection.HasMiHoYo && _mihoyoSelected) operations.Add(_mihoyoAction);
        _primaryActionButton.Text = InstallerActionPlanner.GetPrimaryActionText(operations);
        _primaryActionButton.Invalidate();
    }

    private void OnInstallClicked(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }
        bool star = _detection.HasStarward && _starCheck?.Checked == true;
        bool mihoyo = _detection.HasMiHoYo && _mihoyoCheck?.Checked == true;
        if (!star && !mihoyo)
        {
            bool miHoYoUnsupported = _detection.HasMiHoYo && !MiHoYoLauncherInstaller.IsInstallationSupported(_detection.MiHoYo);
            ShowSelectionError(miHoYoUnsupported
                ? "当前米哈游启动器版本暂未适配，无法安装它的插件注入。"
                : "请至少勾选一个要操作的启动器。");
            return;
        }
        LauncherOperation starOperation = star ? _starAction : LauncherOperation.None;
        LauncherOperation mihoyoOperation = mihoyo ? _mihoyoAction : LauncherOperation.None;
        if (InstallerActionPlanner.RequiresMixedActionConfirmation([starOperation, mihoyoOperation]))
        {
            var actions = new List<string>();
            if (starOperation != LauncherOperation.None)
            {
                actions.Add($"Starward：{InstallerActionPlanner.DescribeOperation(starOperation)}插件注入");
            }
            if (mihoyoOperation != LauncherOperation.None)
            {
                actions.Add($"米哈游启动器：{InstallerActionPlanner.DescribeOperation(mihoyoOperation)}插件注入");
            }
            string message = "本次将执行包含卸载的组合操作：\n\n"
                + string.Join("\n", actions)
                + "\n\n卸载只会恢复对应启动器的原版运行方式，共享插件和个人配置会保留。是否继续？";
            if (MessageBox.Show(this, message, "确认组合操作", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }
        }
        bool needsPluginPath = starOperation is LauncherOperation.Install or LauncherOperation.Reinstall or LauncherOperation.Update
            || mihoyoOperation is LauncherOperation.Install or LauncherOperation.Reinstall or LauncherOperation.Update;
        string raw = _pathBox?.Text.Trim() ?? "";
        if (needsPluginPath)
        {
            if (raw.Length == 0)
            {
                ShowSelectionError("请填写插件安装位置。");
                return;
            }
            if (!Path.IsPathFullyQualified(raw))
            {
                ShowSelectionError(@"插件安装位置必须是完整路径，例如 C:\Users\你的用户名\Documents\Abyss。");
                return;
            }
        }
        string full;
        try
        {
            full = needsPluginPath || string.IsNullOrWhiteSpace(raw) ? PluginLocation.NormalizeDirectory(raw) : _pluginDirectory;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowSelectionError($"插件安装位置无效：{ex.Message}");
            return;
        }
        if (File.Exists(full))
        {
            ShowSelectionError("插件安装位置是一个文件，请选择文件夹路径。");
            return;
        }
        string? root = Path.GetPathRoot(full);
        if (needsPluginPath && !string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            ShowSelectionError("请不要直接选择磁盘根目录，请选择一个文件夹。");
            return;
        }
        _pluginDirectory = full;
        if (_pathBox is not null && _pathBox.Text != full)
        {
            _pathBox.Text = full;
        }
        bool hideFolder = _hideCheck?.Checked == true;
        if (!InstallerApplication.IsAdministrator())
        {
            if (InstallerApplication.TryElevate(starOperation, mihoyoOperation, full, hideFolder, out string? error))
            {
                Close();
            }
            else
            {
                ShowSelectionError(error ?? "无法请求管理员权限。");
            }
            return;
        }
        BeginInstall(starOperation, mihoyoOperation, full, hideFolder);
    }

    private void ShowSelectionError(string message)
    {
        if (_selectionError is not null)
        {
            _selectionError.Text = message;
            _selectionError.Visible = true;
        }
    }

    private async void BeginInstall(LauncherOperation starOperation, LauncherOperation mihoyoOperation, string pluginDirectory, bool hideFolder)
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        _starSelected = starOperation != LauncherOperation.None;
        _mihoyoSelected = mihoyoOperation != LauncherOperation.None;
        _pendingStarAction = starOperation;
        _pendingMiHoYoAction = mihoyoOperation;
        _pendingPluginDirectory = pluginDirectory;
        _pendingHideFolder = hideFolder;
        _closeButton.Enabled = false;
        ShowProgress(starOperation, mihoyoOperation, pluginDirectory, hideFolder);
        AbyssInstallSummary summary;
        try
        {
            AbyssDetection detection = _detection;
            summary = await Task.Run(() => InstallerApplication.ExecutePlan(detection, starOperation, mihoyoOperation, pluginDirectory, hideFolder, ReportProgress));
        }
        catch (Exception ex)
        {
            summary = new AbyssInstallSummary { StarwardSelected = starOperation != LauncherOperation.None, MiHoYoSelected = mihoyoOperation != LauncherOperation.None, FatalError = ex.Message };
        }
        _busy = false;
        _closeButton.Enabled = true;
        ExitCode = summary.NeedsAttention ? InstallerApplication.ExitInstallFailed : InstallerApplication.ExitSuccess;
        ShowResult(summary);
    }

    private void ReportProgress(int percent, string message)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        try
        {
            BeginInvoke(new Action(() => UpdateProgress(percent, message)));
        }
        catch (Exception)
        {
        }
    }

    private void UpdateProgress(int percent, string message)
    {
        if (IsDisposed || _progressBar is null)
        {
            return;
        }
        int clamped = Math.Clamp(percent, 0, 100);
        _progressBar.Value = clamped;
        if (_progressPercent is not null)
        {
            _progressPercent.Text = clamped + "%";
        }
        if (_progressDetail is not null && !string.IsNullOrWhiteSpace(message))
        {
            _progressDetail.Text = message;
        }
    }

    private void ShowProgress(LauncherOperation starOperation, LauncherOperation mihoyoOperation, string pluginDirectory, bool hideFolder)
    {
        ClearPage();
        LeaveSelectionPage(InstallerPage.Progress);
        SetPageHeight(396);
        bool starward = starOperation != LauncherOperation.None;
        bool mihoyo = mihoyoOperation != LauncherOperation.None;
        bool pureUninstall = (starward || mihoyo) && (!starward || starOperation == LauncherOperation.Uninstall) && (!mihoyo || mihoyoOperation == LauncherOperation.Uninstall);
        _pageHost.Controls.Add(MakeLabel(pureUninstall ? "正在卸载启动器插件注入" : "正在处理启动器插件注入", 14f, AbyssTheme.Text, 32, 18));
        _pageHost.Controls.Add(MakeLabel("请稍候", 9.5f, AbyssTheme.Muted, 33, 54));
        static string Describe(string name, LauncherOperation operation) => operation switch
        {
            LauncherOperation.Uninstall => name + "（卸载注入）",
            LauncherOperation.Reinstall => name + "（重新安装注入）",
            LauncherOperation.Update => name + "（更新注入）",
            _ => name + "（安装注入）",
        };
        var targets = new List<string>();
        if (starward) targets.Add(Describe("Starward", starOperation));
        if (mihoyo) targets.Add(Describe("米哈游启动器", mihoyoOperation));
        _pageHost.Controls.Add(MakeLabel("操作目标：" + string.Join("、", targets), 9.2f, AbyssTheme.Accent, 33, 84, FormWidth - 66, 20));
        string directoryText = pureUninstall ? "插件与个人配置将保留：" + pluginDirectory : "插件目录：" + pluginDirectory + (hideFolder ? "（安装后隐藏）" : "");
        _pageHost.Controls.Add(MakeLabel(directoryText, 9.1f, AbyssTheme.Muted, 33, 108, FormWidth - 66, 20));
        _progressPercent = MakeLabel("0%", 11f, AbyssTheme.Accent, FormWidth - 32 - 80, 133, 80, 22);
        _progressPercent.TextAlign = ContentAlignment.TopRight;
        _pageHost.Controls.Add(_progressPercent);
        _progressBar = new AbyssProgressBar { Location = new Point(32, 160), Size = new Size(FormWidth - 64, 10), Value = 0 };
        _pageHost.Controls.Add(_progressBar);
        _progressDetail = MakeLabel("正在准备…", 10f, AbyssTheme.TextSecondary, 33, 188, FormWidth - 66, 48);
        _pageHost.Controls.Add(_progressDetail);
        _pageHost.Controls.Add(MakeLabel("处理过程中请勿关闭此窗口", 9f, AbyssTheme.Dim, 33, 352));
        StartPageAnimation();
    }

    private void ShowResult(AbyssInstallSummary summary)
    {
        ClearPage();
        LeaveSelectionPage(InstallerPage.Result);
        int pageHeight = 500;
        SetPageHeight(pageHeight);
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(
            _pendingStarAction,
            _pendingMiHoYoAction,
            summary.HasFailure,
            summary.AnySuccess,
            summary.MiHoYoLegacyRetained));
        AbyssStatusKind overall = headline.Tone switch
        {
            InstallerResultTone.Success => AbyssStatusKind.Success,
            InstallerResultTone.Warning => AbyssStatusKind.Warning,
            _ => AbyssStatusKind.Error,
        };
        var icon = new AbyssStatusIcon { Kind = overall, Location = new Point(32, 24), Size = new Size(58, 58) };
        _pageHost.Controls.Add(icon);
        _pageHost.Controls.Add(MakeLabel(headline.Title, 14f, AbyssTheme.Text, 108, 23));
        _pageHost.Controls.Add(MakeLabel(headline.Subtitle, 9.5f, AbyssTheme.Muted, 109, 60, FormWidth - 140, 22));

        var details = new AbyssRoundedPanel
        {
            Location = new Point(32, 108),
            Size = new Size(FormWidth - 64, 200),
            FillColor = AbyssTheme.Surface,
            BorderColor = AbyssTheme.Border,
            CornerRadius = 14,
        };
        int y = 14;
        if (summary.FatalError is not null)
        {
            AddResultRow(details, ref y, AbyssStatusKind.Error, "安装器", summary.FatalError);
        }
        if (summary.StarwardSelected)
        {
            if (summary.StarwardUninstallResult is not null)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Success, "Starward", "插件注入已卸载，Starward 已恢复原版运行方式。");
            }
            else if (summary.StarwardResult is not null)
            {
                InstallResult r = summary.StarwardResult;
                AddResultRow(details, ref y, AbyssStatusKind.Success, "Starward", InstallerOutcomePresenter.StarwardDetail(_pendingStarAction, r.Outcome, r.TargetDirectory, r.InstalledVersion));
            }
            else
            {
                AddResultRow(details, ref y, AbyssStatusKind.Error, "Starward", summary.StarwardError ?? "操作未执行。");
            }
        }
        if (summary.PluginDeployment is not null)
        {
            InstallResult p = summary.PluginDeployment;
            AddResultRow(details, ref y, AbyssStatusKind.Success,
                InstallerOutcomePresenter.SharedPluginsTitle(summary.PluginHidden),
                InstallerOutcomePresenter.SharedPluginsDetail(p.InstalledPlugins.Count, p.PreservedPlugins.Count, p.PluginDirectory));
        }
        else if (summary.PluginError is not null)
        {
            AddResultRow(details, ref y, AbyssStatusKind.Error, "共享插件", summary.PluginError);
        }
        if (summary.HideError is not null)
        {
            AddResultRow(details, ref y, AbyssStatusKind.Error, "隐藏文件夹", summary.HideError);
        }
        if (summary.SettingsError is not null)
        {
            AddResultRow(details, ref y, AbyssStatusKind.Error, "插件配置", summary.SettingsError);
        }
        if (summary.MiHoYoSelected)
        {
            if (summary.MiHoYoUninstalled && summary.MiHoYoResult is null && summary.MiHoYoError is null)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Success, "米哈游启动器", "插件注入已卸载，米哈游启动器已恢复原版界面。");
            }
            else if (summary.MiHoYoResult is not null)
            {
                MiHoYoPatchResult m = summary.MiHoYoResult;
                AbyssStatusKind rowKind = InstallerOutcomePresenter.MiHoYoRowTone(m.Outcome) == InstallerResultRowTone.Warning
                    ? AbyssStatusKind.Warning
                    : AbyssStatusKind.Success;
                AddResultRow(details, ref y, rowKind, "米哈游启动器", InstallerOutcomePresenter.MiHoYoDetail(_pendingMiHoYoAction, m.Outcome));
            }
            else if (summary.MiHoYoError is not null)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Error, "米哈游启动器", summary.MiHoYoError);
            }
        }
        if (summary.MiHoYoSelected || summary.InjectorComponentsRemoved)
        {
            if (summary.InjectorComponentsRemoved)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Success, "按需助手组件", "挂起启动助手与相关协议已移除。");
            }
            else if (summary.ServiceResult is not null)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Success, "挂起启动与设置代理", "挂起启动助手与设置代理已部署。");
            }
            else if (summary.ServiceError is not null)
            {
                AddResultRow(details, ref y, AbyssStatusKind.Error, "后台注入服务", summary.ServiceError);
            }
        }
        if (summary.RollbackFailed)
        {
            AddResultRow(details, ref y, AbyssStatusKind.Warning, "自动回滚", "自动回滚未能完整完成，请先不要启动或更新相关程序，并按下面的备份目录恢复。");
        }
        if (!string.IsNullOrWhiteSpace(summary.LogPath))
        {
            AddResultRow(details, ref y, AbyssStatusKind.Warning, "诊断日志", summary.LogPath);
        }
        if (!string.IsNullOrWhiteSpace(summary.BackupDirectory))
        {
            AddResultRow(details, ref y, AbyssStatusKind.Warning, "备份目录", summary.BackupDirectory);
        }
        details.Size = new Size(FormWidth - 64, y + 6);
        _pageHost.Controls.Add(details);

        int buttonsY = Math.Max(422, details.Bottom + 26);
        int desiredHeight = buttonsY + 42 + 28;
        int maxFittingHeight = GetMaxFittingPageHeight();
        if (desiredHeight > maxFittingHeight)
        {
            pageHeight = Math.Max(160, maxFittingHeight);
            _pageHost.AutoScroll = true;
            _pageHost.AutoScrollMinSize = new Size(FormWidth, desiredHeight);
        }
        else
        {
            pageHeight = desiredHeight;
        }
        SetPageHeight(pageHeight);
        var primary = new AbyssButton
        {
            Text = headline.OfferRetry ? "重试" : "完成",
            Primary = true,
            Location = new Point(FormWidth - 32 - 140, buttonsY),
            Size = new Size(140, 42),
        };
        if (headline.OfferRetry)
        {
            primary.Click += (_, _) => BeginInstall(_pendingStarAction, _pendingMiHoYoAction, _pendingPluginDirectory, _pendingHideFolder);
            var close = new AbyssButton { Text = "关闭", Location = new Point(FormWidth - 32 - 140 - 12 - 96, buttonsY), Size = new Size(96, 42) };
            close.Click += (_, _) => Close();
            _pageHost.Controls.Add(close);
        }
        else
        {
            primary.Click += (_, _) => Close();
        }
        _pageHost.Controls.Add(primary);
        StartPageAnimation();
    }

    private static void AddResultRow(AbyssRoundedPanel panel, ref int y, AbyssStatusKind kind, string title, string detail)
    {
        Color color = kind switch
        {
            AbyssStatusKind.Success => AbyssTheme.Green,
            AbyssStatusKind.Error => AbyssTheme.Red,
            AbyssStatusKind.Warning => AbyssTheme.Accent,
            _ => AbyssTheme.Blue,
        };
        string glyph = kind switch
        {
            AbyssStatusKind.Success => "✓",
            AbyssStatusKind.Error => "✕",
            AbyssStatusKind.Warning => "!",
            _ => "•",
        };
        int width = panel.Width - 72;
        var glyphLabel = new Label
        {
            Text = glyph,
            Font = AbyssTheme.Font(11.5f, FontStyle.Bold),
            ForeColor = color,
            BackColor = panel.FillColor,
            Location = new Point(18, y + 9),
            Size = new Size(24, 24),
            TextAlign = ContentAlignment.MiddleCenter,
        };
        var titleLabel = new Label
        {
            Text = title,
            Font = AbyssTheme.Font(10.5f, FontStyle.Regular),
            ForeColor = AbyssTheme.Text,
            BackColor = panel.FillColor,
            Location = new Point(48, y + 8),
            Size = new Size(width, 22),
            AutoEllipsis = true,
        };
        Font detailFont = AbyssTheme.Font(9.1f);
        Size measured = TextRenderer.MeasureText(detail, detailFont, new Size(width, 0), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
        int detailHeight = Math.Max(20, measured.Height + 2);
        var detailLabel = new Label
        {
            Text = detail,
            Font = detailFont,
            ForeColor = kind == AbyssStatusKind.Error ? Color.FromArgb(255, 164, 156) : AbyssTheme.Muted,
            BackColor = panel.FillColor,
            Location = new Point(48, y + 31),
            Size = new Size(width, detailHeight),
        };
        panel.Controls.Add(glyphLabel);
        panel.Controls.Add(titleLabel);
        panel.Controls.Add(detailLabel);
        y += 31 + detailHeight + 13;
    }
}
