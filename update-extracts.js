// 从 tarkov.dev 重新拉取撤离点 / 转图点数据，覆盖 extracts.js。
// 游戏更新后撤离点有变化时运行: node update-extracts.js
"use strict";
const fs = require("fs");
const path = require("path");

const BASE = "https://json.tarkov.dev/regular/";
const get = async (p) => {
  const r = await fetch(BASE + p, { headers: { Accept: "application/json" } });
  if (!r.ok) throw new Error(p + " HTTP " + r.status);
  return (await r.json()).data;
};
const round = (n) => Math.round(n * 100) / 100;
const r1 = (n) => Math.round(n * 10) / 10;
// Boss 中文名（tarkov.dev 的中文翻译不全）
const BOSS_ZH = {
  bossBully: "瑞沙拉 Reshala", bossKilla: "Killa", bossTagilla: "塔吉拉 Tagilla", bossSanitar: "医生 Sanitar",
  bossGluhar: "格鲁哈尔 Glukhar", bossKojaniy: "什图尔曼 Shturman", bossKolontay: "科隆泰 Kollontay", bossBoar: "卡班 Kaban",
  bossZryachiy: "兹里亚奇 Zryachiy", bossKnight: "骑士 Knight", followerBigPipe: "大烟斗 Big Pipe", followerBirdEye: "鸟眼 Birdeye",
  bossPartisan: "游击队员 Partisan", sectantPriest: "邪教徒祭司", pmcBot: "突袭者 Raider", PmcBot: "突袭者 Raider",
  exUsec: "流氓 Rogue", exUsecFree: "流氓 Rogue", followerGluharAssault: "格鲁哈尔护卫",
  arenaFighterEvent: "猎犬 Bloodhound", crazyAssaultEvent: "疯子 Crazy Scav", bossTest: "测试 Boss", bossZombieTagilla: "僵尸塔吉拉",
  infectedAssault: "感染者", infectedPmc: "感染者 PMC", infectedCivil: "感染者平民", infectedLaborant: "感染者实验员", infectedTagilla: "僵尸塔吉拉",
  ravangeZryachiyEvent: "兹里亚奇（复仇）", peacefullZryachiyEvent: "兹里亚奇（和平）", sectactPriestEvent: "邪教徒祭司（活动）", gifter: "圣诞老人",
};

