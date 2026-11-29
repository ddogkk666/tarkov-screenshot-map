// 塔科夫截图定位地图 - 桌面程序
// 一个程序搞定：启动本地服务、托盘图标、主窗口、游戏内小地图悬浮窗。
// 界面用 Windows 自带的 WebView2 组件显示在程序自己的窗口里，不需要打开浏览器。
// 只操作自己的窗口和文件，不接触游戏进程。
// 编译: build.ps1（用 Windows 自带的 .NET Framework 编译器）
using System;
using System.IO;
using System.Drawing;
using System.Threading;
using System.Reflection;
using System.Diagnostics;
using System.Net.Sockets;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program {
  public const int Port = 8787;
  public const string AppName = "塔科夫截图定位地图";
  public static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
  public static readonly string LibDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lib");
  public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TarkovMiniMap");
  public static Icon AppIcon;

  [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

  [STAThread]
  static void Main(string[] args) {
    // WebView2 的 dll 放在 lib 文件夹里
    AppDomain.CurrentDomain.AssemblyResolve += (s, e) => {
      string p = Path.Combine(LibDir, new AssemblyName(e.Name).Name + ".dll");
      return File.Exists(p) ? Assembly.LoadFrom(p) : null;
    };
    try { SetProcessDPIAware(); } catch { }
    Directory.CreateDirectory(DataDir);
    Run(args);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  static void Run(string[] args) {
    bool overlayOnly = Array.IndexOf(args, "--overlay") >= 0;
    bool created;
    using (var mutex = new Mutex(true, "TarkovShotMapLauncher", out created)) {
      if (!created) {
        // 已经在运行了：通知正在运行的那个打开小地图，或者把主窗口调出来
        File.WriteAllText(Path.Combine(DataDir, overlayOnly ? "start.flag" : "show.flag"), "1");
        return;
      }
      Application.EnableVisualStyles();
      Application.SetCompatibleTextRenderingDefault(false);
      // 出了意外错误就记到日志里继续运行，不弹出 .NET 的错误对话框
      Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
      Application.ThreadException += (s, e) => LogError(e.Exception);
      AppDomain.CurrentDomain.UnhandledException += (s, e) => LogError(e.ExceptionObject as Exception);
      try { AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { AppIcon = SystemIcons.Application; }
      if (!WebViewReady()) return;
      Application.Run(new LauncherContext(overlayOnly));
    }
  }

  // 检查 WebView2 运行库（Win11 自带；Win10 可能要装一下）
  static bool WebViewReady() {
    try {
      CoreWebView2Environment.SetLoaderDllFolderPath(LibDir);
      CoreWebView2Environment.GetAvailableBrowserVersionString();
      return true;
    } catch (Exception) {
      var r = MessageBox.Show("这台电脑缺少微软的 WebView2 运行库，程序需要用它显示地图。\n\n要打开微软的下载页面吗？装好后重新打开本程序即可。",
                              AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
      if (r == DialogResult.Yes) OpenUrl("https://developer.microsoft.com/microsoft-edge/webview2/");
      return false;
    }
  }

  public static void OpenUrl(string url) { try { Process.Start(url); } catch { } }

  public static void LogError(Exception ex) {
    try { File.AppendAllText(Path.Combine(DataDir, "error.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + Environment.NewLine + Environment.NewLine); } catch { }
  }

  public static bool ServerUp() {
    try {
      using (var c = new TcpClient()) {
        var r = c.BeginConnect("127.0.0.1", Port, null, null);
        if (!r.AsyncWaitHandle.WaitOne(300)) return false;
        c.EndConnect(r);
        return true;
      }
    } catch { return false; }
  }

  public static void TryDelete(string file) { try { File.Delete(file); } catch { } }

  // 建一个显示本地页面的 WebView2 控件。所有窗口共用一个数据目录，设置互通。
  public static WebView2 CreateWebView(string path, Color background) {
    var wv = new WebView2();
    wv.CreationProperties = new CoreWebView2CreationProperties {
      UserDataFolder = Path.Combine(DataDir, "webview2"),
      // 小地图平时可能是隐藏的，不让内核把隐藏页面的定时器降速，否则截图后位置更新会变慢
      AdditionalBrowserArguments = "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows",
    };
    wv.DefaultBackgroundColor = background;
    wv.CoreWebView2InitializationCompleted += (s, e) => {
      if (!e.IsSuccess) {
        MessageBox.Show("地图界面启动失败：" + (e.InitializationException != null ? e.InitializationException.Message : ""), AppName);
        return;
      }
      var core = wv.CoreWebView2;
      core.Settings.IsStatusBarEnabled = false;
      core.Settings.AreDefaultContextMenusEnabled = false;   // 右键留给“加路径点”
      core.Settings.IsZoomControlEnabled = false;
      // 页面里的外部链接（比如 tarkov.dev）用系统默认浏览器打开
      core.NewWindowRequested += (s2, e2) => { e2.Handled = true; OpenUrl(e2.Uri); };
    };
    wv.Source = new Uri("http://127.0.0.1:" + Port + path);
    return wv;
  }

  public static Rectangle? LoadBounds(string file, int minW, int minH) {
    try {
      var p = File.ReadAllText(file).Trim().Split(',');
      var r = new Rectangle(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]) - int.Parse(p[0]), int.Parse(p[3]) - int.Parse(p[1]));
      foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r) && r.Width >= minW && r.Height >= minH) return r;
    } catch { }
    return null;
  }
}

// ---------- 托盘 + 本地服务 + 窗口管理 ----------
class LauncherContext : ApplicationContext {
  NotifyIcon tray;
  LocalServer server;
  MainWindow main;
  MiniMapHost overlay;
  Control ui;                     // 用来把服务线程的请求切回界面线程
  int overlayRequestedAt = -1;    // 页面点了“打开小地图”的时间，用来显示“正在打开”
  System.Windows.Forms.Timer timer;
  ToolStripMenuItem overlayItem, lockItem, hideItem, moreItem, lessItem;
  bool exiting = false;
  static string Flag(string name) { return Path.Combine(Program.DataDir, name); }

  public LauncherContext(bool overlayOnly) {
    foreach (var f in new[] { "start.flag", "stop.flag", "show.flag", "overlay.pid", "launcher.pid" }) Program.TryDelete(Flag(f));
    ui = new Control();
    ui.CreateControl();

    var menu = new ContextMenuStrip();
    menu.Items.Add(new ToolStripMenuItem("打开主窗口", null, (s, e) => ShowMain()));
    overlayItem = new ToolStripMenuItem("打开小地图", null, (s, e) => { if (overlay == null) OpenOverlay(); else overlay.CloseOverlay(); });
    lockItem = new ToolStripMenuItem("锁定小地图 (Ctrl+Alt+M)", null, (s, e) => { if (overlay != null) overlay.ToggleLock(); });
    hideItem = new ToolStripMenuItem("隐藏小地图 (Ctrl+Alt+H)", null, (s, e) => { if (overlay != null) overlay.ToggleHidden(); });
    moreItem = new ToolStripMenuItem("更不透明 (Ctrl+Alt+↑)", null, (s, e) => { if (overlay != null) overlay.ChangeAlpha(20); });
    lessItem = new ToolStripMenuItem("更透明 (Ctrl+Alt+↓)", null, (s, e) => { if (overlay != null) overlay.ChangeAlpha(-20); });
    menu.Items.Add(overlayItem);
    menu.Items.Add(lockItem);
    menu.Items.Add(hideItem);
    menu.Items.Add(moreItem);
    menu.Items.Add(lessItem);
    menu.Items.Add(new ToolStripSeparator());
    menu.Items.Add(new ToolStripMenuItem("退出", null, (s, e) => ExitAll()));
    menu.Opening += (s, e) => UpdateMenu();

    tray = new NotifyIcon { Icon = Program.AppIcon, Text = Program.AppName, ContextMenuStrip = menu, Visible = true };
    tray.DoubleClick += (s, e) => ShowMain();

    if (!StartServer()) { ExitAll(); return; }

    timer = new System.Windows.Forms.Timer { Interval = 500 };
    timer.Tick += (s, e) => Tick();
    timer.Start();

    if (overlayOnly) OpenOverlay(); else ShowMain();
  }

  // 本地服务跑在程序自己里面（不需要 Node.js）
  bool StartServer() {
    server = new LocalServer(Program.AppDir, Program.DataDir, Program.Port);
    server.OverlayState = () => overlay != null ? "running"
      : (overlayRequestedAt >= 0 && Environment.TickCount - overlayRequestedAt < 20000 ? "starting" : "stopped");
    server.RequestOverlay = open => {
      if (open) overlayRequestedAt = Environment.TickCount; else overlayRequestedAt = -1;
      ui.BeginInvoke((Action)(() => {
        if (open && overlay == null) OpenOverlay();
        else if (!open && overlay != null) overlay.CloseOverlay();
      }));
    };
    if (server.Start()) return true;
    MessageBox.Show("端口 " + Program.Port + " 被别的程序占用了，本程序没法启动。\n\n如果之前开着旧版本（start.bat 或 node serve.js），请先关掉它再打开。",
                    Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    server = null;
    return false;
  }

  void Tick() {
    // 再次双击程序时，另一个进程会留下这些标记
    if (File.Exists(Flag("show.flag"))) { Program.TryDelete(Flag("show.flag")); ShowMain(); }
    if (File.Exists(Flag("start.flag"))) { Program.TryDelete(Flag("start.flag")); if (overlay == null) OpenOverlay(); }
    if (File.Exists(Flag("stop.flag"))) { Program.TryDelete(Flag("stop.flag")); if (overlay != null) overlay.CloseOverlay(); }
  }

  void ShowMain() {
    if (main == null || main.IsDisposed) {
      main = new MainWindow(tray);
      main.FormClosed += (s, e) => { main = null; };
    }
    main.ShowAndActivate();
  }

  void OpenOverlay() {
    if (overlay != null) return;
    overlay = new MiniMapHost(Path.Combine(Program.DataDir, "overlay-window.txt"), tray, server);
    overlay.FormClosed += (s, e) => { overlay = null; overlayRequestedAt = -1; UpdateMenu(); };
    overlay.Show();
    UpdateMenu();
  }

  void UpdateMenu() {
    bool on = overlay != null;
    overlayItem.Text = on ? "关闭小地图 (Ctrl+Alt+Q)" : "打开小地图";
    lockItem.Enabled = hideItem.Enabled = moreItem.Enabled = lessItem.Enabled = on;
    if (on) {
      lockItem.Text = (overlay.Locked ? "解锁" : "锁定") + "小地图 (Ctrl+Alt+M)";
      hideItem.Text = (overlay.Hidden ? "显示" : "隐藏") + "小地图 (Ctrl+Alt+H)";
    }
  }

  void ExitAll() {
    if (exiting) return;
    exiting = true;
    if (timer != null) timer.Stop();
    if (overlay != null) overlay.CloseOverlay();
    if (main != null) main.ForceClose();
    if (server != null) server.Stop();
    tray.Visible = false;
    tray.Dispose();
    ExitThread();
  }
}

// ---------- 主窗口 ----------
class MainWindow : Form {
  readonly NotifyIcon tray;
  readonly string boundsFile = Path.Combine(Program.DataDir, "main-window.txt");
  bool forceClose = false;
  static bool hintShown = false;

  public MainWindow(NotifyIcon trayIcon) {
    tray = trayIcon;
    Text = Program.AppName;
    Icon = Program.AppIcon;
    BackColor = Color.FromArgb(20, 22, 26);
    MinimumSize = new Size(720, 480);
    StartPosition = FormStartPosition.Manual;
    var wa = Screen.PrimaryScreen.WorkingArea;
    int w = Math.Min(1400, wa.Width - 80), h = Math.Min(900, wa.Height - 80);
    Bounds = Program.LoadBounds(boundsFile, 720, 480) ?? new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
    var wv = Program.CreateWebView("/", Color.FromArgb(20, 22, 26));
    wv.Dock = DockStyle.Fill;
    Controls.Add(wv);
    ResizeEnd += (s, e) => SaveBounds();
  }

  public void ShowAndActivate() {
    Show();
    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    Activate();
  }

  public void ForceClose() { forceClose = true; Close(); }

  void SaveBounds() {
    if (WindowState != FormWindowState.Normal) return;
    try { File.WriteAllText(boundsFile, Left + "," + Top + "," + Right + "," + Bottom); } catch { }
  }

  protected override void OnFormClosing(FormClosingEventArgs e) {
    SaveBounds();
    // 点右上角 × 只是收到托盘里，程序继续运行（小地图、截图监视都还在）
    if (!forceClose && e.CloseReason == CloseReason.UserClosing) {
      e.Cancel = true;
      Hide();
      if (!hintShown) {
        hintShown = true;
        tray.ShowBalloonTip(4000, Program.AppName, "程序还在托盘里运行。双击托盘图标打开窗口，右键 → 退出 可以完全关闭。", ToolTipIcon.Info);
      }
      return;
    }
    base.OnFormClosing(e);
  }
}

// ---------- 小地图悬浮窗 ----------
// 无边框置顶窗口，里面直接是地图页面。锁定后半透明、鼠标点穿。
class MiniMapHost : Form {
  [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
  [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
  [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
  [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

  const int GWL_EXSTYLE = -20;
  const long WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
  const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
  static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
  const int WM_HOTKEY = 0x0312, WM_NCHITTEST = 0x84;
  const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_NOREPEAT = 0x4000;
  // 解锁时我们自己的拖动条和边框
  const int BAR = 24, EDGE = 6;

  readonly string settingsFile;
  readonly NotifyIcon tray;
  readonly LocalServer server;
  readonly Panel view;
  readonly WebView2 web;
  readonly System.Windows.Forms.Timer timer;
  bool locked = false, hidden = false, closing = false, hintShown = false;
  int alpha = 215;
  DateTime settingsStamp = DateTime.MinValue;
  // “只在截图后显示”：记住上次看到的截图数，有新截图就显示到 peekUntil
  int lastShotCount, peekUntil;
  bool peekActive = false, visibleNow = true, moving = false;
  // 解锁时多显示一会儿，方便拖到合适的位置
  void ShowForAWhile(int ms) { int until = Environment.TickCount + ms; if (until - peekUntil > 0) peekUntil = until; ApplyVisibility(); }

  public bool Locked { get { return locked; } }
  public bool Hidden { get { return hidden; } }

  public MiniMapHost(string settingsPath, NotifyIcon trayIcon, LocalServer srv) {
    settingsFile = settingsPath; tray = trayIcon; server = srv;
    lastShotCount = server != null ? server.NewShotCount : 0;
    Text = "塔科夫小地图";
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    TopMost = true;
    StartPosition = FormStartPosition.Manual;
    BackColor = Color.FromArgb(28, 31, 37);
    DoubleBuffered = true;
    var wa = Screen.PrimaryScreen.WorkingArea;
    Bounds = new Rectangle(wa.Right - 420, wa.Top + 40, 400, 360);
    MinimumSize = new Size(160, 140);
    LoadSettings();
    // 刚打开时先显示一会儿（解锁状态多给点时间拖到合适位置），之后再按“只在截图后显示”隐藏
    peekUntil = Environment.TickCount + (locked ? 3000 : 10000);

    view = new Panel { BackColor = Color.FromArgb(14, 15, 18) };
    web = Program.CreateWebView("/?overlay=1", Color.FromArgb(14, 15, 18));
    web.Dock = DockStyle.Fill;
    view.Controls.Add(web);
    Controls.Add(view);
    Resize += (s, e) => { DoLayout(); Invalidate(); };
    ResizeBegin += (s, e) => { moving = true; };
    ResizeEnd += (s, e) => { moving = false; SaveSettings(); ShowForAWhile(3000); };

    timer = new System.Windows.Forms.Timer { Interval = 500 };
    timer.Tick += (s, e) => Tick();
  }

  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams {
    get { var cp = base.CreateParams; cp.ExStyle |= (int)(WS_EX_TOOLWINDOW | WS_EX_LAYERED); return cp; }
  }

  protected override void OnHandleCreated(EventArgs e) {
    base.OnHandleCreated(e);
    uint m = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
    RegisterHotKey(Handle, 1, m, (uint)Keys.M);
    RegisterHotKey(Handle, 2, m, (uint)Keys.H);
    RegisterHotKey(Handle, 3, m, (uint)Keys.Up);
    RegisterHotKey(Handle, 4, m, (uint)Keys.Down);
    RegisterHotKey(Handle, 5, m, (uint)Keys.Q);
    ApplyMode();
    timer.Start();
  }

  protected override void OnShown(EventArgs e) {
    base.OnShown(e);
    if (!hintShown) {
      hintShown = true;
      tray.ShowBalloonTip(4000, "塔科夫小地图", "Ctrl+Alt+M 锁定/解锁，Ctrl+Alt+H 隐藏，Ctrl+Alt+↑↓ 透明度，Ctrl+Alt+Q 关闭", ToolTipIcon.Info);
    }
  }

  protected override void WndProc(ref Message msg) {
    if (msg.Msg == WM_HOTKEY) {
      switch (msg.WParam.ToInt32()) {
        case 1: ToggleLock(); break;
        case 2: ToggleHidden(); break;
        case 3: ChangeAlpha(20); break;
        case 4: ChangeAlpha(-20); break;
        case 5: CloseOverlay(); break;
      }
      return;
    }
    if (msg.Msg == WM_NCHITTEST && !locked) {
      // 无边框窗口：自己实现拖动条和边缘缩放
      int x = (short)(msg.LParam.ToInt64() & 0xFFFF), y = (short)((msg.LParam.ToInt64() >> 16) & 0xFFFF);
      Point p = PointToClient(new Point(x, y));
      int g = EDGE + 2;
      bool l = p.X < g, r = p.X >= ClientSize.Width - g, t = p.Y < 4, b = p.Y >= ClientSize.Height - g;
      int hit = 1;
      if (t && l) hit = 13; else if (t && r) hit = 14; else if (b && l) hit = 16; else if (b && r) hit = 17;
      else if (l) hit = 10; else if (r) hit = 11; else if (t) hit = 12; else if (b) hit = 15;
      else if (p.Y < BAR) hit = 2;
      msg.Result = new IntPtr(hit);
      return;
    }
    base.WndProc(ref msg);
  }

  protected override void OnPaint(PaintEventArgs e) {
    base.OnPaint(e);
    if (locked) return;
    var gr = e.Graphics;
    using (var pen = new Pen(Color.FromArgb(214, 178, 94), 2)) gr.DrawRectangle(pen, 1, 1, ClientSize.Width - 2, ClientSize.Height - 2);
    using (var f = new Font("Microsoft YaHei UI", 8.5f))
    using (var br = new SolidBrush(Color.FromArgb(214, 178, 94)))
      gr.DrawString("拖这里移动 · 拖边缘缩放 · Ctrl+Alt+M 锁定", f, br, EDGE + 2, 4);
  }

  void DoLayout() {
    if (view == null) return;
    view.Bounds = locked ? ClientRectangle
                         : new Rectangle(EDGE, BAR, Math.Max(1, ClientSize.Width - 2 * EDGE), Math.Max(1, ClientSize.Height - BAR - EDGE));
  }

  // 主窗口改了透明度 / 锁定时，服务器会改写设置文件；发现文件变了就重新读
  void CheckSettingsFile() {
    try {
      if (!File.Exists(settingsFile)) return;
      var t = File.GetLastWriteTimeUtc(settingsFile);
      if (t == settingsStamp) return;
      settingsStamp = t;
      var p = File.ReadAllText(settingsFile).Trim().Split(',');
      int a = int.Parse(p[4]); bool l = p[5] == "1";
      if (a != alpha || l != locked) {
        bool unlocking = locked && !l;
        alpha = Math.Max(60, Math.Min(255, a)); locked = l; ApplyMode();
        if (unlocking) ShowForAWhile(10000);
      }
    } catch { }
  }

  void Tick() {
    CheckSettingsFile();
    if (server != null) {
      var cfg = server.OverlaySettings();
      peekActive = (bool)cfg["peek"];
      int n = server.NewShotCount;
      if (n != lastShotCount) {
        lastShotCount = n;
        peekUntil = Environment.TickCount + (int)cfg["peekSecs"] * 1000;
      }
    }
    ApplyVisibility();
    // 定期重新置顶，防止被全屏窗口压下去
    if (visibleNow) SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
  }

  // 显示条件：没被手动隐藏，并且（没开“只在截图后显示”，或者还在截图后的显示时间内，或者正在拖动 / 缩放窗口）
  void ApplyVisibility() {
    bool show = !hidden && (!peekActive || moving || peekUntil - Environment.TickCount > 0);
    if (show == visibleNow) return;
    visibleNow = show;
    ShowWindow(Handle, show ? 4 : 0);   // 4 = 显示但不抢焦点
    // 刚弹出来时马上拉一次最新位置
    if (show && web != null && web.CoreWebView2 != null) {
      try { web.CoreWebView2.ExecuteScriptAsync("typeof pollLive === 'function' && pollLive()"); } catch { }
    }
  }

  void ApplyMode() {
    if (!IsHandleCreated) return;
    long ex = (long)GetWindowLongPtr(Handle, GWL_EXSTYLE) | WS_EX_LAYERED | WS_EX_TOOLWINDOW;
    if (locked) ex |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
    else ex &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
    SetWindowLongPtr(Handle, GWL_EXSTYLE, new IntPtr(ex));
    SetLayeredWindowAttributes(Handle, 0, (byte)(locked ? alpha : Math.Max(alpha, 235)), 2);
    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    DoLayout();
    Invalidate();
  }

  public void ToggleLock() { locked = !locked; ApplyMode(); SaveSettings(); if (!locked) ShowForAWhile(10000); }
  public void ToggleHidden() { hidden = !hidden; ApplyVisibility(); }
  public void ChangeAlpha(int d) { alpha = Math.Max(60, Math.Min(255, alpha + d)); ApplyMode(); SaveSettings(); }

  void LoadSettings() {
    try {
      var p = File.ReadAllText(settingsFile).Trim().Split(',');
      alpha = int.Parse(p[4]); locked = p[5] == "1";
    } catch { }
    var r = Program.LoadBounds(settingsFile, 160, 140);
    if (r.HasValue) Bounds = r.Value;
  }
  void SaveSettings() {
    try {
      File.WriteAllText(settingsFile, Left + "," + Top + "," + Right + "," + Bottom + "," + alpha + "," + (locked ? 1 : 0));
      settingsStamp = File.GetLastWriteTimeUtc(settingsFile);
    } catch { }
  }

  public void CloseOverlay() {
    if (closing) return;
    closing = true;
    timer.Stop();
    SaveSettings();
    for (int i = 1; i <= 5; i++) UnregisterHotKey(Handle, i);
    Close();
  }
}
