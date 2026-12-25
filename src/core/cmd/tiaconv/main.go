// tiaconv 是 TIA Version Converter 的独立命令行版，也是"以后拆成独立小软件"的接口样板。
//
// 它只依赖 internal/tia（纯标准库实现），不引入平台、数据库、gin；
// 输出与平台接口同一套 JSON 字段，所以前端、报告、脚本都不用改。
//
// 用法：
//
//	tiaconv env
//	tiaconv inspect "D:\项目\项目.ap21"
//	tiaconv convert "D:\项目\项目.ap21" --target V20 --out "D:\输出"
//	tiaconv convert ... --queue <共享队列目录> --task <常驻宿主计划任务名>
//	tiaconv version
//
// 退出码：0 成功；2 参数问题；3 转换失败。
package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"time"

	"tiaconv/internal/tia"
)

const version = "2.0.9"

var interactive bool

func main() {
	if len(os.Args) < 2 {
		usage()
		os.Exit(2)
	}
	arg := os.Args[1]
	// 独立 GUI / 脚本可以用 --host 指定转换宿主，env / plan / inspect 都认这个参数；
	// 不给就仍按 exe 同目录推断，命令行老用法不变。
	if h := hostFromArgs(os.Args[2:]); h != "" {
		tia.SetHostHint(h)
	}
	switch arg {
	case "env":
		printJSON(tia.RuntimeEnv())
	case "inspect":
		if len(os.Args) < 3 {
			fail(2, "用法：tiaconv inspect <工程文件.apXX>")
		}
		d, err := tia.Inspect(os.Args[2])
		if err != nil {
			fail(exitOf(err), err.Error())
		}
		printJSON(d)
	case "plan":
		if len(os.Args) < 3 {
			fail(2, "用法：tiaconv plan <工程文件.apXX>")
		}
		runPlan(os.Args[2])
	case "convert":
		runConvert(os.Args[2:])
	case "tags":
		runTags(os.Args[2:])
	case "hmi":
		runHmi(os.Args[2:])
	case "compile":
		runCompileOnly(os.Args[2:])
	case "export":
		runExportOnly(os.Args[2:])
	case "version":
		printJSON(map[string]any{"ok": true, "name": "TIA Version Converter", "version": version, "targets": tia.Targets()})
	default:
		// 拖到 exe 上时 Windows 会把工程路径作为第一个参数传进来，直接进交互转换
		if isProjectPath(arg) {
			runInteractive(arg)
			runCleanups()
			return
		}
		usage()
		os.Exit(2)
	}
	runCleanups()
}

func isProjectPath(p string) bool {
	return filepath.Ext(strings.Trim(p, `"`)) != "" &&
		strings.HasPrefix(strings.ToLower(filepath.Ext(p)), ".ap")
}

// hostFromArgs 从参数里取 --host <路径> 或 --host=<路径>
func hostFromArgs(argv []string) string {
	for i := 0; i < len(argv); i++ {
		a := argv[i]
		if a == "--host" && i+1 < len(argv) {
			return strings.Trim(strings.TrimSpace(argv[i+1]), `"`)
		}
		if strings.HasPrefix(a, "--host=") {
			return strings.Trim(strings.TrimSpace(strings.TrimPrefix(a, "--host=")), `"`)
		}
	}
	return ""
}

// runInteractive 拖拽入口：检查工程 → 让用户选目标版本和输出目录 → 转换。
func runInteractive(src string) {
	interactive = true
	defer pause()
	src = strings.Trim(strings.TrimSpace(src), `"`)
	ins, err := tia.Inspect(src)
	if err != nil {
		fail(exitOf(err), err.Error())
	}
	fmt.Printf("工程：%s\n源版本：%s\n", ins.Name, ins.SourceVersion)
	if len(ins.Blockers) > 0 {
		fail(3, ins.Blockers[0])
	}
	var avail []string
	for _, o := range ins.TargetOptions {
		if o.Ready {
			mark := "可转"
			if o.Remote {
				mark = "节点可转"
			}
			name := o.Label
			if name == "" {
				name = o.Version
			}
			fmt.Printf("  %-6s %s\n", name, mark)
			avail = append(avail, o.Version)
		}
	}
	if len(avail) == 0 {
		fail(3, "本机没有可用于 "+ins.SourceVersion+" 的目标版本，请先安装对应博途")
	}
	def := ""
	if rec := tia.Recommend(ins.TargetOptions); rec != nil && rec.Ready {
		def = rec.Version
	}
	if def == "" {
		def = avail[len(avail)-1]
	}
	fmt.Printf("\n目标版本 [%s]：", def)
	line, _ := bufio.NewReader(os.Stdin).ReadString('\n')
	target := strings.ToUpper(strings.TrimSpace(line))
	if target == "" {
		target = def
	}
	// 用户可能照着显示名敲 V21.1，按「大版本.次版本」规范成 V21 / V21.1 再匹配
	target = tia.CanonicalTarget(target)
	valid := false
	for _, v := range avail {
		if v == target {
			valid = true
		}
	}
	if !valid {
		fail(2, "目标版本不在可用列表："+target)
	}
	out := filepath.Dir(src)
	fmt.Printf("输出目录 [%s]：", out)
	line, _ = bufio.NewReader(os.Stdin).ReadString('\n')
	if v := strings.Trim(strings.TrimSpace(line), `"`); v != "" {
		out = v
	}
	runConvert([]string{src, "--target", target, "--out", out})
}

// runPlan 只出方案不执行：版本选项、方向、建议目标、风险。
// 独立版用它渲染"选目标版本"，平台用它做转换前预检。
func runPlan(path string) {
	d, err := tia.Inspect(path)
	if err != nil {
		fail(exitOf(err), err.Error())
	}
	env := tia.RuntimeEnv()
	body := map[string]any{
		"ok":            len(d.Blockers) == 0,
		"project":       d.Path,
		"name":          d.Name,
		"sourceVersion": d.SourceVersion,
		"extVersion":    d.ExtVersion,
		"targetOptions": d.TargetOptions,
		"supported":     tia.Targets(),
		"installed":     env.Installed,
		"hostOk":        env.HostOK,
		"warnings":      d.Warnings,
		"blockers":      d.Blockers,
	}
	if rec := tia.Recommend(d.TargetOptions); rec != nil {
		body["recommended"] = rec.Version
		body["direction"] = rec.Direction
	}
	printJSON(body)
}

