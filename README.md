# TIA 版本转换（TIA Version Converter）

把西门子博途（TIA Portal）工程在 **V15.1 – V21.1** 之间升级、降级的 Windows 桌面工具。
全流程在本机完成：使用 Siemens Openness 导出/重建工程，再由真实 TIA Portal GUI 会话写入
屏起始画面与运行语言，最后对 PLC 与屏做编译校验，**全部设备 0 错误才交付**。

- 选一个 `.ap15_1`/`.ap15`–`.ap21_1` 工程 → 自动体检 → 选目标版本 → 转出目标版本的整套工程
- 产物是可直接双击打开的 `项目名.apXX` 工程目录，同时打一个 `.zip`，不是导入包
- 迁移 PLC 程序块、UDT、变量表、硬件组态，以及 Comfort / Unified / Basic / Smart 屏画面、
  屏连接、屏变量表和图形资源
- 屏变量表在降版时自动改写为绝对寻址并随构建补导；起始画面与运行语言自动写入并保存，
  **不需要人工点界面，也不需要 AI**
- 单文件 exe，目标电脑不需要安装 Go、Node、数据库或 Python；只需要安装对应版本的博途和 Openness

> 主窗口标题固定为 `TIA 版本转换`，不显示版本号；版本号只写入 exe 文件属性。

---

## 1. 功能特性

| 功能 | 说明 |
| --- | --- |
| 升级 / 降级 | 支持 V15.1、V16、V17、V18、V19、V20、V21、V21.1 之间升降；源版本与目标版本需安装在同一台电脑 |
| 原生升版 | 升级优先用目标版本 TIA 打开旧工程并另存，最大程度保留原工程组态 |
| 降版重建 | Openness 导出 SimaticML → 版本戳/兼容性改写 → 目标版本 Openness 重建为整套 `.apXX` |
| 工程体检 | 转换前读取索引版本、最低兼容版本、已用产品、设备清单，并判断本机可用目标 |
| PLC 迁移 | 程序块、UDT、全局/背景 DB、变量表、硬件组态、IO 系统、系统库引用降档 |
| 屏迁移 | Comfort / Unified / Basic / Smart 屏画面、模板、弹窗、连接、变量表、图形/图片资源 |
| 屏运行设置 | 自动生成计划，启动真实 TIA GUI 会话写入**起始画面**与**运行语言**并保存 |
| 自动编译校验 | GUI 写入后调用目标版本 Openness 编译 PLC 与全部屏；任何设备报错或编译异常都会使转换失败 |
| 严格失败策略 | 变量源另存失败、编译异常、编译结果为空、HMI 设置写入失败均停止交付并清理半成品 |
| 环境自检 | `TIA环境检查.exe` 检查已装博途版本、Openness 程序集、授权白名单、Openness 用户组 |
| 命令行内核 | `tiaconv.exe` 提供环境、体检、方案、转换、屏转换、编译校验、单独导出等子命令 |

### 已实测通过的版本方向（摘要）

- **降版**：V21.1→V21/V20/V19/V18/V17；V21→V20/V19/V18/V17；V19→V18/V17；V18→V17；
  V17→V16/V15.1；V18/V21/V21.1→V16/V15.1；V16→V15.1
- **升版**：V21→V21.1；V20→V21.1；V19→V20/V21；V18→V19/V20/V21；V17→V18/V19/V20/V21/V21.1；
  V15.1/V16→更高版本
- 以上组合均要求目标版本对应 Openness 已安装；实测详情和每次修复依据见 [`CHANGELOG.md`](CHANGELOG.md) 与 [`docs/`](docs/)。

---

## 2. 运行环境

