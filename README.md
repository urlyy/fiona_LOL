# Fiona_LOL

这是一个可以在 Windows 上离线玩的心宜练习场。心宜穿着生日服，拿着菲奥娜的剑，可以在召唤师峡谷的中路河道走动，对假人普攻、放技能。
练习场沿用《英雄联盟》的 Map11 地图，以及菲奥娜的骨骼、动作、技能、特效、音效和游戏界面。

![Fiona_LOL](docs/screenshots/practice-ground.png)

![技能特效](docs/screenshots/effects.png)

## 快速开始

在 [Releases](https://github.com/urlyy/fiona_LOL/releases) 打开 v1.0.0，然后在 **Assets** 里选择需要的文件。

| 想做什么 | 选择哪个文件 |
| --- | --- |
| 在 Windows 上玩 | 下载 `Fiona_LOL-1.0.0-win-x64-full.zip`，解压后双击 `Fiona_LOL.exe`。 |
| 在 Blender 里看或编辑心宜 | 下载 `Xinyi-Fiora.blend`，用 Blender 打开。也可打开仓库中的[同一份角色工程](models/心宜剑姬.blend)，点 **Download raw file** 保存。 |
| 从源码运行练习程序 | 下载 `Fiona_LOL-1.0.0-content.zip`，按下节说明解压。 |

Windows 完整包解压后约占 500 MB。`Fiona_LOL.exe`（约 152 MiB，自带 .NET 运行时）和 4 个 DLL 合计约 175 MiB，包里还带有游戏数据、裁剪过的哈希字典（约 38 MiB）和音频解码工具。
双击后即可离线游玩，无需另装《英雄联盟》或 .NET。游戏数据都在 `content/` 里，整个文件夹可以移到其他盘。

Blender 文件里是心宜的原始角色模型，贴图已经打包进去，下载后可以单独打开。练习场中的待机和技能动作由程序加载。

## 从源码运行

从源码运行需要一份裁好的游戏数据（`content/`，约 273 MB）。这部分单独打包，克隆仓库后可按下面两种方式补齐。

### 下载素材包

1. 打开 [Releases](https://github.com/urlyy/fiona_LOL/releases)，下载 `Fiona_LOL-1.0.0-content.zip`（约 295 MiB）。
2. 解压到仓库根目录，检查 `content\DATA\FINAL\*.wad.client` 和 `data\hashes\practice.hashes.txt` 是否就位。
3. 在仓库根目录编译，再启动程序。

```powershell
.\build.ps1
src\LocalLOLPracticeTool\bin\Debug\net10.0-windows\Fiona_LOL.exe
```

### 从本机游戏安装生成素材包

```powershell
.\build.ps1 -Pack -Source "C:\Riot Games\League of Legends\Game"   # 从本机 LOL 裁出 content/ 和裁剪字典
.\build.ps1 -Release -SelfContained                                # 出成品包（玩家下的就是这个）
```

`-Pack` 会用到完整哈希字典。仓库附有 `data/hashes/merged_hashes.cache.gz`，`build.ps1` 会自动解压。如果字典缺失，也可以运行 `Fiona_LOL.exe --sync-hashes` 联网获取。

素材包解压后，`.\build.ps1 -Release -SelfContained` 也能直接出成品包，不必有游戏。

> 改完代码至少跑一次自检，见 [AGENTS.md](AGENTS.md)：`--shot` 出图对比 `docs/screenshots/`，
> `--demo` 自动走位→普攻→QWER，日志里不允许出现 `missing` / `sprite not in` / `LOAD FAILED`。

## 操作

| 操作 | 说明 |
| --- | --- |
| 右键地面 | 走位（A* 走网格，自动绕障碍） |
| 右键假人 | 走进射程后普攻 |
| Q / W / E / R | 施法，冷却与蓝耗取自英雄 bin 的真实数值 |
| S | 停下 |
| 滚轮 / 空格 | 缩放 / 镜头回中 |
| F11 / Alt+Enter | 全屏 |
| Esc | 退出全屏；非全屏时关窗 |
| 左侧面板 | 假人重置、冷却清零等练习开关 |

遇到问题时，在 `Fiona_LOL.exe` 同目录打开 `practice-run.log`，按时间戳查看最后几条记录。脚本运行 `--shot` 或 `--pack` 失败时，可通过非零退出码判断。

## 配置

配置保存在 `Fiona_LOL.exe` 同目录的 `practice.json`。相对路径从该文件所在的目录算起。

| 字段 | 含义 |
| --- | --- |
| `champion` | 英雄名，取游戏里英雄 WAD 的名字，如 `Fiora` |
| `skin` | 皮肤编号，`0` 是经典皮肤 |
| `game` | 游戏数据目录，默认 `content`；也可以指本机安装的 `Game` 目录用原版素材 |
| `project` | 覆盖工程目录（按英雄分子文件夹），留空就用 `content` 里已打好的模型 |
| `source` | 只有 `--pack` 用：从哪个安装读原版素材 |

更换模型时，在 `overrides/Fiora/` 中按游戏内路径替换同名文件，再运行 `.\build.ps1 -Pack`。

## 结构

```
src/LocalLOLPracticeTool/   唯一的工程（Avalonia + D3D11，约 60 个源文件）
content/DATA/FINAL/         裁剪过的游戏数据（生成物，不入库）
data/hashes/                裁剪字典 practice.hashes.txt（入库）+ 完整字典的 .gz（入库）
overrides/Fiora/            心宜的模型与贴图（覆盖工程源文件）
models/心宜剑姬.blend       可编辑的 Blender 角色工程；练习程序读取打包后的游戏格式模型
lib/nuget/                  引擎库 ReyEngine 的 NuGet 包
tools/vgmstream/            音频解码
docs/                       架构、构建、内容包、第三方许可
build.ps1                   编译 / 打包内容 / 发布
```

## 文档

- [docs/architecture.md](docs/architecture.md) — 分层、加载顺序、渲染上的坑
- [docs/build.md](docs/build.md) — 构建、出成品包、发版、干净环境验证
- [docs/content.md](docs/content.md) — 内容包怎么裁、怎么重生
- [docs/first-run.md](docs/first-run.md) — 下载版的使用说明（也会作为 README-使用说明.md 打进包里）
- [docs/third-party-notices.md](docs/third-party-notices.md) — 第三方组件与许可证
- [AGENTS.md](AGENTS.md) — 给协作者/AI 的约定与踩坑表

## 已知限制

- 只做了菲奥娜（含心宜皮肤）；换英雄需要客户端里有对应 WAD 并重新 `--pack`。
- 玩法范围是移动、普攻、QWER；商店、装备、真实伤害公式不做。技能伤害为按公开数值的近似。
- 首次加载约 10 秒、峰值内存约 4 GB（地图 200 万顶点）。
- 需要 Windows 10/11 x64 + 支持 D3D11 的显卡。

## 声明

游戏素材（`content/`、`data/` 里的内容）版权归 Riot Games，不在任何开源许可证范围内，仅供本地学习使用，
请勿分发。程序自身与第三方组件的许可证见 [docs/third-party-notices.md](docs/third-party-notices.md)。