// runConvert 转换主流程：复制 → 导出 → 改版本 → 校验 → 打包
func runConvert(args []string) {
	// 手写参数解析：工程路径放在选项前后都能用（flag 包遇到第一个位置参数就停止解析，
	// 而用户习惯先写路径，这里不能照抄标准库的行为）。
	opts := map[string]string{"task": "TIAVersionConverterHost"}
	bools := map[string]bool{}
	var rest []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		if !strings.HasPrefix(a, "--") {
			rest = append(rest, a)
			continue
		}
		key := strings.TrimPrefix(a, "--")
		switch key {
		case "keep", "json":
			bools[key] = true
			continue
		}
		if i+1 >= len(args) {
			fail(2, "选项 --"+key+" 缺少值")
		}
		opts[key] = args[i+1]
		i++
	}
	// --request 用一份 JSON 作业单代替命令行参数：独立版以后就按这个结构提交任务
	if req := opts["request"]; req != "" {
		raw, err := os.ReadFile(req)
		if err != nil {
			fail(2, "读作业单失败："+err.Error())
		}
		var r struct {
			Project string `json:"project"`
			Target  string `json:"target"`
			OutDir  string `json:"outDir"`
			Host    string `json:"host"`
			Queue   string `json:"queue"`
			Task    string `json:"task"`
		}
		if err := json.Unmarshal(raw, &r); err != nil {
			fail(2, "作业单不是合法 JSON："+err.Error())
		}
		if len(rest) == 0 && r.Project != "" {
			rest = append(rest, r.Project)
		}
		for k, v := range map[string]string{"target": r.Target, "out": r.OutDir, "host": r.Host, "queue": r.Queue, "task": r.Task} {
			if opts[k] == "" && v != "" {
				opts[k] = v
			}
		}
	}
	// 界面可能直接把显示名传进来，统一规范成 V21 / V21.1（两者后缀不同，不能合并）
	target := tia.CanonicalTarget(opts["target"])
	out := opts["out"]
	host := opts["host"]
	queue := opts["queue"]
	task := opts["task"]
	keep := bools["keep"]
	jsonOut := bools["json"]
	if len(rest) < 1 {
		fail(2, "用法：tiaconv convert <工程文件.apXX> --target V20")
	}
	src := rest[0]
	if target == "" {
		fail(2, "--target 必填，例如 --target V20")
	}

	logf := func(format string, a ...any) {
		if !jsonOut {
			fmt.Printf(format+"\n", a...)
		} else {
			fmt.Fprintf(os.Stderr, format+"\n", a...)
		}
	}

	ins, err := tia.Inspect(src)
	if err != nil {
		fail(exitOf(err), err.Error())
	}
	if len(ins.Blockers) > 0 {
		fail(3, ins.Blockers[0])
	}
	okTarget := false
	for _, t := range ins.Targets {
		if t == target {
			okTarget = true
		}
	}
	if !okTarget {
		fail(2, fmt.Sprintf("目标版本 %s 不可用：源版本 %s，可选 %v（升版、降版都支持，同版本不列）", target, ins.SourceVersion, ins.Targets))
	}
	if host == "" {
		host = tia.FindHost()
	}
	if host == "" {
		fail(3, "未找到 TIAVersionHost.exe，请用 --host 指定")
	}
	// 整套工程必须由目标版本 Openness 重建，本机没装这个版本就没法交付工程。
	// V21 与 V21.1 各算一个版本：装了 V21.1 也不能拿它顶 V21。
	if tia.InstalledAPI(target) == "" {
		fail(3, "本机没有安装 TIA Portal "+target+"，无法用它重建工程；请先装好该版本再转")
	}

	workDir, err := newWorkDir()
	if err != nil {
		fail(3, "创建临时目录失败："+err.Error())
	}
	// fail() 走 os.Exit，defer 不会执行，所以临时目录挂在退出清理里登记，
	// 否则每次失败都会在 %TEMP% 留下几个 GB 的工程副本。
	if !keep {
		onExitCleanup(func() { os.RemoveAll(workDir) })
	}
	logf("[1/6] 复制工程副本 → %s", workDir)
	projectName := trimExt(filepath.Base(src))
	copyDir := filepath.Join(workDir, "src", projectName)
	if err := tia.CopyTree(filepath.Dir(src), copyDir); err != nil {
		fail(3, "复制工程失败："+err.Error())
	}
	apCopy := filepath.Join(copyDir, filepath.Base(src))

	// 升版快速通道：目标版本直接打开旧工程并另存，保留全部硬件组态和对象，
	// 比“导出 XML→改版本→重建”快很多，也不会因为导入器不支持的块而丢对象。
	if tia.NeedsPromote(ins.SourceVersion, target) {
		outDirTarget := safeOutDir(out, src)
		if outDirTarget == "" {
			outDirTarget = filepath.Dir(filepath.Dir(src))
		}
		if err := os.MkdirAll(outDirTarget, 0o755); err != nil {
			fail(3, "输出目录不可用："+err.Error())
		}
		container := targetContainer(outDirTarget, projectName, target)
		logf("[2/3] 用 %s 打开旧工程并升级（保留原组态，不做 XML 重建）", target)
		pr, outText, err := (tia.DirectPromoter{Path: tia.BuilderPathFor(target, host), Timeout: 45 * time.Minute}).
			Promote(target, filepath.Join(container, projectName), projectName, apCopy)
		if err != nil {
			// 升版必须走“用目标版本打开旧工程再另存”。绝不能退化成对象重建：
			// 重建只搬程序块/类型/变量表，硬件组态、HMI、工艺对象全丢，
			// 用户拿到的就是一套缺东西的工程，比直接报错还糟。
			// 宿主返回的是翻译好的中文原因，直接用；整段 JSON 只进调试日志。
			why := err.Error()
			if e := tia.HostErrorText(outText); e != "" {
				why = e
			}
			logf("宿主明细：%s", strings.TrimSpace(outText))
			failrm(3, why, container)
		} else {
			logf("[3/3] 校验生成工程")
			pr.Project = tia.CanonicalizeProjectFile(pr.Project, target)
			chk, err := tia.Inspect(pr.Project)
			if err != nil {
				failrm(3, "生成工程无法读取："+err.Error(), container)
			}
			// 生成的后缀必须和目标版本一致：V21.1 就是 .ap21_1，不能被写成 .ap21
			if tia.VersionValue(chk.ExtVersion) != tia.VersionValue(target) {
				failrm(3, "生成工程是 "+chk.ExtVersion+" 后缀，不是 "+tia.TargetExt(target)+"（目标 "+target+"）", container)
			}
			if len(chk.Blockers) > 0 {
				failrm(3, "生成工程结构校验未通过："+chk.Blockers[0], container)
			}
			// 博途另存会把源工程文件夹里的空壳目录一起带过来，交付前清掉
			tia.PruneEmptyDirs(filepath.Dir(pr.Project))
			report := &tia.Report{Project: projectName, SourceVersion: ins.SourceVersion, TargetVersion: target,
				Warnings: chk.Warnings, Risks: []tia.Risk{}, Checks: []tia.Check{}}
			report.ElapsedMs = time.Since(started).Milliseconds()
			pkg := container + ".zip"
			size, zerr := tia.ZipDir(pkg, container)
			if zerr != nil {
				// 打包失败不影响工程本身，别把不存在的压缩包写进结果
				pkg = ""
				size = 0
			}
			printJSON(map[string]any{
				"ok": true, "project": pr.Project, "dir": container, "package": pkg,
				"sizeMb": float64(size) / 1024 / 1024, "blocks": pr.Blocks,
				"sourceVersion": ins.SourceVersion, "targetVersion": target,
				"direction": "up", "fast": true, "engine": "tiaconv " + version, "report": report,
			})
			return
		}
	}

	outDir := filepath.Join(workDir, "export")

	logf("[2/6] Openness 导出（首次会弹授权窗，界面会自动确认；博途启动约 1–3 分钟）")
	var exp tia.Exporter
	srcAPI := tia.InstalledAPI(ins.SourceVersion)
	if srcAPI == "" {
		srcAPI = tia.HighestAPI()
	}
	if queue != "" {
		exp = tia.QueueExporter{QueueDir: queue, TaskName: task}
	} else {
		// 导出优先用源工程自己那个版本的 Openness：用更高版本的产品去开旧工程，
		// 博途会报“发生兼容性错误”（本机最高版本和源版本不一致时最常见）。
		exp = tia.DirectExporter{HostPath: host, APIDir: srcAPI}
	}
	man, raw, err := exp.Export(apCopy, outDir)
	if err != nil {
		fail(3, err.Error())
	}
	logf("      导出 %d 个对象，设备 %d 个", len(man.Files), len(man.Devices))
	// 中文文件名经宿主 stdout 走一圈可能变成乱码，先按磁盘实际文件校正，再落清单
	manifestRaw := raw
	if fixedFiles, n := tia.RepairPaths(outDir, man.Files); n > 0 {
		man.Files = fixedFiles
		logf("      修正 %d 个文件名（编码不一致）", n)
		if patched, perr := tia.PatchManifest(raw, man.Files); perr == nil {
			manifestRaw = patched
		}
	}
	if err := os.WriteFile(filepath.Join(outDir, "manifest.json"), []byte(manifestRaw), 0o644); err != nil {
		fail(3, "写导出清单失败："+err.Error())
	}

	srcVer := man.TIAVersion
	if srcVer == "" {
		srcVer = ins.SourceVersion
	}

	// [3.0] 降版：先把源工程「程序资源」里的系统实例 DB（MB_SERVER_DB / T_CONFIG_DB 等）
	// 导出并改版本放到 outDir\sysx，构建时随工程导入。目标版本库不会自动生成它们，
	// 不导会导致 PLC 编译报“无法解析 MB_SERVER”一类错误（已实测：导入后 V21 编译错误 4→0）。
	if tia.Direction(srcVer, target) == "down" {
		sysxTmp, _ := os.MkdirTemp("", "tiaconv-sysx-")
		sysxOut := filepath.Join(outDir, "sysx")
		_ = os.RemoveAll(sysxOut)
		sr, _, serr := tia.DirectBuilder{Path: tia.BuilderPathFor(srcVer, host), APIDir: srcAPI}.ExportSysx(srcVer, apCopy, sysxTmp, 15*time.Minute)
		if serr != nil {
			logf("      导出系统实例 DB 跳过：%v", serr)
		} else if n, ferr := tia.FilterSysxInstanceDBs(sysxTmp, sysxOut, target); ferr != nil {
			logf("      过滤系统实例 DB 失败：%v", ferr)
		} else if n > 0 {
			logf("      系统实例 DB：%d 个（%s）", n, strings.Join(sr.Blocks, "、"))
		}
		_ = os.RemoveAll(sysxTmp)
	}

	report := &tia.Report{
		Project: projectName, SourceVersion: srcVer, TargetVersion: target,
		DeviceCount: len(man.Devices), Warnings: man.Warnings, Risks: []tia.Risk{}, Checks: []tia.Check{},
	}
	for _, d := range man.Devices {
		report.BlockCount += d.Blocks
		report.TypeCount += d.Types
		report.TagTableCount += d.TagTables
	}

	// 输出位置 & 屏信息先算出来：屏变量改写、屏变量源另存、构建都要用
	outDirTarget := safeOutDir(out, src)
	if outDirTarget == "" {
		outDirTarget = filepath.Dir(filepath.Dir(src))
	}
	container := targetContainer(outDirTarget, projectName, target)
	hmiSrc := tia.HmiSourceDir(container)
	// 降版且工程里有屏：构建阶段先不导原变量表。
	// 屏连接此刻只是"非集成连接"（Openness 造不出带伙伴的连接），变量表按符号寻址必然
	// 报 The controller tag X was not found. 并把 Portal 拖到 dispose，连工程都存不下来。
	// 所以构建时跳过（--no-tags），变量表在下面改写成绝对寻址版本，构建后另存到屏变量源，
	// 由界面上的『屏转换』按钮（tiaconv hmi）补导 + 编译。
	// manifest 里屏的 kind 是 "comfort" / "unified"，不是 "hmi"，这里各种写法都认
	hmiDevices := 0
	for _, d := range man.Devices {
		kl := strings.ToLower(d.Kind)
		if strings.Contains(kl, "hmi") || strings.Contains(kl, "comfort") || strings.Contains(kl, "unified") || strings.Contains(kl, "wincc") {
			hmiDevices++
		}
	}
	degrade := tia.Direction(srcVer, target) == "down"
	skipTags := degrade && hmiDevices > 0 && os.Getenv("TIA_BIND") != "off"

	logf("[3/6] 改写版本标记到 %s", target)
	rw, err := tia.Rewrite(outDir, man.Files, target)
	if err != nil {
		fail(3, "重写版本标记失败："+err.Error())
	}
	report.Rewritten, report.ChangedFiles = rw.Rewritten, rw.ChangedFiles
	report.Risks = rw.Risks
	report.StampsBefore, report.StampsAfter = rw.StampsBefore, rw.StampsAfter
	report.SchemaVersion = rw.Schemas
	logf("      版本戳 %s → %s，改写 %d 处 / %d 个文件", tia.StampsText(rw.StampsBefore), tia.StampsText(rw.StampsAfter), rw.Rewritten, rw.ChangedFiles)
	// V17 不认识 V19/V21 块 XML 里的 <Namespace /> 属性，导入会报 "The 'Namespace' attribute ... is not supported"
	// 并连带实例 DB 报 Block does not exist；目标 V17 及更早版本在重建前统一清理。
	if n, cerr := tia.StripUnsupportedBlockAttrs(outDir, target); cerr != nil {
		fail(3, "清理块 XML 不兼容属性失败："+cerr.Error())
	} else if n > 0 {
		logf("      %s 兼容：清理 %d 个块 XML 中的 <Namespace /> 属性", target, n)
	}

	// [3.5] 屏变量表绝对寻址改写：降版目标工程的屏连接没有伙伴站，符号寻址导入必报
	// "The controller tag X was not found."。把符号引用解析成绝对地址（I/O 点 / DB 偏移），
	// 被引用的优化 DB（如 DB_Set）顺手切成标准访问（否则没有绝对地址可算）。
	if skipTags {
		hrw, herr := tia.RewriteHmiTags(outDir)
		if herr != nil {
			logf("      屏变量绝对寻址改写失败：%v", herr)
			report.Warnings = append(report.Warnings, "屏变量改写失败："+herr.Error())
		} else {
			logf("      屏变量绝对寻址：%d 台屏 / %d 个变量，改写 %d 个，移除 %d 个", hrw.Devices, hrw.Total, hrw.Rewritten, len(hrw.Removed))
			for _, n := range hrw.DBSwitched {
				logf("      DB 布局：%s", n)
			}
			for i, n := range hrw.Unresolved {
				if i >= 12 {
					logf("      …还有 %d 条未解析", len(hrw.Unresolved)-i)
					break
				}
				logf("      未解析：%s", n)
			}
			if len(hrw.Removed) > 0 {
				report.Warnings = append(report.Warnings, fmt.Sprintf("屏变量表里有 %d 个变量解析不了已移除（详见日志）", len(hrw.Removed)))
			}
		}
		// 绝对寻址改写之后再做最后一道清洗：绝不把 ControllerTag/符号寻址的变量表交给 V17，
		// 否则 Hmi.Tag.TagTable.Import 抛 NonRecoverableException 会直接销毁整个工程对象。
		san, serr := tia.SanitizeHmiTags(outDir, outDir)
		if serr != nil {
			fail(3, serr.Error())
		}
		logf("      屏变量导入前清洗：%d 个文件 / %d 个变量，补解析 %d 条，删控制符号引用 %d 条，整条移除 %d 条", san.Files, san.Tags, san.Resolved, san.Stripped, san.Dropped)
		for _, n := range san.Sample {
			logf("      已移除变量：%s", n)
		}
		if san.Dropped > 0 {
			report.Warnings = append(report.Warnings, fmt.Sprintf("屏变量表导入前清洗移除 %d 个仍有符号引用的变量", san.Dropped))
		}
		// 图形列表导出会崩博途，导出侧一直跳过；把引用了缺失图形列表的按钮降级为文本按钮，消除编译报错
		if gn, gerr := tia.FixMissingHmiGraphicLists(outDir); gerr != nil {
			logf("      屏图形列表兼容处理失败：%v", gerr)
			report.Warnings = append(report.Warnings, "屏图形列表兼容处理失败："+gerr.Error())
		} else if gn > 0 {
			logf("      屏图形列表兼容：%d 个引用缺失图形列表的按钮已降级为文本按钮", gn)
		}
	}

	logf("[4/6] 校验")
	vr, err := tia.Verify(outDir, man.Files, target)
	if err != nil {
		fail(3, "校验失败："+err.Error())
	}
	report.Checks = vr.Checks
	report.Files = vr.Files
	report.FileCount = len(vr.Files)
	for _, c := range vr.Checks {
		mark := "通过"
		if !c.OK {
			mark = "未通过"
		}
		logf("      [%s] %s（%s）", mark, c.Name, c.Detail)
		if !c.OK {
			fail(3, "校验未通过："+c.Name+"，已停止打包")
		}
	}

	// V17/V18 Openness 枚举不到 NetPro 层 HMI 连接：从标签表连接名 + manifest 屏 IP 补最小连接清单，
	// 否则构建器建不出连接，Hmi.Tag.TagTable.Import 会报 Connection_xxx not found 并拖垮整个工程。
	if skipTags && hmiDevices > 0 {
		n, miss, serr := tia.SyncTagConnections(outDir, []byte(manifestRaw))
		if serr != nil {
			logf("      屏连接清单补全失败：%v", serr)
			report.Warnings = append(report.Warnings, "屏连接清单补全失败："+serr.Error())
		} else if n > 0 {
			logf("      屏连接清单补全：%d 台屏（Openness 未返回连接，改从标签表连接名+屏 IP 生成 connections.txt）", n)
		}
		if len(miss) > 0 {
			logf("      屏连接清单缺少屏 IP：%s", strings.Join(miss, "、"))
			report.Warnings = append(report.Warnings, "屏连接清单缺少屏 IP："+strings.Join(miss, "、"))
		}
	}
	logf("[5/6] 用 %s 重建成整套工程", target)
	if err := os.MkdirAll(outDirTarget, 0o755); err != nil {
		fail(3, "输出目录不可用："+err.Error())
	}
	// 构建阶段要顺带导入屏变量表（--hmitags）和读取屏设置计划，所以屏变量源要在构建前先另存。
	hmiSourceSaved := ""
	hmiPlanCount := 0
	if skipTags {
		if serr := tia.SaveHmiSource(outDir, hmiSrc); serr != nil {
			failrm(3, "屏变量源另存失败："+serr.Error(), container)
		} else {
			hmiSourceSaved = hmiSrc
			if s2, e2 := tia.SanitizeHmiTags(hmiSrc, outDir); e2 != nil {
				failrm(3, e2.Error(), container)
			} else if s2.Dropped > 0 || s2.Stripped > 0 || s2.Resolved > 0 {
				logf("      屏变量源二次清洗：补解析 %d 条，删控制符号引用 %d 条，整条移除 %d 条", s2.Resolved, s2.Stripped, s2.Dropped)
			}
			plan := tia.BuildHmiPlan(src, []byte(manifestRaw), outDir)
			p, perr := tia.WriteHmiPlan(hmiSrc, plan, tia.PlcDeviceCount([]byte(manifestRaw)))
			if perr != nil {
				failrm(3, "屏设置计划写入失败："+perr.Error(), container)
			}
			if p != "" {
				hmiPlanCount = len(plan)
			}
			logf("      含 %d 台屏：变量源已另存，构建时自动补导；屏设置计划 %d 台 → %s", hmiDevices, len(plan), hmiSrc)
		}
	}
	br, _, err := tia.DirectBuilder{Path: tia.BuilderPathFor(target, host), Timeout: 60 * time.Minute, SkipTags: skipTags, HmiTagSrc: hmiSourceSaved}.
		Build(target, container, projectName, outDir, filepath.Join(outDir, "manifest.json"))
	if err != nil {
		failrm(3, err.Error(), container)
	}
	if len(br.Failed) > 0 {
		for _, f := range br.Failed {
			report.Warnings = append(report.Warnings, "未导入："+f)
		}
		failrm(3, fmt.Sprintf("重建有 %d 个对象未导入，已停止交付：%s", len(br.Failed), strings.Join(br.Failed, "；")), container)
	}
	// 清单里有对象却一个都没导进来，说明导出清单与工程对不上，这种空工程不能当交付。
	// 纯硬件工程本来就没有程序对象，--target 环节共导出 0 个文件时不能按失败处理。
	if br.Blocks == 0 && len(man.Files) > 0 {
		failrm(3, "重建后没有任何对象导入，已停止交付（导出清单与工程不匹配）", container)
	}
	logf("      工程：%s（%d 个对象）", br.Project, br.Blocks)

	// [5.5/6] 用真实 TIA GUI 会话写入起始画面与运行系统语言（不碰 PLF 离线补丁）。
	// 屏变量已在构建时用 --hmitags 自动补导，这里再把运行设置落到目标工程并编译校验。
	guiRuntimeDone := false
	if skipTags && hmiSourceSaved != "" {
		planPath := filepath.Join(hmiSourceSaved, "屏设置计划.txt")
		if _, sterr := os.Stat(planPath); sterr == nil {
			if os.Getenv("TIA_CONV_SKIP_GUI") == "" {
				logf("[5.5/6] 用 TIA GUI 写入屏运行设置（起始画面 / 运行语言，博途窗口会短暂打开，请勿操作）")
				if gerr := applyGuiRuntimeSettings(target, br.Project, planPath, host, logf); gerr != nil {
					failrm(3, "屏运行设置写入失败："+gerr.Error()+"。可在界面点『屏转换』重试", container)
				}
				guiRuntimeDone = true
			} else {
				logf("[5.5/6] 跳过 GUI 写入（诊断开关 TIA_CONV_SKIP_GUI）")
			}
			logf("[5.8/6] 编译校验（PLC 与屏）")
			cr, cout, cerr := (tia.DirectBuilder{Path: tia.BuilderPathFor(target, host)}).
				CompileProject(target, br.Project, 25*time.Minute)
			if cerr != nil {
				why := cerr.Error()
				if e := tia.HostErrorText(cout); e != "" {
					why = e
				}
				failrm(3, "编译校验失败："+why, container)
			}
			if len(cr.Compile) == 0 {
				failrm(3, "编译校验没有返回任何设备编译结果，已停止交付", container)
			}
			bad := 0
			for _, c := range cr.Compile {
				logf("      %s [%s] %s 错误 %d 警告 %d", c.Name, c.Kind, c.State, c.Errors, c.Warnings)
				if compileDiagFailed(c) {
					bad++
					for i, m := range c.Messages {
						if i >= 12 {
							break
						}
						logf("        %s", strings.TrimSpace(m))
					}
				}
			}
			if bad > 0 {
				failrm(3, fmt.Sprintf("编译校验仍有 %d 个设备存在错误，请查看上面的错误信息", bad), container)
			}
			logf("      编译通过：全部设备 0 错误")
		}
	}

	tia.PruneEmptyDirs(container)

	// [6/6] 屏变量源已在构建前另存；构建里通过 --hmitags 自动补导并编译。
	if skipTags && hmiSourceSaved != "" {
		logf("[6/6] 屏变量表：构建时已自动补导 → %s", hmiSourceSaved)
		if hmiPlanCount > 0 {
			if guiRuntimeDone {
				logf("      起始画面/运行语言：已自动写入并保存，编译校验全部设备 0 错误")
			} else {
				logf("      起始画面/运行语言：本次未执行 GUI 写入（诊断开关 TIA_CONV_SKIP_GUI）")
			}
		}
	}

	pkg := container + ".zip"
	size, zerr := tia.ZipDir(pkg, container)
	if zerr != nil {
		pkg = ""
		size = 0
	}
	report.ElapsedMs = time.Since(started).Milliseconds()

	printJSON(map[string]any{
		"ok":            true,
		"project":       br.Project,
		"dir":           container,
		"package":       pkg,
		"sizeMb":        float64(size) / 1024 / 1024,
		"blocks":        br.Blocks,
		"hmiDevices":    hmiDevices,
		"hmiSource":     hmiSourceSaved,
		"guiRuntime":    guiRuntimeDone,
		"sourceVersion": srcVer,
		"targetVersion": target,
		"direction":     tia.Direction(srcVer, target),
		"engine":        "tiaconv " + version,
		"report":        report,
	})
}