| 项目 | 要求 |
| --- | --- |
| 系统 | Windows 10 / 11，64 位 |
| 博途 | **源版本 + 目标版本**都安装在同一台机器；Openness 只能操作本机安装的版本 |
| Openness | 安装博途时勾选；当前 Windows 账户需在本地组 `Siemens TIA Openness` 中（工具会检测并可代为配置） |
| 选件 | 目标版本需安装与工程匹配的 WinCC 选件（Comfort/Basic 屏需 WinCC Advanced 或 Professional；Unified 屏需 WinCC Unified） |
| 运行时 | .NET Framework 4.x（Win10/11 自带） |
| 显示环境 | 需要可交互的桌面会话；屏运行设置自动写入依赖 TIA GUI 界面，建议 100% 缩放、1920×1080 及以上分辨率 |

> 说明：转换使用「本机对应版本 Openness 导出/重建」+「真实 TIA GUI 会话写入屏运行设置」。
> 目标版本未安装时，界面上的对应档位会置灰并给出原因。

---

## 3. 快速使用

1. 双击 `TIA版本转换.exe`（首次启动会后台释放组件，窗口秒开，就绪前“开始转换”暂不可用）。
2. 在「工程文件」选择 `.apXX`，或把工程文件拖进窗口。
3. 查看「源版本」，在「目标版本」选择可用档位（升降都支持，同版本不列出）。
4. 选择输出目录（默认在源工程旁新建），点「开始转换」。
5. 转换期间**不要操作自动打开的博途窗口**：工具会自动完成变量表补导、起始画面/运行语言写入、
   PLC 与屏编译校验；全部 0 错误后才会弹出“转换完成”。
6. 完成后点「打开输出目录」，得到：

```text
<输出目录>\项目名_V18_工程\项目名\项目名.ap18
<输出目录>\项目名_V18_工程.zip
```

- 首次转换若弹出「Openness 访问」授权窗，工具会自动点「全部确定」；自动确认失败时，
  运行 `TIA环境检查.exe` 查看授权白名单与用户组状态，按提示处理。
- 若转换失败：界面会弹出完整原因；详细日志在
  `%LOCALAPPDATA%\TIAVersionConverter\gui.log`，TIA GUI 写入日志在
  `%LOCALAPPDATA%\TIAVersionConverter\guifix.log`。
- 「屏转换」按钮保留用于对既有降版输出做补导/复检；**正常转换已自动完成，无需再点**。

### 3.1 屏变量表与起始画面 / 运行语言是自动的吗？

是。降版构建阶段自动完成：

1. 导出源工程屏变量表并改写为绝对寻址；
2. 在目标工程构建时通过 `--hmitags` 自动补导屏变量表；
3. 从源工程 `PEData.plf` **只读**提取每台屏的起始画面与运行语言，生成 `屏设置计划.txt`；
4. 启动真实 TIA Portal GUI 会话，逐台屏选择起始画面、勾选运行语言并保存；
5. 执行「编译 → 软件（全部重建）」，再由目标版本 Openness 编译校验 PLC 与全部屏；
6. 所有设备 0 错误才打包交付。

全程不依赖 AI、不依赖人工点 TIA，也不使用离线 PLF 补丁冒充完成。

---

## 4. 环境检查

`TIA环境检查.exe` 是独立控制台程序，可拷到现场电脑直接双击，逐项列出：

- 已安装的博途版本与对应 Openness 程序集路径
- Openness 授权白名单登记状态
- 当前账户是否在 `Siemens TIA Openness` 组、组令牌是否生效
- 转换宿主是否存在、能否启动

用于定位“转换失败 / 转不出来”到底卡在环境哪一环。

---

## 5. 命令行内核（tiaconv.exe）

GUI 与命令行共用同一份 `internal/tia` 内核，便于脚本化和排错：

```text
tiaconv env                                   本机可用版本、Openness 是否就绪
tiaconv inspect <工程.apXX>                    工程体检（版本、结构、候选目标）
tiaconv plan <工程.apXX>                       只出方案（方向、建议版本、风险）
tiaconv convert <工程.apXX> --target V18 --out <目录> [--json]
tiaconv compile --project <工程.apXX>          只做 PLC / 屏编译校验
tiaconv tags --project <工程.apXX> --xml <屏变量源>  单独补导屏变量表
tiaconv hmi --project <目标工程.apXX> [--xml <屏变量源>]  屏转换：GUI 写运行设置 + 补导变量表 + 编译
tiaconv export --project <工程.apXX> --out <目录>      只导出 SimaticML
tiaconv version
```

