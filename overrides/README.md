# overrides

`overrides/<英雄>/` 是覆盖工程：里面的文件按**游戏内路径**摆放，加载时同名替换 `content` 里的原始资源。

当前的 `Fiora/`：

```
assets/characters/fiora/skins/base/fiora.skn          替换网格（心宜的模型）
assets/characters/fiora/skins/base/fiora_base_tx_cm.tex  替换贴图
assets/characters/fiora/skins/base/fioraloadscreen.tex   载入图
```

`practice.json` 的 `project` 指向本目录；不填则完全用 `content/` 里已经打好的模型（内容包打包时会把这里贴进去，
所以两种方式看到的是同一个模型）。

改完覆盖工程后重新打包：

```powershell
.\build.ps1 -Pack
```