var started = time.Now()

// runTags 单独补导屏变量表：tiaconv tags --project <目标工程.apXX> --xml <导出目录> --target V20
// 前置条件：该工程里每台屏的 HMI 连接已经在博途界面里选好了"站"，且工程已关闭。
func runTags(args []string) {
	opts := map[string]string{}
	for i := 0; i < len(args); i++ {
		a := args[i]
		if !strings.HasPrefix(a, "--") {
			continue
		}
		key := strings.TrimPrefix(a, "--")
		if i+1 >= len(args) {
			fail(2, "选项 --"+key+" 缺少值")
		}
		opts[key] = args[i+1]
		i++
	}
	project, xmlDir, target, host := opts["project"], opts["xml"], tia.CanonicalTarget(opts["target"]), opts["host"]
	if project == "" || xmlDir == "" {
		fail(2, "用法：tiaconv tags --project <目标工程.apXX> --xml <导出目录> [--target V20]")
	}
	if target == "" {
		target = tia.TargetFromExt(project)
		if target == "" {
			fail(2, "无法判断工程版本，请用 --target 指定（如 V18）")
		}
	}
	if target == "" {
		fail(2, "无法判断目标版本，请用 --target 指定")
	}
	if tia.PortalRunning() {
		fail(3, "博途正在运行，请先关闭博途再补导屏变量表")
	}
	plans := tia.ReadStationPlan(xmlDir)
	fmt.Fprint(os.Stderr, tia.DescribeStationPlan(plans))
	tr, _, err := (tia.DirectBuilder{Path: tia.BuilderPathFor(target, host)}).
		ImportTags(target, project, xmlDir, 20*time.Minute)
	if err != nil {
		printJSON(map[string]any{"ok": false, "error": err.Error()})
		os.Exit(exitOf(err))
	}
	printJSON(map[string]any{"ok": true, "project": project, "devices": tr.Devices, "imported": tr.Imported, "warnings": tr.Warnings})
}