退出码：`0` 成功，`2` 参数问题，`3` 转换/校验失败（编译有错误或编译未返回结果均视为失败）。

示例：

```powershell
.\tiaconv.exe inspect "D:\Projects\line\line.ap19"
.\tiaconv.exe plan "D:\Projects\line\line.ap19"
.\tiaconv.exe convert "D:\Projects\line\line.ap19" --target V17 --out "D:\Out"
.\tiaconv.exe compile --project "D:\Out\line_V17_工程\line\line.ap17"
```

---

## 6. 目录结构

```text
TIA版本转换\
  build.ps1                  一键构建（宿主 → 内核 → 主程序 → 发布）
  VERSION                    版本号唯一来源（写入 exe 属性；不写入窗口标题）
  README.md
  CHANGELOG.md               修复与实测记录
  LICENSE
  docs\                      关键问题定位与实测结论（历史依据）
  tools\                     辅助脚本
  dist\                      构建产物（不提交 Git）
  src\
    gui\                     主程序（WinForms，csc 直接编译）
      MainForm.cs            界面与转换/屏转换流程
      OpennessSetup.cs       Openness 用户组 / 授权配置
      OpennessGuard.cs       自动确认 Openness 授权窗
      AssemblyInfo.cs        程序集信息
      app.ico
    host\                    导出宿主、工程构建器、TIA GUI 写入器（.NET）
      Host.cs                打开源工程、导出 SimaticML / HMI 画面
      Builder.cs             在目标版本重建工程、导入对象、编译
      TiaGuiFix.cs           真实 TIA GUI 写入起始画面/运行语言、全部重建
      ConnDump.cs / ConnCalib.cs  连接探针（开发排错用）
      build-hosts.ps1        按本机每个 Openness 版本各编一份
    core\                    转换内核（Go，纯标准库 + x/sys）
      cmd\tiaconv            命令行内核
      cmd\tiaenv             环境检查
      internal\tia           体检、版本改写、校验、打包、宿主调度、HMI 兼容
```

---

## 7. 从源码构建

```powershell
pwsh -File build.ps1                  # 全量构建，默认发布到当前用户桌面\TIA版本转换
pwsh -File build.ps1 -Out D:\发布     # 指定发布目录
pwsh -File build.ps1 -SkipHosts       # 复用已编好的宿主
pwsh -File build.ps1 -NoPublish       # 只产出到 dist
```

依赖：

