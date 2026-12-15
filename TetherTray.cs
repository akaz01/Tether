// 시계 옆 알림 영역 아이콘과 백그라운드 실행 진입점.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// 왼쪽 클릭은 제어 창을 열고, 오른쪽 클릭은 바로 활성화와 비활성화를 바꾼다.
// 제어 창은 이 프로그램 안에 미리 만들어 두고 보여 주기만 해서 누르자마자 뜬다.
// 새 프로그램을 띄워 창을 만들면 1초 넘게 걸린다.
internal sealed class TrayContext : ApplicationContext
{
    private const int RefreshMs = 2000;
    private const int MaxTipLength = 63;
    private const string ClickHint = "\n왼쪽: 창 열기 · 오른쪽: 켜기/끄기";
    // 로그인 직후를 피해 조금 뒤에 창을 미리 만든다.
    private const int PrepareDelayMs = 3000;
    private const int DialogPrepareGapMs = 300;
    internal const string ControlFileName = "Tether.exe";
    internal const string ShowSignalName = @"Local\TetherShowControl";

    private readonly NetworkMonitor monitor;
    private readonly NotifyIcon notifyIcon = new NotifyIcon();
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = RefreshMs };
    private readonly Icon runningIcon;
    private readonly Icon stoppedIcon;
    // 다른 스레드에서 온 창 띄우기 요청을 화면 스레드로 넘기는 데 쓴다.
    private readonly Control invoker = new Control();
    private readonly EventWaitHandle showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
    private RegisteredWaitHandle showWait;
    private ControlForm control;
    private readonly TrayToast toast = new TrayToast();

    public TrayContext(NetworkMonitor monitor)
    {
        this.monitor = monitor;
        runningIcon = WithBadge(Palette.Signal);
        stoppedIcon = WithBadge(Palette.Slate);
        invoker.CreateControl();
        // 처음 누를 때도 바로 뜨도록 알림 창을 미리 만들어 둔다.
        GC.KeepAlive(toast.Handle);
        notifyIcon.MouseClick += OnTrayClick;
        timer.Tick += (sender, e) => RefreshTray();
        RefreshTray();
        notifyIcon.Visible = true;
        timer.Start();
        showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (state, timedOut) => RequestOpen(), null, Timeout.Infinite, false);
        SchedulePrepare();
    }

    // 종료 중에 요청이 오면 화면 스레드가 이미 없으므로 무시한다.
    private void RequestOpen()
    {
        try { invoker.BeginInvoke((Action)OpenControl); }
        catch (InvalidOperationException) { }
    }

    private void OnControlChanged()
    {
        monitor.Wake();
        RefreshTray();
    }

    private void SchedulePrepare()
    {
        var once = new System.Windows.Forms.Timer { Interval = PrepareDelayMs };
        once.Tick += (sender, e) =>
        {
            once.Dispose();
            PrepareControl();
            SchedulePrepareDialogs();
        };
        once.Start();
    }

    // 설정 같은 대화 상자도 하나씩 사이를 두고 미리 만든다. 그 사이에 오는 클릭은 바로 처리된다.
    private void SchedulePrepareDialogs()
    {
        var step = new System.Windows.Forms.Timer { Interval = DialogPrepareGapMs };
        step.Tick += (sender, e) =>
        {
            bool more = control != null && !control.IsDisposed && control.PrepareNextDialog();
            if (!more) step.Dispose();
        };
        step.Start();
    }

    // 창과 그 안의 컨트롤을 모두 만들어 둔다. 보이지 않으므로 화면에는 나타나지 않는다.
    private ControlForm PrepareControl()
    {
        if (control != null && !control.IsDisposed) return control;
        control = new ControlForm(true) { StateChanged = OnControlChanged };
        control.Prepare();
        return control;
    }

    private void OnTrayClick(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) OpenControl();
        else if (e.Button == MouseButtons.Right) Toggle();
    }

    // 아이콘 오른쪽 아래에 상태 점을 찍어 실행과 중지를 구분한다.
    private static Icon WithBadge(Color color)
    {
        using (Icon source = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
        using (Bitmap bitmap = source.ToBitmap())
        using (Graphics graphics = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(color))
        using (var outline = new SolidBrush(Palette.Ink))
        {
            int size = bitmap.Width / 2;
            int left = bitmap.Width - size;
            int top = bitmap.Height - size;
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.FillEllipse(outline, left - 2, top - 2, size + 2, size + 2);
            graphics.FillEllipse(brush, left, top, size - 2, size - 2);
            return Icon.FromHandle(bitmap.GetHicon());
        }
    }

    private void RefreshTray()
    {
        if (monitor.RemovalDue)
        {
            FinishRemoval();
            return;
        }
        notifyIcon.Icon = Paused.IsOn ? stoppedIcon : runningIcon;
        SetTip(monitor.Status);
    }

    // 오른쪽 클릭으로 켜고 끈다는 것을 모를 수 있어 툴팁에 조작법을 함께 적는다. 길이 제한(63자)을 넘으면 상태만 쓴다.
    private void SetTip(string status)
    {
        string tip = "Tether: " + status;
        string withHint = tip + ClickHint;
        if (withHint.Length <= MaxTipLength) notifyIcon.Text = withHint;
        else notifyIcon.Text = tip.Length > MaxTipLength ? tip.Substring(0, MaxTipLength) : tip;
    }

    // 뚜껑 설정을 되돌리지 못하면 다음 갱신 때 다시 시도한다.
    private void FinishRemoval()
    {
        if (!SelfRemoval.Run()) return;
        timer.Stop();
        notifyIcon.Visible = false;
        ExitThread();
    }

    private void Toggle()
    {
        try
        {
            Paused.Set(!Paused.IsOn);
            monitor.Wake();
        }
        catch (Exception error)
        {
            if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
            Log.Write("상태 변경 실패: " + error.Message);
            toast.Pop(Palette.SignalSearching, "Tether 변경 실패", Cursor.Position);
            return;
        }
        RefreshTray();
        // 감시 상태 문구는 조금 뒤에 바뀌므로, 바꾼 결과를 먼저 보여 준다.
        bool stopped = Paused.IsOn;
        SetTip(stopped ? "비활성화" : "활성화");
        ShowToggleToast(stopped);
    }

    // 오른쪽 클릭 한 번으로 바뀌어 모르고 지나치기 쉬우므로 바뀐 상태만 짧게 보여 준다.
    private void ShowToggleToast(bool stopped)
    {
        if (stopped) toast.Pop(Palette.Slate, "Tether 비활성화", Cursor.Position);
        else toast.Pop(Palette.Signal, "Tether 활성화", Cursor.Position);
    }

    private void OpenControl()
    {
        if (ControlProgram.BringStandaloneToFront()) return;
        ControlForm form = PrepareControl();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        KeepOnScreen(form);
        form.Show();
        TopDialog(form).Activate();
    }

    // 모니터를 뺀 뒤에는 예전 위치가 화면 밖일 수 있어 지금 마우스가 있는 화면 가운데로 옮긴다.
    private static void KeepOnScreen(Form form)
    {
        if (Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(form.Bounds))) return;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        form.Location = new Point(area.Left + (area.Width - form.Width) / 2, area.Top + (area.Height - form.Height) / 2);
    }

    // 창에서 처리하지 못한 오류로 감시까지 꺼지지 않게, 기록을 남기고 창에 알린다.
    public void ReportUiError(Exception error)
    {
        Log.Write("화면 오류: " + error.GetType().Name + " " + error.Message);
        if (control != null && !control.IsDisposed && control.Visible) control.ReportError("작업을 끝내지 못했어요: " + error.Message);
    }

    // 설정 같은 대화 상자가 열려 있으면 그 창을 앞으로 가져온다.
    private static Form TopDialog(Form form)
    {
        Form dialog = form.OwnedForms.LastOrDefault(owned => owned.Visible);
        return dialog == null ? form : TopDialog(dialog);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            if (showWait != null) showWait.Unregister(null);
            showSignal.Dispose();
            if (control != null) control.Dispose();
            toast.Dispose();
            invoker.Dispose();
            notifyIcon.Visible = false;
            notifyIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}

