# 塔科夫截图定位地图 · Tarkov Screenshot Map

一个给《逃离塔科夫》用的**非作弊**实时地图：在游戏里按一下截图键，地图上就会标出你的位置和朝向。
不读游戏内存，不碰游戏网络数据，不修改游戏文件。默认不会替你按键（可选的“自动截图”会模拟按截图键，见下文）。

> A non-cheat live map for Escape from Tarkov. Press the in-game screenshot key and your position and heading appear on the map. It only reads screenshot **file names** and the game's log text. Chinese UI.

## 功能

- **实时位置**：读取截图文件名里的坐标和朝向，一两秒内在地图上显示箭头和本局轨迹。
- **自动切换地图**：读游戏日志，进战局时自动换到对应地图。
- **撤离点 / 转图点**：按 PMC、Scav、共用分颜色显示，列出离你最近的撤离点和方向。
- **上锁的门（标钥匙名）、电闸开关、BTR 停靠站、地名**（地名有中文）。
- **Boss 刷新点（带刷新概率）、危险区域（雷区 / 狙击手区域）、PMC / Scav 出生点、固定机枪**，每个图层单独开关。
- **战利品**：保险箱、电脑机箱、技术物资箱、医疗箱、埋藏物资等高级容器的位置，以及显卡、比特币、LEDX 等高价值物品可能刷新的位置。其他楼层的物资可以设成半透明或不显示。
- **任务**：选择要做的任务，在地图上标出目标位置。
- **路径点和导航**：右键加路径点，角色周围有箭头指向路径点和任务目标，顶部显示距离（可关掉）。可以打开路径点连线，按 1→2→3 依次走，到点后自动切到下一个。
- **游戏内悬浮小地图**：无边框、半透明、可以设置成鼠标穿透。可选截图后自动居中、跟随朝向旋转，也可以设成只在截图后显示几秒。可以选圆形小地图。
- **自动读取任务**：从游戏的通知日志读出接了还没交的任务并自动勾选，可以设成游戏里接 / 交任务时自动更新。
- **HUD 罗盘**：透明背景的方向条，可以拖到任意位置；可选显示撤离点、附近 N 米内的物资刷点、任务方向、队友方向，名字和距离可以单独开关。
- **自动判断 PMC / Scav 和出生区**：按游戏日志判断这局用的角色；PMC 按这局第一张截图找出出生区，另一侧才能走的撤离点标成灰色（出生区数据来自 SPT，`update-exit-zones.js` 可重新拉取）。
  - 默认快捷键：`Ctrl+Alt+M` 锁定/解锁，`Ctrl+Alt+H` 隐藏，`Ctrl+Alt+↑/↓` 调透明度，`Ctrl+Alt+Q` 关闭小地图，`Ctrl+Alt+D` 移除下一个路径点，`Ctrl+Alt+P` 在自己位置标“危险”，`Ctrl+Alt+T` 打开地图窗口 / 再按一次回到游戏。所有快捷键都可以在界面里改。
- **自定义外观**：每种点（撤离点、钥匙门、电闸、BTR、任务、路径点、地名）都可以单独设置颜色、图标大小和文字大小。
- **给队友标点**：标记 / 危险 / 集合三种标点，同步到队友的地图和小地图，3 分钟后自动消失；游戏里可以用快捷键在自己的位置标点。
- **队友共享位置**：昵称和密码一样的人自动连在一起，互相在地图上看到对方的位置，每个人可以自选颜色。不需要服务器、不用注册（见下文）。
- **自动截图（可选，默认关闭）**：每隔几秒替你按一下游戏里的截图键，只在游戏窗口在最前面时才按，默认只在局内按（按游戏日志判断，主菜单 / 匹配 / 加载时不按）。⚠ 模拟按键可能被游戏当成宏，有封号风险，开启前会弹出提示，风险自负。
- **自动清理截图**：读到位置后，把截图移到回收站或永久删除。
- **单个程序**：不需要 Node.js，也不用开浏览器，解压就能用。

## 下载和使用

