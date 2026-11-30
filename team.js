// 队友共享位置：密码一样的人自动连在一起，互相在地图上看到对方最近一次截图时的位置。
// - 密码换算出房间编号和加密钥匙（PBKDF2）。所有消息用 AES-GCM 加密，中转服务器只看到乱码。
// - 通过公共 MQTT 中转站互相发现，同时连几个中转站，任意一个能用就行。
// - 能直连就用 WebRTC 点对点传位置，连不上就继续走中转站。
// - 同一台电脑上主窗口和小地图只有一个页面负责联网（主窗口优先），另一个从本地服务读结果。
"use strict";
(() => {
  const DEFAULT_RELAYS = [
    "wss://broker-cn.emqx.io:8084/mqtt",
    "wss://broker.emqx.io:8084/mqtt",
    "wss://broker.hivemq.com:8884/mqtt",
  ];
  const ICE = [{ urls: ["stun:stun.miwifi.com:3478", "stun:stun.chat.bilibili.com:3478", "stun:stun.cloudflare.com:3478", "stun:stun.l.google.com:19302"] }];
  const COLORS = ["#ff6b6b", "#4dabf7", "#69db7c", "#ffa94d", "#da77f2", "#3bc9db", "#f783ac", "#a9e34b"];
  const HEARTBEAT = 10000, PEER_TIMEOUT = 40000;

  const params = new URLSearchParams(location.search);
  const TEST = params.get("teamtest");   // 调试用：同一台电脑开几个页面模拟几个人
  const P2P = !!window.RTCPeerConnection && !params.has("teamnop2p");   // 调试用：模拟直连失败
  const PAGE_ID = rndHex(6);
  const ROLE = TEST ? "test" : OVERLAY ? "overlay" : "main";
  const enc = new TextEncoder(), dec = new TextDecoder();

  const team = { cfg: null, owner: false, run: null, peers: new Map(), view: [], status: null, lastPos: null, lastPosS: 0 };

  function rndHex(bytes) { return [...crypto.getRandomValues(new Uint8Array(bytes))].map((b) => b.toString(16).padStart(2, "0")).join(""); }
  const okColor = (c) => typeof c === "string" && /^#[0-9a-f]{6}$/i.test(c) ? c.toLowerCase() : "";
  const myColorCfg = () => okColor(team.cfg && team.cfg.color);
  function colorOf(id) { let h = 0; for (const c of id) h = (h * 31 + c.charCodeAt(0)) >>> 0; return COLORS[h % COLORS.length]; }
  const concat = (...parts) => {
    const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let i = 0; for (const p of parts) { out.set(p, i); i += p.length; }
    return out;
  };

  /* ---------- 加密 ---------- */
  async function derive(pass) {
    const base = await crypto.subtle.importKey("raw", enc.encode(pass), "PBKDF2", false, ["deriveBits"]);
    const bits = new Uint8Array(await crypto.subtle.deriveBits(
      { name: "PBKDF2", salt: enc.encode("tarkov-map-team-v1"), iterations: 200000, hash: "SHA-256" }, base, 384));
    const key = await crypto.subtle.importKey("raw", bits.slice(0, 32), "AES-GCM", false, ["encrypt", "decrypt"]);
    const room = [...bits.slice(32, 48)].map((b) => b.toString(16).padStart(2, "0")).join("");
    return { key, room };
  }
  async function seal(key, obj) {
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const ct = new Uint8Array(await crypto.subtle.encrypt({ name: "AES-GCM", iv }, key, enc.encode(JSON.stringify(obj))));
    return concat(iv, ct);
  }
  async function open(key, bytes) {
    if (bytes.length < 29 || bytes.length > 16384) return null;
    try {
      const pt = await crypto.subtle.decrypt({ name: "AES-GCM", iv: bytes.slice(0, 12) }, key, bytes.slice(12));
      return JSON.parse(dec.decode(pt));
    } catch { return null; }   // 密码不同 / 别人乱发的数据
  }

  /* ---------- 极简 MQTT 3.1.1 客户端（WebSocket，QoS 0） ---------- */
  const mqStr = (s) => { const b = enc.encode(s); return concat(Uint8Array.of(b.length >> 8, b.length & 255), b); };
  function mqPacket(head, body) {
    const len = []; let n = body.length;
    do { let d = n % 128; n = Math.floor(n / 128); if (n > 0) d |= 128; len.push(d); } while (n > 0);
    return concat(Uint8Array.of(head, ...len), body);
  }
  class Mqtt {
    constructor(url, clientId, topic, onMessage, onChange) {
      Object.assign(this, { url, clientId, topic, onMessage, onChange, state: "connecting", delay: 2000, closed: false, buf: new Uint8Array(0) });
      this.connect();
    }
    connect() {
      if (this.closed) return;
      this.state = "connecting"; this.buf = new Uint8Array(0);
      let ws;
      try { ws = new WebSocket(this.url, "mqtt"); } catch { this.retry(); return; }
      this.ws = ws;
      ws.binaryType = "arraybuffer";
      ws.onopen = () => ws.send(mqPacket(0x10, concat(Uint8Array.of(0, 4, 77, 81, 84, 84, 4, 2, 0, 60), mqStr(this.clientId))));
      ws.onmessage = (e) => { if (e.data instanceof ArrayBuffer) this.feed(new Uint8Array(e.data)); };
      ws.onerror = () => {};
      ws.onclose = () => {
        clearInterval(this.ping); clearTimeout(this.connTimer);
        if (this.ws !== ws) return;
        this.ws = null;
        if (this.state === "open") this.delay = 2000;
        this.state = "down"; this.onChange();
        this.retry();
      };
      this.connTimer = setTimeout(() => { if (this.state !== "open") try { ws.close(); } catch { } }, 12000);
    }
    retry() {
      if (this.closed) return;
      clearTimeout(this.rt);
      this.rt = setTimeout(() => this.connect(), this.delay);
      this.delay = Math.min(this.delay * 2, 60000);
    }
    feed(chunk) {
      this.buf = this.buf.length ? concat(this.buf, chunk) : chunk;
      while (this.buf.length >= 2) {
        let len = 0, mul = 1, i = 1, b;
        do { if (i >= this.buf.length) return; b = this.buf[i++]; len += (b & 127) * mul; mul *= 128; } while (b & 128 && i < 5);
        if (this.buf.length < i + len) return;
        const type = this.buf[0] >> 4, flags = this.buf[0] & 15, body = this.buf.slice(i, i + len);
        this.buf = this.buf.slice(i + len);
        this.packet(type, flags, body);
      }
    }
    packet(type, flags, body) {
      if (type === 2) {                       // CONNACK
        if (body[1] !== 0) { try { this.ws.close(); } catch { } return; }
        this.send(mqPacket(0x82, concat(Uint8Array.of(0, 1), mqStr(this.topic), Uint8Array.of(0))));
        this.state = "open"; this.delay = 2000;
        clearTimeout(this.connTimer);
        this.ping = setInterval(() => this.send(Uint8Array.of(0xC0, 0)), 25000);
        this.onChange(true);
      } else if (type === 3) {                // PUBLISH
        const qos = (flags >> 1) & 3, tl = (body[0] << 8) | body[1];
        this.onMessage(body.slice(2 + tl + (qos ? 2 : 0)));
      }
    }
    send(bytes) { try { if (this.ws && this.ws.readyState === 1) { this.ws.send(bytes); return true; } } catch { } return false; }
    publish(bytes) { return this.state === "open" && this.send(mqPacket(0x30, concat(mqStr(this.topic), bytes))); }
    close() {
      this.closed = true;
      clearTimeout(this.rt); clearTimeout(this.connTimer); clearInterval(this.ping);
      const ws = this.ws; this.ws = null;
      if (ws) { try { ws.send(Uint8Array.of(0xE0, 0)); } catch { } try { ws.close(); } catch { } }
    }
  }

  /* ---------- 位置数据 ---------- */
  const fin = (v, lim) => typeof v === "number" && isFinite(v) && Math.abs(v) < lim;
  function cleanPos(p) {
    if (!p || typeof p.map !== "string" || !/^[a-z0-9-]{1,40}$/.test(p.map)) return null;
    for (const k of ["x", "y", "z"]) if (!fin(p[k], 1e5)) return null;
    for (const k of ["qx", "qy", "qz", "qw"]) if (!fin(p[k], 2)) return null;
    return { map: p.map, x: p.x, y: p.y, z: p.z, qx: p.qx, qy: p.qy, qz: p.qz, qw: p.qw, t: Number(p.t) > 0 ? Number(p.t) : 0 };
  }
  // 页面拿到新截图位置时调用（index.html 的 setPosition）
  window.teamOnPosition = (p) => {
    const c = cleanPos({ map: p.mapKey, x: p.x, y: p.y, z: p.z, qx: p.qx || 0, qy: p.qy || 0, qz: p.qz || 0, qw: p.qw || 0 });
    if (!c) return;
    c.t = p.time > 0 && p.time <= Date.now() ? p.time : Date.now();   // 截图时间（本机时钟）
    team.lastPos = c; team.lastPosS = Date.now();
    if (team.run && team.run.key) sendPos();
  };

  /* ---------- 联网（只在负责联网的页面里运行） ---------- */
  async function start(cfg) {
    const run = { cfg, sig: runSig(cfg), myId: TEST ? rndHex(8) : cfg.peerId, seen: new Map(), conns: [], key: null };
    team.run = run;
    const { key, room } = await derive(cfg.pass);
    if (team.run !== run) return;
    run.key = key;
    const topic = "tkmap/v1/" + room;
    const relays = cfg.relays && cfg.relays.length ? cfg.relays : DEFAULT_RELAYS;
    let greeted = false;
    run.conns = relays.map((u) => new Mqtt(u, "tk" + run.myId.slice(0, 16) + rndHex(2), topic,
      (bytes) => onRelay(run, bytes),
      (up) => { if (up && team.run === run) { sendHi(!greeted); greeted = true; } render(); }));
    run.beat = setInterval(() => heartbeat(run), HEARTBEAT);
    render();
  }
  function stop() {
    const run = team.run;
    if (!run) return;
    team.run = null;
    clearInterval(run.beat);
    if (run.key) publish(run, { k: "bye" });
    for (const p of team.peers.values()) dropPc(p);
    team.peers.clear();
    setTimeout(() => run.conns.forEach((c) => c.close()), 400);
    render();
  }
  const runSig = (c) => JSON.stringify([c.pass, c.relays, c.peerId]);

  async function publish(run, m) {
    if (!run.key) return;
    m.f = run.myId; m.id = rndHex(8); m.at = Date.now();
    if (myColorCfg()) m.c = myColorCfg();
    m.n = (TEST || team.cfg && team.cfg.name || "").slice(0, 16);
    const bytes = await seal(run.key, m);
    for (const c of run.conns) c.publish(bytes);
  }
  function sendHi(ask) {
    const run = team.run;
    if (!run) return;
    publish(run, { k: "hi", ask: !!ask, pos: team.lastPos, s: team.lastPosS });
  }
  const dcOpen = (p) => p.dc && p.dc.readyState === "open";
  function sendPos() {
    const run = team.run;
    if (!run || !team.lastPos) return;
    const m = { k: "pos", pos: team.lastPos, s: team.lastPosS };
    let needRelay = false;
    for (const p of team.peers.values()) {
      if (dcOpen(p)) { try { p.dc.send(JSON.stringify({ ...m, f: run.myId, at: Date.now(), c: myColorCfg() })); } catch { needRelay = true; } }
      else needRelay = true;
    }
    if (needRelay) publish(run, m);
  }
  function heartbeat(run) {
    if (team.run !== run) return;
    sendHi(false);
    const now = Date.now();
    for (const p of [...team.peers.values()]) {
      if (now - p.seenAt > PEER_TIMEOUT) { dropPc(p); team.peers.delete(p.id); continue; }
      maybeConnect(p);
    }
    for (const [id, t] of run.seen) if (now - t > 120000) run.seen.delete(id);
    render();
  }

  async function onRelay(run, bytes) {
    const m = await open(run.key, bytes);
    if (team.run !== run || !m || typeof m.id !== "string" || run.seen.has(m.id)) return;
    run.seen.set(m.id, Date.now());
    onMsg(run, m, null);
  }
  function onMsg(run, m, viaPeer) {
    if (!m || typeof m !== "object" || typeof m.f !== "string" || !/^[0-9a-f]{8,16}$/.test(m.f) || m.f === run.myId) return;
    if (viaPeer && viaPeer.id !== m.f) return;
    if (m.to && m.to !== run.myId) return;
    let peer = team.peers.get(m.f);
    if (m.k === "bye") { if (peer) { dropPc(peer); team.peers.delete(peer.id); render(); } return; }
    const isNew = !peer;
    if (isNew) { peer = { id: m.f, name: "队友", color: colorOf(m.f), pos: null, posAt: 0, s: 0, seenAt: 0, lastOffer: 0 }; team.peers.set(m.f, peer); }
    peer.seenAt = Date.now();
    if (typeof m.n === "string" && m.n.trim()) peer.name = m.n.trim().slice(0, 16);
    if ("c" in m) peer.color = okColor(m.c) || colorOf(m.f);   // 对方自己选的颜色；没选就按编号自动分配
    if (m.k === "hi") {
      if (m.ask && !isNew) { dropPc(peer); peer.lastOffer = 0; }   // 对方刚(重新)加入：重新建立直连
      if (m.ask || isNew) setTimeout(() => sendHi(false), Math.random() * 500);
    }
    if ((m.k === "hi" || m.k === "pos") && m.pos) {
      const c = cleanPos(m.pos), s = Number(m.s) || 0;
      if (c && s > peer.s) {
        // 截图过了多久按对方自己的时钟算（发送时间 - 截图时间），两台电脑时间不准也没关系
        const age = Number(m.at) > 0 ? Math.max(0, Math.min(86400000, Number(m.at) - (c.t || s))) : 0;
        peer.s = s; peer.pos = c; peer.posAt = Date.now() - age;
      }
    }
    if (m.k === "sig" && m.to === run.myId && !viaPeer) onSig(run, peer, m);
    maybeConnect(peer);
    render();
  }

  /* ---------- WebRTC 直连 ---------- */
  function dropPc(p) {
    const pc = p.pc;
    p.pc = null; p.dc = null;
    if (pc) try { pc.close(); } catch { }
  }
  function gathered(pc) {
    return new Promise((res) => {
      if (pc.iceGatheringState === "complete") return res();
      pc.addEventListener("icegatheringstatechange", () => { if (pc.iceGatheringState === "complete") res(); });
      setTimeout(res, 3000);
    });
  }
  function newPc(run, peer) {
    dropPc(peer);
    const pc = new RTCPeerConnection({ iceServers: ICE });
    peer.pc = pc;
    pc.onconnectionstatechange = () => {
      if (peer.pc === pc && (pc.connectionState === "failed" || pc.connectionState === "closed")) dropPc(peer);
      render();
    };
    pc.ondatachannel = (e) => setupDc(run, peer, pc, e.channel);
    setTimeout(() => { if (peer.pc === pc && !dcOpen(peer)) dropPc(peer); render(); }, 25000);   // 25 秒连不上就算了，继续走中转
    return pc;
  }
  function setupDc(run, peer, pc, dc) {
    if (peer.pc !== pc) return;
    peer.dc = dc;
    dc.onopen = () => {
      render();
      if (team.lastPos) try { dc.send(JSON.stringify({ k: "pos", pos: team.lastPos, s: team.lastPosS, f: run.myId, at: Date.now(), c: myColorCfg() })); } catch { }
    };
    dc.onclose = () => render();
    dc.onmessage = (e) => {
      if (typeof e.data !== "string" || e.data.length > 16384) return;
      let m; try { m = JSON.parse(e.data); } catch { return; }
      if (team.run === run && peer.pc === pc) onMsg(run, m, peer);
    };
  }
  async function maybeConnect(peer) {
    const run = team.run;
    if (!run || !P2P || peer.pc || run.myId > peer.id) return;   // 编号小的一方发起
    if (Date.now() - peer.lastOffer < 60000) return;
    peer.lastOffer = Date.now();
    try {
      const pc = newPc(run, peer);
      setupDc(run, peer, pc, pc.createDataChannel("pos"));
      await pc.setLocalDescription(await pc.createOffer());
      await gathered(pc);
      if (peer.pc !== pc || team.run !== run) return;
      publish(run, { k: "sig", to: peer.id, sdp: { type: pc.localDescription.type, sdp: pc.localDescription.sdp } });
    } catch { dropPc(peer); }
  }
  async function onSig(run, peer, m) {
    const d = m.sdp;
    if (!d || typeof d.sdp !== "string" || d.sdp.length > 12000 || !P2P) return;
    try {
      if (d.type === "offer" && run.myId > peer.id) {
        const pc = newPc(run, peer);
        await pc.setRemoteDescription({ type: "offer", sdp: d.sdp });
        await pc.setLocalDescription(await pc.createAnswer());
        await gathered(pc);
        if (peer.pc !== pc || team.run !== run) return;
        publish(run, { k: "sig", to: peer.id, sdp: { type: pc.localDescription.type, sdp: pc.localDescription.sdp } });
      } else if (d.type === "answer" && peer.pc && peer.pc.signalingState === "have-local-offer") {
        await peer.pc.setRemoteDescription({ type: "answer", sdp: d.sdp });
      }
    } catch { dropPc(peer); }
  }

  /* ---------- 和本地服务同步（谁负责联网、把队友列表给另一个窗口） ---------- */
  function ownView() {
    return [...team.peers.values()].map((p) => ({ id: p.id, name: p.name, color: p.color, pos: p.pos, posAt: p.posAt, link: dcOpen(p) ? "p2p" : "relay" }));
  }
  function ownStatus() {
    const run = team.run;
    if (!run) return null;
    return { up: run.conns.filter((c) => c.state === "open").length, total: run.conns.length, ready: !!run.key };
  }
  let syncing = false;
  async function sync() {
    if (syncing) return;
    syncing = true;
    try {
      const body = { id: PAGE_ID, role: ROLE };
      if (team.owner && !TEST) { body.peers = ownView(); body.status = ownStatus(); }
      const r = await postJSON("/api/team/sync", body);
      // 调试模式只进单独的测试房间（teamtestpass），绝不进真实队伍
      team.cfg = TEST ? { ...r.cfg, pass: params.get("teamtestpass") || "", on: !!params.get("teamtestpass") } : r.cfg;
      team.owner = TEST ? true : r.owner === PAGE_ID;
      const cfg = team.cfg;   // 调试模式下是测试房间的设置，不能用 r.cfg
      const want = team.owner && cfg.on && cfg.pass;
      if (!want) stop();
      else if (!team.run || team.run.sig !== runSig(cfg)) { stop(); start(cfg); }
      if (!team.owner) { team.view = (r.peers || []).filter((p) => p && typeof p.id === "string"); team.status = r.status; }
      fillForm();
      render();
    } catch { } finally { syncing = false; }
  }

  /* ---------- 界面 ---------- */
  const ago = (t) => { const s = Math.max(0, Math.round((Date.now() - t) / 1000)); return s < 60 ? s + " 秒前" : s < 3600 ? Math.round(s / 60) + " 分钟前" : "很久以前"; };
  const shortMap = (k) => (NAMES[k] || k).split(" ")[0];
  function fillForm() {
    const c = team.cfg;
    if (!c) return;
    if (document.activeElement !== $("teamName")) $("teamName").value = c.name || "";
    if (document.activeElement !== $("teamPass")) $("teamPass").value = c.pass || "";
    if (document.activeElement !== $("teamRelays")) $("teamRelays").value = (c.relays && c.relays.length ? c.relays : DEFAULT_RELAYS).join("\n");
    $("teamName").disabled = $("teamPass").disabled = $("teamGen").disabled = !!c.on;
    $("teamToggle").textContent = c.on ? "退出队伍" : "加入队伍";
    renderColors();
  }

  /* ---------- 自己的颜色 ---------- */
  const SWATCHES = ["", ...COLORS];   // "" = 默认（自己看是金色，队友看是自动分配的颜色）
  function renderColors() {
    const cur = myColorCfg();
    const box = $("teamColors");
    if (box.childElementCount !== SWATCHES.length) {
      box.innerHTML = "";
      for (const col of SWATCHES) {
        const b = document.createElement("button");
        b.dataset.c = col;
        b.style.background = col || "#d6b25e";
        b.title = col ? "选这个颜色" : "默认（自己看是金色，队友看到的是自动分配的颜色）";
        b.onclick = () => { saveColor(col); b.blur(); };
        box.appendChild(b);
      }
    }
    let matched = false;
    for (const b of box.children) { const on = b.dataset.c === cur; b.classList.toggle("on", on); matched = matched || on; }
    $("teamColorPick").style.outline = matched ? "" : "2px solid #fff";
    if (document.activeElement !== $("teamColorPick")) {
      $("teamColorPick").value = cur || "#d6b25e";
      if (window.setMyColor) setMyColor(cur);
    }
  }
  let lastDrawn = "";
  function render() {
    if (team.owner) { team.view = ownView(); team.status = ownStatus(); }
    const c = team.cfg, st = team.status;
    if (!c || !c.on) setStatus("team", "", "未加入");
    else if (!st || !st.ready) setStatus("team", "warn", "正在连接…");
    else if (!st.up) setStatus("team", "bad", "连不上中转服务器，正在重试（检查网络）");
    else setStatus("team", "ok", `已加入 · ${team.view.length} 个队友在线` + (st.up < st.total ? ` · 中转站 ${st.up}/${st.total}` : ""));
    const box = $("teamList");
    box.innerHTML = "";
    if (c && c.on && st && st.ready && !team.view.length) {
      box.innerHTML = '<span class="hint">还没有队友。把密码发给队友，让他们填一样的密码再点“加入队伍”。</span>';
    }
    const me = playerHere();
    for (const p of team.view) {
      const row = document.createElement("div");
      row.innerHTML = `<span class="sw"></span><span class="nm"></span><span class="d"></span><span class="dir"></span>`;
      row.children[0].style.background = p.color;
      row.children[1].textContent = p.name;
      row.children[1].title = (p.link === "p2p" ? "直连（不经过中转站）" : "通过中转站（已加密）") + (p.pos ? " · 位置是 " + ago(p.posAt) + "截的图" : "");
      row.children[1].insertAdjacentHTML("beforeend", ` <small style="color:var(--muted)">${p.link === "p2p" ? "直连" : "中转"}${p.pos ? " · " + ago(p.posAt) : ""}</small>`);
      const here = p.pos && geo(p.pos.map) === geo(state.mapKey);
      if (!p.pos) row.children[2].textContent = "还没截图";
      else if (me && here) row.children[2].textContent = Math.round(Math.hypot(p.pos.x - me.x, p.pos.z - me.z)) + "m";
      else row.children[2].textContent = here ? "" : shortMap(p.pos.map);
      // 相对你朝向的方向（前方 / 右前 / 左后……）
      row.children[3].textContent = me && here ? relDir(me, p.pos.x, p.pos.z) : "";
      box.appendChild(row);
    }
    const sig = JSON.stringify(team.view.map((p) => [p.id, p.name, p.color, p.pos, p.posAt]));
    if (sig !== lastDrawn) { lastDrawn = sig; drawTeam(); }
  }

  let teamLayer = null, teamLayerMap = null;
  function teamIcon(color, deg, stale) {
    const d = Math.round(36 * sz("team"));   // 大小在“自定义外观”的“队友”一行里调
    return L.divIcon({
      className: "player-icon" + (stale ? " stale" : ""), iconSize: [d, d], iconAnchor: [d / 2, d / 2],
      html: `<div class="wrap" style="width:${d}px;height:${d}px"><svg width="${d}" height="${d}" viewBox="-18 -18 36 36" style="transform:rotate(${deg}deg)">
        <path d="M -5 -13 L 16 0 L -5 13 Z" fill="${color}" fill-opacity=".25"/>
        <circle r="6" fill="${color}" stroke="#111" stroke-width="2"/>
        <path d="M 7 -4 L 14 0 L 7 4 Z" fill="${color}" stroke="#111" stroke-width="1.2"/></svg></div>`,
    });
  }
  function drawTeam() {
    if (!map) return;
    if (teamLayer && teamLayerMap === map) teamLayer.clearLayers();
    else { teamLayer = L.layerGroup().addTo(map); teamLayerMap = map; }
    for (const p of team.view) {
      if (!p.pos || geo(p.pos.map) !== geo(state.mapKey)) continue;
      const stale = Date.now() - p.posAt > 5 * 60 * 1000;
      const deg = p.pos.qw || p.pos.qx || p.pos.qy || p.pos.qz ? headingDeg(p.pos) : 0;
      // 名字一直显示，或者（“队友”名称开关关掉时）鼠标移上去才显示
      const showName = $("lblTeam").checked;
      L.marker(toLatLng(p.pos.x, p.pos.z), { icon: teamIcon(p.color, deg, stale), interactive: !showName, zIndexOffset: 900 })
        .bindTooltip(`<span class="lbl-in" style="border:1px solid ${p.color};font-size:${STYLE.team.f}px">${esc(p.name)} · ${ago(p.posAt)}</span>`,
          { permanent: showName, direction: "top", offset: [0, -12 * sz("team")], className: "ex-label" })
        .addTo(teamLayer);
    }
    // 角色周围一圈指向队友的箭头，箭头外面写距离（队友不在屏幕里也能知道在哪边、多远）
    const me = playerHere();
    if (!me || !$("teamArrows").checked) return;
    const p0 = map.project(toLatLng(me.x, me.z), 0);
    const parts = [];
    for (const p of team.view) {
      if (!p.pos || geo(p.pos.map) !== geo(state.mapKey)) continue;
      const d = Math.hypot(p.pos.x - me.x, p.pos.z - me.z);
      if (d < 5) continue;
      const q = map.project(toLatLng(p.pos.x, p.pos.z), 0);
      const a = Math.atan2(q.y - p0.y, q.x - p0.x);
      const R = 50, tx = Math.cos(a) * (R + 22), ty = Math.sin(a) * (R + 22);
      parts.push(`<g transform="rotate(${(a * 180 / Math.PI).toFixed(1)})"><path d="M${R + 9} 0 L${R - 3} -7 L${R} 0 L${R - 3} 7 Z" fill="${p.color}" stroke="#111" stroke-width="1.2"/></g>` +
        ($("teamArrowDist").checked ? `<text class="tm-dist" x="${tx.toFixed(1)}" y="${ty.toFixed(1)}" fill="${p.color}">${Math.round(d)}m</text>` : ""));
    }
    if (!parts.length) return;
    L.marker(toLatLng(me.x, me.z), { icon: L.divIcon({ className: "ring-icon", iconSize: [0, 0], iconAnchor: [0, 0],
      html: `<svg width="1" height="1" style="position:absolute;left:0;top:0">${parts.join("")}</svg>` }), interactive: false, zIndexOffset: 880 }).addTo(teamLayer);
  }
  // 换地图、自己位置变了之后重画。同一张地图上会先清掉旧的标记和箭头（换了地图时旧图层随旧地图一起没了）
  window.drawTeam = () => drawTeam();
  // 小地图顶部的提示：同一张图上的队友，按距离排（开关在“游戏内小地图”里）
  window.teamHudRows = (me) => {
    if (!me) return [];
    return team.view.filter((p) => p.pos && geo(p.pos.map) === geo(state.mapKey))
      .map((p) => ({ name: p.name, color: p.color, d: Math.hypot(p.pos.x - me.x, p.pos.z - me.z), dir: relDir(me, p.pos.x, p.pos.z) }))
      .sort((a, b) => a.d - b.d).slice(0, 4);
  };
  // “角色周围的箭头”和“箭头旁的距离”两个开关，主窗口和小地图同步
  for (const id of ["teamArrows", "teamArrowDist"]) {
    $(id).checked = localStorage.getItem(id) !== "0";
    $(id).onchange = () => { localStorage.setItem(id, $(id).checked ? "1" : "0"); window.drawTeam(); };
  }
  window.addEventListener("storage", (e) => {
    if (e.key === "teamArrows" || e.key === "teamArrowDist") { $(e.key).checked = e.newValue !== "0"; window.drawTeam(); }
  });
  setInterval(() => { lastDrawn = ""; render(); }, 15000);   // 刷新“几分钟前”

  const saveCfg = (patch) => postJSON("/api/team/config", patch).then((c) => { team.cfg = { ...team.cfg, ...c }; fillForm(); render(); sync(); });
  $("teamName").onchange = () => saveCfg({ name: $("teamName").value.trim() }).catch((e) => alert(e.message));
  $("teamPass").onchange = () => saveCfg({ pass: $("teamPass").value }).catch((e) => alert(e.message));
  $("teamColorPick").oninput = () => { if (window.setMyColor) setMyColor($("teamColorPick").value); };   // 拖动时先预览
  $("teamColorPick").onchange = () => { saveColor($("teamColorPick").value.toLowerCase()); $("teamColorPick").blur(); };
  // 改了颜色马上告诉队友，不用等下一次心跳
  const saveColor = (c) => saveCfg({ color: c }).then(() => sendHi(false)).catch((e) => alert(e.message));
  $("teamShowPass").onclick = () => {
    const i = $("teamPass");
    i.type = i.type === "password" ? "text" : "password";
    $("teamShowPass").textContent = i.type === "password" ? "显示" : "隐藏";
  };
  $("teamGen").onclick = () => {
    const A = "abcdefghjkmnpqrstuvwxyz23456789", r = crypto.getRandomValues(new Uint8Array(16));
    const pass = [0, 1, 2, 3].map((g) => [...r.slice(g * 4, g * 4 + 4)].map((b) => A[b % A.length]).join("")).join("-");
    $("teamPass").value = pass;
    $("teamPass").type = "text"; $("teamShowPass").textContent = "隐藏";
    saveCfg({ pass }).catch((e) => alert(e.message));
  };
  $("teamCopy").onclick = async () => {
    const v = $("teamPass").value;
    if (!v) return;
    try { await navigator.clipboard.writeText(v); $("teamCopy").textContent = "已复制"; } catch { prompt("复制下面的密码：", v); }
    setTimeout(() => ($("teamCopy").textContent = "复制密码"), 1500);
  };
  $("teamToggle").onclick = async () => {
    const on = !(team.cfg && team.cfg.on);
    if (on) {
      const name = $("teamName").value.trim(), pass = $("teamPass").value;
      if (!name) { alert("先填一个昵称，队友会看到这个名字。"); $("teamName").focus(); return; }
      if (!pass) { alert("先填队伍密码（或点“随机生成”），再把密码发给队友。"); $("teamPass").focus(); return; }
      if ((pass.length < 10 || /^\d+$/.test(pass)) &&
          !confirm("这个密码比较简单。如果别人碰巧填了一样的密码，会进到你们的队伍、看到你们的位置。\n\n建议点“随机生成”。仍然用这个密码？")) return;
      if (!localStorage.getItem("teamNoticeOk") &&
          !confirm("加入后，每次截图时你的位置（地图、坐标、朝向）会用密码加密，通过公共中转服务器发给同密码的队友；能直连时直接发给队友。\n\n中转服务器只能看到加密后的乱码。只有按截图键时才会发送位置。\n\n确定加入？")) return;
      localStorage.setItem("teamNoticeOk", "1");
      await saveCfg({ name, pass, on: true }).catch((e) => alert(e.message));
    } else {
      await saveCfg({ on: false }).catch((e) => alert(e.message));
    }
    $("teamToggle").blur();
  };
  $("teamRelaySave").onclick = () => {
    const list = $("teamRelays").value.split(/\s+/).map((s) => s.trim()).filter(Boolean);
    const same = list.join("\n") === DEFAULT_RELAYS.join("\n");
    saveCfg({ relays: same ? [] : list }).then(() => { $("teamRelaySave").textContent = "已保存"; setTimeout(() => ($("teamRelaySave").textContent = "保存"), 1500); })
      .catch((e) => alert(e.message));
  };
  $("teamRelayReset").onclick = () => { $("teamRelays").value = DEFAULT_RELAYS.join("\n"); saveCfg({ relays: [] }).catch((e) => alert(e.message)); };

  window.addEventListener("beforeunload", stop);
  sync();
  setInterval(sync, 1500);
})();
