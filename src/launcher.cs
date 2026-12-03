// 塔科夫截图定位地图 - 桌面程序
// 一个程序搞定：启动本地服务、托盘图标、主窗口、游戏内小地图悬浮窗。
// 界面用 Windows 自带的 WebView2 组件显示在程序自己的窗口里，不需要打开浏览器。
// 只操作自己的窗口和文件，不接触游戏进程。
// 编译: build.ps1（用 Windows 自带的 .NET Framework 编译器）
using System;
using System.IO;
using System.Drawing;
using System.Threading;
using System.Collections.Generic;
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

  // 快捷键显示用：Ctrl+Alt+Up -> Ctrl+Alt+↑，Ctrl+Alt+D1 -> Ctrl+Alt+1
  public static string KeyText(string k) {
    if (string.IsNullOrEmpty(k)) return "未设置";
    var parts = k.Split('+');
    string last = parts[parts.Length - 1];
    if (last == "Up") last = "↑"; else if (last == "Down") last = "↓"; else if (last == "Left") last = "←"; else if (last == "Right") last = "→";
    else if (last.Length == 2 && last[0] == 'D' && char.IsDigit(last[1])) last = last.Substring(1);
    else if (last.StartsWith("NumPad")) last = "小键盘" + last.Substring(6);
    parts[parts.Length - 1] = last;
    return string.Join("+", parts);
  }
  // "Ctrl+Alt+M" -> 修饰键 + 虚拟键码
  public static bool ParseHotkey(string k, out uint mod, out uint vk) {
    mod = 0; vk = 0;
    if (string.IsNullOrEmpty(k)) return false;
    var parts = k.Split('+');
    for (int i = 0; i < parts.Length - 1; i++) {
      if (parts[i] == "Alt") mod |= 1; else if (parts[i] == "Ctrl") mod |= 2; else if (parts[i] == "Shift") mod |= 4; else if (parts[i] == "Win") mod |= 8; else return false;
    }
    Keys key;
    if (!Enum.TryParse(parts[parts.Length - 1], true, out key)) return false;
    vk = (uint)key;
    return mod != 0 && vk != 0;
  }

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
// 只用来接收全局快捷键消息的隐藏窗口
class HotkeyWindow : NativeWindow {
  public Action<int> Pressed;
  public HotkeyWindow() { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); }   // HWND_MESSAGE
  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x0312) { if (Pressed != null) Pressed(m.WParam.ToInt32()); return; }   // WM_HOTKEY
    base.WndProc(ref m);
  }
}

