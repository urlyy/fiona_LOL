# AGENTS.md

给在这个仓库里干活的 AI agent / 协作者：这是什么、怎么改、哪里会踩坑。
人类读者看 [README.md](README.md) 与 [docs/](docs/)。

## 这个项目是什么

一个完全离线的英雄联盟练习程序（召唤师峡谷 Map11 + 心宜模型）：Avalonia 窗口 + 自己写的 D3D11 场景 +
按游戏原版布局绘制的 HUD。玩法只做移动、普攻、QWER。

- 语言/框架：C# 13，`net10.0-windows`，Avalonia 12，D3D11
- 引擎：ReyEngine 的 4 个**库**，以 NuGet 包形式放在 `lib/nuget/`（编辑器工程不参与）
- 数据：`content/DATA/FINAL/*.wad.client`（裁剪过的游戏数据 + 心宜模型）
- 唯一的可执行工程：`src/LocalLOLPracticeTool/`

## 命令

```powershell
.\build.ps1                              # 编译 Debug
.\build.ps1 -Pack                        # 重新裁 content/（需要本机 LOL）
.\build.ps1 -Release -SelfContained      # 成品包（exe + 原生 dll + content + data + tools），手动上传 Release
.\build.ps1 -ContentPack                   # 素材包（只有 content + 裁剪字典），留着重打包用
```

验证（不靠肉眼，**每个功能改动都要跑**）：

```powershell
# 出图 + 非零退出码表示失败
src\LocalLOLPracticeTool\bin\Debug\net10.0-windows\Fiona_LOL.exe --shot out.png --frames 14 --delay 4000

# 自走：走位 → 普攻 → QWER → 出图
...Fiona_LOL.exe --demo --shot out.png --frames 100000
```

- 出图与 `docs/screenshots/practice-ground.png`、`effects.png` 对比（允许文字/血条 ±几像素）。
- 日志 `practice-run.log` 里**不允许**出现 `missing`、`sprite not in`、`LOAD FAILED`。
- 引擎版本：`lib/nuget/*.nupkg`；改引擎需要重新 pack，并把 `ReyEngine.*` 版本号一起改。

## 目录约定

```
src/LocalLOLPracticeTool/     唯一的工程
  Program.cs                  命令行：--pack / --sync-hashes / --shot / --demo
  PracticeWindow.axaml(.cs)   窗口、加载顺序、输入、渲染循环
  Views/                      HUD（不碰 3D）
  Engine/                     所有与游戏数据打交道的代码
content/DATA/FINAL/           生成的游戏数据（生成物，勿提交）
data/hashes/practice.hashes.txt   裁剪字典（入库，运行时用）
data/hashes/merged_hashes.cache.gz  完整字典的压缩版（入库，--pack 用；解压出的 .cache 不提交）
overrides/<英雄>/             覆盖工程源文件（游戏内路径布局，约 3 MB，可提交）
lib/nuget/                    引擎包（可提交）
_packs/                       本地缓存的 .NET 运行时包（不提交）
docs/                         文档、截图、第三方许可
```

## 不变量（改代码时守住）

1. **所有 WAD 读取必须走 `AssetReader`。** `--pack` 靠它记录「程序读了什么」，绕过去 = 内容包缺文件。
   新增读取点时用 `AssetReader.Read/TryRead`，不要直接 `wad.Extract`。
2. **不要新增「读本机安装」的路径。** 数据目录只有一个来源：`PracticeConfig.ResolveGameDirectory`
   → `GameContent`，其余全从 `GameContent` 拿。
3. **`content/` 是生成物。** 要改内容就改 `ContentPacker` 的 `Extras` 或代码里的读取，然后重新 `--pack`。
4. **不许在 `practice.json` 里写本机绝对路径**（`source` 除外，它只服务 `--pack`；发布脚本会剥掉）。
5. **无人值守运行不许阻塞。** 加载失败：写日志、置 `Environment.ExitCode = 1`、关窗（见 `FailAndClose`）。
   任何 `--shot/--pack/--demo` 都必须自己退出。
6. **注释与文档**：代码注释/标识符用英文，`docs/` 与 README 用中文；提交信息用中文或英文皆可，但要说清「为什么」。
7. **不要提交**：`content/`、`data/hashes/merged_hashes.cache`（解压出来的 255 MB）、`dist/`、`bin/`、`obj/`、
   `cache/`、`_packs/`、`practice-run.log`（见 `.gitignore`）。
8. **哈希字典分两套，别混**：`--pack` 用完整字典（`merged_hashes.cache`）；运行时和发布包只用
   `practice.hashes.txt`。新增一条读取路径后要重新 `--pack`，否则新路径不在裁剪字典里。

## 踩过的坑（别重犯）

| 现象 | 根因 / 做法 |
| --- | --- |
| 画面一片黑 | `ShaderPreviewRenderer.Initialize` 没调；或没建 `ShaderPermutationIndex`（材质参数全 0） |
| 小地图只剩图标没有底图 | 底图是 Map11 的资源，`HudAtlasLoader` 的搜索列表里必须含 Map11 |
| 特效全没了（只剩 1 个系统） | VFX 闭包按 bin 的**真实路径**记录；用截断的显示名会得到错误的 chunk 哈希 |
| 打包报「文件名语法不正确」 | Riot 的多皮肤 bin 名 300+ 字符，Windows 建不出来；走 `<hash>.bin` loose 形式 |
| 打包卡在 `%TEMP%` 或 `%LOCALAPPDATA%` | 某些环境只允许写工作目录；staging 放在输出目录里，音频缓存在 exe 旁 |
| 角色全黑 / 材质丢 | 覆盖工程里的 `.tex` 必须是游戏格式（不是 PNG）；路径要与游戏内路径一致 |
| 窗口停在「加载失败」不退出 | 无人值守时用 `Program.EndHeadless`（post 到调度器再 Shutdown）；直接 `Close()` 会与 Avalonia 启动竞态，抛 NRE 并得到 0xC0000005 |
| 运行时改名/移动资源后崩 | 裁剪字典只含 `content/` 里那 741 条路径；删改 content 后必须重新 `--pack` |

## 变更前自检

- [ ] `.\build.ps1` 通过，0 error
- [ ] `--shot` 出图，与参考图无新增差异
- [ ] `--demo` 跑完 Q/E/R/W，日志无缺失资源
- [ ] 如果动了 `ContentPacker` 或读取路径：重新 `--pack` 后再验证一次
- [ ] 文档里提到的命令、文件名、体积仍然正确