// compileDiagFailed 判断单个设备的编译诊断是否应视为失败。
// 编译服务抛异常时宿主会把 State 置为 Error 且 Errors 无法取得（为 0），
// 不能只看 Errors>0；State 为空同样说明没有拿到可信的编译结果。
func compileDiagFailed(c tia.CompileDiag) bool {
	if c.Errors > 0 {
		return true
	}
	switch strings.ToLower(strings.TrimSpace(c.State)) {
	case "success", "warning":
		return false
	default:
		return true
	}
}

// applyGuiRuntimeSettings 用真实 TIA GUI 会话写入起始画面与运行语言并保存。
func applyGuiRuntimeSettings(target, project, planPath, host string, logf func(string, ...any)) error {
	if planPath == "" {
		return nil
	}
	if _, err := os.Stat(planPath); err != nil {
		return nil
	}
	res, out, err := (tia.DirectGuiFix{Path: tia.GuiFixPathFor(host), APIDir: tia.InstalledAPI(target), Timeout: 12 * time.Minute}).
		Run(target, project, planPath)
	if err != nil {
		if detail := strings.TrimSpace(tia.HostErrorText(out)); detail != "" {
			logf("      %s", detail)
		}
		return err
	}
	if len(res.Devices) > 0 {
		logf("      已写入 %d 台屏：%s（保存=%v）", len(res.Devices), strings.Join(res.Devices, "、"), res.Saved)
	} else {
		logf("      运行设置已确认")
	}
	// 等 TIA 进程完全退出，避免后面 Openness 补导/编译端口被占用
	for i := 0; i < 40 && tia.PortalRunning(); i++ {
		time.Sleep(500 * time.Millisecond)
	}
	return nil
}