// 트레이 위에 잠깐 떴다 사라지는 한 줄 알림. Windows 알림은 크고 트레이를 가려서 직접 그린다.
// 작업 표시줄 바로 바깥에 띄우고, 누르거나 시간이 지나면 사라진다. 다른 창의 입력을 빼앗지 않는다.
internal sealed class TrayToast : Form
{
    private const int ShowMs = 2200;
    private const int Gap = 10;
    private const int OverflowGap = 8;
    private const int Windows11OverflowInset = 14;
    private const int ExtendedFrameBounds = 9;
    private const int Height96 = 34;
    private const int PadX = 14;
    private const int DotSize = 8;
    private const int DotGap = 8;
    private const int ToolWindowStyle = 0x80;
    private const int NoActivateStyle = 0x08000000;
    private const int TopMostStyle = 0x8;
    private static readonly Color Back = Palette.Ink;
    private static readonly IntPtr TopMostWindow = new IntPtr(-1);
    private const uint NoMoveSizeActivate = 0x0001 | 0x0002 | 0x0010 | 0x0040;

    private static readonly string[] OverflowClasses = { "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow" };

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "FindWindowW")]
    private static extern IntPtr FindWindow(string className, IntPtr title);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out WindowRect rect, int size);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    private readonly Font textFont = new Font(Ui.FontName, 9.5f, FontStyle.Bold);
    private readonly System.Windows.Forms.Timer hideTimer = new System.Windows.Forms.Timer { Interval = ShowMs };
    private Color dot;
    private string text = "";

    public TrayToast()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Back;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        hideTimer.Tick += (sender, e) => { hideTimer.Stop(); Hide(); };
        Click += (sender, e) => Hide();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= ToolWindowStyle | NoActivateStyle | TopMostStyle;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.RoundCorners(this);
    }

    // anchor: 누른 트레이 아이콘의 위치. 작업 표시줄이 어느 쪽에 있든 그 바로 바깥에 띄운다.
    public void Pop(Color dotColor, string message, Point anchor)
    {
        dot = dotColor;
        text = message;
        int width = Ui.S(PadX * 2 + DotSize + DotGap) + TextRenderer.MeasureText(text, textFont, Size.Empty, TextFormatFlags.NoPadding).Width;
        Size = new Size(width, Ui.S(Height96));
        Location = PlaceNear(anchor, Size);
        Invalidate();
        if (!Visible) Show();
        // 그 사이 트레이 창이 맨 앞을 차지했을 수 있어 띄울 때마다 다시 맨 앞으로 올린다.
        SetWindowPos(Handle, TopMostWindow, 0, 0, 0, 0, NoMoveSizeActivate);
        hideTimer.Stop();
        hideTimer.Start();
    }

    // 트레이 아이콘이 숨김 영역("^")에 있으면 그 작은 창이 아이콘 근처를 덮는다.
    // 숨김 영역 창이 열려 있으면 그 위에 겹치지 않게, 없으면 볼륨 표시처럼 화면 가운데 작업 표시줄 바로 바깥에 띄운다.
    private static Point PlaceNear(Point anchor, Size size)
    {
        Screen screen = Screen.FromPoint(anchor);
        Rectangle area = screen.WorkingArea;
        int gap = Ui.S(Gap);
        Rectangle overflow = OpenOverflowBounds();
        if (!overflow.IsEmpty && overflow.Top - size.Height - Ui.S(OverflowGap) >= area.Top)
        {
            int left = overflow.Left + (overflow.Width - size.Width) / 2;
            left = Math.Max(area.Left + gap, Math.Min(left, area.Right - size.Width - gap));
            return new Point(left, overflow.Top - size.Height - Ui.S(OverflowGap));
        }
        Rectangle bounds = screen.Bounds;
        int x = area.Left + (area.Width - size.Width) / 2;
        bool taskbarOnTop = area.Top > bounds.Top && area.Bottom == bounds.Bottom;
        int y = taskbarOnTop ? area.Top + gap : area.Bottom - size.Height - gap;
        return new Point(x, y);
    }

    // Windows 11은 TopLevelWindowForOverflowXamlIsland, Windows 10은 NotifyIconOverflowWindow가 숨김 영역 창이다.
    private static Rectangle OpenOverflowBounds()
    {
        foreach (string className in OverflowClasses)
        {
            IntPtr window = FindWindow(className, IntPtr.Zero);
            if (window == IntPtr.Zero || !IsWindowVisible(window)) continue;
            // 창 크기에는 보이지 않는 그림자 여백이 들어 있어, 눈에 보이는 테두리를 먼저 쓴다.
            WindowRect rect;
            bool visibleFrame = DwmGetWindowAttribute(window, ExtendedFrameBounds, out rect, System.Runtime.InteropServices.Marshal.SizeOf(typeof(WindowRect))) == 0;
            if (!visibleFrame && !GetWindowRect(window, out rect)) continue;
            if (rect.Right <= rect.Left) continue;
            // Windows 11 숨김 영역 창은 테두리 정보에도 투명한 여백이 들어 있어 그만큼 안쪽을 실제 창으로 본다.
            int inset = className == OverflowClasses[0] ? Ui.S(Windows11OverflowInset) : 0;
            return Rectangle.FromLTRB(rect.Left + inset, rect.Top + inset, rect.Right - inset, rect.Bottom - inset);
        }
        return Rectangle.Empty;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.Clear(Back);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int left = Ui.S(PadX);
        int dotSize = Ui.S(DotSize);
        using (var brush = new SolidBrush(dot)) graphics.FillEllipse(brush, left, (Height - dotSize) / 2, dotSize, dotSize);
        left += dotSize + Ui.S(DotGap);
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(graphics, text, textFont, new Rectangle(left, 0, Width - left, Height), Color.White, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            hideTimer.Dispose();
            textFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Tether.exe를 받은 폴더가 지워지면 뚜껑 설정과 자동 시작을 되돌리고 프로그램을 지운다.
// 백신 격리도 삭제와 똑같이 보이므로, 등록 네트워크와 설정은 남겨 다시 받으면 이어서 쓰게 한다.
internal static class SelfRemoval
{
    private const string ServiceFileName = "TetherService.exe";
    private const int KillWaitMs = 5000;
    private const int ExitWaitPings = 6;
    private static readonly string[] DataFiles =
    {
        "paused.flag", "source.txt", "watcher.log",
        "networks.txt.tmp", "settings.txt.tmp", "source.txt.tmp", ServiceFileName + ".new"
    };

    // 복원을 가장 먼저 하고, 다른 단계가 실패해도 나머지를 계속 진행한다.
    public static bool Run()
    {
        if (!LidAction.Apply(LidAction.Sleep))
        {
            Log.Write("제거 보류: 뚜껑 동작을 절전으로 되돌리지 못했습니다");
            return false;
        }
        Attempt(() => Watcher.SetAutoStart(false));
        Attempt(CloseControl);
        Attempt(ScheduleFileDelete);
        return true;
    }

    private static void Attempt(Action step)
    {
        try { step(); }
        catch (Exception error) { Log.Write("제거 중 오류: " + error.Message); }
    }

    private static void CloseControl()
    {
        string control = Path.Combine(Log.Dir, TrayContext.ControlFileName);
        int session = Process.GetCurrentProcess().SessionId;
        foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(control)))
        {
            using (process)
            {
                if (process.SessionId != session) continue;
                if (!string.Equals(process.MainModule.FileName, control, StringComparison.OrdinalIgnoreCase)) continue;
                process.Kill();
                process.WaitForExit(KillWaitMs);
            }
        }
    }

    // 실행 중인 파일은 스스로 지울 수 없고 종료 직전까지 기록이 쓰일 수 있어, 모두 종료 뒤에 지운다.
    // 정해진 파일만 지우므로 사용자가 둔 다른 파일이 있으면 폴더는 남는다.
    private static void ScheduleFileDelete()
    {
        string folder = Path.GetFileName(Log.Dir);
        string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var names = DataFiles.Concat(new[] { ServiceFileName, TrayContext.ControlFileName });
        string files = string.Join(" ", names.Select(name => "\"" + folder + "\\" + name + "\""));
        string command = string.Format("/c \"\"{0}\" -n {1} 127.0.0.1 >nul & del /f /q {2} & rmdir \"{3}\"\"", ping, ExitWaitPings, files, folder);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), command)
        {
            WorkingDirectory = Path.GetDirectoryName(Log.Dir),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (Process.Start(start)) { }
    }
}

