package tia

// 工程直出：把导出的程序对象用「目标版本 Openness」重建成一整套 .apXX 工程，
// 输出是能直接双击打开的工程目录，不是导入包。
//
// 为什么要另起一个宿主：导出用本机最高版本博途，重建必须用目标版本的 Openness，
// 两个版本的程序集不通用，只能分进程跑。

import (
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

// BuildResult 构建宿主回传的结果
type BuildResult struct {
	OK      bool     `json:"ok"`
	Project string   `json:"project"` // 工程文件绝对路径（xxx.ap18）
	Dir     string   `json:"dir"`     // 工程目录
	Blocks  int      `json:"blocks"`  // 成功导入的对象数
	Failed  []string `json:"failed"`  // 失败的项（名字 + 原因）
	Error   string   `json:"error"`
	Diag    string   `json:"diag"`
}

// Builder 工程重建通道，和 Exporter 一样分平台/独立版两种实现
type Builder interface {
	// Build 在 outRoot 下用 name 建一套目标版本工程，xmlDir 是已改好版本的 SimaticML 目录
	Build(target, outRoot, name, xmlDir, manifest string) (BuildResult, string, error)
}

// BuilderPath 构建宿主位置：与导出宿主同目录的 TIAProjectBuilder.exe
func BuilderPath(hostHint ...string) string {
	host := FindHost(hostHint...)
	if host != "" {
		cand := filepath.Join(filepath.Dir(host), "TIAProjectBuilder.exe")
		if _, err := os.Stat(cand); err == nil {
			return cand
		}
	}
	// 独立版只认程序自身目录与显式环境变量，不再探测任何旧平台路径，
	// 避免异机残留同名旧工具时误用过期宿主。
	var cands []string
	if exe, err := os.Executable(); err == nil {
		cands = append(cands,
			filepath.Join(filepath.Dir(exe), "TIAProjectBuilder.exe"),
			filepath.Join(filepath.Dir(exe), "tools", "TIAProjectBuilder.exe"),
		)
	}
	if dir := os.Getenv("TIA_BUILDER_DIR"); dir != "" {
		cands = append(cands, filepath.Join(dir, "TIAProjectBuilder.exe"))
	}
	for _, c := range cands {
		if _, err := os.Stat(c); err == nil {
			return c
		}
	}
	return ""
}

// BuilderPathFor 按目标版本挑构建器。
// 构建器本身不绑定版本：它按 --api 加载本机目标版本的 Openness，所以 V15–V20 共用一份
// （编译时按这份里最低的版本，运行时向上绑定）；V21 起 Openness 拆成 Siemens.Engineering.Base.dll，
// 程序集布局不同，另备一份 TIAProjectBuilder21.exe。
func BuilderPathFor(target string, hostHint ...string) string {
	p := BuilderPath(hostHint...)
	if p == "" {
		return ""
	}
	if MajorOf(target) >= 21 {
		alt := filepath.Join(filepath.Dir(p), "TIAProjectBuilder21.exe")
		if _, err := os.Stat(alt); err == nil {
			return alt
		}
	}
	return p
}

// DirectBuilder 独立版：直接起构建宿主进程
type DirectBuilder struct {
	Path    string
	APIDir  string
	Timeout time.Duration
	// SkipTags 构建阶段先不导屏变量表。
	// 降版时屏连接只是"非集成连接"（Openness 造不出带伙伴的连接），
	// 原样的符号寻址变量表必然解析失败把整个 Portal 拖死，所以构建时先跳过；
	// 变量表已在导出目录里改写成绝对寻址并另存到 <工程>_屏变量源，
	// 构建完成后由『屏转换』（tiaconv hmi → ImportTags）补导。
	SkipTags bool
	// HmiTagSrc 构建内顺带导入屏变量表的根目录（已改写成绝对寻址的 *_屏变量源）。
	HmiTagSrc string
}

// Build 实现 Builder
func (d DirectBuilder) Build(target, outRoot, name, xmlDir, manifest string) (BuildResult, string, error) {
	var r BuildResult
	exe := d.Path
	if exe == "" {
		exe = BuilderPathFor(target)
	}
	if exe == "" {
		return r, "", Business("未找到工程构建宿主 TIAProjectBuilder.exe")
	}
	api := d.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target + "，无法生成该版本的工程")
	}
	// 构建器也得和目标版本的 Openness 对得上，否则加载程序集就失败（V21 起还是拆开的 Base）
	exe = BuilderForAPI(exe, api)
	timeout := d.Timeout
	if timeout <= 0 {
		timeout = 45 * time.Minute
	}
	args := []string{"--api", api, "--out", outRoot, "--name", name, "--xml", xmlDir, "--manifest", manifest}
	if d.SkipTags {
		args = append(args, "--no-tags")
	}
	if d.HmiTagSrc != "" {
		args = append(args, "--hmitags", d.HmiTagSrc)
	}
	out, err := RunProcess(exe, timeout, args...)
	if perr := json.Unmarshal([]byte(lastJSONLine(out)), &r); perr != nil {
		return r, out, Business("构建宿主没有返回结果：" + truncate(out, 300))
	}
	if !r.OK {
		detail := r.Error
		if strings.TrimSpace(r.Diag) != "" {
			detail += r.Diag
		}
		if strings.TrimSpace(detail) == "" {
			detail = truncate(strings.TrimSpace(out), 200)
		}
		return r, out, WithHint("生成工程失败：", detail)
	}
	if err != nil && r.Project == "" {
		return r, out, Business("生成工程失败：" + err.Error())
	}
	return r, out, nil
}

