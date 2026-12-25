# 变更记录

> 版本顺序：最新在上。历史实测细节与原始依据见 `docs/` 与各条说明；本文件不记录任何本机客户工程路径。

## v2.0.9（2026-12-25，最终发布候选）

### 最终审查修订（发布前）

- 清理 `dist/work/` 下 14 个测试工程副本（约 170 MB 客户工程数据），发布目录只保留可执行产物。
- `.gitignore` 补齐 `dist/`、`build/`、`work/`、`*.exe`、`*.dll`、`*.log`、`*.zip`、`*.tmp`、`*.png`、`*.cache.json` 等，防止编译产物/截图/日志进入仓库。
- 移除所有旧平台硬编码路径与测试路径：
  - `BuilderPath` 只认程序目录与 `TIA_BUILDER_DIR`，不再探测旧平台目录；
  - `build.ps1` 默认发布目录改为系统桌面已知文件夹，Go 只从 `PATH`/`GOROOT`/标准安装位置查找；
  - `opennessTools` 移除旧平台工具名；
  - `plfpatch_manual_test.go` 改为必须显式提供 `PLF_PATCH_SRC`/`PLF_PATCH_TARGET`，默认跳过，源码不含本机样本路径；
  - `docs/`、`CHANGELOG.md`、源码注释中的本机绝对路径全部脱敏。
- 修复失败分支与编译校验漏判：
  - `SaveHmiSource` / `WriteHmiPlan` 失败立即中断并清理半成品输出，不再以 `ok=true` 交付残缺工程；
  - `Builder.cs` 编译服务缺失、抛异常、返回 null、读取结果失败时均写入 `State=Error, Errors=1` 和错误信息；
  - Go 侧新增 `compileDiagFailed`：`Errors>0`、`State=Error` 或空状态均判失败；编译诊断为空也判失败；
  - 转换、`tiaconv compile`、`tiaconv hmi` 均使用同一判定；转换失败时用 `failrm` 清理输出目录。
- 修复 GUI 写入器隐私与跨机健壮性：
  - `TiaGuiFix` 全屏调试截图默认关闭，仅 `--shots` 或 `TIACONV_DEBUG_SHOTS=1` 时保存；
  - 移除硬编码 `SetCursorPos(1560,880)`，改为按当前窗口尺寸计算右下角空区；
  - 「编译 → 软件（全部重建）」优先通过 UIA 按名称查找菜单项并点击；仅在 TIA 主题不向 UIA 暴露菜单项时回退到已在 V15.1–V21.1 实测的行相对偏移兜底；
  - `WaitCompileIdle` 必须观测到真实 CPU 编译活动才判成功，菜单未命中会明确失败；
  - 主界面完成提示改为“屏变量表、起始画面、运行语言均已自动完成并编译校验 0 错误”，不再误导用户点『屏转换』；
  - 后台进程 `BeginInvoke` 回调统一走 `PostUi`，窗体关闭时不再向后台线程抛异常。
- 文档与许可证：
  - README 重写为完整发布说明（功能、版本范围 V15.1–V21.1、环境、使用、CLI、构建、耗时、限制、排障、隐私）；
  - 目录结构、窗口标题（固定 `TIA 版本转换`，不显示版本号）、Basic/Smart 支持、自动写入/编译校验流程与代码对齐；
  - 新增 MIT `LICENSE`，并说明 `golang.org/x/sys` 的 BSD-3-Clause 许可。

### V18→V17 三台屏最后 1 项编译错误清零 + 起始画面/运行语言全自动写入

- 根因：TIA Openness 导入后增量编译会保留导入阶段的内部 proxy/符号关系，HMI_2（TP700）在 GUI 中执行一次
  “编译 → 软件（全部重建）”后 0 错误。`TiaGuiFix.cs` 在写入每台屏设置后自动右键设备树 → 编译 → 软件（全部重建），
  暂停 watchdog 防止菜单被收起，按 TIA 进程 CPU 活动等待编译结束并保存。
- 起始画面自动写入：起始画面是 WinForms 文本框 + 独立顶层 ObjectPicker 下拉弹窗。修复包括：
  打开下拉后暂停 watchdog；主窗临时取消 TOPMOST；鼠标移出控件区域让黄色提示框消失；
  UIA 定位 `Home(1-8)` 行，点击第一列勾选框并点击 OK 确认；校验粉红必填框消失。
- 运行语言继续自动勾选 `en-US` 并保存。
- `tiaconv compile --project` 之前固定用默认最高版本构建器，低版本校验会报
  `Siemens.Engineering.Base Version=21.0.0.0` 不匹配；改为按目标扩展名调用 `BuilderPathFor(target)`。
- 端到端实测：V18→V17 `ok=true`，3 台屏起始画面/运行语言已写入并保存，
  `PLC_1/HMI_RT_1/HMI_RT_2/HMI_RT_3 全部 0 错误`。

### 补齐 V15.1 / V16：系统库降档、SCL CASE 兼容，实测双向通过

- `rewrite.go` 的 `alignSystemLibs`：目标 V15.1 及以下时，系统库 `MB_SERVER` 从 V5.3/V5.2 降到 V5.1，
  并删除 V5.2 才引入的 `overflow_buffer`、`overflow_size_bytes`、`BytesReceived` 成员。
  依据：V15.1 `lib\Combining\content.xml` 的 MB_SERVER 最高 V5.1，V16 为 V5.2；
  实测保留 `BytesReceived` 会报 `Element 'BytesReceived' cannot be found`。