// runHmi 屏转换（界面上的『屏转换』按钮走这里）：把降版转换时另存的“屏变量源”（已改写成
// 绝对寻址的屏变量表）导入目标工程并编译 PLC / 屏。
// 用法：tiaconv hmi --project <降版后的工程.apXX> [--xml <屏变量源目录>] [--target V18] [--host 转换宿主.exe]
// runCompileOnly 只对已有目标工程做一次 Openness 编译校验并打印全部消息（排错 / 复检用）。
func runCompileOnly(args []string) {
	project := ""
	for i := 0; i < len(args); i++ {
		if args[i] == "--project" && i+1 < len(args) {
			project = args[i+1]
			i++
		}
	}
	if project == "" {
		fail(2, "用法：tiaconv compile --project <工程文件.apXX>")
	}
	if st, err := os.Stat(project); err != nil || st.IsDir() {
		fail(2, "工程文件不存在："+project)
	}
	target := tia.TargetFromExt(project)
	if target == "" {
		fail(2, "无法判断工程版本")
	}
	cr, cout, err := (tia.DirectBuilder{Path: tia.BuilderPathFor(target)}).CompileProject(target, project, 20*time.Minute)
	if err != nil {
		if e := tia.HostErrorText(cout); e != "" {
			fail(3, e)
		}
		fail(3, err.Error())
	}
	if os.Getenv("TIA_CONV_DEBUG") != "" {
		fmt.Fprintln(os.Stderr, cout)
	}
	if len(cr.Compile) == 0 {
		fmt.Fprintln(os.Stderr, "编译没有返回任何设备结果")
		os.Exit(3)
	}
	bad := 0
	for _, c := range cr.Compile {
		fmt.Printf("%s [%s] %s 错误 %d 警告 %d\n", c.Name, c.Kind, c.State, c.Errors, c.Warnings)
		if compileDiagFailed(c) {
			bad++
		}
		for _, m := range c.Messages {
			fmt.Printf("  %s\n", strings.TrimSpace(m))
		}
	}
	if bad > 0 {
		os.Exit(3)
	}
}