// CompileDiag 构建宿主编译单个软件对象（PLC / 屏）的结果
type CompileDiag struct {
	Name     string   `json:"name"`
	Kind     string   `json:"kind"` // plc / hmi
	State    string   `json:"state"`
	Errors   int      `json:"errors"`
	Warnings int      `json:"warnings"`
	Messages []string `json:"messages"`
}

// TagsResult 屏变量表补导结果（构建宿主 --op tags 的回执）
type TagsResult struct {
	OK       bool          `json:"ok"`
	Devices  int           `json:"devices"`
	Imported int           `json:"imported"`
	Warnings []string      `json:"warnings"`
	Compile  []CompileDiag `json:"compile"`
	Error    string        `json:"error"`
}

// ImportTags 往既有目标工程里补导屏变量表并保存。
// 现在变量表是“绝对寻址”版本（见 hmitags.go），不再依赖连接的伙伴站；
// compile=true 时宿主导完会顺带编译 PLC 与屏，并在回执里带上编译结果。
func (d DirectBuilder) ImportTags(target, project, xmlDir string, timeout time.Duration, compile ...bool) (TagsResult, string, error) {
	var r TagsResult
	exe := d.Path
	if exe == "" {
		exe = BuilderPathFor(target)
	}
	if exe == "" {
		return r, "", Business("未找到工程构建宿主 TIAProjectBuilder.exe")
	}
	api := d.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target)
	}
	exe = BuilderForAPI(exe, api)
	if timeout <= 0 {
		timeout = 20 * time.Minute
	}
	targs := []string{"--op", "tags", "--api", api,
		"--project", project, "--xml", xmlDir, "--save"}
	doCompile := len(compile) > 0 && compile[0]
	if doCompile {
		targs = append(targs, "--compile")
	}
	out, err := RunProcess(exe, timeout, targs...)
	if perr := json.Unmarshal([]byte(lastJSONLine(out)), &r); perr != nil {
		return r, out, Business("补导屏变量表没有返回结果：" + truncate(out, 300))
	}
	if !r.OK {
		detail := r.Error
		if strings.TrimSpace(detail) == "" {
			detail = truncate(strings.TrimSpace(out), 200)
		}
		return r, out, WithHint("补导屏变量表失败：", detail)
	}
	return r, out, err
}

