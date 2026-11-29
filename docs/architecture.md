# 架构

## 一句话

一个 Avalonia 窗口，里面是自己实现的场景：D3D11 离屏渲染游戏地图和角色，Avalonia 控件在上面叠 HUD，
所有素材来自 `content/` 里裁剪过的游戏 WAD。

## 分层

```
Program.cs                 命令行解析；--pack / --shot / --demo，其余情况直接开窗口
App.axaml(.cs)             主题、字体、图标
PracticeWindow.axaml(.cs)  唯一的窗口：加载顺序、输入、镜头、渲染循环、技能事件
Views/                     HUD 绘制（LayoutHud 为主），不碰 3D
Engine/                    全部与游戏数据打交道的代码
Rendering/PracticeSurface  D3D11 离屏面 → Avalonia Bitmap
```

### Engine/ 里各文件的职责

| 文件 | 职责 |
| --- | --- |
| `PracticeConfig` | 读 `practice.json`，把相对路径按文件位置解析成绝对路径 |
| `GameContent` | 打开 `DATA/FINAL` 下的 WAD，按路径/哈希读单个 chunk；整个进程共用一份 |
| `AssetReader` | **所有** chunk 读取的唯一入口；`--pack` 用它记录「程序到底读了什么」 |
| `PracticeStageModel` → `ArenaLoader` | 地图：mapgeo、材质、光照、navgrid |
| `ChampionStage` | 角色：skn/skl/anm + skin bin，材质与着色的准备 |
| `DummyLoader` | 训练假人和防御塔 |
| `HudAssets` / `HudAtlasLoader` / `HudLayout` | HUD 图、图集、按游戏 bin 的布局 |
| `ChampionVfx` + `Vfx*` | 技能特效：粒子系统定义、播放、D3D11 提交 |
| `GameAudio` → `WwiseAudio` | Wwise bank 解析 + vgmstream 解码播放 |
| `PracticeActor` / `PracticeRules` / `RiposteMissile` | 玩法：移动、普攻、技能、伤害、冷却 |
| `ContentPacker` | `--pack`：把这次运行读过的资源裁成可移植的 `content/` |

## 加载顺序（`PracticeWindow.LoadStageAsync`）

1. D3D11 设备。
2. 哈希字典（`data/hashes`）→ `GameContent`。
3. 地图 → 背景 + navgrid。
4. 角色（有覆盖工程就优先覆盖）→ 提交材质、骨骼调色板。
5. 假人 + 防御塔（走 prop 管线）。
6. 玩法状态（`PracticeActor`、`PracticeRules`），把 QWER 的真实冷却/蓝耗接进规则。
7. 字体、HUD 图、HUD 布局、小地图、练习面板。
8. 音频、特效。
9. 渲染循环（16 ms 定时器）。首帧出来后才把加载图换成画面。

任何一步抛异常都会写进 `practice-run.log`，并在界面上显示失败原因：
`--shot`/`--pack`/`--demo` 这类无人值守运行会立刻退出并置非零退出码，双击运行则停留 12 秒后自动关闭，
不会留下一个永远等不到画面的窗口。

## 渲染要点（踩过的坑）

- D3D11 的 `ShaderPreviewRenderer` 必须先 `Initialize`，否则 `RenderFrame` 永远 null。
- 背景每帧都要重新推 `SetBackdropFrame`。
- 英雄是「一个网格 + 一个世界矩阵 + 骨骼调色板」；`CharacterInstances` 是地图 prop 那条路，用在英雄上什么都不画。
- 必须建 `ShaderPermutationIndex(finalDir)`，否则材质里没写死的着色器参数全是 0，角色全黑。
- 渲染时世界 X 镜像（`MirrorX`），所以屏幕坐标反算世界点时要再翻一次。

## 体积与耗时（实测）

| 项 | 值 |
| --- | --- |
| 地图 | 2,045,063 顶点 / 913,925 三角面，约 12 秒 |
| 角色 | 12,603 顶点 / 9,464 三角面 / 72 骨骼 |
| `content/` | 273 MB（地图 195 MB、着色器缓存 46 MB、音频 10 MB） |
| `data/` | 38 MB（裁剪过的哈希字典：741 条 WAD 路径 + 573,701 条 bin 名） |
| 程序 | 175 MB：152 MB 的 exe（自带 .NET 运行时）+ 4 个原生 dll |
| 解压后整体 | 完整包约占 500 MB |
| 内存 | 峰值约 4 GB |