- `rewrite.go` 新增 `fixSclCaseSelectors`：目标 V15 及以下，把接口成员类型为 Byte/Word/DWord 的 `CASE` 选择器
  自动包一层 `BYTE_TO_INT`/`WORD_TO_UINT`/`DWORD_TO_UDINT`。
  依据：S7-1200 手册注明 V16 起才支持位串类型变量用于 CASE；实测 V17→V15.1 的 `Lib_Scale`
  报 `Invalid data type for CASE expression.`。
- `hmiruntime.go` 的 `FilterSysxInstanceDBs`：系统实例 DB 走独立导出通道，同样执行命名空间对齐、
  实例 DB 属性清理、CASE 兼容和系统库降档；修复 V21/V21.1→V15.1 时 `DVER:MB_SERVER:V5.3 cannot be found`。
- `Builder.cs`：HMI 设备型号固件按源版本→16.0→15.1→15.0→14.0→13.0 回退创建，PLC CPU 同型号逐档降固件；
  创建失败时输出完整 InnerException 链。
- `installs.go` / `installs_windows.go`：支持 V15.1 安装目录下划线 `Portal V15_1` 与早期
  `PublicAPI\<版本>`（无 `net48`）的 Openness 布局。
- 实测（全部 `ok=true`、`warnings=[]`、退出码 0）：
  - V17→V15.1：20 对象/1 台屏，PLC 与 HMI 编译 0 错误；
  - V16→V15.1、V17→V16、V18→V15.1、V21/V21.1→V15.1、V21/V21.1→V16：均 0 错误；
  - V15.1→V16/V17/V18/V19/V20/V21/V21.1、V16→V15.1/V17/V18/V19/V20/V21/V21.1：全部 exit=0。

### V21 / V21.1 多版本升级降级实测 + 窄项目树布局兼容

- `TiaGuiFix.cs` 项目树箭头扫描改为按树矩形左边界动态计算（`L+16..L+32`），兼容 V21 目标工程树面板
  宽度/位置变化；修复 V21.1→V21 的 `HMI_1 未能打开运行系统设置编辑器`。
- 实测全部通过（均 `编译通过：全部设备 0 错误`）：
  - 升级：V21→V21.1，生成 `V21.ap21_1`，保留全部组态；
  - V21.1→V21/V20/V19/V18/V17、V19→V18/V17、V18→V17：PLC_1 0 错，HMI 0 错。

### 基础屏（Basic/Smart）+ 屏变量/图形兼容

- 基础屏连接驱动修正：V21 源工程使用 `SMART_S7_1200_OMST`，V20/V19 的 Smart 目标只认
  `SMART_S7_1200_OMS`；`Builder.cs` 按 HMI 订货号（6AV2123…）识别基础屏并规范驱动标识。
- 屏变量绝对寻址兜底：源 Basic 屏变量表缺 `<ControllerTag>` 时，按变量名反查 PLC 变量表 / DB 成员
  （含多维 Bool 数组布局），139/139 个变量全部改写。
- 屏图形列表兼容：引用缺失图形列表的按钮自动降级为文本按钮，保留位置/事件/变量绑定。
- GUI 写入起始画面/运行语言：V20 Basic 设备树展开重试、快速双击、语言导航 y 自适应、
  起始画面红框消失校验、保存后复读确认。
- 实测：V21→V20、V21→V19、V21→V17、V21→V18 均 `ok=true`，PLC_1 与 HMI 全部 0 错误。

## v2.0.8 及更早（2026-12-19 ~ 2026-12-24）

- **v2.0.1**：启动加速——窗口秒开，18 个宿主/构建器组件释放转到后台，就绪前按钮禁用并显示准备中状态。
- **v2.0.0**：从旧平台拆为独立软件；一键构建（各版本宿主 → Go 内核 → WinForms 主程序）；
  `VERSION` 统一版本来源；主窗口标题改为固定显示 `TIA 版本转换`，不显示版本号。
- **拆分前承接能力**：V15.1–V21.1 升降版本直出整套工程 + zip；PLC 块/UDT/变量表/硬件组态；
  Comfort / Unified / Basic / Smart 屏画面迁移；转换前体检；目标版本可用性判断；
  Openness 用户组检测与授权窗自动确认；`TIA环境检查.exe`。
- **早期关键修复**：硬件接口操作模式按实际类型取枚举；悬空实例 DB 改为剔除失效网络并写日志；
  系统块（程序资源里的指令实例 DB）不可由 Openness 重建的结论存档 `docs/系统块与PLC编译错_实测结论.md`；
  屏连接无法用 Openness 构造伙伴站的结论及后续绝对寻址方案见 `docs/屏连接与屏变量_实测结论.md`。
- **v2.0.2 / v2.0.3**：屏变量绝对寻址改写与 S7 String/WString 类型对齐；PLF 二进制分析结论仅作历史记录，
  当前发布路径已改为真实 TIA GUI 写入起始画面/运行语言，不再使用离线 PLF 补丁作为交付方式。