# lib/nuget

这里放的是本程序唯一依赖的引擎库，来自 ReyEngine 仓库，`dotnet pack` 出来的 4 个包：

- `ReyEngine.Core`      资产解析、WAD、哈希字典
- `ReyEngine.Formats`   地图/骨骼/动画/贴图/bin 解码
- `ReyEngine.Rendering` 渲染抽象
- `ReyEngine.Rendering.D3D11` D3D11 实现

**只打包了引擎库，编辑器工程（ReyEngine.App）不参与，也不在依赖里。**

`NuGet.Config` 把本目录注册成 `local` 源，所以编译不需要引擎仓库的 checkout，也不需要联网拉引擎。

## 升级

```powershell
# 在引擎仓库里
dotnet pack src/ReyEngine.Core/ReyEngine.Core.csproj -c Release -o <本目录>
# ... 另外三个工程同理
# 然后把 LocalLOLPracticeTool.csproj 里的 Version 一起改掉
```

引擎许可证：MIT，文本见 `docs/reyengine-LICENSE.txt`。