func runExportOnly(args []string) {
	var project, out, host string
	for i := 0; i < len(args); i++ {
		switch args[i] {
		case "--project":
			if i+1 < len(args) { project = args[i+1]; i++ }
		case "--out":
			if i+1 < len(args) { out = args[i+1]; i++ }
		case "--host":
			if i+1 < len(args) { host = args[i+1]; i++ }
		}
	}
	if project == "" || out == "" {
		fail(2, "用法：tiaconv export --project <工程文件.apXX> --out <导出目录> [--host <Host.exe>]")
	}
	if host != "" {
		tia.EnsureOpennessAllow(host)
	}
	m, cout, err := (tia.DirectExporter{HostPath: host, Timeout: 15 * time.Minute}).Export(project, out)
	if err != nil {
		if e := tia.HostErrorText(cout); e != "" {
			fail(3, e)
		}
		fail(3, err.Error())
	}
	fmt.Printf("导出 %d 个对象，%d 个设备 → %s\n", len(m.Files), len(m.Devices), out)
}

func runHmi(args []string) {
	opts := map[string]string{}
	for i := 0; i < len(args); i++ {
		a := args[i]
		if !strings.HasPrefix(a, "--") {
			continue
		}
		key := strings.TrimPrefix(a, "--")
		if i+1 >= len(args) || strings.HasPrefix(args[i+1], "--") {
			opts[key] = "1" // 无值开关（如 --json）
			continue
		}
		opts[key] = args[i+1]
		i++
	}
	logf := func(format string, a ...any) { fmt.Fprintf(os.Stderr, format+"\n", a...) }
	project, xmlDir, target, host := opts["project"], opts["xml"], tia.CanonicalTarget(opts["target"]), opts["host"]
	if project == "" {
		fail(2, "用法：tiaconv hmi --project <降版后的工程.apXX> [--xml <屏变量源目录>]")
	}
	if st, err := os.Stat(project); err != nil || st.IsDir() {
		fail(2, "工程文件不存在："+project)
	}
	if target == "" {
		target = tia.TargetFromExt(project)
		if target == "" {
			fail(2, "无法判断工程版本，请用 --target 指定（如 V18）")
		}
	}
	if target == "" {
		fail(2, "无法判断工程版本，请用 --target 指定（如 V18）")
	}
	container := filepath.Dir(filepath.Dir(project))
	if xmlDir == "" {
		xmlDir = tia.HmiSourceDir(container)
	}
	if st, err := os.Stat(filepath.Join(xmlDir, "hmi")); err != nil || !st.IsDir() {
		fail(3, "工程旁没有找到屏变量源："+xmlDir+"。请先用本工具完成一次降版转换（会自动另存 *_屏变量源 文件夹）")
	}
	if tia.PortalRunning() {
		fail(3, "博途正在运行，请先关闭博途再点屏转换")
	}
	// 如果降版时生成了屏设置计划，先用真实 TIA GUI 会话写入起始画面/运行语言。
	// 这是 TIA 认可的写入方式（不是离线改 PLF），写完保存后再补导屏变量并编译。
	planPath := filepath.Join(xmlDir, "屏设置计划.txt")
	if _, perr := os.Stat(planPath); perr == nil {
		logf("[0/3] 用 TIA GUI 写入屏运行设置（起始画面 / 运行语言，请勿操作博途窗口）")
		if gerr := applyGuiRuntimeSettings(target, project, planPath, host, logf); gerr != nil {
			fail(3, gerr.Error())
		}
	}
	logf("[1/3] 导入屏变量表（绝对寻址）→ %s", project)
	logf("      屏变量源：%s", xmlDir)
	tr, outText, err := (tia.DirectBuilder{Path: tia.BuilderPathFor(target, host)}).
		ImportTags(target, project, xmlDir, 25*time.Minute, true)
	if err != nil {
		why := err.Error()
		if e := tia.HostErrorText(outText); e != "" {
			why = e
		}
		detail := strings.TrimSpace(outText)
		if len(detail) > 1600 {
			detail = detail[len(detail)-1600:]
		}
		logf("      宿主明细：%s", detail)
		fail(3, why)
	}
	logf("[2/3] 已导入：%d 台屏 / %d 个对象", tr.Devices, tr.Imported)
	for _, w := range tr.Warnings {
		logf("      提醒：%s", w)
	}
	logf("[3/3] 编译结果")
	if len(tr.Compile) == 0 {
		fail(3, "屏转换没有返回任何设备编译结果")
	}
	bad := 0
	for _, c := range tr.Compile {
		logf("      %s [%s] %s 错误 %d 警告 %d", c.Name, c.Kind, c.State, c.Errors, c.Warnings)
		for i, m := range c.Messages {
			if i >= 30 {
				logf("      …还有 %d 条", len(c.Messages)-i)
				break
			}
			logf("        %s", strings.TrimSpace(m))
		}
		if compileDiagFailed(c) {
			bad++
		}
	}
	pkg := ""
	if strings.HasSuffix(filepath.Base(container), "_工程") {
		p := container + ".zip"
		if _, zerr := tia.ZipDir(p, container); zerr == nil {
			pkg = p
		}
	}
	printJSON(map[string]any{
		"ok": bad == 0, "project": project, "devices": tr.Devices, "imported": tr.Imported,
		"warnings": tr.Warnings, "compile": tr.Compile, "compileFailed": bad, "package": pkg,
	})
}

