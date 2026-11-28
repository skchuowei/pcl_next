# 示例：代码级扩展（L1 / Mixin）

演示一个最小的 L1 扩展：用 Harmony 给启动器的 `ModMain.Hint` 打 Postfix，
每次启动器弹提示就往 `PCL\DemoMixin.log` 追加一行。

## 目录结构

```
ext-mixin-demo/
├── DemoMixin.csproj
├── Plugin.cs
├── plugin.json
└── README.md
```

安装后的包结构（扩展包内）：

```
demo.mixin/
├── plugin.json
└── lib/
    └── Demo.Mixin.dll     ← 只放自己的程序集，不要放 0Harmony.dll
```

## 构建与打包

```powershell
# 1) 编译（输出到临时目录，避免把构建产物混进仓库树）
dotnet build .\DemoMixin.csproj -c Release -o "$env:TEMP\demo-mixin\lib"

# 2) 放进包目录
$pkg = "$env:TEMP\demo-mixin\demo.mixin"
New-Item -ItemType Directory -Force "$pkg\lib" | Out-Null
Copy-Item .\plugin.json $pkg
Copy-Item "$env:TEMP\demo-mixin\lib\Demo.Mixin.dll" "$pkg\lib"

# 3) 打成 .pclnx
Compress-Archive -Path "$pkg\*" -DestinationPath "$env:TEMP\demo.mixin.pclnx" -Force
```

## 安装与验证

1. 启动器 → 设置 → 扩展 → 勾选「允许扩展执行代码（Harmony 补丁）」，在风险提示里点「确定」。
2. 点「安装扩展包…」，选择 `demo.mixin.pclnx`。
3. 列表里该扩展会带 `[代码级]` 标记，详情显示 `代码级：已加载，patch 1 个方法`。
4. 再看 `PCL\DemoMixin.log`：每次 `ModMain.Hint` 被调用都会追加一行，说明补丁真的生效。
5. 取消勾选后，补丁会被立即撤销（日志不再增长），无需重启。

## 注意

- 扩展包内**不要**带 `0Harmony.dll`：Harmony 由启动器统一提供，宿主会把对它的引用回落到自己那份，
  包内自带会被拒绝加载。
- `mixin.allow` 只是发起者自查表（用于审计与展示），不是强制白名单；真正的边界是
  「默认不加载 + 用户显式开启 + `--safe-ext` 可跳过」。
- 补丁目标用字符串（`[HarmonyPatch("PCL.ModMain", "Hint")]`），插件工程就不必引用宿主程序集。