(async () => {
  console.log("正在下载数据（约 40MB，要等一会儿）…");
  const [d, en, zh, itemsZh, itemsEn, itemsAll] = await Promise.all([get("maps"), get("maps_en"), get("maps_zh"), get("items_zh"), get("items_en"), get("items")]);
  // 物品价格（跳蚤市场 24 小时均价，没有就用最低价 / 基础价），用来挑高价值物品
  const PRICE = {};
  for (const it of Object.values((itemsAll && itemsAll.items) || {})) PRICE[it.id] = it.avg24hPrice || it.lastLowPrice || it.basePrice || 0;
  const VALUABLE = 100000;   // 10 万卢布以上算高价值
  // 高价值物品按商人手册的分类分组（门禁卡 / 钥匙 / 电子 / 贵重品 / 医疗 / 情报 / 收纳箱 / 其他）
  const HB = (itemsAll && itemsAll.handbookCategories) || {};
  const hbName = (c) => { const x = HB[c] || HB[c && c.id] || c; return (x && (itemsEn[x.name] || x.name)) || ""; };
  const ITEM_GROUPS = [
    ["card", /Electronic keys/], ["key", /Mechanical keys/], ["elec", /Electronics|Energy elements/], ["btc", /Valuables/],
    ["med", /Medical supplies|Medication|Injectors/], ["info", /Info items/], ["case", /Storage containers/],
  ];
  const groupOf = (id) => {
    const it = itemsAll.items[id];
    const path = it ? (it.handbookCategories || []).map(hbName).join(">") : "";
    const g = ITEM_GROUPS.find(([, re]) => re.test(path));
    return g ? g[0] : "other";
  };
  // 高级容器：按英文名分类，其他普通容器不显示
  const CONTAINER_TYPES = [
    ["safe", /^safe|stash/i], ["pc", /pc block/i], ["tech", /technical supply/i], ["med", /medcase|medical supply|medbag/i],
    ["cache", /buried barrel|ground cache/i], ["ration", /ration supply/i], ["weapon", /weapon box/i],
  ];
  const containerType = (id) => {
    const c = d.lootContainers && d.lootContainers[id];
    const n = c ? (en[c.name] || c.name) : "";
    const hit = CONTAINER_TYPES.find(([, re]) => re.test(n));
    return hit ? hit[0] : null;
  };
  const tr = (k) => zh[k] || en[k] || k;
  // 地名标注（places.js），用来给没有坐标的 Boss 刷新区找个大概位置
  let PLACES = {};
  try { global.window = {}; require("./places.js"); PLACES = global.window.TARKOV_PLACES || {}; } catch {}
  const norm = (s) => String(s || "").toLowerCase().replace(/[^a-z0-9]/g, "");
  const placeOf = (mapKey, zoneName) => {
    const z = norm(zoneName);
    if (z.length < 3) return null;
    const hit = (PLACES[mapKey] || []).find((p) => { const n = norm(p.en); return n.length >= 3 && (z === n || z.startsWith(n) || n.startsWith(z)); });
    return hit ? { x: hit.x, z: hit.z } : null;
  };
  const itemName = (id, kind) => (id && (itemsZh[id + " " + kind] || itemsEn[id + " " + kind])) || "";
  const outline = (o) => (o || []).map((p) => [round(p.x), round(p.z)]);
  const out = {};
  for (const m of Object.values(d.maps)) {
    const extracts = (m.extracts || []).filter((e) => e.position).map((e) => ({
      zh: tr(e.name), en: en[e.name] || e.name, f: e.faction,
      x: round(e.position.x), y: round(e.position.y), z: round(e.position.z),
      o: outline(e.outline), top: e.top, bottom: e.bottom, paid: !!e.transferItem,
    }));
    const transits = (m.transits || []).filter((t) => t.position).map((t) => ({
      zh: tr(t.description), en: en[t.description] || t.description,
      x: round(t.position.x), y: round(t.position.y), z: round(t.position.z),
      o: outline(t.outline), top: t.top, bottom: t.bottom,
    }));
    // 上锁的门 / 箱子，以及对应的钥匙
    const locks = (m.locks || []).filter((l) => l.position).map((l) => ({
      x: round(l.position.x), y: round(l.position.y), z: round(l.position.z), t: l.lockType,
      key: itemName(l.key, "Name"), short: itemName(l.key, "ShortName"), power: !!l.needsPower,
    }));
    // 电闸 / 开关
    const switches = (m.switches || []).filter((s) => s.position).map((s) => ({
      x: round(s.position.x), y: round(s.position.y), z: round(s.position.z), n: tr(s.name),
    }));
    // BTR 停靠站
    const btr = (m.btrStops || []).map((b) => ({ x: round(b.x), y: round(b.y), z: round(b.z), n: tr(b.name) }));
    // 把挨得很近的点合成一个（取平均位置，记下合了几个）
    // dy：给了就只合并高度差在这以内的点（不同楼层的东西不合在一起）
    const cluster = (pts, dist, dy) => {
      const groups = [];
      for (const p of pts) {
        const g = groups.find((c) => Math.hypot(c.x - p.x, c.z - p.z) < dist && (!dy || Math.abs(c.y - (p.y || 0)) < dy));
        if (g) { g.n++; g.x += (p.x - g.x) / g.n; g.z += (p.z - g.z) / g.n; g.y += ((p.y || 0) - g.y) / g.n; }
        else groups.push({ x: p.x, z: p.z, y: p.y || 0, n: 1 });
      }
      return groups;
    };
    // 玩家出生点：[x, z, 这里有几个出生点]。一队出生点通常挤在一小块，25 米以内的合成一个点。
    // PMC 出生点有的图标 pmc，有的图标 all（只给玩家用、不刷 AI 的点）
    const isPlayer = (s) => s.position && (s.categories || []).includes("player");
    const spawnGroups = (list) => cluster(list.map((s) => s.position), 25).map((c) => [r1(c.x), r1(c.z), c.n]);
    const pmcSpawns = spawnGroups((m.spawns || []).filter((s) => isPlayer(s) && !(s.categories || []).includes("bot") &&
      ((s.sides || []).includes("pmc") || (s.sides || []).includes("all"))));
    const scavSpawns = spawnGroups((m.spawns || []).filter((s) => isPlayer(s) && (s.sides || []).includes("scav")));
    // Boss 刷新点：同一个刷新区合并成一个点，列出会在这里刷新的所有 Boss 和概率
    const zones = {}, roamers = [];
    for (const b of m.bosses || []) {
      const mob = d.mobs && d.mobs[b.mob];
      const name = BOSS_ZH[b.mob] || (mob && (zh[mob.name] || en[mob.name])) || b.mob;
      const total = Math.round((b.spawnChance || 0) * 100);
      const placed = [], missing = [];   // 有坐标的刷新区 / 没坐标、画不出来的刷新区
      for (const l of b.spawnLocations || []) {
        let pts = (l.positions || []).filter(Boolean);
        // 没给具体坐标时，用同名刷新区里的 Boss 出生点；还没有就用这个刷新区里的任意出生点
        const inZone = (m.spawns || []).filter((s) => s.position && s.zoneName === l.spawnKey);
        if (!pts.length) pts = inZone.filter((s) => (s.categories || []).includes("boss")).map((s) => s.position);
        if (!pts.length) pts = inZone.map((s) => s.position);
        const zoneName = zh[l.name] || en[l.name] || l.name;
        let approx = false;
        if (!pts.length) {   // 还没有：按同名地名标注的位置，标成“大致位置”
          const p = placeOf(m.normalizedName, en[l.name] || l.name);
          if (p) { pts = [p]; approx = true; }
        }
        if (!pts.length) { missing.push(zoneName); continue; }
        const z = zones[l.spawnKey] || (zones[l.spawnKey] = { zone: zoneName, pts, b: [], approx });
        if (!z.b.some((v) => v.n === name)) { const e = { n: name, c: Math.round((b.spawnChance || 0) * (l.chance || 1) * 100), t: total }; z.b.push(e); placed.push(e); }
      }
      // 地图上标不出来的刷新区，写在提示里，免得以为 Boss 只会在标出来的地方刷
      for (const e of placed) if (missing.length) e.miss = missing;
      // 完全没有固定刷新点的（比如全图游走的游击队员），单独列出来
      if (!placed.length && !roamers.some((v) => v.n === name)) roamers.push({ n: name, t: total });
    }
    // 同一个刷新区的点可能分得很开：相距 80 米以内的合成一个图标，离得远的各自一个
    const bosses = Object.values(zones).flatMap((z) => cluster(z.pts, 80).map((c) => ({
      x: r1(c.x), z: r1(c.z), zone: z.zone, b: z.b, ...(z.approx ? { approx: true } : {}),
    })));
    // 战利品：高级容器（位置固定），8 米以内的同类合成一个点 -> { 类型: [[x, z, 个数]] }
    const byType = {};
    for (const c of m.lootContainers || []) {
      const t = c.position && containerType(c.lootContainer);
      if (t) (byType[t] = byType[t] || []).push(c.position);
    }
    const containers = {};
    // [x, z, 个数, 高度]，高度用来判断在哪一层
    for (const [t, pts] of Object.entries(byType)) containers[t] = cluster(pts, 8, 2.5).map((g) => [r1(g.x), r1(g.z), g.n, r1(g.y)]);
    // 战利品：高价值散落物品可能刷新的位置，按分组 -> { 分组: [[x, z, [最值钱的几样], 最高价(千卢布)]] }
    const valuableByGroup = {};
    for (const l of m.lootLoose || []) {
      if (!l.position) continue;
      for (const id of l.items || []) {
        if (!(PRICE[id] >= VALUABLE)) continue;
        const list = valuableByGroup[groupOf(id)] = valuableByGroup[groupOf(id)] || [];
        // 6 米以内的同组物品合成一个点，物品列表取并集
        const g = list.find((v) => Math.hypot(v.x - l.position.x, v.z - l.position.z) < 6 && Math.abs(v.y - l.position.y) < 2.5);
        if (g) g.ids.add(id); else list.push({ x: l.position.x, z: l.position.z, y: l.position.y, ids: new Set([id]) });
      }
    }
    const valuable = {};
    for (const [grp, list] of Object.entries(valuableByGroup)) {
      valuable[grp] = list.map((v) => {
        const ids = [...v.ids].sort((a, b) => PRICE[b] - PRICE[a]);
        const names = [...new Set(ids.map((id) => itemName(id, "ShortName") || itemName(id, "Name")).filter(Boolean))];   // 有的不同物品简称一样，去重
        return [r1(v.x), r1(v.z), names.slice(0, 5), Math.round(PRICE[ids[0]] / 1000), r1(v.y)];   // 最后是高度
      });
    }
    // 危险区域：雷区 / 狙击手区域（多边形）
    const hazards = (m.hazards || []).filter((h) => h.position).map((h) => ({
      t: h.hazardType === "minefield" ? "mine" : h.hazardType === "sniper" ? "sniper" : h.hazardType,
      x: r1(h.position.x), z: r1(h.position.z), o: (h.outline || []).map((p) => [r1(p.x), r1(p.z)]),
    }));
    // 固定机枪 / 榴弹发射器
    const guns = (m.stationaryWeapons || []).filter((g) => g.position).map((g) => ({
      x: r1(g.position.x), z: r1(g.position.z),
      n: itemName(g.stationaryWeapon, "ShortName") || itemName(g.stationaryWeapon, "Name") || "固定武器",
    }));
    if (extracts.length || transits.length || locks.length || switches.length || btr.length || pmcSpawns.length) {
      out[m.normalizedName] = { zh: zh[m.name], en: en[m.name], extracts, transits, locks, switches, btr, pmcSpawns, scavSpawns, bosses, roamers, hazards, guns, loot: { c: containers, v: valuable } };
    }
  }
  const today = new Date().toISOString().slice(0, 10);
  const js = `// 撤离点 / 转图点数据来源: tarkov.dev (json.tarkov.dev/regular/maps, ${today} 快照)\n` +
    `// 用 update-extracts.js 可以重新拉取最新数据\nwindow.TARKOV_EXTRACTS = ${JSON.stringify(out)};\n`;
  fs.writeFileSync(path.join(__dirname, "extracts.js"), js);
  console.log("已更新 extracts.js：\n" + Object.entries(out).map(([k, v]) =>
    `${v.zh || k}: 撤离 ${v.extracts.length}，PMC出生 ${v.pmcSpawns.length}，Scav出生 ${v.scavSpawns.length}，Boss区 ${v.bosses.length}，危险区 ${v.hazards.length}，固定武器 ${v.guns.length}`).join("\n"));
})().catch((e) => { console.error("更新失败：", e.message); process.exit(1); });