1. 到 [Releases](../../releases/latest) 下载最新的 `TarkovMap-vX.Y.Z.zip`，解压到任意位置。
2. 双击 `TarkovMap.exe`。程序没有数字签名，Windows 可能会提示“已保护你的电脑”，点“更多信息”→“仍要运行”即可。
3. 程序会自动找到截图文件夹（`文档\Escape from Tarkov\Screenshots`）和游戏日志文件夹（`游戏安装目录\Logs`）。找不到的话，在窗口左边点“更改”手动填路径。
4. 进入战局后按截图键（游戏默认 `PrtSc`）。
5. 要用悬浮小地图，游戏需要设成**无边框窗口**模式。

**系统要求**：Windows 10 / 11（64 位），以及 WebView2 运行库。Win11 自带；Win10 一般已经随 Edge 装好，没有的话程序会提示去哪里下载。

点窗口右上角的 × 只会把程序收到托盘里。要完全退出，右键托盘图标选“退出”。设置保存在 `%LOCALAPPDATA%\TarkovMiniMap`。

## 队友共享是怎么工作的

- 程序用密码算出一个房间编号和一把加密钥匙，所以密码一样的人会进同一个房间。
- 位置用 AES-GCM 加密后，通过免费的公共 MQTT 中转服务器发送（默认 EMQX 和 HiveMQ 的公共服务器，同时连几个，任意一个能用就行）。中转服务器只能看到乱码。
- 能直连的时候，用 WebRTC 点对点发送位置；连不上就继续走中转。
- 只有你按截图键时才会发送位置。
- 建议用“随机生成密码”。密码太简单的话，别人碰巧填了同一个密码就会进到你们的房间。

## 原理

游戏截图时，会把当前坐标和朝向（四元数）写进截图的文件名，例如：

```
2024-11-29[16-52]_-123.45, 2.34, 56.78_0.00000, 0.70711, 0.00000, 0.70711_12.34 (0).png
```

本程序只监视截图文件夹里的文件名，以及游戏日志里的 `Location` 字段（用来判断是哪张地图）。地图坐标换算方式和 [tarkov.dev](https://tarkov.dev) 相同。

> 本工具不读游戏内存，也不和游戏进程交互，但我们无法替游戏官方保证任何事，使用风险自负。

## 从源码编译

需要 Windows 自带的 .NET Framework 4.x（用其中的 `csc.exe` 编译，不需要安装 Visual Studio）。

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1            # 生成图标、编译 TarkovMap.exe、创建桌面快捷方式
powershell -ExecutionPolicy Bypass -File build.ps1 -NoShortcut
powershell -ExecutionPolicy Bypass -File make-dist.ps1        # 打包成 dist\塔科夫地图.zip
```

更新地图数据需要 Node.js 18 以上（只有更新数据时才需要，运行程序不需要）：

```powershell
node update-extracts.js   # 撤离点、转图点、上锁的门、电闸、BTR、Boss、危险区域、出生点、固定武器
node update-tasks.js      # 任务
node update-places.js     # 地名（中文名在脚本里）
```

### 项目结构

| 文件 | 说明 |
| --- | --- |
| `src/launcher.cs` | 主程序：托盘图标、主窗口、悬浮小地图窗口（WebView2）、全局快捷键 |
| `src/server.cs` | 内置的本地服务（只监听 127.0.0.1:8787）：监视截图和日志、保存设置、缓存地图图片 |
| `index.html` | 地图界面，主窗口和小地图共用 |
| `team.js` | 队友共享：MQTT 客户端、加密、WebRTC |
| `maps-config.js` / `extracts.js` / `tasks.js` / `places.js` | 地图、撤离点、任务、地名数据（由 `update-*.js` 生成） |
| `lib/` | WebView2 SDK 的 dll（来自 NuGet 包 `Microsoft.Web.WebView2`） |
| `vendor/` | [Leaflet](https://leafletjs.com) 1.9.4 |

## 致谢和数据来源

- 地图、坐标校准、撤离点、任务和地名数据来自 [tarkov.dev](https://tarkov.dev) 社区项目（[the-hideout/tarkov-dev](https://github.com/the-hideout/tarkov-dev)，MIT 许可）。地图图片在第一次查看时从 tarkov.dev 下载，并缓存在本地。
- 地图显示使用 [Leaflet](https://leafletjs.com)（BSD-2-Clause）。
- 界面使用 Microsoft WebView2。

各组件的许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 免责声明

本项目与 Battlestate Games 没有任何关系。Escape from Tarkov 及相关名称、图片归其各自所有者所有。

## 许可

[MIT](LICENSE)
