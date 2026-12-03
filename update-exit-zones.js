// 从 SPT 的游戏数据里取“出生区 → 能用哪些撤离点”，生成 exit-zones.js（需要 Node.js 18+）
// 游戏里每个 PMC 出生点属于一个出生区（比如海关的 Customs / Boiler Tanks 两侧），
// 每个 PMC 撤离点只对某几个出生区开放。程序按你这局第一张截图的位置找出出生区，把另一侧的撤离点标成“这局不开”。
// 撤离点按英文名和 extracts.js（tarkov.dev）里的对上；对不上的当作不确定，照常显示。
// 用法：node update-exit-zones.js
const fs = require("fs");
const path = require("path");
const BASE = "https://raw.githubusercontent.com/sp-tarkov/server-csharp/develop/Libraries/SPTarkov.Server.Assets/SPT_Data/database/";
// extracts.js 里的地图名 -> SPT 的地图文件夹
const FOLDERS = {
  customs: "bigmap", factory: "factory4_day", "night-factory": "factory4_night", woods: "woods", lighthouse: "lighthouse",
  shoreline: "shoreline", reserve: "rezervbase", interchange: "interchange", "streets-of-tarkov": "tarkovstreets",
  "the-lab": "laboratory", "ground-zero": "sandbox", "ground-zero-21": "sandbox_high", "the-labyrinth": "labyrinth",
};
// 英文语言包里没有名字的撤离点，手动对上
const ALIAS = { Road_at_railbridge: "Railway Bridge" };
const get = async (p) => { const r = await fetch(BASE + p); if (!r.ok) throw new Error(p + " " + r.status); return r.json(); };
const norm = (s) => (s || "").toLowerCase().replace(/[^a-z0-9]/g, "");
const r1 = (v) => Math.round(v * 10) / 10;

(async () => {
  global.window = {};
  require(path.join(__dirname, "extracts.js"));
  const X = window.TARKOV_EXTRACTS;
  const en = await get("locales/global/en.json");
  const out = {};
  for (const [key, folder] of Object.entries(FOLDERS)) {
    if (!X[key]) continue;
    let d;
    try { d = await get("locations/" + folder + "/base.json"); } catch (e) { console.log("跳过", key, e.message); continue; }
    const zones = {};
    for (const s of d.SpawnPointParams || []) {
      if (!(s.Sides || []).includes("Pmc") || !(s.Categories || []).includes("Player") || !s.Infiltration) continue;
      (zones[s.Infiltration] = zones[s.Infiltration] || []).push([r1(s.Position.x), r1(s.Position.z)]);
    }
    const names = Object.keys(zones);
    if (names.length < 2) { console.log(key, "只有一个出生区，不用分"); continue; }
    const pmc = X[key].extracts.filter((e) => e.f !== "scav");
    const ex = {};
    for (const e of d.exits || []) {
      const eps = String(e.EntryPoints || "").split(",").map((s) => s.trim()).filter((s) => names.includes(s));
      if (!eps.length || eps.length === names.length) continue;   // 所有出生区都能用：不用记
      const loc = norm(ALIAS[e.Name.trim()] || en[e.Name] || en[e.Name.trim()] || e.Name);
      const hit = pmc.find((p) => norm(p.en) === loc) || pmc.find((p) => loc.length >= 5 && (norm(p.en).includes(loc) || loc.includes(norm(p.en))));
      if (!hit) { console.log("  对不上：", key, e.Name, "=>", en[e.Name]); continue; }
      ex[hit.en] = eps;
    }
    out[key] = { zones, ex };
    console.log(key, names.join(" / "), "·", Object.keys(ex).length, "个撤离点分出生区");
  }
  const text = "// 由 update-exit-zones.js 生成（数据来自 SPT 项目的游戏数据），不要手动改\n" +
    "// zones：每个出生区的 PMC 出生点 [x, z]；ex：撤离点英文名 -> 哪些出生区能用（没列出的撤离点所有出生区都能用，或者不确定）\n" +
    "window.TARKOV_EXIT_ZONES = " + JSON.stringify(out) + ";\n";
  fs.writeFileSync(path.join(__dirname, "exit-zones.js"), text);
  console.log("已写入 exit-zones.js");
})().catch((e) => { console.error(e); process.exit(1); });