// SysxResult 系统块（程序资源里的系统实例 DB，如 MB_SERVER_DB / T_CONFIG_DB）导出结果。
type SysxResult struct {
	OK     bool     `json:"ok"`
	Blocks []string `json:"blocks"`
	Error  string   `json:"error"`
}

// ExportSysx 用源版本 Openness 导出源工程 PLC 的「系统块组」XML。
// 降版时目标库不自动生成系统实例 DB，构建前把这些 XML 改版本后导入目标工程，
// 才能让 MB_SERVER / T_CONFIG 这类系统指令的实例 DB 在目标版本里存在。
func (d DirectBuilder) ExportSysx(target, project, outDir string, timeout time.Duration) (SysxResult, string, error) {
	var r SysxResult
	exe := d.Path
	if exe == "" {
		exe = BuilderPathFor(target)
	}
	if exe == "" {
		return r, "", Business("未找到工程构建宿主 TIAProjectBuilder.exe")
	}
	api := d.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target)
	}
	exe = BuilderForAPI(exe, api)
	if timeout <= 0 {
		timeout = 15 * time.Minute
	}
	args := []string{"--op", "sysx", "--api", api, "--project", project, "--out", outDir}
	out, err := RunProcess(exe, timeout, args...)
	if perr := json.Unmarshal([]byte(lastJSONLine(out)), &r); perr != nil {
		return r, out, Business("导出系统块没有返回结果：" + truncate(out, 300))
	}
	if !r.OK {
		return r, out, Business("导出系统块失败：" + truncate(r.Error+" "+out, 300))
	}
	return r, out, err
}

// CompileProject 只编译既有工程（不导入任何对象），用于 GUI 写入运行设置后的最终校验。
func (d DirectBuilder) CompileProject(target, project string, timeout time.Duration) (TagsResult, string, error) {
	var r TagsResult
	exe := d.Path
	if exe == "" {
		exe = BuilderPathFor(target)
	}
	if exe == "" {
		return r, "", Business("未找到工程构建宿主 TIAProjectBuilder.exe")
	}
	api := d.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target)
	}
	exe = BuilderForAPI(exe, api)
	if timeout <= 0 {
		timeout = 20 * time.Minute
	}
	empty, _ := os.MkdirTemp("", "tiaconv-emptyxml-")
	defer os.RemoveAll(empty)
	args := []string{"--op", "tags", "--api", api, "--project", project, "--xml", empty, "--compile"}
	out, err := RunProcess(exe, timeout, args...)
	if perr := json.Unmarshal([]byte(lastJSONLine(out)), &r); perr != nil {
		return r, out, Business("编译工程没有返回结果：" + truncate(out, 300))
	}
	if !r.OK {
		detail := r.Error
		if strings.TrimSpace(detail) == "" {
			detail = truncate(strings.TrimSpace(out), 200)
		}
		return r, out, WithHint("编译工程失败：", detail)
	}
	return r, out, err
}

// Promoter 升版快速通道：目标版本打开旧工程、升级后另存。只适用于升版。
type Promoter interface {
	Promote(target, outRoot, name, src string) (BuildResult, string, error)
}

// DirectPromoter 独立版：直接调用构建宿主的 promote 操作。
type DirectPromoter struct {
	Path    string
	APIDir  string
	Timeout time.Duration
}