class LauncherContext : ApplicationContext {
  [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
  [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Explicit)] struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; [FieldOffset(8)] public MOUSEINPUT mi; }   // 64 位布局

  // ---------- 自动截图：游戏窗口在最前面时，每隔几秒按一下玩家设置的截图键 ----------
  System.Windows.Forms.Timer autoTimer;
  int lastAutoShot = Environment.TickCount;
  uint lastFgPid; bool lastFgIsGame;
  static readonly HashSet<Keys> ExtendedKeys = new HashSet<Keys> {
    Keys.Insert, Keys.Delete, Keys.Home, Keys.End, Keys.PageUp, Keys.PageDown, Keys.Divide,
    Keys.Up, Keys.Down, Keys.Left, Keys.Right, Keys.RControlKey, Keys.RMenu, Keys.Apps, Keys.NumLock,
  };

  bool GameInFront() {
    uint pid;
    GetWindowThreadProcessId(GetForegroundWindow(), out pid);
    if (pid == 0) return false;
    if (pid != lastFgPid) {
      lastFgPid = pid;
      try { lastFgIsGame = Process.GetProcessById((int)pid).ProcessName.Equals("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase); }
      catch { lastFgIsGame = false; }
    }
    return lastFgIsGame;
  }

  void AutoShotTick() {
    if (server == null) return;
    bool on, raidOnly; string keyName; double secs;
    server.AutoShotSettings(out on, out keyName, out secs, out raidOnly);
    // 检查的频率跟着按键间隔走：间隔 0.2 秒就每 0.2 秒看一次；间隔长于 1 秒时每秒看一次（状态显示别太慢）；没开时每秒一次
    int want = on ? Math.Max(50, Math.Min(1000, (int)Math.Round(secs * 1000))) : 1000;
    if (autoTimer.Interval != want) autoTimer.Interval = want;
    if (!on) { server.AutoShotStatus = "off"; return; }
    if (!GameInFront()) { server.AutoShotStatus = "waiting"; lastAutoShot = Environment.TickCount; return; }   // 切回游戏后等满间隔再按
    // 只在局内按：日志显示在主菜单 / 匹配 / 加载时不按（读不到日志时没法判断，照常按）
    if (raidOnly && server.LogsAvailable && !server.InRaid) { server.AutoShotStatus = "menu"; lastAutoShot = Environment.TickCount; return; }
    server.AutoShotStatus = "running";
    // 定时器会差几毫秒，留半个检查周期的余量，免得刚好差一点就要等到下一轮（间隔变成两倍）
    if (Environment.TickCount - lastAutoShot < (int)(secs * 1000) - want / 2) return;
    lastAutoShot = Environment.TickCount;
    Keys key;
    if (!Enum.TryParse(keyName, out key) || key == Keys.Escape || key == Keys.LButton || key == Keys.RButton || key == Keys.None) return;
    PressKey(key);
    server.AutoShotCount++;
  }

  void PressKey(Keys key) {
    // 鼠标中键 / 侧键（游戏里可以把截图绑在鼠标上）
    if (key == Keys.MButton || key == Keys.XButton1 || key == Keys.XButton2) {
      uint downF = key == Keys.MButton ? 0x20u : 0x80u, upF = key == Keys.MButton ? 0x40u : 0x100u;   // MIDDLEDOWN/UP, XDOWN/XUP
      uint xb = key == Keys.XButton1 ? 1u : key == Keys.XButton2 ? 2u : 0u;
      var md = new INPUT { type = 0, mi = new MOUSEINPUT { data = xb, flags = downF } };
      var mu = new INPUT { type = 0, mi = new MOUSEINPUT { data = xb, flags = upF } };
      SendInput(2, new[] { md, mu }, Marshal.SizeOf(typeof(INPUT)));
      return;
    }
    ushort vk = (ushort)key;
    // 截图键的扫描码要特别处理（E0 37）；其他键查系统表
    ushort scan = key == Keys.PrintScreen ? (ushort)0x37 : (ushort)MapVirtualKey(vk, 0);
    uint ext = key == Keys.PrintScreen || ExtendedKeys.Contains(key) ? 1u : 0u;   // KEYEVENTF_EXTENDEDKEY
    var down = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = ext } };
    var up = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = ext | 2 } };   // KEYEVENTF_KEYUP
    SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(INPUT)));
  }

  HotkeyWindow hk;
  Dictionary<string, string> keys = new Dictionary<string, string>();
  NotifyIcon tray;
  LocalServer server;
  MainWindow main;
  MiniMapHost overlay;
  MiniMapHost compassWin;
  static string CompassOpenFlag { get { return Path.Combine(Program.DataDir, "compass-open.txt"); } }
  Control ui;                     // 用来把服务线程的请求切回界面线程
  int overlayRequestedAt = -1;    // 页面点了“打开小地图”的时间，用来显示“正在打开”
  System.Windows.Forms.Timer timer;
  ToolStripMenuItem overlayItem, lockItem, hideItem, moreItem, lessItem;
  bool exiting = false;
  static string Flag(string name) { return Path.Combine(Program.DataDir, name); }

  public LauncherContext(bool overlayOnly) {
    foreach (var f in new[] { "start.flag", "stop.flag", "show.flag" }) Program.TryDelete(Flag(f));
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
    hk = new HotkeyWindow { Pressed = OnHotkey };
    server.HotkeysChanged += () => ui.BeginInvoke((Action)RegisterHotkeys);
    RegisterHotkeys();
    autoTimer = new System.Windows.Forms.Timer { Interval = 1000 };   // 实际频率在 AutoShotTick 里按截图间隔调整
    autoTimer.Tick += (s, e) => AutoShotTick();
    autoTimer.Start();

    timer = new System.Windows.Forms.Timer { Interval = 500 };
    timer.Tick += (s, e) => Tick();
    timer.Start();

    if (overlayOnly) OpenOverlay(); else ShowMain();
    if (File.Exists(CompassOpenFlag)) OpenCompass();   // 上次退出时罗盘开着，就接着打开
  }

  void OpenCompass() {
    if (compassWin != null) return;
    compassWin = new MiniMapHost(Path.Combine(Program.DataDir, "compass-window.txt"), tray, server, true);
    compassWin.FormClosed += (s, e) => { compassWin = null; };
    compassWin.Show();
    try { File.WriteAllText(CompassOpenFlag, "1"); } catch { }
  }
  void CompassCommand(string cmd) {
    if (cmd == "start") OpenCompass();
    else if (cmd == "stop") { Program.TryDelete(CompassOpenFlag); if (compassWin != null) compassWin.CloseOverlay(); }
    else if (compassWin != null) compassWin.Place(cmd);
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
    server.CompassState = () => compassWin != null ? "running" : "stopped";
    server.CompassCommand = cmd => ui.BeginInvoke((Action)(() => CompassCommand(cmd)));
    if (server.Start()) return true;
    MessageBox.Show("端口 " + Program.Port + " 被别的程序占用了，本程序没法启动。\n\n请检查是不是已经开着另一个地图程序，关掉后再打开。",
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
    overlay.FormClosed += (s, e) => { overlay = null; overlayRequestedAt = -1; RegisterHotkeys(); };
    overlay.Show();
    RegisterHotkeys();   // 小地图的快捷键只在小地图打开时占用
  }

  // ---------- 全局快捷键（可以在页面里改，存在 hotkeys.json） ----------
  void RegisterHotkeys() {
    if (hk == null || server == null) return;
    var actions = LocalServer.HotkeyActions;
    for (int i = 1; i <= actions.Length; i++) UnregisterHotKey(hk.Handle, i);
    keys = server.Hotkeys();
    var status = new Dictionary<string, string>();
    for (int i = 0; i < actions.Length; i++) {
      string a = actions[i];
      uint mod, vk;
      if (keys[a] == "") { status[a] = "off"; continue; }
      if (!Program.ParseHotkey(keys[a], out mod, out vk)) { status[a] = "fail"; continue; }
      bool ok = RegisterHotKey(hk.Handle, i + 1, mod | 0x4000, vk);   // MOD_NOREPEAT
      if (a != "removeWp" && a != "pingHere" && a != "toggleMain" && a != "autoShot" && overlay == null) {
        // 小地图没开：先试注册一下看有没有被别的程序占用，然后放掉
        if (ok) UnregisterHotKey(hk.Handle, i + 1);
        status[a] = ok ? "idle" : "fail";
      } else status[a] = ok ? "ok" : "fail";
    }
    lock (server.HotkeyStatus) { server.HotkeyStatus.Clear(); foreach (var kv in status) server.HotkeyStatus[kv.Key] = kv.Value; }
    if (overlay != null) overlay.SetHotkeyHint(Program.KeyText(keys["lock"]));
    UpdateMenu();
  }

  void OnHotkey(int id) {
    var actions = LocalServer.HotkeyActions;
    if (id < 1 || id > actions.Length) return;
    string a = actions[id - 1];
    if (a == "removeWp") { RunInPage("typeof removeNextWaypoint === 'function' ? removeNextWaypoint() : ''", "setTimeout(loadNav, 300)"); return; }
    if (a == "pingHere") { RunInPage("typeof teamPingHere === 'function' ? teamPingHere() : ''", "0"); return; }
    if (a == "toggleMain") { ToggleMain(); return; }
    if (a == "autoShot") {
      var on = server.ToggleAutoShot();
      if (on == null) tray.ShowBalloonTip(4000, Program.AppName, "第一次开启自动截图要在主窗口「⚙ 设置 → 自动截图」里勾选（会先提示封号风险），之后才能用快捷键开关。", ToolTipIcon.Info);
      else {
        tray.ShowBalloonTip(1500, Program.AppName, on.Value ? "自动截图：已开启" : "自动截图：已关闭", ToolTipIcon.Info);
        System.Media.SystemSounds.Asterisk.Play();   // 在游戏里看不到气泡时也能听出来
      }
      AutoShotTick();
      return;
    }
    if (overlay == null) return;
    if (a == "lock") overlay.ToggleLock();
    else if (a == "hide") overlay.ToggleHidden();
    else if (a == "alphaUp") overlay.ChangeAlpha(20);
    else if (a == "alphaDown") overlay.ChangeAlpha(-20);
    else if (a == "close") overlay.CloseOverlay();
  }

  // 一个快捷键来回切：在游戏里按 → 打开地图窗口；在地图窗口里再按 → 回到游戏（找不到游戏就回到之前的窗口）
  IntPtr beforeMain = IntPtr.Zero;
  void ToggleMain() {
    IntPtr fg = GetForegroundWindow();
    bool mainInFront = main != null && !main.IsDisposed && main.Visible && main.WindowState != FormWindowState.Minimized
                       && (fg == main.Handle || main.ContainsFocus);
    if (!mainInFront) {
      if (fg != IntPtr.Zero && (main == null || main.IsDisposed || fg != main.Handle)) beforeMain = fg;
      ShowMain();
      return;
    }
    IntPtr back = GameWindow();
    if (back == IntPtr.Zero && beforeMain != IntPtr.Zero && IsWindow(beforeMain)) back = beforeMain;
    if (back == IntPtr.Zero) { main.WindowState = FormWindowState.Minimized; return; }
    if (IsIconic(back)) ShowWindow(back, 9);   // SW_RESTORE
    SetForegroundWindow(back);
  }

  static IntPtr GameWindow() {
    foreach (var p in Process.GetProcessesByName("EscapeFromTarkov")) {
      try { if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle; } catch { }
    }
    return IntPtr.Zero;
  }

  // 快捷键要在页面里做的事（移除下一个路径点、在自己位置标点）：在一个页面里执行（主窗口优先），
  // 它返回的提示文字也在小地图上显示，afterInOther 是小地图页面接着要做的事（比如马上同步路径点）。
  async void RunInPage(string script, string afterInOther) {
    WebView2 mw = main != null && !main.IsDisposed ? main.Web : null;
    WebView2 ow = overlay != null ? overlay.Web : null;
    WebView2 first = mw != null && mw.CoreWebView2 != null ? mw : ow;
    if (first == null || first.CoreWebView2 == null) { tray.ShowBalloonTip(2000, Program.AppName, "先打开主窗口或小地图。", ToolTipIcon.Info); return; }
    if (overlay != null) overlay.ShowForAWhile(3000);   // “只在截图后显示”时也让小地图露一下脸
    string msg = "\"\"";
    try { msg = await first.CoreWebView2.ExecuteScriptAsync(script); } catch { }
    if (first != ow && ow != null && ow.CoreWebView2 != null) {
      try { await ow.CoreWebView2.ExecuteScriptAsync("typeof showToast === 'function' && (showToast(" + msg + "), " + afterInOther + ")"); } catch { }
    }
  }

  void UpdateMenu() {
    bool on = overlay != null;
    Func<string, string> k = a => keys.ContainsKey(a) && keys[a] != "" ? " (" + Program.KeyText(keys[a]) + ")" : "";
    overlayItem.Text = on ? "关闭小地图" + k("close") : "打开小地图";
    lockItem.Enabled = hideItem.Enabled = moreItem.Enabled = lessItem.Enabled = on;
    lockItem.Text = (on && overlay.Locked ? "解锁" : "锁定") + "小地图" + k("lock");
    hideItem.Text = (on && overlay.Hidden ? "显示" : "隐藏") + "小地图" + k("hide");
    moreItem.Text = "更不透明" + k("alphaUp");
    lessItem.Text = "更透明" + k("alphaDown");
  }

  void ExitAll() {
    if (exiting) return;
    exiting = true;
    if (timer != null) timer.Stop();
    if (autoTimer != null) autoTimer.Stop();
    if (hk != null) { for (int i = 1; i <= LocalServer.HotkeyActions.Length; i++) UnregisterHotKey(hk.Handle, i); hk.DestroyHandle(); hk = null; }
    if (overlay != null) overlay.CloseOverlay();
    if (compassWin != null) compassWin.CloseOverlay();   // 不删“开着”的标记，下次启动接着打开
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
  public WebView2 Web;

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
    Web = wv;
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
  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
  [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
  [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
  [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("gdi32.dll")] static extern IntPtr CreateEllipticRgn(int l, int t, int r, int b);
  [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

  const int GWL_EXSTYLE = -20;
  const long WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
  const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
  static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
  const int WM_NCHITTEST = 0x84;
  // 解锁时我们自己的拖动条和边框
  const int BAR = 24, EDGE = 6;

  readonly string settingsFile;
  readonly NotifyIcon tray;
  readonly LocalServer server;
  readonly Panel view;
  readonly WebView2 web;
  readonly System.Windows.Forms.Timer timer;
  bool locked = false, hidden = false, closing = false, hintShown = false;
  bool round = false;            // 圆形小地图：锁定时把窗口裁成圆，四角透明
  string regionKey = "";         // 上次设的窗口形状，没变就不重设
  int alpha = 215;
  DateTime settingsStamp = DateTime.MinValue;
  // “只在截图后显示”：记住上次看到的截图数，有新截图就显示到 peekUntil
  int lastShotCount, peekUntil;
  bool peekActive = false, visibleNow = true, moving = false;
  // 解锁时多显示一会儿，方便拖到合适的位置
  public void ShowForAWhile(int ms) { int until = Environment.TickCount + ms; if (until - peekUntil > 0) peekUntil = until; ApplyVisibility(); }

  public WebView2 Web { get { return web; } }
  // 拖动条上显示的“锁定”快捷键（快捷键可以在页面里改）
  string lockKeyText = "Ctrl+Alt+M";
  public void SetHotkeyHint(string lockKey) { lockKeyText = lockKey; Invalidate(); }
  public bool Locked { get { return locked; } }
  public bool Hidden { get { return hidden; } }

  // 罗盘窗口也用这个类：没有“只在截图后显示”和圆形，背景是抠色（这个颜色的像素透明、鼠标点穿）
  readonly bool compass;
  public static readonly Color KeyColor = Color.FromArgb(1, 2, 3);
  public MiniMapHost(string settingsPath, NotifyIcon trayIcon, LocalServer srv, bool isCompass = false) {
    settingsFile = settingsPath; tray = trayIcon; server = srv; compass = isCompass;
    lastShotCount = server != null ? server.NewShotCount : 0;
    Text = compass ? "塔科夫罗盘" : "塔科夫小地图";
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    TopMost = true;
    StartPosition = FormStartPosition.Manual;
    BackColor = Color.FromArgb(28, 31, 37);
    DoubleBuffered = true;
    var wa = Screen.PrimaryScreen.WorkingArea;
    Bounds = compass ? new Rectangle(wa.Left + (wa.Width - 640) / 2, wa.Top + 8, 640, 96)
                     : new Rectangle(wa.Right - 420, wa.Top + 40, 400, 360);
    MinimumSize = compass ? new Size(200, 50) : new Size(100, 80);   // 可以拖得很小，只看角色附近一小块
    LoadSettings();
    // 刚打开时先显示一会儿（解锁状态多给点时间拖到合适位置），之后再按“只在截图后显示”隐藏
    peekUntil = Environment.TickCount + (locked ? 3000 : 10000);

    Color bg = compass ? KeyColor : Color.FromArgb(14, 15, 18);
    view = new Panel { BackColor = bg };
    // 罗盘：网页背景全透明，露出后面抠色的窗口底色，抠色那部分再被系统变透明
    web = Program.CreateWebView(compass ? "/?compass=1" : "/?overlay=1", compass ? Color.Transparent : bg);
    web.Dock = DockStyle.Fill;
    view.Controls.Add(web);
    Controls.Add(view);
    Resize += (s, e) => { DoLayout(); Invalidate(); };
    ResizeBegin += (s, e) => { moving = true; };
    ResizeEnd += (s, e) => { moving = false; SaveSettings(); ShowForAWhile(3000); };

    timer = new System.Windows.Forms.Timer { Interval = 500 };
    timer.Tick += (s, e) => Tick();
    if (server != null) server.NewShot += OnNewShot;   // 有新截图马上处理，不等定时器
  }
  void OnNewShot() {
    if (closing || !IsHandleCreated) return;
    try { BeginInvoke((Action)Tick); } catch { }
  }

  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams {
    // 锁定的标志也要写在这里：WinForms 显示窗口时会按 CreateParams 重设样式，不写的话上次保存的“锁定”会被冲掉
    get {
      var cp = base.CreateParams;
      cp.ExStyle |= (int)(WS_EX_TOOLWINDOW | WS_EX_LAYERED);
      if (locked) cp.ExStyle |= (int)(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
      return cp;
    }
  }

  protected override void OnHandleCreated(EventArgs e) {
    base.OnHandleCreated(e);
    ApplyMode();   // 快捷键由 LauncherContext 统一注册
    timer.Start();
  }

  protected override void OnShown(EventArgs e) {
    base.OnShown(e);
    ApplyMode();
    BeginInvoke((Action)ApplyMode);   // 显示完、网页控件挂上之后再套一次，确保“锁定”生效
    if (!hintShown && !compass) {
      hintShown = true;
      tray.ShowBalloonTip(4000, "塔科夫小地图", lockKeyText + " 锁定/解锁。其他快捷键可以在主窗口的“快捷键”里查看和修改。", ToolTipIcon.Info);
    }
  }

  protected override void WndProc(ref Message msg) {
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
      gr.DrawString(compass ? "罗盘：拖这里移动 · 拖边缘改宽度 · 在主窗口里锁定" : "拖这里移动 · 拖边缘缩放 · " + lockKeyText + " 锁定", f, br, EDGE + 2, 4);
  }

  void DoLayout() {
    if (view == null) return;
    view.Bounds = locked ? ClientRectangle
                         : new Rectangle(EDGE, BAR, Math.Max(1, ClientSize.Width - 2 * EDGE), Math.Max(1, ClientSize.Height - BAR - EDGE));
    ApplyShape();
  }

  // 锁定 + 圆形：窗口只保留中间最大的圆（和页面里画的圆一样大），外面点得穿、看得穿；
  // 解锁时恢复方框，方便拖动和缩放
  void ApplyShape() {
    if (!IsHandleCreated) return;
    int w = ClientSize.Width, h = ClientSize.Height, d = Math.Min(w, h);
    string key = locked && round ? w + "x" + h : "";
    if (key == regionKey) return;
    regionKey = key;
    if (key == "") { SetWindowRgn(Handle, IntPtr.Zero, true); return; }
    int x = (w - d) / 2, y = (h - d) / 2;
    SetWindowRgn(Handle, CreateEllipticRgn(x, y, x + d + 1, y + d + 1), true);   // 窗口接管这个区域，不用自己释放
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
    if (server != null && !compass) {
      var cfg = server.OverlaySettings();
      peekActive = (bool)cfg["peek"];
      bool r = (bool)cfg["round"];
      if (r != round) { round = r; ApplyShape(); }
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
    // 罗盘：LWA_COLORKEY | LWA_ALPHA，抠色背景透明
    uint key = (uint)(KeyColor.R | (KeyColor.G << 8) | (KeyColor.B << 16));
    SetLayeredWindowAttributes(Handle, compass ? key : 0, (byte)(locked ? alpha : Math.Max(alpha, 235)), compass ? 3u : 2u);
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
    var r = compass ? Program.LoadBounds(settingsFile, 200, 50) : Program.LoadBounds(settingsFile, 160, 140);
    if (r.HasValue) Bounds = r.Value;
  }
  void SaveSettings() {
    try {
      File.WriteAllText(settingsFile, Left + "," + Top + "," + Right + "," + Bottom + "," + alpha + "," + (locked ? 1 : 0));
      settingsStamp = File.GetLastWriteTimeUtc(settingsFile);
    } catch { }
  }

  // 罗盘：放到窗口所在屏幕的顶部 / 底部居中，大小不变
  public void Place(string where) {
    var wa = Screen.FromControl(this).WorkingArea;
    int x = wa.Left + (wa.Width - Width) / 2;
    int y = where == "bottom" ? wa.Bottom - Height - 8 : wa.Top + 8;
    Location = new Point(x, y);
    SaveSettings();
  }

  public void CloseOverlay() {
    if (closing) return;
    closing = true;
    timer.Stop();
    if (server != null) server.NewShot -= OnNewShot;
    SaveSettings();
    Close();
  }
}
