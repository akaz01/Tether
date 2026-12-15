// TetherService의 제어 창: 상태 표시, 네트워크 우선순위, 시작·중지, 기록.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Ui
{
    public const string FontName = "Malgun Gothic";
    private static readonly float Factor = ReadFactor();

    private static float ReadFactor()
    {
        using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero)) return graphics.DpiX / 96f;
    }

    // 96 DPI 기준 픽셀을 현재 화면 배율로 바꾼다.
    public static int S(int pixels) { return (int)Math.Round(pixels * Factor); }
    public static Padding Pad(int left, int top, int right, int bottom) { return new Padding(S(left), S(top), S(right), S(bottom)); }

    private const int CaptionColorAttribute = 35;
    private const int CornerPreferenceAttribute = 33;
    private const int RoundCornerPreference = 2;

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    // Windows 11의 둥근 창 모서리를 쓴다. 지원하지 않는 Windows에서는 그대로 둔다.
    public static void RoundCorners(Control control)
    {
        int preference = RoundCornerPreference;
        DwmSetWindowAttribute(control.Handle, CornerPreferenceAttribute, ref preference, sizeof(int));
    }

    // 숨긴 창은 Windows Forms가 안쪽 컨트롤을 만들지 않아 내부 메서드를 직접 불러 모두 만든다.
    public static void CreateAll(Control control)
    {
        var createControl = typeof(Control).GetMethod("CreateControl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
        if (createControl != null) createControl.Invoke(control, new object[] { true });
        else control.CreateControl();
    }

    // 화면 밖에서 한 번 그려 두면 처음 보여 줄 때 그리기 준비 시간이 없다.
    public static void PaintOnce(Control control)
    {
        using (var bitmap = new Bitmap(Math.Max(1, control.Width), Math.Max(1, control.Height)))
            control.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
    }

    // 다시 쓰는 대화 상자는 처음 위치를 기억하므로 열 때마다 부모 창 가운데로 옮긴다.
    public static void CenterOn(Form dialog, Form owner)
    {
        Rectangle area = Screen.FromControl(owner).WorkingArea;
        int left = owner.Left + (owner.Width - dialog.Width) / 2;
        int top = owner.Top + (owner.Height - dialog.Height) / 2;
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new Point(
            Math.Max(area.Left, Math.Min(left, area.Right - dialog.Width)),
            Math.Max(area.Top, Math.Min(top, area.Bottom - dialog.Height)));
    }

    public static void StyleTitleBar(Form form, Palette palette)
    {
        int captionColor = ColorTranslator.ToWin32(palette.Background);
        DwmSetWindowAttribute(form.Handle, CaptionColorAttribute, ref captionColor, sizeof(int));
    }
}

internal sealed class Palette
{
    public Color Background, Card, Divider, Text, Muted, Link, Primary, OnPrimary, Good, Warn, Bad, Ring, SwitchOn, SwitchOff;

    public static readonly Color Ink = Color.FromArgb(0x18, 0x1C, 0x26);
    public static readonly Color Blush = Color.FromArgb(0xFB, 0x92, 0xA0);
    public static readonly Color Slate = Color.FromArgb(0x94, 0xA3, 0xB8);
    public static readonly Color MascotTile = Color.FromArgb(0x1E, 0x24, 0x30);
    public static readonly Color Signal = Color.FromArgb(0x4A, 0xDE, 0x80);
    public static readonly Color SignalSearching = Color.FromArgb(0xFB, 0xBF, 0x24);

    public static readonly Palette Default = new Palette
    {
        Background = Color.FromArgb(0xF2, 0xF3, 0xF7),
        Card = Color.White,
        Divider = Color.FromArgb(0xE5, 0xE5, 0xEA),
        Text = Color.FromArgb(0x1C, 0x1C, 0x1E),
        Muted = Color.FromArgb(0x63, 0x63, 0x6A),
        Link = Color.FromArgb(0x00, 0x66, 0xCC),
        Primary = Color.FromArgb(0x15, 0x80, 0x3D),
        OnPrimary = Color.White,
        Good = Color.FromArgb(0x15, 0x80, 0x3D),
        Warn = Color.FromArgb(0xB4, 0x53, 0x09),
        Bad = Color.FromArgb(0xC8, 0x1E, 0x1E),
        Ring = Color.FromArgb(0x00, 0x66, 0xCC),
        SwitchOn = Color.FromArgb(0x22, 0xA3, 0x4F),
        SwitchOff = Color.FromArgb(0xC7, 0xC7, 0xCC)
    };
}

