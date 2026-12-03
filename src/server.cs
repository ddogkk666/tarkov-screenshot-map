// 本地服务（跑在程序里面，不需要 Node.js）
// 只监听 127.0.0.1，提供页面、地图图片缓存，以及截图 / 日志监视和各种设置的接口。
using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using System.Threading;
using System.Net.Sockets;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

class LocalServer {
  public int Port;
  readonly string root, cache, dataDir;
  TcpListener listener;
  readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

  // 小地图开关由程序主体实现（在界面线程上执行）
  public Func<string> OverlayState = () => "stopped";
  public Action<bool> RequestOverlay = (open) => { };
  public Func<string> CompassState = () => "stopped";
  public Action<string> CompassCommand = (cmd) => { };

  static readonly Dictionary<string, string> Types = new Dictionary<string, string> {
    { ".html", "text/html; charset=utf-8" }, { ".js", "text/javascript; charset=utf-8" }, { ".css", "text/css; charset=utf-8" },
    { ".svg", "image/svg+xml" }, { ".png", "image/png" }, { ".jpg", "image/jpeg" }, { ".webp", "image/webp" }, { ".json", "application/json" },
  };
  static readonly HashSet<string> Static = new HashSet<string> {
    "/index.html", "/maps-config.js", "/extracts.js", "/exit-zones.js", "/tasks.js", "/places.js", "/team.js", "/vendor/leaflet.js", "/vendor/leaflet.css",
  };

  public LocalServer(string appDir, string dataDirectory, int port) {
    root = appDir; cache = Path.Combine(appDir, "cache"); dataDir = dataDirectory; Port = port;
    try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
  }

  // ---------- 启动 / 停止 ----------
  public bool Start() {
    try {
      listener = new TcpListener(IPAddress.Loopback, Port);
      listener.Start();
    } catch (SocketException) { return false; }   // 端口被占用
    LoadConfig();
    ResolveDirs();
    new Thread(AcceptLoop) { IsBackground = true, Name = "http" }.Start();
    // 文件夹监视正常时，定时扫描只是后备，5 秒一次就够（截图很多时整个文件夹列一遍也要花时间）
    shotTimer = new Timer(_ => { if (shotWatcher == null || Environment.TickCount - lastShotScan > 5000) ScanShots(); }, null, 200, 1000);
    logTimer = new Timer(_ => ScanLogs(), null, 300, 2000);
    questTimer = new Timer(_ => QuestAutoTick(), null, 3000, 5000);   // 自动同步任务：每 5 秒看一次通知日志有没有变
    return true;
  }
  public void Stop() {
    try { listener.Stop(); } catch { }
    if (shotTimer != null) shotTimer.Dispose();
    if (shotWatcher != null) try { shotWatcher.Dispose(); } catch { }
    if (logTimer != null) logTimer.Dispose();
    if (questTimer != null) questTimer.Dispose();
  }
  Timer shotTimer, logTimer, questTimer;

  void AcceptLoop() {
    while (true) {
      TcpClient c;
      try { c = listener.AcceptTcpClient(); } catch { return; }
      ThreadPool.QueueUserWorkItem(_ => { try { Handle(c); } catch { } finally { try { c.Close(); } catch { } } });
    }
  }

  // ---------- 极简 HTTP ----------
  class Req { public string Method, Path, Query = ""; public Dictionary<string, string> Headers = new Dictionary<string, string>(); public byte[] Body = new byte[0]; }

  static Req ReadRequest(NetworkStream s) {
    var head = new MemoryStream();
    int b, state = 0;
    while (state < 4 && (b = s.ReadByte()) >= 0) {
      head.WriteByte((byte)b);
      if (head.Length > 64 * 1024) return null;
      state = (b == '\r' && (state == 0 || state == 2)) || (b == '\n' && (state == 1 || state == 3)) ? state + 1 : (b == '\r' ? 1 : 0);
    }
    var lines = Encoding.UTF8.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
    var first = lines[0].Split(' ');
    if (first.Length < 2) return null;
    var r = new Req { Method = first[0].ToUpperInvariant() };
    string target = first[1];
    int q = target.IndexOf('?');
    r.Path = Uri.UnescapeDataString(q >= 0 ? target.Substring(0, q) : target);
    if (q >= 0) r.Query = target.Substring(q + 1);
    for (int i = 1; i < lines.Length; i++) {
      int k = lines[i].IndexOf(':');
      if (k > 0) r.Headers[lines[i].Substring(0, k).Trim().ToLowerInvariant()] = lines[i].Substring(k + 1).Trim();
    }
    string cl;
    if (r.Headers.TryGetValue("content-length", out cl)) {
      int len; int.TryParse(cl, out len);
      if (len < 0 || len > 4 * 1024 * 1024) return null;
      r.Body = new byte[len];
      int read = 0;
      while (read < len) { int n = s.Read(r.Body, read, len - read); if (n <= 0) break; read += n; }
    }
    return r;
  }

  static void Send(NetworkStream s, int code, byte[] body, string type) {
    string reason = code == 200 ? "OK" : code == 400 ? "Bad Request" : code == 403 ? "Forbidden" : code == 404 ? "Not Found" : code == 502 ? "Bad Gateway" : "Error";
    string head = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: " + (type ?? "text/plain; charset=utf-8") +
                  "\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
    var h = Encoding.ASCII.GetBytes(head);
    s.Write(h, 0, h.Length);
    s.Write(body, 0, body.Length);
  }
  static void Send(NetworkStream s, int code, string text, string type) { Send(s, code, Encoding.UTF8.GetBytes(text), type); }
  void SendJson(NetworkStream s, object data) { Send(s, 200, json.Serialize(data), Types[".json"]); }
  void SendJson(NetworkStream s, int code, object data) { Send(s, code, json.Serialize(data), Types[".json"]); }

  // 写操作只接受本程序页面发来的 POST（带自定义请求头，别的网站跨域发不了）
  static bool Trusted(Req r) { string v; return r.Method == "POST" && r.Headers.TryGetValue("x-tarkov-map", out v) && v == "1"; }

