// 从 tarkov.dev 拉取各地图的地名标注位置，配上中文名，生成 places.js。
// 用法: node update-places.js（需要电脑上装有 Node.js；只有更新数据时才用，程序运行不需要）
"use strict";
const fs = require("fs");
const path = require("path");

// 中文地名（玩家常用叫法）。没列出来的（多是商店品牌名）保留原文。
const ZH = {
  // 海关
  "Big Red": "大红仓库", "Dorms": "宿舍", "New Gas": "新加油站", "Old Gas": "老加油站", "Fortress": "堡垒",
  "Crackhouse": "毒窟", "Streamer House": "主播房", "Main Bridge": "大桥", "Sniper Hill": "狙击山", "Storage": "储物区",
  "Trailer Park": "拖车停车场", "Junk Bridge": "废品桥", "Repair Shop": "修理厂", "Sniper Ridge": "狙击岭",
  "Old Construction": "旧工地", "Skeleton": "骨架楼", "Warehouse 3": "3号仓库", "Depot": "货运站", "Warehouse 7": "7号仓库",
  "Military Checkpoint": "军事检查站", "Bus Station": "公交站", "Warehouse 4": "4号仓库", "Powerline Tower": "电塔",
  "Warehouse 17": "17号仓库",
  // 工厂
  "Office Building": "办公楼", "Main Office": "主办公室", "Breach Room": "破门房", "Locked Office": "上锁办公室",
  "North Stairs": "北楼梯", "South Stairs": "南楼梯", "Sky Bridge": "天桥", "Connector": "连接通道", "Locker Rooms": "更衣室",
  "Sinks": "洗手池", "Hole": "大洞", "Platform": "平台", "Servers": "服务器", "Med Tent": "医疗帐篷", "Silos": "筒仓",
  "Heli Crash": "直升机残骸", "Pit": "坑道", "Underground Stash": "地下藏匿点", "Scav Bunker": "Scav地堡",
  "Blue Containers": "蓝色集装箱", "Wood Room": "木板房", "Glass Hall": "玻璃大厅", "Boilers": "锅炉", "Pumping Station": "泵站",
  "East Halls": "东侧大厅", "Forklifts": "叉车区", "Rafters": "横梁",
  // 立交桥
  "Power Station": "发电站", "Go Kart": "卡丁车场", "Four Camp": "四人营地", "Cargo Containers": "集装箱区", "Wall Break": "墙洞",
  "Ramps": "坡道", "Oli Tower": "OLI塔", "Idea Tower": "IDEA塔", "Scav Camp": "Scav营地", "Highway Construction": "高速工地",
  "Garage A": "A车库", "Garage B": "B车库", "Garage C": "C车库", "Garage D": "D车库", "Book Store": "书店", "Sports": "体育用品店",
  "Fashion Store": "时装店", "ТАРЗДРАВ": "药店（ТАРЗДРАВ）", "МЕБЕЛЬ МК": "家具店", "ПУШКИН": "普希金", "МУЗЕЙ ИСТОРИИ": "历史博物馆",
  "ЗАКРЫТО НА РЕМОНТ": "装修停业", "НА-СВЯЗИ": "手机店", "СКОРО ОТКРЫТИЕ": "即将开业", "АПТЕКА": "药店",
  // 实验室
  "Parking": "停车场", "Vestibules #1": "1号门厅", "Vestibules #2": "2号门厅", "Main Working Area": "主工作区",
  "Negotiation Room": "洽谈室", "Infirmary Lvl 1": "医务室 1层", "Test Room": "测试室", "Server Room": "服务器室",
  "Warehouse Tunnels": "仓库隧道", "Warehouse": "仓库", "Warehouse Gate": "仓库大门", "Lecture Hall": "报告厅",
  "Recreation Area": "休闲区", "Gym": "健身房", "Men's Locker Room": "男更衣室", "Women's Locker Room": "女更衣室",
  "Boiler Room": "锅炉房", "Security Barracks": "安保宿舍", "Reception": "前台", "Administrative Office": "行政办公室",
  "Security Office": "安保办公室", "Security #1": "1号安保室", "Security #2": "2号安保室", "Conference Room": "会议室",
  "Cafeteria": "食堂", "Offices #1": "1号办公区", "Offices #2": "2号办公区", "Infirmary Lvl 2": "医务室 2层",
  "Sterile Laboratory": "无菌实验室", "Control Room": "控制室", "Corridor To Building #2": "通往2号楼的走廊",
  // 灯塔
  "Train Yard": "火车站场", "Drug Lab": "毒品实验室", "Water Treatment": "水处理厂", "Plant 1": "1号厂房", "Plant 2": "2号厂房",
  "Plant 3": "3号厂房", "Pipes": "管道区", "Gunner Nest": "机枪阵地", "Island": "小岛", "Cabins": "小木屋", "Cottages": "别墅区",
  "Convenience": "便利店", "Red Brick": "红砖房", "Hillside": "山坡别墅", "Boathouses": "船屋", "Dead Tree": "枯树",
  "Construction": "工地", "Pikes Peak Resort": "派克峰度假村", "Grand Chalet": "大木屋", "Tennis Court": "网球场",
  "Lightkeeper Island": "灯塔商人岛", "Crash Site": "坠机点",
  // 储备站
  "K Buildings": "K楼", "White Queen": "白后", "White Pawn": "白兵", "Black Bishop": "黑象", "White Bishop": "白象",
  "White King": "白王", "Black Knight": "黑马", "White Knight": "白马", "White Rook": "白车", "Train Station": "火车站",
  "Black Pawn": "黑兵", "Barracks": "营房", "E1 Bunkers": "E1地堡", "E2 Bunkers": "E2地堡", "д - Warehouse Bunkers": "Д仓库地堡",
  "Garage": "车库", "Mechanic": "机修车间", "Gas Station": "加油站", "Shipping Yard": "货运场", "Dome": "穹顶", "Tarmac": "停机坪",
  // 海岸线
  "Resort": "疗养院", "Weather Station": "气象站", "Radio Tower": "无线电塔", "Swamp": "沼泽", "Village": "村庄",
  "Tank Bridge": "坦克桥", "Pier": "码头", "Scav Island": "Scav岛", "Bus Stop": "公交站", "Bunker": "地堡", "Crane": "吊车",
  "Scav Farm": "Scav农场", "West Wing": "西楼", "East Wing": "东楼", "Admin": "行政楼",
  // 森林
  "Sawmill": "锯木厂", "Scav Town": "Scav镇", "Old Sawmill": "旧锯木厂", "Cultist Village": "邪教徒村", "USEC Camp": "USEC营地",
  "Military Camp": "军营", "Ponds": "池塘", "Checkpoint": "检查站", "Shack": "小屋", "Lumber": "木材场",
  "Jaeger's Camp": "猎人营地", "Sniper Rock": "狙击岩", "Convoy": "车队",
  // 塔科夫街区
  "Primorsky Ave.": "滨海大道", "Kilmov St.": "克利莫夫街", "Nikitskaya St.": "尼基茨卡亚街", "Verhnyaya St.": "上街",
  "Malevecha St.": "马列维奇街", "Chekannaya St.": "切坎纳亚街", "Nizhnyaya St.": "下街", "Razvedchikov St.": "侦察兵街",
  "Zmejskij Alley": "蛇巷", "Kamchatskaya St.": "堪察加街", "Kilmov Shopping Mall": "克利莫夫购物中心",
  "Beluga": "Beluga餐厅", "Cardinal Apartments": "Cardinal公寓", "Lexos": "Lexos车行", "Sparja Grocery": "Sparja超市",
  "Cinema": "电影院", "Shestyorochka": "Shestyorochka超市", "Pinewood Hotel": "松木酒店", "Concordia": "Concordia公寓",
  "Cardinal Bank": "Cardinal银行", "LERM Expo": "LERM展览中心", "Sparja Express": "Sparja便利店", "Post Office": "邮局",
  "Pharmacy 1": "1号药店", "Pharmacy 2": "2号药店", "Pharmacy 3": "3号药店", "Office": "办公楼", "Corner Restaurant": "街角餐厅",
  "Tarbank": "塔科夫银行", "School": "学校", "Vet Clinic": "宠物医院", "Family Market": "家庭超市", "Marked Hotel": "标记房酒店",
  "South Hotel": "南方酒店", "Abandon Factory": "废弃工厂", "Diner": "小餐馆", "Primorskij 49": "滨海大道49号",
  "Prestigio Cafe": "Prestigio咖啡馆", "Bilbo Coffee": "Bilbo咖啡",
  // 中心区
  "TerraGroup": "TerraGroup大楼", "ASAP Winery": "ASAP酒庄", "GAGRIN Hotel": "GAGRIN酒店", "M Showroom": "M展厅",
  "Science Office": "科研办公室",
};