// newWorkDir 建转换用的临时目录。
//
// 两条硬约束（都是实测踩出来的）：
//  1. 工作副本绝对不能落在 junction / 符号链接 / 映射盘 / 网络盘下面。博途能打开工程，
//     但一调 Export 就报“Connection to TiaPortal failed”或块导出全失败，
//     所以在真盘上：%LOCALAPPDATA%\TIAVersionConverter\work → %TEMP% → 程序目录 work → 当前目录 work。
//  2. 每个候选目录都先确认不是被链接过去的（EvalSymlinks 前后一致），否则跳过。
func newWorkDir() (string, error) {
	var bases []string
	if c, err := os.UserCacheDir(); err == nil {
		bases = append(bases, filepath.Join(c, "TIAVersionConverter", "work"))
	}
	bases = append(bases, filepath.Join(os.TempDir(), "TIAVersionConverter"))
	if exe, err := os.Executable(); err == nil {
		bases = append(bases, filepath.Join(filepath.Dir(exe), "work"))
	}
	if wd, err := os.Getwd(); err == nil {
		bases = append(bases, filepath.Join(wd, "work"))
	}
	// 纯英文的兜底位置：程序装在带中文的目录时，
	// 工作副本落在中文路径下博途会起不来（报 Connection to TiaPortal failed），
	// 优先选这些不含非 ASCII 字符的目录。
	if pd := os.Getenv("ProgramData"); pd != "" {
		bases = append(bases, filepath.Join(pd, "TIAVersionConverter", "work"))
	}
	bases = append(bases, `C:\Users\Public\TIAVersionConverter\work`)

	ascii := make([]string, 0, len(bases))
	for _, b := range bases {
		if b == "" {
			continue
		}
		if !isASCII(b) {
			if os.Getenv("TIA_CONV_DEBUG") != "" {
				fmt.Fprintf(os.Stderr, "DEBUG skip workdir (non-ascii) %s\n", b)
			}
			continue
		}
		ascii = append(ascii, b)
	}
	bases = ascii

	var lastErr error
	for _, base := range bases {
		if base == "" {
			continue
		}
		if err := os.MkdirAll(base, 0o755); err != nil {
			lastErr = err
			if os.Getenv("TIA_CONV_DEBUG") != "" {
				fmt.Fprintf(os.Stderr, "DEBUG mkdir %s: %v\n", base, err)
			}
			continue
		}
		// 被 junction / 符号链接指到别处的目录不能用：博途在里面导出必失败
		if tia.IsLinkedPath(base) {
			lastErr = fmt.Errorf("临时目录在链接盘上：%s", base)
			if os.Getenv("TIA_CONV_DEBUG") != "" {
				fmt.Fprintf(os.Stderr, "DEBUG skip workdir %s (link)\n", base)
			}
			continue
		}
		dir, err := os.MkdirTemp(base, "tiaconv-")
		if err != nil {
			lastErr = err
			if os.Getenv("TIA_CONV_DEBUG") != "" {
				fmt.Fprintf(os.Stderr, "DEBUG mkdtemp %s: %v\n", base, err)
			}
			continue
		}
		if os.Getenv("TIA_CONV_DEBUG") != "" {
			fmt.Fprintf(os.Stderr, "DEBUG workdir=%s\n", dir)
		}
		return dir, nil
	}
	if lastErr == nil {
		lastErr = fmt.Errorf("没有可写的临时目录")
	}
	return "", lastErr
}

