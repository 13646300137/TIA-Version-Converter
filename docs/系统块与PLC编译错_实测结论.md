# PLC 编译错根因：系统块（程序资源）里的指令实例 DB —— 实测结论

> 2026-12-20 晚，V21.1 → V18 实测。全部结论来自实机命令/日志，非推测。

## 现象

目标工程（V18）编译 `PLC_1` 剩 4 条错，全部来自 `Comm`（FB，STL/SCL 文本里的 MB_SERVER 调用）：

```
Error Network 1 | Tag "MB_SERVER_DB" not defined.
Error Network 1 | The formal parameter 'DISCONNECT' is invalid.
Error Network 1 | The formal parameter 'MB_HOLD_REG' is invalid.
Error Network 1 | The formal parameter 'CONNECT' is invalid.
```

源工程升级日志（`plc.ap21_1\Logs\ConversionLog_18.0.1.0_to_21.1.0.0.xml`）里写着：
`MB_SERVER_DB`、`T_CONFIG_DB` 都是 `\PLC_1\ProgramBlocksFolder\SystemBlocksFolder\ProgramResourcesFolder\` 下的对象
—— 即「程序块 → 系统块 → 程序资源」里的**指令实例 DB**，不是用户块。

## 根因

宿主 `Host.cs` 的 `ExportBlocks(PlcBlockGroup)` 只遍历了 `group.Blocks`（用户块）和 `group.Groups`（用户组）。
Openness 里 `PlcSoftware.BlockGroup` 实际类型是 `PlcBlockSystemGroup`（继承 `PlcBlockGroup`），
系统块在它多出来的 `SystemBlockGroups`（`PlcSystemBlockGroup`，如“系统块 → 程序资源”，含 `Blocks`/`Groups`）下面。
所以 `MB_SERVER_DB`、`T_CONFIG_DB`、`MB_SERVER`、`MOVE_BLK_VARIANT` 从来没被导出 → 目标工程自然没有。

（同源还发现：`T_CONFIG_DB` 悬空引用其实也是同一个系统块缺失，而不是“源工程缺 DB”。）

## 已验证走不通的补救（都实测过）

| 尝试 | 结果 |
|---|---|
| 导出系统块（反射走 `SystemBlockGroups` → 写到 `_sys\系统块_程序资源\`，共 4 个 XML） | ✅ 导出成功（109 个对象，比原来多 4 个：MB_SERVER、MB_SERVER_DB、MOVE_BLK_VARIANT、T_CONFIG_DB） |
| 往目标工程系统块组 `PlcSystemBlockGroup.Blocks.Import(...)` 导入 | ❌ `Cannot create the 'SW.Blocks.InstanceDB' / 'SW.Blocks.FB' / 'SW.Blocks.FC' object … Error when calling method 'Create' of type 'PlcBlockComposition'`（系统块不可由 API 创建） |
| `sw.BlockGroup.Blocks.CreateInstanceDB("MB_SERVER_DB", true, 1, "MB_SERVER")` | ❌ `Block 'MB_SERVER' does not exist at the object with UID ''`（CreateInstanceDB 只接受工程内已有 FB；系统指令 FB 不在工程 Blocks 里） |
| `sw.UpdateProgram()`（V18 API 有该方法） | ❌ 不但没补出实例 DB，还把目标工程「程序资源」里已有的 `MOVE_BLK_VARIANT` 清成了 0 个块 |

另外：**不能**把系统块 XML 按普通用户块导进 `sw.BlockGroup.Blocks`（同一 `PlcBlockComposition.Import` 报错）。
结论：指令实例 DB（ProgramResources）在 Openness 里属于 TIA 自管对象，没法用 API/XML 重建。

## 本轮对源码的处理

- `Host.cs` 增加的系统块导出、`Builder.cs` 增加的 `_sys` 系统块导入通道**已回滚**（保留注释说明原因）。
  原因：系统块 XML 导不进目标工程，tiaconv 会把“4 个对象未导入”当失败并停止交付（回归）。
- `Builder.FixMissingInstanceRefs` 维持原策略：遇到悬空的 `xxx_DB` 引用 → 有同名基块就复制副本 DB，没有就剔除该段网络。
- 回滚后全量重编（77 s，自检 ok）并发布到桌面 `TIA版本转换\`（主程序 5,364 KB）。

## 后续可行方向（未做）

1. 在 TIA 界面里给 `Comm` 的 MB_SERVER 调用手动生成一次实例 DB（右键调用 → 生成实例 DB），保存后再编译 —— GUI 一次性操作，能否脚本化待测。
2. 换源：从原始 V18 工程直接转（源 `plc.ap21_1` 是 18.0.1.0 升级来的，升级日志里已有校验和修复记录）。
3. 联系/查西门子论坛：是否有 Openness 创建 ProgramResources 指令实例 DB 的官方途径（目前资料未见）。

## 引用位置

- 系统块组 API（V18）：`Siemens.Engineering.SW.Blocks.PlcBlockSystemGroup.SystemBlockGroups` → `PlcSystemBlockGroup.{Blocks,Groups,Name}`
- 导出结果路径（已清理）：`%LOCALAPPDATA%\TIAVersionConverter\work\tiaconv-*\export\sw\<设备>\_sys\系统块_程序资源\{MB_SERVER,MB_SERVER_DB,MOVE_BLK_VARIANT,T_CONFIG_DB}.xml`
- 探针：临时测试程序 `mkinst.cs`（CreateInstanceDB / UpdateProgram 实验，已清理，不随仓库发布）