internal static class Watcher
{
    private const string ProcessName = "TetherService";
    private const string ServiceArgument = "--service";
    private const int KillWaitMs = 5000;
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string ServicePath = Path.Combine(Log.Dir, ProcessName + ".exe");
    private static readonly string ControlPath = Path.Combine(Log.Dir, TrayContext.ControlFileName);

    public static bool IsInstalled { get { return File.Exists(ServicePath); } }
    public static bool IsRunning { get { return IsServiceAlive && !Paused.IsOn; } }

    public static bool IsServiceAlive
    {
        get
        {
            System.Threading.Mutex mutex;
            if (!System.Threading.Mutex.TryOpenExisting(Service.MutexName, out mutex)) return false;
            mutex.Dispose();
            return true;
        }
    }

    // 트레이 프로그램 안에서 연 창도 설치본으로 본다. 그래야 원본 위치를 설치 폴더로 잘못 기억하지 않는다.
    private static bool IsInstalledCopy
    {
        get
        {
            return string.Equals(Application.ExecutablePath, ControlPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Application.ExecutablePath, ServicePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ZIP을 풀지 않고 실행하면 임시 폴더에서 돌아가고, 이 폴더는 ZIP 창을 닫으면 사라진다.
    private static bool IsTemporaryCopy
    {
        get
        {
            string localTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp") + Path.DirectorySeparatorChar;
            return new[] { Path.GetTempPath(), localTemp }.Any(folder => Application.ExecutablePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        }
    }

    // 이 파일이 사라지면 Tether를 제거한다. 다른 사본을 잠깐 연 것으로는 바꾸지 않는다.
    private static void RememberSource()
    {
        if (!IsInstalledCopy && !IsTemporaryCopy) SourceProgram.Remember(Application.ExecutablePath);
    }

    // 실행 중인 Tether.exe를 복사해 쓰므로 별도 설치가 필요 없다.
    public static void Start(bool autoStart)
    {
        if (IsTemporaryCopy) throw new InvalidOperationException("ZIP 압축을 푼 뒤 Tether.exe를 실행해 주세요.");
        RememberSource();
        Paused.Set(false);
        if (!IsServiceAlive)
        {
            CopyProgram();
            Launch();
        }
        SetAutoStart(autoStart);
    }

    // 프로그램은 살려 두고 동작만 멈춘다. 그래야 시계 옆 아이콘에서 다시 실행할 수 있다.
    public static void Stop()
    {
        Paused.Set(true);
        if (IsServiceAlive) return;
        if (!LidAction.Apply(LidAction.Sleep)) throw new InvalidOperationException("뚜껑 동작을 절전으로 되돌리지 못했습니다.");
    }

    // 뒤에서 도는 프로그램이 비정상 종료돼 뚜껑 설정이 남아 있으면 되돌린다.
    public static void RestoreIfServiceDead()
    {
        if (!IsInstalled || IsServiceAlive || LidAction.IsApplied(LidAction.Sleep)) return;
        if (LidAction.Apply(LidAction.Sleep)) Log.Write("프로그램이 꺼져 있어 뚜껑 동작을 절전으로 복원");
    }

    // 새 파일을 먼저 준비해 두어 복사가 실패해도 기존 프로그램을 잃지 않는다.
    public static void UpgradeIfNeeded()
    {
        if (!IsInstalled) return;
        if (SourceProgram.NeedsUpdate) RememberSource();
        if (IsSameBuild(ServicePath)) return;
        RememberSource();
        bool wasAlive = IsServiceAlive;
        string staged = ServicePath + ".new";
        File.Copy(Application.ExecutablePath, staged, true);
        KillService();
        try
        {
            File.Copy(staged, ServicePath, true);
            CopyControl();
        }
        finally
        {
            File.Delete(staged);
            if (wasAlive) Launch();
        }
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    private const int AnyProcess = -1;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    // 사용자가 연 이 프로그램만 창을 앞으로 가져올 권한이 있어, 미리 만들어 둔 창의 주인에게만 넘겨준다.
    // 프로세스 목록을 뒤지면 처음 한 번이 0.5초 넘게 걸려 창 제목으로 바로 찾는다.
    // 아직 창을 만들기 전(시작 직후 몇 초)이라 못 찾으면 어느 프로그램이든 받을 수 있게 둔다.
    private static void LetServiceComeForward()
    {
        IntPtr window = FindWindow(null, ControlProgram.WindowTitle);
        uint processId = 0;
        if (window != IntPtr.Zero) GetWindowThreadProcessId(window, out processId);
        AllowSetForegroundWindow(processId != 0 ? (int)processId : AnyProcess);
    }

    // 같은 버전이 이미 돌고 있으면 그쪽에 미리 만들어 둔 창을 띄우게 한다. 새 창을 만드는 것보다 훨씬 빠르다.
    // 버전이 다르면 업그레이드해야 하므로 넘기지 않는다.
    public static bool TryShowInService()
    {
        if (!IsServiceAlive || IsTemporaryCopy || !IsSameBuild(ServicePath)) return false;
        System.Threading.EventWaitHandle signal;
        if (!System.Threading.EventWaitHandle.TryOpenExisting(TrayContext.ShowSignalName, out signal)) return false;
        using (signal)
        {
            if (SourceProgram.NeedsUpdate) RememberSource();
            LetServiceComeForward();
            signal.Set();
        }
        return true;
    }

    private static bool IsSameBuild(string path)
    {
        var current = new FileInfo(Application.ExecutablePath);
        var other = new FileInfo(path);
        return other.Exists && other.Length == current.Length && other.LastWriteTimeUtc == current.LastWriteTimeUtc;
    }

    private static void CopyProgram()
    {
        Directory.CreateDirectory(Log.Dir);
        File.Copy(Application.ExecutablePath, ServicePath, true);
        CopyControl();
    }

    private static void CopyControl()
    {
        if (!IsInstalledCopy) File.Copy(Application.ExecutablePath, ControlPath, true);
    }

    // 작업 폴더를 물려받으면 사용자가 받은 폴더가 잠겨 지울 수 없다.
    private static void Launch()
    {
        var start = new ProcessStartInfo(ServicePath, ServiceArgument) { WorkingDirectory = Log.Dir };
        using (Process.Start(start)) { }
    }

    // 다른 사용자 세션의 프로그램은 건드리지 않는다.
    private static void KillService()
    {
        int session = Process.GetCurrentProcess().SessionId;
        foreach (Process process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                if (process.SessionId != session) continue;
                process.Kill();
                process.WaitForExit(KillWaitMs);
            }
        }
    }

    public static bool IsAutoStartEnabled()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
            return key != null && key.GetValue(ProcessName) != null;
    }

    public static void SetAutoStart(bool enabled)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
        {
            if (enabled) key.SetValue(ProcessName, "\"" + ServicePath + "\" " + ServiceArgument);
            else key.DeleteValue(ProcessName, false);
        }
        // 보안 프로그램이 오류 없이 막는 경우가 있어 실제 값을 다시 확인한다.
        if (IsAutoStartEnabled() != enabled) throw new InvalidOperationException("자동 시작 설정이 막혔어요. 보안 프로그램에서 Tether를 허용해 주세요.");
    }
}

internal sealed class ControlForm : Form
{
    private const int RefreshMs = 2000;
    // 좁은 창: 기능은 그대로 두고 글자와 여백을 줄였다.
    private const int ContentWidth = 340;
    private const int SublineWidth = 248;
    private const int SublineHeight = 18;
    private const int MascotSize = 56;
    private const uint DoNothing = 0;
    private const string WarnMark = "▲ ";

    private readonly Palette palette = Palette.Default;
    private readonly Font smallFont = new Font(Ui.FontName, 9f);
    private readonly Font bodyFont = new Font(Ui.FontName, 10f);
    private readonly Font headlineFont = new Font(Ui.FontName, 12f, FontStyle.Bold);

    private readonly Mascot mascot;
    private readonly Label headline = new Label { AutoSize = true, Margin = Padding.Empty };
    private readonly Label subline = new Label { AutoSize = false, AutoEllipsis = true, Margin = Padding.Empty };
    private readonly Label summary = new Label { AutoSize = true, Margin = Padding.Empty };
    private readonly Label notice = new Label { AutoSize = true, Visible = false };
    private readonly RoundCheck autoStartBox;
    private readonly TableLayoutPanel rowHost = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
    private RoundedCard networkCard;
    private readonly Timer timer = new Timer { Interval = RefreshMs };
    private readonly List<NetworkRow> rows = new List<NetworkRow>();
    private readonly ActionButton toggleButton;
    private readonly ActionButton addButton;
    private readonly ActionButton settingsButton;
    private readonly ActionButton helpButton;
    private readonly bool hostedInTray;
    private SettingsForm settingsDialog;
    private AddNetworkForm addDialog;
    private HelpForm helpDialog;
    private LogForm logDialog;
    private VisibleNetwork[] lastVisible = new VisibleNetwork[0];

    public ControlForm() : this(false) { }

    // hostedInTray: 트레이 프로그램 안에 미리 만들어 두는 창. 닫으면 숨기기만 하고 업그레이드는 하지 않는다.
    public ControlForm(bool hostedInTray)
    {
        this.hostedInTray = hostedInTray;
        AutoScaleMode = AutoScaleMode.None;
        Text = ControlProgram.WindowTitle;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = bodyFont;
        BackColor = palette.Background;
        ForeColor = palette.Text;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        // 크기가 고정이고 닫으면 트레이로 숨으므로 X만 둔다. 최소화가 있으면 흐린 최대화 버튼이 함께 보인다.
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        mascot = new Mascot(palette, MascotSize);
        autoStartBox = new RoundCheck(palette, "자동 시작", true) { Anchor = AnchorStyles.Left };
        toggleButton = new ActionButton(palette.Ring, 96, 32);
        addButton = LinkButton("+ 추가", palette.Background);
        addButton.AccessibleName = "네트워크 추가";
        settingsButton = LinkButton("설정", palette.Background);
        helpButton = LinkButton("도움말", palette.Background);

        Controls.Add(BuildLayout());
        toggleButton.Click += (sender, e) =>
        {
            Guarded(Watcher.IsRunning ? (Action)Watcher.Stop : StartWatcher);
            LoadAutoStart();
            NotifyStateChanged();
        };
        addButton.Click += (sender, e) => OpenAddNetwork();
        settingsButton.Click += (sender, e) => OpenSettings();
        helpButton.Click += (sender, e) => OpenHelp();
        autoStartBox.Click += (sender, e) => ToggleAutoStart();
        timer.Tick += (sender, e) => RefreshStatus();
        Load += (sender, e) => { if (!hostedInTray) { Guarded(Watcher.UpgradeIfNeeded); Guarded(Watcher.RestoreIfServiceDead); } };
        VisibleChanged += (sender, e) => OnVisibilityChanged();
        Shown += (sender, e) => Activate();
    }

    // 보일 때만 갱신한다. 숨긴 창이 와이파이를 계속 읽으면 트레이 반응이 느려진다.
    // 와이파이 목록 읽기는 0.1초쯤 걸려, 가벼운 상태만 먼저 맞추고 나머지는 창이 뜬 직후에 채운다.
    private void OnVisibilityChanged()
    {
        if (Visible)
        {
            LoadAutoStart();
            RefreshToggle();
            if (IsHandleCreated) BeginInvoke((Action)RefreshStatus);
            else RefreshStatus();
            timer.Start();
            return;
        }
        timer.Stop();
        ShowNotice(null);
    }

    // 처리하지 못한 오류를 창 아래 알림 줄에 보여 준다.
    public void ReportError(string message)
    {
        ShowNotice(message);
    }

    // 안쪽 컨트롤까지 모두 만들고 한 번 그려 둔다. 그래야 처음 보여 줄 때도 바로 뜬다.
    public void Prepare()
    {
        Ui.CreateAll(this);
        LoadAutoStart();
        RefreshStatus();
        Ui.PaintOnce(this);
    }

    // 대화 상자를 하나씩 미리 만든다. 한꺼번에 만들면 그동안 트레이가 멈춘다. 더 만들 것이 없으면 false.
    public bool PrepareNextDialog()
    {
        Form next = settingsDialog == null ? (Form)GetSettings()
            : addDialog == null ? (Form)GetAddDialog(Networks.Load())
            : helpDialog == null ? (Form)GetHelp()
            : logDialog == null ? (Form)GetLog()
            : null;
        if (next == null) return false;
        Ui.CreateAll(next);
        Ui.PaintOnce(next);
        return true;
    }

    // 대화 상자는 닫아도 없애지 않고 다시 쓴다. 새로 만들면 열 때마다 0.2~0.5초가 걸린다.
    private SettingsForm GetSettings()
    {
        if (settingsDialog == null) settingsDialog = new SettingsForm(palette, Icon, OpenLog);
        return settingsDialog;
    }

    private AddNetworkForm GetAddDialog(string[] selected)
    {
        if (addDialog == null) addDialog = new AddNetworkForm(palette, Icon, selected);
        return addDialog;
    }

    private HelpForm GetHelp()
    {
        if (helpDialog == null) helpDialog = new HelpForm(palette, Icon);
        return helpDialog;
    }

    private LogForm GetLog()
    {
        if (logDialog == null) logDialog = new LogForm(palette, Icon);
        return logDialog;
    }

    private static void ShowOver(Form dialog, Form owner)
    {
        Ui.CenterOn(dialog, owner);
        dialog.ShowDialog(owner);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (Form dialog in new Form[] { settingsDialog, addDialog, helpDialog, logDialog })
            {
                if (dialog != null) dialog.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 작업 관리자의 작업 끝내기도 창만 닫으라는 뜻이라 숨긴다. 없애면 다음에 열 때 다시 1초쯤 걸린다.
        bool closedByUser = e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.TaskManagerClosing;
        if (hostedInTray && closedByUser)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    private ActionButton LinkButton(string text, Color background)
    {
        return new ActionButton(palette.Ring, 44, 28) { Text = text, Font = smallFont, BackColor = background, ForeColor = palette.Link };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.StyleTitleBar(this, palette);
    }

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 5, Padding = Ui.Pad(12, 12, 12, 10), Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(ContentWidth)));
        for (int row = 0; row < 5; row++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(BuildHero(), 0, 0);
        root.Controls.Add(BuildSectionHeader(), 0, 1);
        root.Controls.Add(BuildNetworkCard(), 0, 2);
        root.Controls.Add(BuildFooter(), 0, 3);
        root.Controls.Add(BuildNotice(), 0, 4);
        return root;
    }

    private Control BuildHero()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 3, BackColor = palette.Card, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        mascot.Margin = new Padding(0, 0, Ui.S(12), 0);
        headline.Font = headlineFont;
        headline.ForeColor = palette.Text;
        subline.ForeColor = palette.Text;
        subline.Font = smallFont;
        subline.Size = new Size(Ui.S(SublineWidth), Ui.S(SublineHeight));
        subline.Margin = new Padding(0, Ui.S(2), 0, 0);
        summary.Font = smallFont;
        summary.ForeColor = palette.Muted;
        summary.Margin = new Padding(0, Ui.S(2), 0, 0);
        grid.Controls.Add(mascot, 0, 0);
        grid.SetRowSpan(mascot, 3);
        grid.Controls.Add(headline, 1, 0);
        grid.Controls.Add(subline, 1, 1);
        grid.Controls.Add(summary, 1, 2);

        var card = new RoundedCard(palette.Card, palette.Background)
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = Ui.Pad(12, 12, 12, 12),
            Margin = Padding.Empty
        };
        card.Controls.Add(grid);
        return card;
    }

