# official.hotfix.mc2shell

pcl-next 官方紧急补丁扩展（L0，声明式 `hotfix.patch`），修复 **Minecraft2Shell** 漏洞在旧版 Minecraft 上的遗留。

## 影响范围

- Minecraft Java 版 `1.20.5` ～ `1.21.11`（版本清单仍使用 `org.lwjgl:lwjgl-freetype:3.3.3`，内含 FreeType 2.13.2）。
- 更早的版本（≤ 1.20.4）不使用 `lwjgl-freetype`，不受影响；26.x 版本由启动器内置的 Mojang 重发布版本覆盖。

## 修复方式

- 只替换 natives jar 里的 `windows/<arch>/org/lwjgl/freetype/freetype.dll`（及对应 `.sha1`）为 Mojang 在
  `lwjgl-freetype:3.4.3-mojang-2.15.0` 中发布的 FreeType 2.15.0 二进制；
- Java 侧继续使用 `lwjgl-freetype:3.3.3` wrapper jar（不跨 LWJGL 小版本混用 Java 类）；
- 3.4.3 native 导出的 FreeType 符号是 3.3.3 的超集（782 个导出包含 3.3.3 的全部 721 个）；
- 落地到独立坐标目录 `libraries/org/lwjgl/lwjgl-freetype/3.3.3-pclnext-2.15.0/`，**不覆盖**官方 `3.3.3/` 文件，
  其它启动器若仍用原版 jar 不受影响（也仍需它们各自修复）。

## 支持的架构

- `natives-windows`（x64）：`lib/lwjgl-freetype-3.3.3-pclnext-2.15.0-natives-windows.jar`
- `natives-windows-arm64`：`lib/lwjgl-freetype-3.3.3-pclnext-2.15.0-natives-windows-arm64.jar`

## 版本适配

- `hotfix.minNextVersionCode = 101010000`、`maxNextVersionCode = 101099999`（对应 pcl-next 2.1010.x）。
- 官方补丁索引 `extensions/official.hotfix/index.json` 里同样用 `nextMinVersionCode` / `nextMaxVersionCode`
  指定该包适用的 Next 版本区间；Next 启动时会按自身 `VersionCode` 自动选择对应版本。

## 来源与许可

- 原始 `lwjgl-freetype-3.3.3-natives-windows*.jar` 与替换用 FreeType 2.15.0 DLL 均来自 Mojang 官方库仓库
  `https://libraries.minecraft.net/`；FreeType 采用 FreeType License / GPLv2 双许可。
- 本扩展仅重新打包 natives jar，不包含额外可执行代码。