using System.Runtime.InteropServices;

namespace Starward.PluginInjection.Installer;

internal sealed class DisclaimerDialog : Form
{
    private const int DialogWidth = 620;

    private const int DialogHeight = 696;

    public static string TermsFingerprint => DisclaimerTerms.Fingerprint;

    private readonly AbyssWindowButton _closeButton;

    private readonly TextBox _textBox;

    private readonly AbyssCheckBox _agreeCheck;

    private readonly Label _readStateLabel;

    private readonly Label _countdownLabel;

    private readonly Label _agreeLabel;

    private readonly AbyssButton _continueButton;

    private readonly System.Windows.Forms.Timer _scrollTimer = new() { Interval = 100 };

    private bool _reachedBottom;

    private bool _countdownDone;

    private long _countdownDeadline;

    private bool _accepted;

    public DisclaimerDialog()
    {
        Text = "免责声明与风险警告";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = AbyssTheme.Background;
        ForeColor = AbyssTheme.Text;
        Font = AbyssTheme.Font(9.5f);
        AutoScaleMode = AutoScaleMode.None;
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
        ClientSize = new Size(DialogWidth, DialogHeight);
        Load += (_, _) => CenterOnPrimaryScreen();

        var logo = new AbyssLogoBadge { Location = new Point(28, 15), Size = new Size(42, 42) };
        var title = new Label
        {
            Text = "免责声明与风险警告",
            Font = AbyssTheme.Font(13f),
            ForeColor = AbyssTheme.Text,
            BackColor = AbyssTheme.Background,
            AutoSize = true,
            Location = new Point(86, 23),
        };
        _closeButton = new AbyssWindowButton { Location = new Point(DialogWidth - 56, 15), Size = new Size(40, 34) };
        _closeButton.Click += (_, _) => Decline();
        var divider = new Panel { Location = new Point(28, 70), Size = new Size(DialogWidth - 56, 1), BackColor = Color.FromArgb(48, 52, 60) };
        Controls.Add(logo);
        Controls.Add(title);
        Controls.Add(_closeButton);
        Controls.Add(divider);
        foreach (Control draggable in new Control[] { this, logo, title })
        {
            draggable.MouseDown += OnDragAreaMouseDown;
        }

        var warningIcon = new AbyssStatusIcon { Kind = AbyssStatusKind.Warning, Location = new Point(32, 88), Size = new Size(46, 46) };
        Controls.Add(warningIcon);
        Controls.Add(MakeLabel("请完整阅读后再决定是否安装", 13f, AbyssTheme.Accent, 92, 86));
        Controls.Add(MakeLabel("继续操作涉及对启动器的修改、第三方 DLL 注入及账号风险。", 9.3f, AbyssTheme.TextSecondary, 93, 116));

        var textPanel = new AbyssRoundedPanel
        {
            Location = new Point(32, 148),
            Size = new Size(DialogWidth - 64, 380),
            FillColor = Color.FromArgb(38, 42, 48),
            BorderColor = AbyssTheme.Border,
            CornerRadius = 12,
        };
        _textBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(38, 42, 48),
            ForeColor = AbyssTheme.TextSecondary,
            Font = AbyssTheme.Font(9.5f),
            Location = new Point(16, 14),
            Size = new Size(textPanel.Width - 32, textPanel.Height - 28),
            Text = DisclaimerTerms.Text.Replace("\n", Environment.NewLine),
            TabStop = true,
            ShortcutsEnabled = true,
            WordWrap = true,
        };
        textPanel.Controls.Add(_textBox);
        Controls.Add(textPanel);

        _readStateLabel = MakeLabel("请向下滚动阅读至底部（0%）", 8.9f, AbyssTheme.Muted, 34, 540, 340, 22);
        Controls.Add(_readStateLabel);
        _countdownLabel = MakeLabel("冷静阅读倒计时：30 秒", 8.9f, AbyssTheme.Accent, DialogWidth - 34 - 230, 540, 230, 22);
        _countdownLabel.TextAlign = ContentAlignment.TopRight;
        Controls.Add(_countdownLabel);

        _agreeCheck = new AbyssCheckBox
        {
            Location = new Point(34, 574),
            Size = new Size(22, 22),
            Enabled = false,
        };
        _agreeCheck.CheckedChanged += (_, _) => UpdateContinueState();
        _scrollTimer.Tick += (_, _) =>
        {
            UpdateCountdown();
            CheckScrollPosition();
            if (_reachedBottom && _countdownDone)
            {
                _scrollTimer.Stop();
            }
        };
        Shown += (_, _) =>
        {
            _textBox.SelectionStart = 0;
            _textBox.SelectionLength = 0;
            try
            {
                SetWindowTheme(_textBox.Handle, "DarkMode_Explorer", null);
                int dark = 1;
                DwmSetWindowAttribute(_textBox.Handle, 20, ref dark, sizeof(int));
            }
            catch (Exception)
            {
            }
            _countdownDeadline = Environment.TickCount64 + 30000;
            _countdownDone = false;
            UpdateCountdown();
            _scrollTimer.Start();
            CheckScrollPosition();
        };
        _agreeLabel = MakeLabel("我已完整阅读全部内容，理解修改、账号、程序及数据风险，并自愿同意继续。", 9f, AbyssTheme.Muted, 66, 573, DialogWidth - 100, 42);
        _agreeLabel.Enabled = false;
        _agreeLabel.Click += (_, _) =>
        {
            if (_agreeCheck.Enabled)
            {
                _agreeCheck.Checked = !_agreeCheck.Checked;
            }
        };
        Controls.Add(_agreeCheck);
        Controls.Add(_agreeLabel);