- Go 1.26+（脚本优先从 `PATH` 查找，其次 `GOROOT`、`C:\Go\bin` 等默认位置）
- .NET Framework 4 的 `csc.exe`（`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）
- 本机已安装 TIA Portal（`build-hosts.ps1` 按已装 Openness 版本 V15.1–V21.1 逐个编译宿主）
- 发布目录必须是**真实本地路径**，不要放在 junction / 符号链接 / 映射盘 / 网络盘下，
  否则 .NET 会按远程程序集加载导致 Openness 连不上博途。

测试与静态检查：

```powershell
cd src\core
$env:GOFLAGS='-mod=mod'
go test ./...
go vet ./...
```

> 手动测试 `TestManualV21Patch` 默认跳过；只有显式设置 `PLF_PATCH_SRC` 或 `PLF_PATCH_TARGET`
> 环境变量时才会执行，源码不含任何本机测试路径。

---

## 8. 性能说明

- 以实测 V18→V17（1 台 PLC + 3 台 Comfort 屏，9 画面/屏）为例：全流程约 **12 分 20 秒**
  （前 5 步约 372 s，TIA GUI 写入约 266 s，最终编译校验约 102 s）。
- 耗时主要来自真实的 TIA Openness 导入/编译与 TIA GUI 会话写入；**不能压到 1 分钟以内**，
  除非跳过真实编译校验或离线补丁（这违背“零报错、不冒充完成”的要求）。项目规模越小耗时越短。

---

## 9. 已知限制

- **目标版本必须本机已安装**，且该版本要有对应 WinCC 选件；本机缺目标版本时对应档位置灰。
- **Unified 屏**走 `Siemens.Engineering.HmiUnified`，与 Comfort 不是一套 API；两边均已实现，
  但跨代（Comfort ↔ Unified）不互转。
- 目标版本没有的控件/属性会列在转换报告里作为「降级损失」，不会静默丢弃。
- **源工程自带的悬空实例 DB 无法自动补建**：如果某条 FB 调用的实例 DB 已丢失、工程里只剩同名全局 DB，
  Openness 既不能导入 InstanceDB，也不能为系统指令 `CreateInstanceDB`；工具会剔除该失效网络并在日志中说明，
  需要保留该功能时请先在源工程补回实例 DB。
- 屏起始画面/运行语言写入依赖 TIA GUI 界面自动化：已验证环境为中文界面、100% 缩放、
  1920×1080 的可交互桌面（菜单/控件名称已做中英文兼容，但英文界面与其它缩放比例未逐一实测）；
  高 DPI 缩放、远程桌面断开/锁屏、非标准主题下可能写入失败，此时转换会明确失败并保留日志，不会当作成功交付。
- 依赖博途 Openness，无法在没装博途的电脑上运行（西门子接口限制）。
- 调试截图默认关闭；排错时可设置 `TIACONV_DEBUG_SHOTS=1` 让 `TiaGuiFix` 保存 `guifix_*.png`，
  或将 `TIA_CONV_SKIP_GUI=1` 仅用于跳过 GUI 的诊断（**不要用于正式交付**）。

---

## 10. 常见问题排查

| 现象 | 原因 / 处理 |
| --- | --- |
| 启动后提示未找到宿主或转换秒失败 | 程序放在了含中文/空格/符号链接/网络盘路径；移到纯英文本地目录再运行 |
| `Connection to TiaPortal failed` | 博途未关闭、Openness 未安装、用户不在 `Siemens TIA Openness` 组、工作目录落在中文路径或映射盘；运行 `TIA环境检查.exe` 逐项确认 |
| 提示“Openness 访问”授权窗 | 工具会自动点“全部确定”；失败时检查 `TIA环境检查.exe` 的授权白名单，或手动点一次后重试 |
| 转换完成但编译报 HMI 错误 | 查看弹窗和 `%LOCALAPPDATA%\TIAVersionConverter\guifix.log`；确认 TIA 窗口未被手动关闭/遮挡、显示缩放为 100%、目标版本 WinCC 选件已安装 |
| 屏起始画面/运行语言写入失败 | 同上；可用「屏转换」按钮对既有输出重试（它同样走真实 TIA GUI，不会用离线补丁） |
| 屏变量表仍是符号寻址报错 | 旧版本产物才会出现；最终版在构建时已自动改写绝对寻址并补导，重新用最终版转换一次 |
| 转换中途如何停止 | 界面点「停止转换」，工具会结束后台内核进程；不要手动同时操作 TIA 窗口 |

---

## 11. 隐私与合规

- 工具只在本机处理工程，不上传任何工程数据或日志到网络。
- 工作副本/日志默认放在 `%LOCALAPPDATA%\TIAVersionConverter\`、`%TEMP%` 或纯英文用户目录；
  发布包不包含任何客户工程或测试样本。
- GUI 调试截图默认关闭，仅显式设置 `TIACONV_DEBUG_SHOTS=1` 时才保存。
- 第三方组件：Go 标准库及 `golang.org/x/sys`（BSD-3-Clause）；本仓库自身采用 MIT 许可，详见 [`LICENSE`](LICENSE)。

## 12. 许可

MIT License，详见 [`LICENSE`](LICENSE)。