    // 제목과 추가 버튼을 한 줄에 둔다. 순서는 네트워크 줄의 숫자 배지가 보여 준다.
    private Control BuildSectionHeader()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = Ui.Pad(4, 10, 0, 4) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = new Label
        {
            Text = "유지할 네트워크 (최대 " + Networks.MaxCount + "개)",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Ui.FontName, 10f, FontStyle.Bold),
            ForeColor = palette.Text,
            Margin = Padding.Empty
        };
        addButton.Anchor = AnchorStyles.Right;
        grid.Controls.Add(title, 0, 0);
        grid.Controls.Add(addButton, 1, 0);
        return grid;
    }

    private Control BuildNetworkCard()
    {
        rowHost.BackColor = palette.Card;
        rowHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        networkCard = new RoundedCard(palette.Card, palette.Background)
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = Ui.Pad(8, 4, 6, 4),
            Margin = Padding.Empty
        };
        networkCard.Controls.Add(rowHost);
        return networkCard;
    }

    // 켜기/끄기 버튼을 자동 시작, 설정, 도움말과 한 줄에 둔다. 초록 버튼이라 주 버튼임은 그대로 눈에 띈다.
    private Control BuildFooter()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 5, RowCount = 1, Margin = Ui.Pad(4, 10, 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        autoStartBox.ForeColor = palette.Text;
        settingsButton.Anchor = AnchorStyles.None;
        helpButton.Anchor = AnchorStyles.None;
        toggleButton.Font = new Font(Ui.FontName, 10f, FontStyle.Bold);
        toggleButton.Anchor = AnchorStyles.Right;
        toggleButton.Margin = new Padding(Ui.S(6), 0, 0, 0);
        grid.Controls.Add(autoStartBox, 0, 0);
        grid.Controls.Add(settingsButton, 2, 0);
        grid.Controls.Add(helpButton, 3, 0);
        grid.Controls.Add(toggleButton, 4, 0);
        return grid;
    }

    private Control BuildNotice()
    {
        notice.ForeColor = palette.Bad;
        notice.Font = smallFont;
        notice.MaximumSize = new Size(Ui.S(ContentWidth), 0);
        notice.Margin = Ui.Pad(4, 4, 0, 0);
        return notice;
    }

    private void Guarded(Action action)
    {
        try
        {
            action();
            ShowNotice(null);
        }
        catch (Exception error) { ShowNotice(error.Message); }
        RefreshStatus(false);
    }

    private void ShowNotice(string message)
    {
        notice.Visible = message != null;
        notice.Text = WarnMark + message;
    }

    private void StartWatcher()
    {
        if (Networks.Load().Length == 0) throw new InvalidOperationException("유지할 네트워크를 하나 이상 추가해 주세요.");
        Watcher.Start(autoStartBox.Checked);
    }

    private void OpenAddNetwork()
    {
        string[] current = Networks.Load();
        AddNetworkForm dialog = GetAddDialog(current);
        dialog.Reset(current);
        ShowOver(dialog, this);
        if (dialog.ChosenName != null) SaveNetworks(current.Concat(new[] { dialog.ChosenName }));
    }

    private void OpenHelp()
    {
        ShowOver(GetHelp(), this);
    }

    // 설정 창 안에서도 열리므로 그때는 설정 창 위에 띄운다.
    private void OpenLog()
    {
        Form owner = settingsDialog != null && settingsDialog.Visible ? (Form)settingsDialog : this;
        ShowOver(GetLog(), owner);
    }

    private void OpenSettings()
    {
        SettingsForm dialog = GetSettings();
        dialog.Reset();
        ShowOver(dialog, this);
        RefreshStatus(false);
        NotifyStateChanged();
    }

    private void LoadAutoStart()
    {
        autoStartBox.Checked = Watcher.IsAutoStartEnabled();
    }

    private void ToggleAutoStart()
    {
        if (!Watcher.IsInstalled) return;
        Guarded(() => Watcher.SetAutoStart(autoStartBox.Checked));
        LoadAutoStart();
    }

    // 눌린 줄이 지워질 수 있어 클릭 처리가 끝난 뒤에 저장한다.
    private void RemoveNetwork(NetworkRow row)
    {
        string name = row.NetworkName;
        BeginInvoke((Action)(() => SaveNetworks(Networks.Load().Where(item => item != name))));
    }

    private void MoveNetwork(NetworkRow row, int offset)
    {
        string[] order = Networks.Load();
        int index = Array.IndexOf(order, row.NetworkName);
        int target = index + offset;
        if (index < 0 || target < 0 || target >= order.Length) return;
        order[index] = order[target];
        order[target] = row.NetworkName;
        SaveNetworks(order);
    }

    private void SaveNetworks(IEnumerable<string> names)
    {
        try
        {
            Networks.Save(names.ToArray());
            ShowNotice(null);
        }
        catch (IOException error) { ShowNotice("네트워크 목록을 저장하지 못했습니다: " + error.Message); }
        RefreshStatus(false);
        NotifyStateChanged();
    }

    // 일시적인 읽기 실패로 창이 오류를 띄우지 않게 다음 갱신에 맡긴다.
    private void RefreshStatus()
    {
        RefreshStatus(true);
    }

    // 트레이 안에서 열렸으면 바꾼 내용을 감시와 트레이 아이콘에 바로 알린다. 안 알리면 최대 5초 늦게 반영된다.
    public Action StateChanged { get; set; }

    private void NotifyStateChanged()
    {
        if (StateChanged != null) StateChanged();
    }

    private void RefreshStatus(bool readWifi)
    {
        try { RefreshStatusNow(readWifi); }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // readWifi: 주변 와이파이를 다시 읽는다(0.1초쯤). 버튼을 눌렀을 때는 주변이 바뀌지 않으니 바로 전 목록을 써서 바로 반응한다.
    private void RefreshStatusNow(bool readWifi)
    {
        string[] selected = Networks.Load();
        if (readWifi) lastVisible = ReadVisible();
        VisibleNetwork[] visible = lastVisible;
        RefreshHero(selected, visible);
        RefreshToggle();
        RefreshRows(selected, visible);
        summary.Text = DescribePower();
    }

    private static VisibleNetwork[] ReadVisible()
    {
        try { return Wlan.Visible(); }
        catch (InvalidOperationException) { return new VisibleNetwork[0]; }
    }

    private void RefreshHero(string[] selected, VisibleNetwork[] visible)
    {
        Tuple<uint, uint> lid = PowerReader.LidAction();
        bool keepsRunning = lid.Item1 == DoNothing && lid.Item2 == DoNothing;
        VisibleNetwork connected = visible.FirstOrDefault(network => network.Connected && selected.Contains(network.Name));
        if (!Watcher.IsInstalled) SetHero("시작할 준비가 됐어요", "네트워크를 추가하고 활성화를 눌러 주세요.", MascotMood.Ready);
        else if (!Watcher.IsRunning) SetHero("지금은 쉬는 중이에요", keepsRunning ? "뚜껑을 닫아도 절전하지 않습니다." : "뚜껑을 닫으면 절전합니다.", MascotMood.Off);
        else if (keepsRunning && connected != null) SetHero("깨어서 일하는 중이에요", "뚜껑을 닫아도 작업이 계속됩니다.", MascotMood.Awake);
        else if (keepsRunning) SetHero("연결을 찾고 있어요", TimingSettings.Load().GraceMinutes + "분 안에 연결되지 않으면 절전합니다.", MascotMood.Searching);
        else SetHero("네트워크를 기다리고 있어요", "연결 전에 뚜껑을 닫으면 절전합니다.", MascotMood.Ready);
    }

    private void SetHero(string title, string detail, MascotMood mood)
    {
        if (headline.Text != title) headline.Text = title;
        if (subline.Text != detail) subline.Text = detail;
        mascot.Mood = mood;
    }

    private void RefreshToggle()
    {
        bool running = Watcher.IsRunning;
        toggleButton.Text = running ? "비활성화" : "활성화";
        toggleButton.BackColor = running ? palette.Card : palette.Primary;
        toggleButton.ForeColor = running ? palette.Bad : palette.OnPrimary;
    }

    // 줄을 다시 만들지 않고 내용만 바꿔 깜빡임과 포커스 이동을 막는다.
    private void RefreshRows(string[] selected, VisibleNetwork[] visible)
    {
        bool canAddMore = selected.Length < Networks.MaxCount;
        while (rows.Count < selected.Length) AddRow();
        while (rows.Count > selected.Length) RemoveLastRow();
        for (int i = 0; i < selected.Length; i++)
        {
            VisibleNetwork network = visible.FirstOrDefault(item => item.Name == selected[i]);
            rows[i].Bind(selected[i], i, selected.Length, network, i < selected.Length - 1);
        }
        addButton.Visible = canAddMore;
        // 비어 있으면 카드를 숨긴다. 위 카드의 안내 문구가 추가를 알려 준다.
        networkCard.Visible = selected.Length > 0;
    }

    private void AddRow()
    {
        var row = new NetworkRow(palette, RemoveNetwork, MoveNetwork);
        rows.Add(row);
        rowHost.RowCount = rows.Count;
        rowHost.Controls.Add(row, 0, rows.Count - 1);
    }

    private void RemoveLastRow()
    {
        NetworkRow row = rows[rows.Count - 1];
        rows.RemoveAt(rows.Count - 1);
        rowHost.Controls.Remove(row);
        row.Dispose();
    }

    private static string DescribePower()
    {
        PowerStatus status = SystemInformation.PowerStatus;
        bool online = status.PowerLineStatus == PowerLineStatus.Online;
        return (online ? "전원 연결 " : "배터리 ") + (int)Math.Round(status.BatteryLifePercent * 100) + "%";
    }
}

