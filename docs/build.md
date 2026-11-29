# 构建与发布

## 需要什么

| 项 | 版本 | 说明 |
| --- | --- | --- |
| .NET SDK | 10.0 | 编译用；目标框架 `net10.0-windows` |
| Windows | 10/11 x64 | 渲染走 D3D11 |
| 英雄联盟 | 任意近期版本 | **只有生成内容包需要**（`-Pack`）；只玩不需要 |
| NuGet | nuget.org | 引擎包已放在 `lib/nuget/`，不走网络 |

## 编译

编译代码需要 .NET SDK。运行时还要准备单独打包的游戏数据（`content/`，约 273 MB）：从 Releases 下载 `*-content.zip`（`content/` 与裁剪字典），解压到仓库根目录，或者用本机英雄联盟运行 `-Pack` 自己裁。

```powershell
.\build.ps1
# 等价于
dotnet build src/LocalLOLPracticeTool/LocalLOLPracticeTool.csproj -c Debug
```

## 打包

```powershell
$version = '1.0.0'  # 对应发布标签 v1.0.0
.\build.ps1 -Pack -Source "C:\Riot Games\League of Legends\Game"   # 从本机 LOL 裁出 content/ 和裁剪字典
.\build.ps1 -Release -SelfContained -Version $version
.\build.ps1 -ContentPack -Version $version
```

构建脚本生成两个 ZIP。Blender 工程单独提供，编辑角色只需下载一个 `.blend` 文件。

| 文件 | 大小 | 给谁 |
| --- | --- | --- |
| `dist/Fiona_LOL-<版本>-win-x64-full.zip` | 解压约 500 MB | **玩家**：程序 + 素材，解压双击即玩 |
| `dist/Fiona_LOL-<版本>-content.zip` | 295 MB | **自己**：只有 `content/` + 裁剪字典，以后重打包不用再开英雄联盟 |

素材包解压到仓库根目录（得到 `content/` 和 `data/hashes/practice.hashes.txt`）后，直接
`.\build.ps1 -Release -SelfContained` 就能重新出完整包，不需要 `-Pack`、不需要游戏安装。

完整包包含：

```
dist/Fiona_LOL/                    解压后的目录（约 500 MB）
  Fiona_LOL.exe                    152 MB   自带 .NET 运行时（单文件，不解包到 %TEMP%）
  libSkiaSharp.dll 等 4 个原生 dll  23 MB   渲染/解码需要的原生库
  content/DATA/FINAL/              273 MB   地图、角色、特效、HUD、音频
  data/hashes/                      38 MB   裁剪字典（practice.hashes.txt）
  tools/vgmstream/                  10 MB   音频解码
  licenses/  practice.json  README-使用说明.md
dist/Fiona_LOL-<版本>-win-x64-full.zip       ← 上传这个给玩家
```

发布用 `PublishSingleFile`，但**不开 bundle 压缩、也不开原生库自解包**：那两项会让程序每次启动都往
`%TEMP%\.net\` 解包，在临时目录受限的机器上直接启动失败（实测报 `Error code: 5 拒绝访问`）。
不开压缩的代价是 exe 152 MB 而不是 71 MB，换来的是启动不依赖临时目录、也不慢一两秒。
`-SelfContained` 需要 .NET 运行时包（`Microsoft.NETCore.App.Runtime.win-x64`，约 38 MB）；国内网络慢可以从
华为云镜像取（实测 ~19 MB/s，nuget.org 只有 ~67 KB/s），放进 `_packs/` 再用 `--source` 指过去：

```powershell
Invoke-WebRequest "https://repo.huaweicloud.com/artifactory/api/nuget/v3/nuget-remote/microsoft.netcore.app.runtime.win-x64/10.0.15/microsoft.netcore.app.runtime.win-x64.10.0.15.nupkg" -OutFile _packs/microsoft.netcore.app.runtime.win-x64.10.0.15.nupkg
```

## 发布到 GitHub

公开仓库保存可编辑工程 [models/心宜剑姬.blend](../models/心宜剑姬.blend)。发布前先将所用贴图打包进工程（Blender 的 **File → External Data → Pack Resources**），保存，再把单个文件复制到空目录重新打开，检查角色材质与姿势。工程中引用的第三方素材按[第三方素材说明](third-party-notices.md)区分来源。

| Release 附件 | 本地来源 | 用途 |
| --- | --- | --- |
| `Fiona_LOL-<版本>-win-x64-full.zip` | `dist/` 中的同名文件 | Windows 完整包，供玩家直接运行 |
| `Fiona_LOL-<版本>-content.zip` | `dist/` 中的同名文件 | 地图等运行时资源与裁剪字典，供源码构建使用 |
| `Xinyi-Fiora.blend` | `models/心宜剑姬.blend` | 心宜的可编辑角色工程，单独下载 |

在仓库根目录执行下面两行，为模型准备英文附件名并记录三个附件的 SHA-256（`$version` 同上）。

```powershell
Copy-Item -LiteralPath 'models/心宜剑姬.blend' -Destination 'dist/Xinyi-Fiora.blend'
Get-FileHash -Algorithm SHA256 -LiteralPath "dist/Fiona_LOL-$version-win-x64-full.zip", "dist/Fiona_LOL-$version-content.zip", 'dist/Xinyi-Fiora.blend'
```

新版本在 [GitHub Releases](https://github.com/urlyy/fiona_LOL/releases) 创建草稿，标签取 `v<版本>`，目标提交选与附件对应的源码版本。按表上传三个文件，并在说明中标出各自用途。给既有版本补模型时，仅添加 `Xinyi-Fiora.blend`，保留已有的标签与 ZIP。发布后从页面下载模型，比对 SHA-256 与仓库内 `.blend` 一致。

## 自检（不靠肉眼）

```powershell
# 出一张图；退出码非 0 表示失败
Fiona_LOL.exe --shot out.png --frames 14 --delay 4000

# 程序自己走位 → 普攻 → QWER，然后出图
Fiona_LOL.exe --demo --shot out.png --frames 100000
```

判读方式：与 `docs/screenshots/practice-ground.png`、`effects.png` 对比（允许文字/血条 ±几像素），
并检查 `practice-run.log` 没有新增 `missing` / `sprite not in` / `LOAD FAILED`。

## 干净环境验证清单

1. 全新目录解压 → 双击 → 首帧出现（约 10 秒 / 7.5 秒实测）；
2. F11 / Alt+Enter 切全屏再切回；
3. 右键走位、右键假人普攻、S 停；
4. QWER 各放一次（W 靠近假人放，看格挡后反伤）；
5. 有声音（技能、语音、升级音）；
6. 关窗，`practice-run.log` 无 `LOAD FAILED`。
