# 第三方组件

程序自身包含的第三方代码和素材，以及各自的许可证。游戏素材（`content/` 里的 WAD）版权归 Riot Games，
**不在任何开源许可证范围内**，仅供本地学习使用。

## 运行期依赖

| 组件 | 版本 | 许可证 | 用途 |
| --- | --- | --- | --- |
| [Avalonia](https://avaloniaui.net/) | 12.1.2 | MIT | 窗口、控件、2D 合成、位图编解码 |
| ReyEngine（Core / Formats / Rendering / Rendering.D3D11） | 0.5.4 | MIT | 资产解析、地图/骨骼/动画/贴图解码、D3D11 渲染 |
| [LeagueToolkit](https://github.com/KebsCS/LeagueToolkit) | 4.1.0-beta.53 | GPL-3.0 | WAD / bin / 网格等 Riot 格式的底层读取 |
| [Silk.NET](https://github.com/dotnet/Silk.NET) | 2.x | MIT | Direct3D 11 / DXGI / Assimp 绑定 |
| [SixLabors.ImageSharp](https://github.com/SixLabors/ImageSharp) | 3.1.12 | Six Labors Split License 1.0 | 海报裁切成头像 |
| [ZstdSharp](https://github.com/oleg-st/ZstdSharp) | 0.8.x | MIT | WAD chunk 的 zstd 解压 |
| [CommunityToolkit.HighPerformance](https://github.com/CommunityToolkit/dotnet) | 8.4.2 | MIT | 内存池、Span2D |
| [SharpGLTF](https://github.com/vpenades/SharpGLTF) | 1.x | MIT | glTF 相关（引擎间接依赖） |
| [BCnEncoder.NET](https://github.com/Nominom/BCnEncoder.NET) | 1.x | MIT | BCn 纹理编码 |
| [System.IO.Hashing](https://github.com/dotnet/runtime) | 10.0.11 | MIT | xxHash，WAD 路径哈希 |

ReyEngine 的包放在 `lib/nuget/`，由引擎仓库 `dotnet pack` 生成；其 MIT 许可证文本见
[`reyengine-LICENSE.txt`](reyengine-LICENSE.txt)。

## 随包分发的二进制

| 组件 | 许可证 | 用途 |
| --- | --- | --- |
| [vgmstream](https://github.com/vgmstream/vgmstream) r2168（`tools/vgmstream/`） | ISC（见 `tools/vgmstream/COPYING`） | 把 Wwise 的 `.wem` 解成 WAV 播放 |

## 字体

| 字体 | 许可证 | 用途 |
| --- | --- | --- |
| [霞鹜文楷 LXGW WenKai](https://github.com/lxgw/LxgwWenKai) | SIL Open Font License 1.1 | HUD 与伤害数字（`licenses/LXGW-WenKai/OFL.txt`） |

HUD 其余字体（`fzdhtk`、Beaufort、Spiegel 等）直接取自游戏数据，随 `content/` 分发。

## 游戏素材

`content/DATA/FINAL/*.wad.client` 中取自《英雄联盟》客户端的地图、角色、特效、音效、界面和字体，版权归 Riot Games。菲奥娜的原剑、骨架和动作也属于游戏素材。本仓库不对这些素材授权，请勿公开分发。

心宜角色的模型与贴图由项目作者提供，可编辑工程位于 [models/心宜剑姬.blend](../models/心宜剑姬.blend)，供练习程序使用的覆盖文件位于 `overrides/Fiora/`。公开的 Blender 工程只打包心宜原有角色和贴图。覆盖资源中的第三方素材沿用原有权利归属。