// isASCII 判断路径是否只含 ASCII 字符（博途打不开中文路径下的工作副本）
func isASCII(s string) bool {
	for _, r := range s {
		if r > 127 {
			return false
		}
	}
	return true
}

func trimExt(name string) string {
	return name[:len(name)-len(filepath.Ext(name))]
}

// safeOutDir 输出目录不能落在源工程文件夹里面：产物会变成源工程的一部分，
// 下次再转就被当成工程内容一起拷走，越拷越深，最后路径超长直接失败。
func safeOutDir(outDir, apPath string) string {
	if outDir == "" {
		return ""
	}
	projDir := filepath.Clean(filepath.Dir(apPath))
	o := filepath.Clean(outDir)
	lowO, lowP := strings.ToLower(o), strings.ToLower(projDir)
	if lowO == lowP || strings.HasPrefix(lowO, lowP+string(os.PathSeparator)) {
		return filepath.Dir(projDir)
	}
	return outDir
}

// targetContainer 生成不重名的输出目录，避免覆盖上一次结果。
func targetContainer(outDir, projectName, target string) string {
	c := filepath.Join(outDir, fmt.Sprintf("%s_%s_工程", projectName, target))
	for i := 2; ; i++ {
		if _, err := os.Stat(c); err != nil {
			return c
		}
		c = filepath.Join(outDir, fmt.Sprintf("%s_%s_工程%d", projectName, target, i))
	}
}

func printJSON(v any) {
	b, _ := json.MarshalIndent(v, "", "  ")
	fmt.Println(string(b))
}

func fail(code int, msg string) {
	fmt.Fprintln(os.Stderr, "错误："+msg)
	runCleanups()
	pause()
	os.Exit(code)
}

// failrm 失败时顺手删掉半成品输出目录，别让用户看到空的"_工程"文件夹
func failrm(code int, msg string, paths ...string) {
	for _, p := range paths {
		if p == "" {
			continue
		}
		os.RemoveAll(p)
		os.Remove(p + ".zip")
	}
	fail(code, msg)
}

// onExitCleanup 登记退出前要做的清理（fail 里统一执行，弥补 os.Exit 不跑 defer）
func onExitCleanup(f func()) { cleanups = append(cleanups, f) }

func runCleanups() {
	for i := len(cleanups) - 1; i >= 0; i-- {
		func() {
			defer func() { recover() }()
			cleanups[i]()
		}()
	}
	cleanups = nil
}

var cleanups []func()

func pause() {
	if !interactive {
		return
	}
	fmt.Print("\n按回车退出...")
	_, _ = bufio.NewReader(os.Stdin).ReadString('\n')
}

func exitOf(err error) int {
	if tia.IsParam(err) {
		return 2
	}
	return 3
}

func usage() {
	fmt.Println(`TIA Version Converter 命令行版

  tiaconv env                              查看博途与转换宿主环境
  tiaconv inspect <工程.apXX>              工程体检（版本、结构、候选目标）
  tiaconv plan <工程.apXX>                 只出方案（升/降方向、本机可用的目标、建议版本）
  tiaconv convert <工程.apXX> --target V20 转换并生成整套目标版本工程（可直接打开）
        [--out 目录] [--host 宿主.exe] [--queue 队列目录 --task 任务名]
        [--request 作业单.json] [--keep] [--json]
  tiaconv compile --project <工程.apXX>    只做 PLC / 屏编译校验
  tiaconv tags --project <工程.apXX> --xml <屏变量源> 单独补导屏变量表
  tiaconv hmi --project <降版后的工程.apXX> 屏转换：写入运行设置、补导变量表并编译
  tiaconv export --project <工程.apXX> --out <目录> 只导出 SimaticML
  tiaconv version                          版本信息

支持 V15.1–V21.1（含 V21.1），升版和降版同一套流程：复制副本 + Openness 导出/升版
+ 改版本戳 + 校验 + 用目标版本 Openness 重建/另存为 .apXX 工程，并由真实 TIA GUI
写入起始画面/运行语言后做 PLC 与屏编译校验。目标版本必须装在本机。`)
}