  Dictionary<string, object> BodyJson(Req r) {
    try { return json.DeserializeObject(Encoding.UTF8.GetString(r.Body)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
    catch { return new Dictionary<string, object>(); }
  }

  void Handle(TcpClient c) {
    c.ReceiveTimeout = 10000; c.SendTimeout = 10000;
    var s = c.GetStream();
    var r = ReadRequest(s);
    if (r == null) { Send(s, 400, "bad request", null); return; }
    // 只认本机地址，防止别的网站通过 DNS 重绑定冒充本地页面
    string host; r.Headers.TryGetValue("host", out host);
    if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) { Send(s, 403, "forbidden", null); return; }
    string p = r.Path;

    if (p == "/api/live") { object j; lock (live) j = LiveJson(); SendJson(s, j); return; }
    if (p == "/api/live/wait") {
      // 长轮询：页面带上它已有的序号，有新截图就马上返回，最多等 25 秒
      int since = int.MinValue;
      foreach (var kv in r.Query.Split('&')) if (kv.StartsWith("seq=")) int.TryParse(kv.Substring(4), out since);
      object j;
      lock (live) {
        var end = DateTime.UtcNow.AddSeconds(25);
        while (live.Seq == since) {
          var left = end - DateTime.UtcNow;
          if (left <= TimeSpan.Zero) break;
          Monitor.Wait(live, left);
        }
        j = LiveJson();
      }
      SendJson(s, j);
      return;
    }
    if (p == "/api/config") { ApiConfig(s, r); return; }
    if (p == "/api/shots/count") { SendJson(s, new Dictionary<string, object> { { "count", ShotFiles().Count } }); return; }
    if (p == "/api/shots/clean") {
      if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
      var res = RemoveShots(ShotFiles());
      SendJson(s, new Dictionary<string, object> { { "ok", res[0] }, { "fail", res[1] } });
      return;
    }
    if (p == "/api/tasks") { ApiTasks(s, r); return; }
    if (p == "/api/quests") { ApiQuests(s, r); return; }
    if (p == "/api/nav") { ApiNav(s, r); return; }
    if (p == "/api/hotkeys") { ApiHotkeys(s, r); return; }
    if (p == "/api/autoshot") { ApiAutoShot(s, r); return; }
    if (p == "/api/team/config") { ApiTeamConfig(s, r); return; }
    if (p == "/api/team/sync") { ApiTeamSync(s, r); return; }
    if (p == "/api/overlay/settings") {
      if (r.Method == "POST") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        SendJson(s, WriteOverlaySettings(BodyJson(r)));
      } else SendJson(s, ReadOverlaySettings());
      return;
    }
    if (p.StartsWith("/api/overlay")) {
      if (p != "/api/overlay") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        if (p == "/api/overlay/start") RequestOverlay(true);
        else if (p == "/api/overlay/stop") RequestOverlay(false);
        else { Send(s, 404, "not found", null); return; }
      }
      SendJson(s, new Dictionary<string, object> { { "state", OverlayState() } });
      return;
    }
    if (p == "/api/compass/settings") {
      if (r.Method == "POST") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        SendJson(s, WriteCompassSettings(BodyJson(r)));
      } else SendJson(s, CompassSettings());
      return;
    }
    if (p.StartsWith("/api/compass")) {
      if (p != "/api/compass") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        string cmd = p.Substring("/api/compass/".Length);
        if (cmd != "start" && cmd != "stop" && cmd != "top" && cmd != "bottom") { Send(s, 404, "not found", null); return; }
        CompassCommand(cmd);
      }
      SendJson(s, new Dictionary<string, object> { { "state", CompassState() } });
      return;
    }
    if (p.StartsWith("/tdassets/")) { ProxyAsset(s, p.Substring("/tdassets/".Length)); return; }
    if (p == "/") p = "/index.html";
    if (!Static.Contains(p)) { Send(s, 404, "not found", null); return; }
    string file = Path.Combine(root, p.TrimStart('/').Replace('/', '\\'));
    if (!File.Exists(file)) { Send(s, 404, "not found", null); return; }
    string type; Types.TryGetValue(Path.GetExtension(file).ToLowerInvariant(), out type);
    Send(s, 200, File.ReadAllBytes(file), type);
  }

  // ---------- 地图图片：先看本地缓存，没有再从 tarkov.dev 下载并缓存 ----------
  static readonly Regex SafeAsset = new Regex(@"^[A-Za-z0-9_\-./]+$");
  void ProxyAsset(NetworkStream s, string rel) {
    if (!SafeAsset.IsMatch(rel) || rel.Contains("..")) { Send(s, 400, "bad path", null); return; }
    string type; Types.TryGetValue(Path.GetExtension(rel).ToLowerInvariant(), out type);
    string file = Path.Combine(cache, rel.Replace('/', '\\'));
    if (File.Exists(file)) { Send(s, 200, File.ReadAllBytes(file), type); return; }
    try {
      var req = (HttpWebRequest)WebRequest.Create("https://assets.tarkov.dev/" + rel);
      req.UserAgent = "tarkov-shot-map";
      req.Timeout = 20000;
      byte[] data;
      using (var resp = (HttpWebResponse)req.GetResponse())
      using (var rs = resp.GetResponseStream())
      using (var ms = new MemoryStream()) { rs.CopyTo(ms); data = ms.ToArray(); }
      Directory.CreateDirectory(Path.GetDirectoryName(file));
      File.WriteAllBytes(file, data);
      Send(s, 200, data, type);
    } catch (WebException e) {
      var hr = e.Response as HttpWebResponse;
      // 地图边缘本来就没有的瓦片会返回 404，照实转给页面
      Send(s, hr != null && hr.StatusCode == HttpStatusCode.NotFound ? 404 : 502, "下载失败: " + e.Message, null);
    }
  }

  // ---------- 检测截图 / 日志文件夹的默认位置 ----------
  static bool IsDir(string p) { try { return !string.IsNullOrEmpty(p) && Directory.Exists(p); } catch { return false; } }

  Dictionary<string, object> DetectPaths() {
    // 文档文件夹（可能被 OneDrive 重定向）
    var docs = new List<string>();
    Action<string> addDoc = d => { if (!string.IsNullOrEmpty(d) && !docs.Contains(d, StringComparer.OrdinalIgnoreCase)) docs.Add(d); };
    addDoc(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents"));
    addDoc(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
    string od = Environment.GetEnvironmentVariable("OneDrive");
    if (!string.IsNullOrEmpty(od)) { addDoc(Path.Combine(od, "Documents")); addDoc(Path.Combine(od, "文档")); }
    var shots = docs.Select(d => Path.Combine(d, "Escape from Tarkov", "Screenshots")).ToList();

    // 游戏安装目录：官方启动器写在卸载信息里；再加几个常见默认位置
    var installs = new List<string>();
    foreach (var key in new[] { @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\EscapeFromTarkov",
                                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EscapeFromTarkov" }) {
      try {
        using (var k = Registry.LocalMachine.OpenSubKey(key)) {
          var v = k == null ? null : k.GetValue("InstallLocation") as string;
          if (!string.IsNullOrEmpty(v)) installs.Add(v.Trim());
        }
      } catch { }
    }
    installs.AddRange(new[] { @"C:\Battlestate Games\Escape from Tarkov", @"C:\Battlestate Games\EFT",
                              @"C:\Program Files (x86)\Steam\steamapps\common\Escape from Tarkov\build" });
    var logs = installs.Distinct(StringComparer.OrdinalIgnoreCase).Select(d => Path.Combine(d, "Logs")).ToList();

    Func<List<string>, object[]> pack = list => {
      var items = list.Select(x => new Dictionary<string, object> { { "path", x }, { "exists", IsDir(x) } }).ToList();
      var found = items.Where(i => (bool)i["exists"]).ToList();
      return (found.Count > 0 ? found : items.Take(1).ToList()).Cast<object>().ToArray();
    };
    return new Dictionary<string, object> { { "screenshots", pack(shots) }, { "logs", pack(logs) } };
  }

  // ---------- 配置 ----------
  Dictionary<string, object> config = new Dictionary<string, object>();
  Dictionary<string, object> detected = new Dictionary<string, object>();
  string ConfigFile { get { return Path.Combine(dataDir, "config.json"); } }

  void LoadConfig() {
    try { config = json.DeserializeObject(File.ReadAllText(ConfigFile)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
    catch { config = new Dictionary<string, object>(); }
  }
  void SaveConfig() { Directory.CreateDirectory(dataDir); File.WriteAllText(ConfigFile, json.Serialize(config)); }
  string ConfigStr(string k) { object v; return config.TryGetValue(k, out v) && v is string ? (string)v : ""; }
  bool ConfigBool(string k) { object v; return config.TryGetValue(k, out v) && v is bool && (bool)v; }

  void ResolveDirs() {
    detected = DetectPaths();
    Func<object, string> pick = list => {
      var arr = (object[])list;
      foreach (Dictionary<string, object> i in arr) if ((bool)i["exists"]) return (string)i["path"];
      return arr.Length > 0 ? (string)((Dictionary<string, object>)arr[0])["path"] : "";
    };
    string shots = ConfigStr("shotsDir"); if (shots == "") shots = pick(detected["screenshots"]);
    string logs = ConfigStr("logsDir"); if (logs == "") logs = pick(detected["logs"]);
    lock (live) {
      if (shots != live.ShotsDir) { live.ShotsDir = shots; shotSeen = null; }
      if (logs != live.LogsDir) { live.LogsDir = logs; logTag = null; logFile = ""; logSize = -1; }
      live.AutoDelete = ConfigBool("autoDelete");
      live.PermanentDelete = ConfigBool("permanentDelete");
    }
  }

  void ApiConfig(NetworkStream s, Req r) {
    if (r.Method == "POST") {
      if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
      var body = BodyJson(r);
      foreach (var k in new[] { "shotsDir", "logsDir" }) {
        if (!body.ContainsKey(k)) continue;
        string v = (Convert.ToString(body[k]) ?? "").Trim().Trim('"');
        if (v != "" && !IsDir(v)) { SendJson(s, 400, new Dictionary<string, object> { { "error", "文件夹不存在：" + v } }); return; }
        if (v != "") config[k] = v; else config.Remove(k);   // 空字符串 = 恢复自动检测
      }
      if (body.ContainsKey("autoDelete")) config["autoDelete"] = Truthy(body["autoDelete"]);
      if (body.ContainsKey("permanentDelete")) config["permanentDelete"] = Truthy(body["permanentDelete"]);
      SaveConfig();
      ResolveDirs();
      ThreadPool.QueueUserWorkItem(_ => { ScanShots(); ScanLogs(); });
    }
    var outp = new Dictionary<string, object>(config);
    outp["detected"] = detected;
    lock (live) outp["live"] = LiveJson();
    SendJson(s, outp);
  }
  static bool Truthy(object v) { return v is bool ? (bool)v : v != null && !(v is string && (string)v == "") && !(v is int && (int)v == 0); }

  // ---------- 截图监视 ----------
  class Live {
    public int Seq, Raid, Deleted;
    public Dictionary<string, object> Pos;
    public string Loc, ShotsDir = "", LogsDir = "", Error = "";
    public bool ShotsOk, LogsOk, AutoDelete, PermanentDelete;
    public bool InRaid;   // 按游戏日志判断：现在在局内（不是主菜单 / 匹配 / 加载中）
    public string RaidTag = "", Side = "";   // 这一局的标记（哪个日志文件第几次进图）；这局用的角色：pmc / scav / ""（不知道）
  }
  // 给自动截图用：日志能读到时才有意义
  public bool InRaid { get { lock (live) return live.InRaid; } }
  public bool LogsAvailable { get { lock (live) return live.LogsOk && logFile != ""; } }
  readonly Live live = new Live();
  Dictionary<string, object> LiveJson() {
    return new Dictionary<string, object> {
      { "seq", live.Seq }, { "pos", live.Pos }, { "raid", live.Raid }, { "loc", live.Loc },
      { "shotsDir", live.ShotsDir }, { "logsDir", live.LogsDir }, { "shotsOk", live.ShotsOk }, { "logsOk", live.LogsOk },
      { "autoDelete", live.AutoDelete }, { "permanentDelete", live.PermanentDelete }, { "deleted", live.Deleted }, { "error", live.Error },
      { "inRaid", live.InRaid }, { "raidTag", live.RaidTag }, { "side", live.Side },
    };
  }

  const string NUM = @"(-?\d+(?:\.\d+)?)";
  static readonly Regex ReShot = new Regex("_" + NUM + @",\s*" + NUM + @",\s*" + NUM + "_" + NUM + @",\s*" + NUM + @",\s*" + NUM + @",\s*" + NUM);
  static Dictionary<string, object> ParseShot(string name) {
    var m = ReShot.Match(name);
    if (!m.Success) return null;
    Func<int, double> g = i => double.Parse(m.Groups[i].Value, System.Globalization.CultureInfo.InvariantCulture);
    return new Dictionary<string, object> {
      { "x", g(1) }, { "y", g(2) }, { "z", g(3) }, { "qx", g(4) }, { "qy", g(5) }, { "qz", g(6) }, { "qw", g(7) }, { "name", name },
    };
  }

  HashSet<string> shotSeen;
  readonly Dictionary<string, DateTime> pendingDelete = new Dictionary<string, DateTime>();
  int shotBusy = 0, scanAgain = 0;
  // 有新截图（不算启动时已有的）时触发，小地图窗口用它马上显示
  public event Action NewShot;

  // 截图文件夹一有新文件就马上扫描（游戏一创建文件，文件名里就有坐标了）；
  // 每秒一次的定时扫描保留作后备（网络盘、监视出错等情况）
  FileSystemWatcher shotWatcher;
  string shotWatchDir;
  void EnsureWatcher(string dir) {
    if (shotWatcher != null && shotWatchDir == dir) return;
    if (shotWatcher != null) { try { shotWatcher.Dispose(); } catch { } shotWatcher = null; }
    shotWatchDir = dir;
    try {
      var w = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.FileName, IncludeSubdirectories = false };
      w.Created += (s, e) => ThreadPool.QueueUserWorkItem(_ => ScanShots());
      w.Renamed += (s, e) => ThreadPool.QueueUserWorkItem(_ => ScanShots());
      w.Error += (s, e) => { shotWatchDir = null; };   // 下次扫描时重建
      w.EnableRaisingEvents = true;
      shotWatcher = w;
    } catch { shotWatchDir = null; }
  }

  void ScanShots() {
    while (true) {
      // 正在扫描时又来了新文件：记下来，扫完再扫一次
      if (Interlocked.Exchange(ref shotBusy, 1) == 1) { Interlocked.Exchange(ref scanAgain, 1); return; }
      Interlocked.Exchange(ref scanAgain, 0);
      try { ScanShotsOnce(); } finally { Interlocked.Exchange(ref shotBusy, 0); }
      if (Interlocked.CompareExchange(ref scanAgain, 0, 1) != 1) return;
    }
  }

  int lastShotScan = Environment.TickCount;
  void ScanShotsOnce() {
    lastShotScan = Environment.TickCount;
    try {
      string dir; lock (live) { dir = live.ShotsDir; live.ShotsOk = IsDir(dir); if (!live.ShotsOk) return; }
      EnsureWatcher(dir);
      var names = Directory.GetFiles(dir).Select(Path.GetFileName).ToList();
      bool first = shotSeen == null;
      if (first) shotSeen = new HashSet<string>();
      // 第一次只看最新的几张（文件名以日期开头），之后只看新文件
      var candidates = first ? names.Where(n => ParseShot(n) != null).OrderBy(n => n, StringComparer.Ordinal).Reverse().Take(20).ToList()
                             : names.Where(n => !shotSeen.Contains(n)).ToList();
      foreach (var n in names) shotSeen.Add(n);
      Dictionary<string, object> newest = null;
      bool autoDel; lock (live) autoDel = live.AutoDelete;
      foreach (var n in candidates) {
        var p = ParseShot(n);
        if (p == null) continue;
        string full = Path.Combine(dir, n);
        double t;
        try { t = (File.GetLastWriteTimeUtc(full) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; } catch { continue; }
        p["time"] = t;
        if (newest == null || t > (double)newest["time"]) newest = p;
        if (!first && autoDel) lock (pendingDelete) pendingDelete[full] = DateTime.UtcNow;
      }
      if (newest != null) {
        lock (live) { live.Pos = newest; live.Seq++; if (!first) newShots++; Monitor.PulseAll(live); }   // 叫醒等待中的页面
        var h = NewShot;
        if (!first && h != null) try { h(); } catch { }
      }
      // 等游戏写完文件几秒后再删
      List<string> ready;
      lock (pendingDelete) {
        ready = pendingDelete.Where(kv => (DateTime.UtcNow - kv.Value).TotalMilliseconds > 2500).Select(kv => kv.Key).ToList();
        foreach (var f in ready) pendingDelete.Remove(f);
      }
      if (ready.Count > 0) { var res = RemoveShots(ready); lock (live) live.Deleted += res[0]; }
    } catch (Exception e) { lock (live) live.Error = "读取截图文件夹失败：" + e.Message; }
  }

  List<string> ShotFiles() {
    string dir; lock (live) dir = live.ShotsDir;
    try { return Directory.GetFiles(dir).Where(f => ParseShot(Path.GetFileName(f)) != null).ToList(); } catch { return new List<string>(); }
  }

  // 按设置删除：默认移到回收站；勾了“永久删除”就直接删掉。只会传进来带坐标的截图文件。
  int[] RemoveShots(List<string> files) {
    bool permanent; lock (live) permanent = live.PermanentDelete;
    int ok = 0, fail = 0;
    foreach (var f in files) {
      try {
        if (!File.Exists(f)) continue;
        if (permanent) File.Delete(f);
        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                                                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        ok++;
      } catch { fail++; }
    }
    return new[] { ok, fail };
  }

  // ---------- 日志监视：每 3 秒看一次最新的 application 日志 ----------
  string logTag, logFile = "", logLoc;
  long logSize = -1, logPos;
  byte[] logCarry = new byte[0];
  int logLocCount;
  int logBusy = 0;
  static readonly Regex ReLocation = new Regex(@"Location:\s*([A-Za-z0-9_]+)");
  // 进图时日志里会写这局用的角色编号。Scav 角色的编号 = PMC 角色的编号 + 1（同一个账号的两个角色是连着建的）
  static readonly Regex ReProfileId = new Regex(@"Profileid:\s*([0-9a-f]{24})", RegexOptions.IgnoreCase);
  readonly Dictionary<string, KeyValuePair<long, List<string>>> profileCache = new Dictionary<string, KeyValuePair<long, List<string>>>();
  string logProfile = "";
  string SideOf(string id, string dir) {
    if (string.IsNullOrEmpty(id)) return "";
    HashSet<string> ids;
    lock (questLock) {
      RefreshCache(profileCache, FindLogs(dir, "*application*.log"), text => ReProfileId.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList());
      ids = new HashSet<string>(profileCache.Values.SelectMany(v => v.Value));
    }
    ids.Add(id);
    Func<string, string, bool> next = (a, b) => {   // b 是不是 a 的下一个编号
      if (a.Substring(0, 16) != b.Substring(0, 16)) return false;
      return Convert.ToUInt32(b.Substring(16), 16) == unchecked(Convert.ToUInt32(a.Substring(16), 16) + 1u);
    };
    if (ids.Any(o => next(o, id))) return "scav";
    return "pmc";   // 没有比它小 1 的编号：是 PMC（只打过一种角色时也按 PMC 算）
  }

  void ScanLogs() {
    if (Interlocked.Exchange(ref logBusy, 1) == 1) return;
    try {
      string dir; lock (live) { dir = live.LogsDir; live.LogsOk = IsDir(dir); if (!live.LogsOk) return; }
      var subs = Directory.GetDirectories(dir).Select(Path.GetFileName).Where(n => n.StartsWith("log_", StringComparison.OrdinalIgnoreCase))
                          .OrderBy(n => n, StringComparer.Ordinal).ToList();
      if (subs.Count > 0) dir = Path.Combine(dir, subs[subs.Count - 1]);
      var files = Directory.GetFiles(dir).Select(Path.GetFileName)
                           .Where(n => Regex.IsMatch(n, @"application.*\.log$", RegexOptions.IgnoreCase)).OrderBy(n => n, StringComparer.Ordinal).ToList();
      if (files.Count == 0) return;
      string file = Path.Combine(dir, files[files.Count - 1]);
      long size = new FileInfo(file).Length;
      if (file == logFile && size == logSize) return;
      // 只读新写进来的部分（以前每次都重读最后 4MB，局内日志一直在涨，等于每 2 秒读一遍 4MB）。
      // 换了日志文件、或者文件变小了（被重写）：从头开始算，第一次只看最后 4MB。
      if (file != logFile || size < logPos) {
        logFile = file; logPos = Math.Max(0, size - 4 * 1024 * 1024); logCarry = new byte[0];
        logLocCount = 0; logLoc = null; logProfile = "";
        lock (live) live.InRaid = false;
      }
      logSize = size;
      byte[] buf;
      // 游戏正在写这个文件，要用共享方式打开
      using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
        long len = Math.Min(fs.Length, size) - logPos;
        if (len <= 0) return;
        fs.Seek(logPos, SeekOrigin.Begin);
        buf = new byte[logCarry.Length + len];
        Buffer.BlockCopy(logCarry, 0, buf, 0, logCarry.Length);
        int read = logCarry.Length;
        while (read < buf.Length) { int n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
        logPos += read - logCarry.Length;
        // 最后一行可能还没写完：留到下次和后面的内容拼起来（按字节切，不会切坏中文）
        int cut = Array.LastIndexOf(buf, (byte)'\n', read - 1) + 1;
        if (cut == 0 && read > 64 * 1024) cut = read;   // 一行太长就不等了
        logCarry = new byte[read - cut];
        Buffer.BlockCopy(buf, cut, logCarry, 0, read - cut);
        Array.Resize(ref buf, cut);
      }
      if (buf.Length == 0) return;
      string text = Encoding.UTF8.GetString(buf);
      // 是否在局内：最近一次“GameStarted”（进局）在最近一次“GC mode switched to Enabled”（出局回主菜单）之后。
      // 这一段里两样都没有就保持原来的判断。
      int started = text.LastIndexOf("|GameStarted:", StringComparison.Ordinal);
      int ended = text.LastIndexOf("GC mode switched to Enabled", StringComparison.Ordinal);
      if (started >= 0 || ended >= 0) lock (live) live.InRaid = started > ended;
      var all = ReLocation.Matches(text);
      logLocCount += all.Count;
      if (all.Count > 0) logLoc = all[all.Count - 1].Groups[1].Value;
      var prof = ReProfileId.Matches(text);
      if (prof.Count > 0) {
        string id = prof[prof.Count - 1].Groups[1].Value.ToLowerInvariant();
        if (id != logProfile) {
          logProfile = id;
          string logsDir; lock (live) logsDir = live.LogsDir;
          string side = "";
          try { side = SideOf(id, logsDir); } catch { }
          lock (live) live.Side = side;
        }
      }
      // tag 记录“哪个日志文件里有几条进图记录”。日志里还没有进图记录时也要记下来，
      // 否则这次游戏启动后的第一局不会被当成“新的一局”，已经打开的小地图就不会换图。
      string tag = file + "#" + logLocCount;
      if (tag != logTag) {
        bool baseline = logTag == null;   // 程序刚启动（或刚换了日志文件夹）时读到的是已有记录，不算新的一局
        logTag = tag;
        if (logLoc != null) {
          lock (live) {
            if (!baseline) live.Raid++;
            live.Loc = logLoc;
            live.RaidTag = tag;
          }
        }
      }
    } catch (Exception e) { lock (live) live.Error = "读取日志失败：" + e.Message; }
    finally { Interlocked.Exchange(ref logBusy, 0); }
  }

  // ---------- 任务选择 / 路径点 / 小地图设置（主窗口和小地图共用） ----------
  readonly object fileLock = new object();
  Dictionary<string, object> ReadJsonFile(string name, Dictionary<string, object> fallback) {
    try { return json.DeserializeObject(File.ReadAllText(Path.Combine(dataDir, name))) as Dictionary<string, object> ?? fallback; }
    catch { return fallback; }
  }
  void WriteJsonFile(string name, object data) { Directory.CreateDirectory(dataDir); File.WriteAllText(Path.Combine(dataDir, name), json.Serialize(data)); }

  static readonly Regex ReTaskId = new Regex("^[0-9a-f]{24}$", RegexOptions.IgnoreCase);
  void ApiTasks(NetworkStream s, Req r) {
    lock (fileLock) {
      if (r.Method == "POST") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        var body = BodyJson(r);
        var ids = (body.ContainsKey("ids") ? body["ids"] as object[] : null) ?? new object[0];
        var clean = ids.OfType<string>().Where(x => ReTaskId.IsMatch(x)).Take(500).Cast<object>().ToArray();
        bool show = !(body.ContainsKey("show") && body["show"] is bool && !(bool)body["show"]);
        WriteJsonFile("selected-tasks.json", new Dictionary<string, object> { { "ids", clean }, { "show", show } });
      }
      SendJson(s, ReadJsonFile("selected-tasks.json", new Dictionary<string, object> { { "ids", new object[0] }, { "show", true } }));
    }
  }

  // ---------- 从游戏的通知日志读任务（只读日志文件）----------
  // 接任务 / 任务失败 / 完成时，游戏会在 *notifications*.log 里写一条消息：type 10 = 接了，11 = 失败，12 = 完成，
  // templateId 的前 24 位就是任务 ID（和 tasks.js 里的一样）。按时间排一遍，每个任务看最后一条。
  // PvE、赛季 PvP、普通 PvP 的任务记录都写在同样的日志里：application 日志里的“Session mode: Pve / PvpSeason / Regular”
  // 是切换模式的时间点，每条任务记录按它前面最近的一次切换算属于哪个模式，只用当前模式的。
  static readonly Regex ReQuestEvent = new Regex("\"type\":\\s*(1[012]),\\s*\"dt\":\\s*(\\d+),\\s*\"text\":\\s*\"[^\"]*\",\\s*\"templateId\":\\s*\"([0-9a-f]{24})\\s");
  static readonly Regex ReSessionMode = new Regex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+\|[^|\r\n]*\|[^|\r\n]*\|application\|Session mode: (\w+)", RegexOptions.Multiline);
  class QuestEvent { public int Type; public long Dt; public string Id; }
  class ModeMark { public long Dt; public string Mode; }
  readonly Dictionary<string, KeyValuePair<long, List<QuestEvent>>> questCache = new Dictionary<string, KeyValuePair<long, List<QuestEvent>>>();
  readonly Dictionary<string, KeyValuePair<long, List<ModeMark>>> modeCache = new Dictionary<string, KeyValuePair<long, List<ModeMark>>>();
  readonly object questLock = new object();
  string questOldest = "", questModeNow = "", questModeUsed = "";
  static readonly string[] QuestModes = { "Pve", "PvpSeason", "Regular" };

  static string ReadShared(string f) {
    using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    using (var sr = new StreamReader(fs, Encoding.UTF8)) return sr.ReadToEnd();
  }
  // 文件大小没变就用上次解析的结果
  static void RefreshCache<T>(Dictionary<string, KeyValuePair<long, List<T>>> cache, List<string> files, Func<string, List<T>> parse) {
    var seen = new HashSet<string>(files);
    foreach (var k in cache.Keys.Where(k => !seen.Contains(k)).ToList()) cache.Remove(k);
    foreach (var f in files) {
      long size; try { size = new FileInfo(f).Length; } catch { continue; }
      KeyValuePair<long, List<T>> c;
      if (cache.TryGetValue(f, out c) && c.Key == size) continue;
      List<T> list;
      try { list = parse(ReadShared(f)); } catch { continue; }
      cache[f] = new KeyValuePair<long, List<T>>(size, list);
    }
  }
  static List<string> FindLogs(string dir, string pattern) {
    try { return Directory.GetFiles(dir, pattern, SearchOption.AllDirectories).ToList(); } catch { return new List<string>(); }
  }

  // 返回当前模式下每个任务最后的状态（10 / 11 / 12）
  Dictionary<string, int> QuestStates(out int events) {
    events = 0;
    var result = new Dictionary<string, int>();
    string dir; lock (live) dir = live.LogsDir;
    if (!IsDir(dir)) return result;
    lock (questLock) {
      var notif = FindLogs(dir, "*notifications*.log");
      RefreshCache(questCache, notif, text => ReQuestEvent.Matches(text).Cast<Match>().Select(m => new QuestEvent {
        Type = int.Parse(m.Groups[1].Value), Dt = long.Parse(m.Groups[2].Value), Id = m.Groups[3].Value.ToLowerInvariant() }).ToList());
      var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
      RefreshCache(modeCache, FindLogs(dir, "*application*.log"), text => ReSessionMode.Matches(text).Cast<Match>().Select(m => new ModeMark {
        // 日志里是本地时间，任务记录里的 dt 是 UTC 秒数
        Dt = (long)(DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() - epoch).TotalSeconds,
        Mode = m.Groups[2].Value }).ToList());
      var marks = modeCache.Values.SelectMany(v => v.Value).OrderBy(m => m.Dt).ToList();
      questModeNow = marks.Count > 0 ? marks[marks.Count - 1].Mode : "";
      string want = ConfigStr("questMode");
      if (!QuestModes.Contains(want)) want = questModeNow;   // 自动：用最近一次进游戏时的模式
      questModeUsed = want;
      int mi = -1;
      foreach (var e in questCache.Values.SelectMany(v => v.Value).OrderBy(e => e.Dt)) {
        while (mi + 1 < marks.Count && marks[mi + 1].Dt <= e.Dt) mi++;
        string mode = mi >= 0 ? marks[mi].Mode : "";
        if (want != "" && mode != want) continue;
        events++;
        result[e.Id] = e.Type;
      }
      var subs = notif.Select(f => Path.GetFileName(Path.GetDirectoryName(f))).Where(n => n.StartsWith("log_", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.Ordinal).ToList();
      var m2 = subs.Count > 0 ? Regex.Match(subs[0], @"log_(\d{4})\.(\d{2})\.(\d{2})") : Match.Empty;
      questOldest = m2.Success ? m2.Groups[1].Value + "-" + m2.Groups[2].Value + "-" + m2.Groups[3].Value : "";
    }
    return result;
  }

  // 把日志里的任务状态合进“选中的任务”。只动从日志加进来的任务，你手动勾的不会被去掉。
  // full（点按钮 / 换了模式）：当前模式进行中的都勾上，以前从日志加的、现在不在进行中的去掉；
  // 否则只处理和上次相比状态变了的任务（你手动取消勾选的不会被加回来）
  int[] MergeQuests(Dictionary<string, int> states, bool full) {
    lock (fileLock) {
      var last = ReadJsonFile("quest-sync.json", new Dictionary<string, object>());
      object o;
      var lastStates = last.TryGetValue("states", out o) && o is Dictionary<string, object> ? (Dictionary<string, object>)o : new Dictionary<string, object>();
      var fromLog = new HashSet<string>(((last.TryGetValue("added", out o) ? o as object[] : null) ?? new object[0]).OfType<string>());
      string lastMode = last.TryGetValue("mode", out o) ? Convert.ToString(o) : "";
      if (lastMode != questModeUsed) full = true;   // 换了模式：按新模式全部对一遍
      var sel = ReadJsonFile("selected-tasks.json", new Dictionary<string, object> { { "ids", new object[0] }, { "show", true } });
      var ids = new List<string>(((sel.ContainsKey("ids") ? sel["ids"] as object[] : null) ?? new object[0]).OfType<string>());
      int added = 0, removed = 0;
      if (full) {
        foreach (var id in fromLog.ToList()) {
          int st;
          if (states.TryGetValue(id, out st) && st == 10) continue;
          fromLog.Remove(id);
          if (ids.Remove(id)) removed++;
        }
      }
      foreach (var kv in states) {
        object prev;
        if (!full && lastStates.TryGetValue(kv.Key, out prev) && Convert.ToString(prev) == kv.Value.ToString()) continue;
        if (kv.Value == 10) { if (!ids.Contains(kv.Key)) { ids.Add(kv.Key); fromLog.Add(kv.Key); added++; } }
        else { fromLog.Remove(kv.Key); if (ids.Remove(kv.Key)) removed++; }
      }
      if (added > 0 || removed > 0) {
        bool show = !(sel.ContainsKey("show") && sel["show"] is bool && !(bool)sel["show"]);
        WriteJsonFile("selected-tasks.json", new Dictionary<string, object> { { "ids", ids.Take(500).Cast<object>().ToArray() }, { "show", show } });
      }
      WriteJsonFile("quest-sync.json", new Dictionary<string, object> {
        { "mode", questModeUsed },
        { "states", states.ToDictionary(kv => kv.Key, kv => (object)kv.Value.ToString()) },
        { "added", fromLog.Cast<object>().ToArray() },
      });
      return new[] { added, removed };
    }
  }

  int questBusy = 0;
  void QuestAutoTick() {
    if (!ConfigBool("questAuto")) return;
    if (Interlocked.Exchange(ref questBusy, 1) == 1) return;
    try { int n; var st = QuestStates(out n); MergeQuests(st, false); }
    catch { }
    finally { Interlocked.Exchange(ref questBusy, 0); }
  }

  void ApiQuests(NetworkStream s, Req r) {
    var outp = new Dictionary<string, object>();
    if (r.Method == "POST") {
      if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
      var body = BodyJson(r);
      bool apply = body.ContainsKey("apply") && Truthy(body["apply"]);
      if (body.ContainsKey("mode")) {
        string m = Convert.ToString(body["mode"]);
        if (QuestModes.Contains(m)) config["questMode"] = m; else config.Remove("questMode");
        SaveConfig();
        apply = true;
      }
      if (body.ContainsKey("auto")) {
        bool on = Truthy(body["auto"]);
        config["questAuto"] = on; SaveConfig();
        if (on) apply = true;   // 刚打开自动同步：先全部对一遍
      }
      if (apply) {
        int n; var st = QuestStates(out n);
        var res = MergeQuests(st, true);
        outp["added"] = res[0]; outp["removed"] = res[1];
      }
    }
    int count; var states = QuestStates(out count);
    outp["auto"] = ConfigBool("questAuto");
    outp["events"] = count;
    outp["active"] = states.Where(kv => kv.Value == 10).Select(kv => (object)kv.Key).ToArray();
    outp["done"] = states.Count(kv => kv.Value != 10);
    outp["oldest"] = questOldest;
    outp["mode"] = questModeUsed;            // 正在用哪个模式的记录
    outp["modeNow"] = questModeNow;          // 日志里最近一次的模式
    outp["modeSetting"] = QuestModes.Contains(ConfigStr("questMode")) ? ConfigStr("questMode") : "auto";
    bool ok; lock (live) ok = live.LogsOk;
    outp["logsOk"] = ok;
    SendJson(s, outp);
  }

  static readonly Regex ReMapKey = new Regex("^[a-z0-9-]{1,40}$");
  static string Clip(object v, int n) { var t = v == null ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture); return t.Length > n ? t.Substring(0, n) : t; }
  static bool Num(object v, out double d) {
    d = 0;
    if (!(v is int || v is long || v is decimal || v is double || v is float)) return false;
    d = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
    return !double.IsNaN(d) && !double.IsInfinity(d) && Math.Abs(d) < 100000;
  }

  void ApiNav(NetworkStream s, Req r) {
    lock (fileLock) {
      if (r.Method == "POST") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        var body = BodyJson(r);
        var wps = new Dictionary<string, object>();
        var src = body.ContainsKey("waypoints") ? body["waypoints"] as Dictionary<string, object> : null;
        if (src != null) {
          foreach (var kv in src) {
            var list = kv.Value as object[];
            if (!ReMapKey.IsMatch(kv.Key) || list == null) continue;
            var outList = new List<object>();
            foreach (var item in list) {
              var w = item as Dictionary<string, object>;
              double x, z; object ox, oz;
              if (w == null || !w.TryGetValue("x", out ox) || !w.TryGetValue("z", out oz) || !Num(ox, out x) || !Num(oz, out z)) continue;
              object id, n; w.TryGetValue("id", out id); w.TryGetValue("n", out n);
              outList.Add(new Dictionary<string, object> { { "id", Clip(id, 24) }, { "x", x }, { "z", z }, { "n", Clip(n, 40) } });
              if (outList.Count >= 100) break;
            }
            wps[kv.Key] = outList.ToArray();
          }
        }
        object target = null;
        var t = body.ContainsKey("target") ? body["target"] as Dictionary<string, object> : null;
        object type;
        if (t != null && t.TryGetValue("type", out type) && new[] { "wp", "task", "nearestTask" }.Contains(type as string)) {
          object id, oi; t.TryGetValue("id", out id); t.TryGetValue("oi", out oi);
          double oiNum; Num(oi, out oiNum);
          target = new Dictionary<string, object> { { "type", type }, { "id", Clip(id, 40) }, { "oi", (int)oiNum } };
        }
        Func<string, bool, bool> flag = (k, def) => body.ContainsKey(k) && body[k] is bool ? (bool)body[k] : def;
        WriteJsonFile("nav.json", new Dictionary<string, object> { { "waypoints", wps }, { "target", target },
          { "arrows", flag("arrows", true) }, { "hud", flag("hud", true) }, { "chain", flag("chain", false) } });
      }
      SendJson(s, ReadJsonFile("nav.json", new Dictionary<string, object> { { "waypoints", new Dictionary<string, object>() }, { "target", null }, { "arrows", true } }));
    }
  }

  // follow / rotate 存在 overlay-view.json；透明度和锁定存在 overlay-window.txt（悬浮窗直接读这个文件）
  string WinFile { get { return Path.Combine(dataDir, "overlay-window.txt"); } }
  Dictionary<string, object> ReadOverlaySettings() {
    var view = ReadJsonFile("overlay-view.json", new Dictionary<string, object>());
    int alpha = 215; bool locked = false;
    try {
      var p = File.ReadAllText(WinFile).Trim().Split(',');
      if (p.Length >= 6) { int a; if (int.TryParse(p[4], out a) && a > 0) alpha = a; locked = p[5] == "1"; }
    } catch { }
    object f, rt, pk, ps, rd;
    double secs = 8;
    if (view.TryGetValue("peekSecs", out ps)) Num(ps, out secs);
    return new Dictionary<string, object> {
      { "follow", !(view.TryGetValue("follow", out f) && f is bool && !(bool)f) },
      { "rotate", view.TryGetValue("rotate", out rt) && rt is bool && (bool)rt },
      { "round", view.TryGetValue("round", out rd) && rd is bool && (bool)rd },        // 圆形小地图
      { "peek", view.TryGetValue("peek", out pk) && pk is bool && (bool)pk },          // 只在截图后显示
      { "peekSecs", (int)Math.Max(2, Math.Min(120, secs <= 0 ? 8 : secs)) },          // 显示几秒后自动隐藏
      { "alpha", alpha }, { "locked", locked },
    };
  }
  public Dictionary<string, object> OverlaySettings() { lock (fileLock) return ReadOverlaySettings(); }

  // 有新截图（不算程序启动时已经存在的那些）就 +1，小地图用它来判断“刚截了图”
  public int NewShotCount { get { lock (live) return newShots; } }
  int newShots = 0;
  Dictionary<string, object> WriteOverlaySettings(Dictionary<string, object> patch) {
    lock (fileLock) {
      var cur = ReadOverlaySettings();
      if (patch.ContainsKey("follow") || patch.ContainsKey("rotate") || patch.ContainsKey("round") || patch.ContainsKey("peek") || patch.ContainsKey("peekSecs")) {
        double secs;
        WriteJsonFile("overlay-view.json", new Dictionary<string, object> {
          { "follow", patch.ContainsKey("follow") ? Truthy(patch["follow"]) : cur["follow"] },
          { "rotate", patch.ContainsKey("rotate") ? Truthy(patch["rotate"]) : cur["rotate"] },
          { "round", patch.ContainsKey("round") ? Truthy(patch["round"]) : cur["round"] },
          { "peek", patch.ContainsKey("peek") ? Truthy(patch["peek"]) : cur["peek"] },
          { "peekSecs", patch.ContainsKey("peekSecs") && Num(patch["peekSecs"], out secs) ? (int)Math.Max(2, Math.Min(120, Math.Round(secs))) : cur["peekSecs"] },
        });
      }
      if (patch.ContainsKey("alpha") || patch.ContainsKey("locked")) {
        var p = new[] { "0", "0", "0", "0", cur["alpha"].ToString(), (bool)cur["locked"] ? "1" : "0" };
        try { var q = File.ReadAllText(WinFile).Trim().Split(','); if (q.Length >= 6) p = q.Take(6).ToArray(); } catch { }
        double a;
        if (patch.ContainsKey("alpha")) p[4] = (Num(patch["alpha"], out a) ? (int)Math.Max(60, Math.Min(255, Math.Round(a))) : 215).ToString();
        if (patch.ContainsKey("locked")) p[5] = Truthy(patch["locked"]) ? "1" : "0";
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(WinFile, string.Join(",", p));
      }
      return ReadOverlaySettings();
    }
  }

  // 罗盘窗口：位置、透明度、锁定存在 compass-window.txt（格式和小地图一样，窗口自己读这个文件）
  string CompassFile { get { return Path.Combine(dataDir, "compass-window.txt"); } }
  Dictionary<string, object> CompassSettings() {
    int alpha = 255; bool locked = false;
    try {
      var q = File.ReadAllText(CompassFile).Trim().Split(',');
      if (q.Length >= 6) { int a; if (int.TryParse(q[4], out a) && a > 0) alpha = a; locked = q[5] == "1"; }
    } catch { }
    return new Dictionary<string, object> { { "alpha", alpha }, { "locked", locked }, { "state", CompassState() } };
  }
  Dictionary<string, object> WriteCompassSettings(Dictionary<string, object> patch) {
    lock (fileLock) {
      var cur = CompassSettings();
      var p = new[] { "0", "0", "0", "0", cur["alpha"].ToString(), (bool)cur["locked"] ? "1" : "0" };
      try { var q = File.ReadAllText(CompassFile).Trim().Split(','); if (q.Length >= 6) p = q.Take(6).ToArray(); } catch { }
      double a;
      if (patch.ContainsKey("alpha")) p[4] = (Num(patch["alpha"], out a) ? (int)Math.Max(60, Math.Min(255, Math.Round(a))) : 255).ToString();
      if (patch.ContainsKey("locked")) p[5] = Truthy(patch["locked"]) ? "1" : "0";
      Directory.CreateDirectory(dataDir);
      File.WriteAllText(CompassFile, string.Join(",", p));
      return CompassSettings();
    }
  }

  // ---------- 快捷键（存在 hotkeys.json，由程序主体注册成全局快捷键） ----------
  public static readonly string[] HotkeyActions = { "lock", "hide", "alphaUp", "alphaDown", "close", "removeWp", "pingHere", "toggleMain", "autoShot" };
  public static readonly Dictionary<string, string> HotkeyNames = new Dictionary<string, string> {
    { "lock", "锁定/解锁小地图" }, { "hide", "隐藏/显示小地图" }, { "alphaUp", "小地图更不透明" },
    { "alphaDown", "小地图更透明" }, { "close", "关闭小地图" }, { "removeWp", "移除下一个路径点" },
    { "pingHere", "在我的位置给队友标“危险”" }, { "toggleMain", "打开地图窗口 / 回到游戏" },
    { "autoShot", "开启/关闭自动截图" },
  };
  static readonly Dictionary<string, string> HotkeyDefaults = new Dictionary<string, string> {
    { "lock", "Ctrl+Alt+M" }, { "hide", "Ctrl+Alt+H" }, { "alphaUp", "Ctrl+Alt+Up" },
    { "alphaDown", "Ctrl+Alt+Down" }, { "close", "Ctrl+Alt+Q" }, { "removeWp", "Ctrl+Alt+D" }, { "pingHere", "Ctrl+Alt+P" },
    { "toggleMain", "Ctrl+Alt+T" }, { "autoShot", "Ctrl+Alt+S" },
  };
  static readonly Regex ReHotkey = new Regex(@"^((Ctrl|Alt|Shift|Win)\+){1,4}([A-Z]|D[0-9]|F([1-9]|1[0-9]|2[0-4])|Up|Down|Left|Right|NumPad[0-9]|Home|End|Insert|Delete|PageUp|PageDown|Space)$");
  // 必须带 Ctrl 或 Alt，免得抢走游戏里的普通按键
  static bool ValidHotkey(string k) { return ReHotkey.IsMatch(k) && (k.Contains("Ctrl+") || k.Contains("Alt+")); }

  public event Action HotkeysChanged;
  public readonly Dictionary<string, string> HotkeyStatus = new Dictionary<string, string>();   // 程序主体注册后填：ok / idle / fail / off

  public Dictionary<string, string> Hotkeys() {
    lock (fileLock) {
      var f = ReadJsonFile("hotkeys.json", new Dictionary<string, object>());
      var o = new Dictionary<string, string>();
      foreach (var a in HotkeyActions) {
        object v; string k = f.TryGetValue(a, out v) ? v as string : null;
        o[a] = k != null && (k == "" || ValidHotkey(k)) ? k : HotkeyDefaults[a];
      }
      return o;
    }
  }

  void ApiHotkeys(NetworkStream s, Req r) {
    if (r.Method == "POST") {
      if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
      var body = BodyJson(r);
      lock (fileLock) {
        var cur = Hotkeys();
        if (body.ContainsKey("reset") && Truthy(body["reset"])) cur = new Dictionary<string, string>(HotkeyDefaults);
        else {
          string action = Clip(body.ContainsKey("action") ? body["action"] : "", 20), key = Clip(body.ContainsKey("key") ? body["key"] : "", 40);
          if (!HotkeyActions.Contains(action)) { SendJson(s, 400, new Dictionary<string, object> { { "error", "未知的操作" } }); return; }
          if (key != "" && !ValidHotkey(key)) { SendJson(s, 400, new Dictionary<string, object> { { "error", "快捷键要包含 Ctrl 或 Alt（免得和游戏按键冲突）" } }); return; }
          var dup = cur.Where(kv => kv.Key != action && key != "" && kv.Value == key).Select(kv => kv.Key).FirstOrDefault();
          if (dup != null) { SendJson(s, 400, new Dictionary<string, object> { { "error", "和「" + HotkeyNames[dup] + "」的快捷键重复了" } }); return; }
          cur[action] = key;
        }
        WriteJsonFile("hotkeys.json", cur);
      }
      var h = HotkeysChanged;
      if (h != null) h();
    }
    Dictionary<string, string> st;
    lock (HotkeyStatus) st = new Dictionary<string, string>(HotkeyStatus);
    SendJson(s, new Dictionary<string, object> { { "keys", Hotkeys() }, { "status", st }, { "names", HotkeyNames } });
  }

  // ---------- 自动截图（定时替玩家按游戏里的截图键；默认关闭，开启前页面会提示风险） ----------
  // 玩家按哪个键就绑哪个（键名和 System.Windows.Forms.Keys 一致），但 Esc 和鼠标左右键不行（会打开菜单 / 开枪）
  static readonly Regex ReShotKeyName = new Regex(@"^[A-Za-z][A-Za-z0-9]{0,19}$");
  static readonly HashSet<string> BannedShotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Escape", "LButton", "RButton", "None" };
  static bool ValidShotKey(string k) { return ReShotKeyName.IsMatch(k) && !BannedShotKeys.Contains(k); }
  readonly object autoLock = new object();
  bool autoOn = false, autoRaidOnly = true, autoConfirmed = false; string autoKey = "PrintScreen"; double autoSecs = 10;
  public string AutoShotStatus = "off";   // 程序主体填：off / waiting / running
  public int AutoShotCount = 0;           // 本次开启后按了几次
  bool autoLoaded = false;

  void LoadAutoShot() {
    var c = ReadJsonFile("autoshot.json", new Dictionary<string, object>());
    object v; double d;
    autoOn = c.TryGetValue("on", out v) && v is bool && (bool)v;
    autoKey = c.TryGetValue("key", out v) && v is string && ValidShotKey((string)v) ? (string)v : "PrintScreen";
    autoSecs = c.TryGetValue("secs", out v) && Num(v, out d) ? ClampSecs(d) : 10;
    autoRaidOnly = !(c.TryGetValue("raidOnly", out v) && v is bool && !(bool)v);   // 默认只在局内按
    // 在页面里看过风险提示并开启过一次（以前开着的也算）：之后才能用快捷键开关
    autoConfirmed = autoOn || (c.TryGetValue("confirmed", out v) && v is bool && (bool)v);
    autoLoaded = true;
  }
  void SaveAutoShot() {
    lock (fileLock) WriteJsonFile("autoshot.json", new Dictionary<string, object> {
      { "on", autoOn }, { "key", autoKey }, { "secs", autoSecs }, { "raidOnly", autoRaidOnly }, { "confirmed", autoConfirmed } });
  }
  // 快捷键开关自动截图。返回 null = 还没在页面里确认过风险提示，不能用快捷键开
  public bool? ToggleAutoShot() {
    lock (autoLock) {
      if (!autoLoaded) lock (fileLock) LoadAutoShot();
      if (!autoOn && !autoConfirmed) return null;
      autoOn = !autoOn;
      if (autoOn) AutoShotCount = 0;
      SaveAutoShot();
      return autoOn;
    }
  }
  // 程序主体每次检查时调用
  // 间隔最短 0.2 秒，按 0.1 秒取整
  static double ClampSecs(double d) { return Math.Round(Math.Max(0.2, Math.Min(600, d)), 1); }
  public void AutoShotSettings(out bool on, out string key, out double secs, out bool raidOnly) {
    lock (autoLock) { if (!autoLoaded) lock (fileLock) LoadAutoShot(); on = autoOn; key = autoKey; secs = autoSecs; raidOnly = autoRaidOnly; }
  }

  void ApiAutoShot(NetworkStream s, Req r) {
    lock (autoLock) {
      if (!autoLoaded) lock (fileLock) LoadAutoShot();
      if (r.Method == "POST") {
        if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
        var body = BodyJson(r);
        double d;
        if (body.ContainsKey("key")) {
          var k = Clip(body["key"], 20);
          if (!ValidShotKey(k)) { SendJson(s, 400, new Dictionary<string, object> { { "error", "不能用这个键（Esc 和鼠标左右键不行）" } }); return; }
          autoKey = k;
        }
        if (body.ContainsKey("secs") && Num(body["secs"], out d)) autoSecs = ClampSecs(d);
        if (body.ContainsKey("on")) { bool on = Truthy(body["on"]); if (on && !autoOn) AutoShotCount = 0; autoOn = on; if (on) autoConfirmed = true; }
        if (body.ContainsKey("raidOnly")) autoRaidOnly = Truthy(body["raidOnly"]);
        SaveAutoShot();
      }
      SendJson(s, new Dictionary<string, object> {
        { "on", autoOn }, { "key", autoKey }, { "secs", autoSecs }, { "raidOnly", autoRaidOnly },
        { "status", autoOn ? AutoShotStatus : "off" }, { "count", AutoShotCount }, { "logsOk", LogsAvailable },
      });
    }
  }

  // ---------- 队友共享 ----------
  // 设置存在 team.json。联网本身在页面里做（WebRTC / 加密都在浏览器内核里），
  // 主窗口和小地图里只有一个页面负责联网（主窗口优先），它把队友列表交给这里，另一个页面来取。
  static readonly Regex ReRelay = new Regex(@"^wss?://[A-Za-z0-9.-]{1,100}(:\d{1,5})?(/[A-Za-z0-9._~/-]{0,100})?$");
  static readonly Regex RePageId = new Regex("^[0-9a-f]{4,16}$");
  static readonly Regex RePeerId = new Regex("^[0-9a-f]{16}$");
  static readonly Regex ReColor = new Regex("^#[0-9a-f]{6}$");

  Dictionary<string, object> TeamConfig() {   // 调用方持有 fileLock
    var c = ReadJsonFile("team.json", new Dictionary<string, object>());
    object v;
    string peerId = c.TryGetValue("peerId", out v) ? v as string : null;
    if (peerId == null || !RePeerId.IsMatch(peerId)) {
      var b = new byte[8];
      using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(b);
      peerId = string.Concat(b.Select(x => x.ToString("x2")));
      c["peerId"] = peerId;
      WriteJsonFile("team.json", c);
    }
    var relays = (c.TryGetValue("relays", out v) ? v as object[] : null) ?? new object[0];
    return new Dictionary<string, object> {
      { "on", c.TryGetValue("on", out v) && v is bool && (bool)v },
      { "name", Clip(c.TryGetValue("name", out v) ? v : "", 16) },
      { "pass", Clip(c.TryGetValue("pass", out v) ? v : "", 64) },
      { "color", c.TryGetValue("color", out v) && v is string && ReColor.IsMatch((string)v) ? v : "" },   // 空 = 默认
      { "relays", relays.OfType<string>().Where(x => ReRelay.IsMatch(x)).Take(6).Cast<object>().ToArray() },
      { "peerId", peerId },
    };
  }

  void ApiTeamConfig(NetworkStream s, Req r) {
    if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
    var body = BodyJson(r);
    lock (fileLock) {
      var c = TeamConfig();
      if (body.ContainsKey("name")) c["name"] = Clip(body["name"], 16).Trim();
      if (body.ContainsKey("pass")) c["pass"] = Clip(body["pass"], 64);
      if (body.ContainsKey("on")) c["on"] = Truthy(body["on"]);
      if (body.ContainsKey("color")) { var col = Clip(body["color"], 7).ToLowerInvariant(); c["color"] = ReColor.IsMatch(col) ? col : ""; }
      if (body.ContainsKey("relays")) {
        var list = (body["relays"] as object[]) ?? new object[0];
        var bad = list.OfType<string>().FirstOrDefault(x => !ReRelay.IsMatch(x));
        if (bad != null || list.Length > 6) { SendJson(s, 400, new Dictionary<string, object> { { "error", bad != null ? "地址格式不对：" + bad : "最多 6 个地址" } }); return; }
        c["relays"] = list.OfType<string>().Cast<object>().ToArray();
      }
      if ((bool)c["on"] && ((string)c["pass"] == "" || (string)c["name"] == "")) { SendJson(s, 400, new Dictionary<string, object> { { "error", "昵称和密码不能为空" } }); return; }
      WriteJsonFile("team.json", c);
      SendJson(s, TeamConfig());
    }
  }

  readonly object teamLock = new object();
  string teamOwner, teamOwnerRole;
  DateTime teamOwnerSeen;
  object teamPeers = new object[0], teamStatus;

  void ApiTeamSync(NetworkStream s, Req r) {
    if (!Trusted(r)) { Send(s, 403, "forbidden", null); return; }
    var body = BodyJson(r);
    string id = Clip(body.ContainsKey("id") ? body["id"] : "", 16), role = Clip(body.ContainsKey("role") ? body["role"] : "", 10);
    var outp = new Dictionary<string, object>();
    lock (teamLock) {
      var now = DateTime.UtcNow;
      bool canOwn = (role == "main" || role == "overlay") && RePageId.IsMatch(id);
      bool expired = teamOwner == null || (now - teamOwnerSeen).TotalSeconds > 6;
      if (canOwn && (expired || teamOwner == id || (teamOwnerRole == "overlay" && role == "main"))) {
        if (teamOwner != id) { teamOwner = id; teamOwnerRole = role; teamPeers = new object[0]; teamStatus = null; }
        teamOwnerSeen = now;
        var peers = body.ContainsKey("peers") ? body["peers"] as object[] : null;
        if (peers != null && peers.Length <= 32) { teamPeers = peers; teamStatus = body.ContainsKey("status") ? body["status"] : null; }
      }
      outp["owner"] = teamOwner;
      outp["peers"] = teamPeers;
      outp["status"] = teamStatus;
    }
    lock (fileLock) outp["cfg"] = TeamConfig();
    SendJson(s, outp);
  }
}