func (d DirectPromoter) Promote(target, outRoot, name, src string) (BuildResult, string, error) {
	var r BuildResult
	exe := d.Path
	if exe == "" {
		exe = BuilderPathFor(target)
	}
	if exe == "" {
		return r, "", Business("未找到工程构建宿主 TIAProjectBuilder.exe")
	}
	api := d.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target + "，无法生成该版本的工程")
	}
	exe = BuilderForAPI(exe, api)
	timeout := d.Timeout
	if timeout <= 0 {
		timeout = 45 * time.Minute
	}
	out, err := RunProcess(exe, timeout, "--op", "promote", "--api", api, "--out", outRoot, "--name", name, "--src", src)
	if perr := json.Unmarshal([]byte(lastJSONLine(out)), &r); perr != nil {
		return r, out, Business("构建宿主没有返回结果：" + truncate(out, 300))
	}
	if !r.OK {
		return r, out, WithHint("升版失败：", r.Error)
	}
	if err != nil && r.Project == "" {
		return r, out, Business("升版失败：" + err.Error())
	}
	return r, out, nil
}

// QueueBuilder 平台用法：和导出共用同一个常驻助手（跑在登录会话里，能看到 Openness 授权窗）
type QueueBuilder struct {
	QueueDir string
	TaskName string
	Wait     time.Duration
	Trigger  func() error
}

// Build 实现 Builder
func (q QueueBuilder) Build(target, outRoot, name, xmlDir, manifest string) (BuildResult, string, error) {
	var r BuildResult
	if err := os.MkdirAll(q.QueueDir, 0o755); err != nil {
		return r, "", err
	}
	reqPath := filepath.Join(q.QueueDir, "request.json")
	resPath := filepath.Join(q.QueueDir, "result.json")
	_ = os.Remove(resPath)
	body, _ := json.Marshal(map[string]string{
		"op": "build", "project": "", "out": outRoot, "name": name,
		"xml": xmlDir, "manifest": manifest, "target": target, "api": InstalledAPI(target),
	})
	tmp := reqPath + ".tmp"
	if err := os.WriteFile(tmp, body, 0o644); err != nil {
		return r, "", err
	}
	if err := os.Rename(tmp, reqPath); err != nil {
		return r, "", err
	}

	trigger := q.Trigger
	if trigger == nil {
		trigger = func() error { return exec.Command("schtasks", "/run", "/tn", q.TaskName).Run() }
	}
	_ = trigger()

	wait := q.Wait
	if wait <= 0 {
		wait = 25 * time.Minute
	}
	deadline := time.Now().Add(wait)
	lastTrigger := time.Now()
	for time.Now().Before(deadline) {
		if raw, err := os.ReadFile(resPath); err == nil && len(raw) > 2 {
			_ = os.Remove(resPath)
			if uerr := json.Unmarshal([]byte(lastJSONLine(string(raw))), &r); uerr != nil {
				return r, string(raw), Business("解析构建结果失败：" + uerr.Error())
			}
			if !r.OK {
				return r, string(raw), Business("生成工程失败：" + r.Error)
			}
			return r, string(raw), nil
		}
		if time.Since(lastTrigger) >= 12*time.Second {
			lastTrigger = time.Now()
			_ = trigger()
		}
		time.Sleep(1500 * time.Millisecond)
	}
	return r, "", Business("构建助手没有响应：请确认计划任务 " + q.TaskName + " 已创建，并在 Openness 授权窗点『全部确定』")
}

// TargetAPI 目标版本 Openness 目录。
// V15–V17 在 net48 子目录，V18 之后直接放在版本目录里；程序集命名也变过：
// V20 及以下叫 Siemens.Engineering.dll，V21 起拆成 Siemens.Engineering.Base.dll。
// 探测走注册表 + 全盘扫描，装到哪个盘、哪个目录都认。
func TargetAPI(version string) string {
	return Installs()[MajorOf(version)]
}

// InstalledAPI 本机该「精确版本」的 Openness 目录；没装这一档就返回空。
// V21 与 V21.1 各有一套 API，装了 V21.1 不等于能按 V21 出工程。
func InstalledAPI(version string) string {
	Installs()
	return installsExact[CanonicalTarget(version)]
}