internal static class ControlProgram
{
    internal const string WindowTitle = "Tether";
    internal const string MutexName = @"Local\Tether";
    private const int ShowRestore = 9;

    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    // 이미 열려 있으면 새 창 대신 기존 창을 맨 앞으로 가져온다.
    private static bool BringExistingToFront()
    {
        bool found = false;
        using (Process current = Process.GetCurrentProcess())
        {
            string name = Path.GetFileNameWithoutExtension(TrayContext.ControlFileName);
            foreach (Process other in Process.GetProcessesByName(name))
            {
                using (other)
                {
                    if (other.Id == current.Id || other.SessionId != current.SessionId || other.MainWindowHandle == IntPtr.Zero) continue;
                    ShowWindow(other.MainWindowHandle, ShowRestore);
                    SetForegroundWindow(other.MainWindowHandle);
                    found = true;
                }
            }
        }
        return found;
    }

    // Tether.exe로 따로 연 창이 있으면 트레이 쪽 창 대신 그 창을 보여 준다. 창이 두 개 뜨지 않게 한다.
    internal static bool BringStandaloneToFront()
    {
        System.Threading.Mutex mutex;
        if (!System.Threading.Mutex.TryOpenExisting(MutexName, out mutex)) return false;
        mutex.Dispose();
        return BringExistingToFront();
    }

    [STAThread]
    private static void Main(string[] args)
    {
        SetProcessDPIAware();
        if (args.Contains("--service"))
        {
            Service.Run();
            return;
        }

        bool isFirstInstance;
        using (new System.Threading.Mutex(true, MutexName, out isFirstInstance))
        {
            if (!isFirstInstance)
            {
                BringExistingToFront();
                return;
            }
            if (Watcher.TryShowInService()) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ControlForm());
        }
    }
}