internal static class Service
{
    internal const string MutexName = @"Local\TetherService";

    // Tether가 없는 동안에는 뚜껑을 닫으면 절전하도록 되돌려 둔다.
    private static void RestoreLid(string reason)
    {
        Log.Write(reason + ", 뚜껑 동작을 절전으로 복원");
        LidAction.Apply(LidAction.Sleep);
    }

    private static void RestoreForSessionEnd(NetworkMonitor monitor)
    {
        bool isRestored = monitor.RestoreForSessionEnd();
        Log.Write("로그아웃 또는 종료, " + (isRestored ? "뚜껑 동작을 절전으로 복원" : "뚜껑 동작 복원 실패"));
    }

    public static void Run()
    {
        bool isFirstInstance;
        using (new Mutex(true, MutexName, out isFirstInstance))
        {
            if (!isFirstInstance) return;
            Log.Write("Tether 실행");
            // 제어 창도 이 프로그램 안에서 열리므로 따로 실행할 때와 같은 화면 스타일을 쓴다.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 화면 스레드의 오류는 창에 알리고 계속 돈다. 감시 스레드의 오류는 그대로 뚜껑을 복원하고 끝낸다.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            AppDomain.CurrentDomain.UnhandledException += (sender, e) => RestoreLid("오류로 종료");
            var monitor = new NetworkMonitor();
            SystemEvents.SessionEnding += (sender, e) => RestoreForSessionEnd(monitor);
            new Thread(monitor.Run) { IsBackground = true }.Start();
            using (var tray = new TrayContext(monitor))
            {
                Application.ThreadException += (sender, e) => tray.ReportUiError(e.Exception);
                Application.Run(tray);
            }
        }
    }
}