// TargetExt 目标版本对应的工程扩展名：V21.1 → .ap21_1，V21 → .ap21。
// 两个后缀互不通用，所以按目标版本自己的次版本算，不看本机装的是哪一版。
func TargetExt(target string) string {
	n := MajorOf(target)
	if n == 0 {
		return ""
	}
	if m := MinorOfVersion(target); m > 0 {
		return fmt.Sprintf(".ap%d_%d", n, m)
	}
	return fmt.Sprintf(".ap%d", n)
}

// CanonicalizeProjectFile 只修「重复后缀」这一种：博途另存时偶尔写成 项目1.ap21_1_1，
// 收成该版本规范的后缀（V21.1 → .ap21_1，V21/V20… → .ap21）。跨大版本、跨小版本一概不动。
func CanonicalizeProjectFile(p, target string) string {
	if p == "" {
		return p
	}
	want := strings.ToLower(TargetExt(target))
	if want == "" || !strings.Contains(want, "_") {
		// 只有带次版本的目标（V21.1 → .ap21_1）才会出现「_1_1」这种重复后缀；
		// 大版本目标绝不能把 .ap21_1 收成 .ap21，那是另一个版本。
		return p
	}
	dir := filepath.Dir(p)
	base := filepath.Base(p)
	lower := strings.ToLower(base)
	if strings.HasSuffix(lower, want) {
		return p
	}
	i := strings.Index(lower, want+"_")
	if i < 0 {
		return p
	}
	// 后面必须只剩数字，才是重复后缀（.ap21_1_1），别误伤别的名字
	for _, c := range lower[i+len(want)+1:] {
		if c < '0' || c > '9' {
			return p
		}
	}
	np := filepath.Join(dir, base[:i+len(want)])
	if _, err := os.Stat(np); err == nil {
		return p
	}
	if err := os.Rename(p, np); err != nil {
		return p
	}
	return np
}

// ProjectFileName 在工程目录里找主工程文件（xxx.ap18 / xxx.ap21_1）
func ProjectFileName(dir, target string) string {
	entries, err := os.ReadDir(dir)
	if err != nil {
		return ""
	}
	want := strings.ToLower(TargetExt(target))
	alt := ".ap" + strconv.Itoa(MajorOf(target))
	for _, e := range entries {
		if e.IsDir() {
			continue
		}
		name := strings.ToLower(e.Name())
		if name == "" {
			continue
		}
		if (want != "" && strings.HasSuffix(name, want)) || (alt != "" && strings.HasSuffix(name, alt)) {
			return filepath.Join(dir, e.Name())
		}
	}
	return ""
}

// ZipDir 把整套工程目录压成一个压缩包，便于下载或拷贝
func ZipDir(zipPath, srcDir string) (int64, error) {
	return zipTree(zipPath, srcDir, "")
}

// PruneEmptyDirs 清掉工程目录里空着的子目录。
// 源工程文件夹里若留着上一次尝试的空壳（xxx_V21_工程 之类），博途另存时会一起带过来，
// 交付给用户的工程里就不该再有这些空壳；只删空的，不会碰到博途自己的数据。
func PruneEmptyDirs(root string) {
	var dirs []string
	_ = filepath.Walk(root, func(path string, info os.FileInfo, err error) error {
		if err == nil && info != nil && info.IsDir() && path != root {
			dirs = append(dirs, path)
		}
		return nil
	})
	// 从最深的开始删，父目录才能在子目录删完后也变成空的
	sort.Sort(sort.Reverse(sort.StringSlice(dirs)))
	for _, d := range dirs {
		ents, err := os.ReadDir(d)
		if err == nil && len(ents) == 0 {
			_ = os.Remove(d)
		}
	}
}

// FolderSizeMB 目录体积
func FolderSizeMB(dir string) float64 {
	var total int64
	_ = filepath.Walk(dir, func(_ string, info os.FileInfo, err error) error {
		if err == nil && info != nil && !info.IsDir() {
			total += info.Size()
		}
		return nil
	})
	return float64(total) / 1024 / 1024
}