        var decline = new AbyssButton { Text = "不同意并退出", Location = new Point(DialogWidth - 32 - 140 - 12 - 136, DialogHeight - 66), Size = new Size(136, 42) };
        decline.Click += (_, _) => Decline();
        _continueButton = new AbyssButton
        {
            Text = "同意并继续",
            Primary = true,
            Enabled = false,
            Location = new Point(DialogWidth - 32 - 140, DialogHeight - 66),
            Size = new Size(140, 42),
        };
        _continueButton.Click += (_, _) =>
        {
            if (!_reachedBottom || !_countdownDone || !_agreeCheck.Checked)
            {
                return;
            }
            _accepted = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        Controls.Add(decline);
        Controls.Add(_continueButton);

        FormClosed += (_, _) => _scrollTimer.Dispose();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Decline();
            }
        };
    }

    public bool Accepted => _accepted;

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

    private static Label MakeLabel(string text, float size, Color color, int x, int y, int width = 0, int height = 0)
    {
        var label = new Label
        {
            Text = text,
            Font = AbyssTheme.Font(size),
            ForeColor = color,
            BackColor = AbyssTheme.Background,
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

    private void CenterOnPrimaryScreen()
    {
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
    }

    private void OnDragAreaMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            ReleaseCapture();
            SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
        }
    }

    private void Decline()
    {
        _accepted = false;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private void UpdateCountdown()
    {
        if (_countdownDeadline == 0 || _countdownDone)
        {
            return;
        }
        long remainingMs = _countdownDeadline - Environment.TickCount64;
        if (remainingMs <= 0)
        {
            _countdownDone = true;
            _countdownLabel.Text = "倒计时已结束";
            _countdownLabel.ForeColor = AbyssTheme.Green;
            UpdateAgreementState();
            return;
        }
        int seconds = (int)Math.Ceiling(remainingMs / 1000.0);
        _countdownLabel.Text = $"冷静阅读倒计时：{seconds} 秒";
    }

    private void CheckScrollPosition()
    {
        if (_textBox.IsHandleCreated && _countdownDeadline != 0)
        {
            var info = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
            bool ok = GetScrollInfo(_textBox.Handle, SB_VERT, ref info);
            int maximum = info.nMax - (int)info.nPage + 1;
            bool atBottom = !ok || maximum <= 0 || info.nPos >= maximum - 1;
            int percent = maximum <= 0 ? 100 : Math.Clamp((int)Math.Round(100.0 * info.nPos / maximum), 0, 100);
            if (atBottom)
            {
                if (!_reachedBottom)
                {
                    _reachedBottom = true;
                    _readStateLabel.Text = _countdownDone ? "已阅读至底部，请勾选下方同意选项" : "已阅读至底部，请等待冷静阅读倒计时结束";
                    _readStateLabel.ForeColor = _countdownDone ? AbyssTheme.Green : AbyssTheme.Accent;
                    UpdateAgreementState();
                }
            }
            else if (!_reachedBottom)
            {
                _readStateLabel.Text = $"请向下滚动阅读至底部（{percent}%）";
            }
        }
    }

    private void UpdateAgreementState()
    {
        bool ready = _reachedBottom && _countdownDone;
        if (!ready && _agreeCheck.Checked)
        {
            _agreeCheck.Checked = false;
        }
        _agreeCheck.Enabled = ready;
        _agreeLabel.Enabled = ready;
        _agreeLabel.ForeColor = ready ? AbyssTheme.TextSecondary : AbyssTheme.Dim;
        if (_reachedBottom && _countdownDone)
        {
            _readStateLabel.Text = "已阅读至底部且倒计时结束，请勾选下方同意选项";
            _readStateLabel.ForeColor = AbyssTheme.Green;
        }
        UpdateContinueState();
    }

    private void UpdateContinueState()
    {
        _continueButton.Enabled = _reachedBottom && _countdownDone && _agreeCheck.Checked;
        _continueButton.Invalidate();
    }

    private const int SB_VERT = 1;
    private const uint SIF_ALL = 0x17;

    [StructLayout(LayoutKind.Sequential)]
    private struct SCROLLINFO
    {
        public uint cbSize;
        public uint fMask;
        public int nMin;
        public int nMax;
        public uint nPage;
        public int nPos;
        public int nTrackPos;
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetScrollInfo(IntPtr hwnd, int nBar, ref SCROLLINFO scrollInfo);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
