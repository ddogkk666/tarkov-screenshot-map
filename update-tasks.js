// 从 tarkov.dev 拉取任务数据，只保留和地图位置有关的部分，生成 tasks.js。
// 游戏更新后任务有变化时运行: node update-tasks.js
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

// 商人常用中文名（数据里的中文翻译是英文名）
const TRADER_ZH = {
  Prapor: "俄商 Prapor", Therapist: "大妈 Therapist", Fence: "黑商 Fence", Skier: "小蓝帽 Skier",
  Peacekeeper: "美商 Peacekeeper", Mechanic: "机械师 Mechanic", Ragman: "服装商 Ragman", Jaeger: "猎人 Jaeger",
  Lightkeeper: "灯塔商人 Lightkeeper", Ref: "Ref", "BTR Driver": "BTR 司机",
};

(async () => {
  console.log("正在下载任务数据（约 2MB）…");
  const [tasksData, en, zh, mapsData, tradersEn, itemsZh, itemsEn] = await Promise.all([
    get("tasks"), get("tasks_en"), get("tasks_zh"), get("maps"), get("traders_en"), get("items_zh"), get("items_en"),
  ]);
  // 钥匙名字（物品 ID -> 中文名）
  const itemName = (id) => itemsZh[id + " Name"] || itemsEn[id + " Name"] || id;
  // requiredKeys 是“几选一”的列表：[[A, B], [C]] = (A 或 B) 和 C
  const keyText = (alts) => [...new Set((alts || []).map(itemName))].join(" 或 ");
  const tr = (k) => (k && (zh[k] || en[k])) || "";
  const mapKey = {};
  for (const m of Object.values(mapsData.maps)) mapKey[m.id] = m.normalizedName;
  const questItems = tasksData.questItems || {};

  const out = [];
  for (const t of Object.values(tasksData.tasks)) {
    const objectives = [];
    const maps = new Set();
    const keys = new Set();   // 可能需要的钥匙
    if (t.map && mapKey[t.map]) maps.add(mapKey[t.map]);
    for (const o of t.objectives || []) {
      for (const m of o.maps || []) if (mapKey[m]) maps.add(mapKey[m]);
      const zones = (o.zones || []).filter((z) => z.position && mapKey[z.map]).map((z) => ({
        m: mapKey[z.map], x: round(z.position.x), y: round(z.position.y), z: round(z.position.z),
        o: (z.outline || []).map((p) => [round(p.x), round(p.z)]),
      }));
      const locs = (o.possibleLocations || []).filter((l) => mapKey[l.map]).map((l) => ({
        m: mapKey[l.map], pts: (l.positions || []).map((p) => [round(p.x), round(p.z), round(p.y)]),
      }));
      const okeys = (o.requiredKeys || []).map(keyText).filter(Boolean);
      for (const k of okeys) keys.add(k);
      if (!zones.length && !locs.length) continue;
      const qi = o.questItem && questItems[o.questItem];
      objectives.push({
        d: tr(o.description), type: o.type, opt: !!o.optional,
        item: qi ? tr(qi.name) : undefined, keys: okeys.length ? okeys : undefined, zones, locs,
      });
    }
    for (const nk of t.neededKeys || []) { const k = keyText(nk.keys); if (k) keys.add(k); }
    const traderName = tradersEn[t.trader + " Nickname"] || "";
    out.push({
      id: t.id, n: tr(t.name), en: en[t.name] || "", trader: TRADER_ZH[traderName] || traderName,
      lvl: t.minPlayerLevel || 0, kappa: !!t.kappaRequired, faction: t.factionName || "Any",
      // “A 或 B”已经写了，就不再单独列 A、B
      maps: [...maps], keys: [...keys].filter((k) => ![...keys].some((o) => o !== k && o.split(" 或 ").includes(k))), obj: objectives,
    });
  }
  out.sort((a, b) => a.lvl - b.lvl || a.n.localeCompare(b.n, "zh"));
  const today = new Date().toISOString().slice(0, 10);
  const js = `// 任务数据来源: tarkov.dev (json.tarkov.dev/regular/tasks, ${today} 快照)，只保留有地图位置的目标\n` +
    `// 用 update-tasks.js 可以重新拉取最新数据\nwindow.TARKOV_TASKS = ${JSON.stringify(out)};\n`;
  fs.writeFileSync(path.join(__dirname, "tasks.js"), js);
  const withPos = out.filter((t) => t.obj.length).length;
  console.log(`已更新 tasks.js：共 ${out.length} 个任务，其中 ${withPos} 个有地图标点，文件 ${(js.length / 1024).toFixed(0)} KB`);
})().catch((e) => { console.error("更新失败：", e.message); process.exit(1); });