(async () => {
  const r = await fetch("https://raw.githubusercontent.com/the-hideout/tarkov-dev/main/src/data/maps.json");
  if (!r.ok) throw new Error("HTTP " + r.status);
  const groups = await r.json();
  const out = {};
  let n = 0, zh = 0;
  for (const g of groups) {
    for (const m of g.maps) {
      if (m.projection !== "interactive" || !(m.labels || []).length) continue;
      out[g.normalizedName] = m.labels.map((l) => {
        n++; if (ZH[l.text]) zh++;
        const o = { x: l.position[0], z: l.position[1], zh: ZH[l.text] || l.text, en: l.text };
        if (l.rotation) o.rot = l.rotation;
        if (l.size) o.size = l.size;
        return o;
      });
    }
  }
  const today = new Date().toISOString().slice(0, 10);
  const js = `// 地名标注位置来源: tarkov.dev (src/data/maps.json, ${today} 快照)；中文名见 update-places.js\n` +
    `window.TARKOV_PLACES = ${JSON.stringify(out)};\n`;
  fs.writeFileSync(path.join(__dirname, "places.js"), js);
  console.log(`已更新 places.js：${Object.keys(out).length} 张地图，${n} 个地名，其中 ${zh} 个有中文名`);
})().catch((e) => { console.error("更新失败：", e.message); process.exit(1); });
