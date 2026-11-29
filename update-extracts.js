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

(async () => {
  console.log("正在下载数据（约 12MB）…");
  const [d, en, zh, itemsZh, itemsEn] = await Promise.all([get("maps"), get("maps_en"), get("maps_zh"), get("items_zh"), get("items_en")]);
  const tr = (k) => zh[k] || en[k] || k;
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
    if (extracts.length || transits.length || locks.length || switches.length || btr.length) {
      out[m.normalizedName] = { zh: zh[m.name], en: en[m.name], extracts, transits, locks, switches, btr };
    }
  }
  const today = new Date().toISOString().slice(0, 10);
  const js = `// 撤离点 / 转图点数据来源: tarkov.dev (json.tarkov.dev/regular/maps, ${today} 快照)\n` +
    `// 用 update-extracts.js 可以重新拉取最新数据\nwindow.TARKOV_EXTRACTS = ${JSON.stringify(out)};\n`;
  fs.writeFileSync(path.join(__dirname, "extracts.js"), js);
  console.log("已更新 extracts.js：" + Object.entries(out).map(([k, v]) => `${v.zh || k} ${v.extracts.length}`).join("，"));
})().catch((e) => { console.error("更新失败：", e.message); process.exit(1); });
