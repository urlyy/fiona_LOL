# 内容包（`content/`）

## 它是什么

`content/` 是一份**裁剪过的游戏数据副本**，目录形状和游戏自己的 `Game` 目录一样：

```
content/
  manifest.json                        这次打包的来源、时间、每个 WAD 的条目数和体积
  DATA/FINAL/
    UI.wad.client                      HUD 布局、图集、字体表、指针图
    DATA.wad.client                    召唤师技能图标
    Global.wad.client                  数据/着色器定义 + 共用粒子贴图
    ShaderCache.dx11.wad.client        着色器缓存（整份复制）
    Maps/Shipping/Map11.wad.client     召唤师峡谷：mapgeo、材质、navgrid、假人、塔
    Maps/Shipping/Common.wad.client    共用音效 bank
    Champions/Fiora.wad.client         菲奥娜基础皮肤 + 心宜的替换模型
    Champions/Fiora.zh_CN.wad.client   中文语音
```

程序启动时 `practice.json` 的 `game` 指向它，`GameReferenceLibrary.FindFinalDirectory` 认
`<game>/DATA/FINAL`，之后所有读取和读本机安装完全一样。**没有第二套代码路径**，这正是能换掉安装却不改逻辑的原因。

## 怎么决定收哪些文件

不写死清单——清单一定会和代码漂移。做法是：打包时照常启动一次程序，`AssetReader.Observer`
把这次运行真正读过的每个（WAD，路径）记下来，再按原 WAD 分组重新压缩成一份新的 `.wad.client`。

只读一次碰不到的东西，用 `ContentPacker.Extras` 按前缀补上：

| WAD | 补的内容 | 原因 |
| --- | --- | --- |
| `Fiora.wad.client` | 整个 `skins/base/`、`hud/`、`data/characters/fiora/`、`sfx/characters/fiora/` | 换皮肤、播没播到的动作、没放的语音 |
| `Map11.wad.client` | 假人、塔 | 由地图摆位决定，不由角色 |
| `Global.wad.client` | `data/shaders/shaders.bin` | 材质管线读它取着色器默认值，且它走的不是 `AssetReader` |

技能特效的贴图是「放技能时才读」的，所以打包前会调 `ChampionVfx.WarmReferences()` 把所有定义引用到的
精灵、网格、骨骼、动作都解一遍——既保证包完整，也顺便把「引用了但找不到」的资源报出来。

## 重新打包

需要两样东西：一份游戏安装（原版素材）和哈希字典 `data/hashes`。仓库里不带哈希字典（第三方数据，体积也大），
第一次用先下载：

```powershell
.\Fiona_LOL.exe --sync-hashes
```

然后重新打包：

```powershell
.\build.ps1 -Pack
# 或手动：
Fiona_LOL.exe --pack content --source "C:\Riot Games\League of Legends\Game"
```

打包流程跑的是真实加载路径，所以它同时也是最严格的自检：打包前后各跑一次 `--shot`，
图一样、日志里没有新增的 missing，就说明包是完整的。

## 打完之后

`practice.json` 的 `game` 写 `content` 即可。想临时用本机安装的原版素材对比：

```json
{ "champion": "Fiora", "skin": 0, "game": "C:\\Riot Games\\League of Legends\\Game" }
```

## 裁剪字典是怎么来的

`--pack` 结束时会写 `data/hashes/practice.hashes.txt`，内容只有两部分：

1. **这次打进 `content/` 的每一条路径**（16 位十六进制，精确，一条不多一条不少）；
2. **整份 bin 名表**（8 位十六进制）。bin 名没法按需裁剪：材质、HUD 布局、特效定义都是靠哈希查名字，
   查不到就静默降级，所以宁可整份带上。

格式就是引擎支持的散装字典 `<hex> <name>` 每行一条，`data/hashes/*.txt` 会被自动合并。
实测：完整字典 255 MB → 裁剪后 38 MB；把完整字典移走后重新出图，与基线逐块比对无差异
（地图 169 张贴图、75 个特效系统、HUD 图集全部正常）。

## 换英雄 / 换皮肤

`content` 只收了菲奥娜。换英雄需要客户端里有那个英雄的 WAD，然后：

1. `practice.json` 改 `champion`、`skin`（若用覆盖工程，还要有 `overrides/<英雄>/`）。
2. `--pack` 重新打包（Extras 里的前缀是按 WAD 文件名匹配的，新英雄需要在那里补一行）。
3. HUD 的图标、模型、语音会跟着换；技能数值取自英雄自己的 bin。

## 版权

包里的内容是 Riot Games 的游戏素材，本仓库不对其授权。`docs/third-party-notices.md` 列出程序自身用到的
第三方组件；游戏素材仅供本地学习，不要分发到公开渠道。
