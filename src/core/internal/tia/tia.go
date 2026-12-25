// Package tia TIA Version Converter 的转换内核，刻意与平台无关。
//
// 这个包不依赖 gin、数据库、配置或任何平台组件，只做四件事：
//
//	1. 找到本机博途安装与 Openness 转换宿主；
//	2. 体检 .apXX 工程（版本、结构、可降目标）；
//	3. 把导出的 SimaticML 版本标记改到目标版本，并逐项校验；
//	4. 打包成目标版本可导入的交换包。
//
// 平台侧（internal/service）把它包成带进度的 HTTP 任务；
// 独立版（cmd/tiaconv）直接调用，导出方式换成同步进程调用即可。
// 两条路共用同一份实现，避免"平台能转、独立版转坏"这种两份代码的漂移。
package tia

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"regexp"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// 产品支持的版本区间。低到 V15 是因为 V15 起 Openness 的对象模型才够建整套工程；
// V13/V14 的接口差异大，不在承诺范围内。方向上不设限：同一份内核既能降也能升。
var targets = []string{"V15", "V16", "V17", "V18", "V19", "V20", "V21"}

// Targets 返回全部目标版本（副本）
func Targets() []string {
	return append([]string{}, targets...)
}

// SupportsTarget 目标版本是否在产品支持区间内（V15–V21，含 V21.1 这类次版本）
func SupportsTarget(version string) bool {
	n := MajorOf(version)
	return n >= 15 && n <= 21
}

// Direction 转换方向：up 升版 / down 降版 / same 同版本重建。
// 按「大版本.次版本」一起比：V21.1 → V21 算降版，V21 → V21.1 算升版。
func Direction(source, target string) string {
	s, t := VersionValue(source), VersionValue(target)
	switch {
	case t > s:
		return "up"
	case t < s:
		return "down"
	default:
		return "same"
	}
}

// VersionValue 把 V21 / V21.1 / 21.0 变成可比较的整数：21.1 → 2101，21 → 2100。
// 大版本放百位，次版本放个位，够用到 V99.99。
func VersionValue(v string) int {
	n := MajorOf(v)
	if n == 0 {
		return 0
	}
	return n*100 + MinorOfVersion(v)
}

// MinorOfVersion 版本号的次版本：V21.1 → 1，V21 → 0
func MinorOfVersion(v string) int {
	s := strings.TrimSpace(strings.TrimPrefix(strings.ToUpper(strings.TrimSpace(v)), "V"))
	if i := strings.Index(s, "."); i >= 0 {
		rest := s[i+1:]
		if j := strings.Index(rest, "."); j >= 0 {
			rest = rest[:j]
		}
		n, _ := strconv.Atoi(rest)
		return n
	}
	return 0
}

// NeedsPromote 是否走「用目标版本打开旧工程、升级后另存」的快通道：目标版本比源版本高就走。
// 跨大版本（V18 → V21.1）和同大版本升次版本（V21 → V21.1）都算升版；V21.1 → V21 是降版，得走重建。
func NeedsPromote(source, target string) bool {
	s, t := VersionValue(source), VersionValue(target)
	if s == 0 || t == 0 {
		return false
	}
	return t > s
}

// Recommend 从候选里挑一个默认目标：优先本机装好、离源版本最近的降版；
// 没有可用的降版，就挑本机装着的最高版本（升到最新那一档）。
func Recommend(opts []TargetOption) *TargetOption {
	var down, up *TargetOption
	for i := range opts {
		o := &opts[i]
		if !o.Ready {
			continue
		}
		switch o.Direction {
		case "down":
			down = o // targets 升序，最后一个 down 就是离源版本最近的一档
		case "up":
			up = o // 升版里最后一个是最高版本
		}
	}
	if down != nil {
		return down
	}
	return up
}

// TargetOption 一个候选目标版本的可用性，给界面选版本、也给独立版做能力探测。
// 只有 Ready 为真才可执行：整套工程必须由目标版本 Openness 重建，本机没装就做不了。
type TargetOption struct {
	Version   string `json:"version"`         // 传给内核用的版本：V21 就是 V21，V21.1 就是 V21.1
	Label     string `json:"label,omitempty"` // 界面显示名，和 Version 一致
	Direction string `json:"direction"`
	Installed bool   `json:"installed"`
	Remote    bool   `json:"remote"`
	Ready     bool   `json:"ready"`
	Reason    string `json:"reason,omitempty"`
}

// hostProbe 探测一次转换宿主是否可执行。
// 冷启动 + 杀毒扫描时宿主可能十几秒才答话，超时给足 60 秒；结果缓存 1 分钟，
// 免得界面里每读一次工程都再拉一次进程。
var (
	hostProbeMu sync.Mutex
	hostProbeAt time.Time
	hostProbeOK bool
)

func hostReady() bool {
	hostProbeMu.Lock()
	defer hostProbeMu.Unlock()
	if !hostProbeAt.IsZero() && time.Since(hostProbeAt) < time.Minute {
		return hostProbeOK
	}
	ok := false
	if host := PickHost(FindHost()); host != "" {
		if out, err := RunHost(host, 60*time.Second, "version"); err == nil {
			var v struct {
				OK bool `json:"ok"`
			}
			ok = unmarshalLastJSON(out, &v) == nil && v.OK
		}
	}
	hostProbeAt, hostProbeOK = time.Now(), ok
	return ok
}

// Options 列出相对 source 的候选目标版本。同版本不列（没有转换意义）。
// V21 和 V21.1 是两个独立版本（.ap21 / .ap21_1 不通用），本机装的是 V21.1 时
// 两个都列：V21.1 可用，V21 标成未安装，用户能看清区别而不是被合成一个。
func Options(source string) []TargetOption {
	envReady := hostReady()
	sv := VersionValue(source)
	var cands []string
	for _, t := range targets { // V15 … V21
		cands = append(cands, t)
	}
	cands = append(cands, InstalledExactList()...) // 本机实际装着的精确版本（V21 与 V21.1 各占一档）
	sort.SliceStable(cands, func(i, j int) bool { return VersionValue(cands[i]) < VersionValue(cands[j]) })

	seen := map[string]bool{}
	var list []TargetOption
	for _, c := range cands {
		c = CanonicalTarget(c)
		if seen[c] || VersionValue(c) == sv {
			continue
		}
		seen[c] = true
		opt := TargetOption{Version: c, Label: c, Direction: Direction(source, c)}
		if InstalledAPI(c) == "" {
			opt.Reason = "本机未安装 TIA Portal " + c + "，无法用它重建工程"
		} else {
			opt.Installed = true
			if !envReady {
				opt.Reason = "转换宿主不可用，暂时无法执行"
			} else {
				opt.Ready = true
			}
		}
		list = append(list, opt)
	}
	return list
}

// Error 内核错误，Kind 让调用方决定 HTTP 状态码或退出码，内核本身不认识平台。
type Error struct {
	Kind string // param / business / notfound
	Msg  string
}

func (e *Error) Error() string { return e.Msg }

// Param 参数类错误（路径不存在、目标版本不合法）
func Param(msg string) error { return &Error{Kind: "param", Msg: msg} }

// Business 业务类错误（环境未就绪、导出失败、校验不通过）
func Business(msg string) error { return &Error{Kind: "business", Msg: msg} }

// ---------------------------------------------------------------- 环境

// Install 本机安装的一套博途
type Install struct {
	Version   string `json:"version"`   // V21
	Root      string `json:"root"`      // D:\Program Files\Siemens\Automation\Portal V21
	PublicAPI string `json:"publicApi"` // ...\PublicAPI\V21\net48
}

// Env 转换环境
type Env struct {
	Installed   []Install `json:"installed"`
	Latest      string    `json:"latest"`
	HostPath    string    `json:"hostPath"`
	HostOK      bool      `json:"hostOk"`
	HostVersion string    `json:"hostVersion"`
	Targets     []string  `json:"targets"`
	Ready       bool      `json:"ready"`
	NodeURL     string    `json:"nodeUrl"`
	NodeOK      bool      `json:"nodeOk"`
	Notes       []string  `json:"notes"`
}

// hostCandidates 宿主程序位置：发布包 tools 目录优先，其次开发目录
func hostCandidates(extra ...string) []string {
	list := append([]string{}, extra...)
	if exe, err := os.Executable(); err == nil {
		dir := filepath.Dir(exe)
		list = append(list,
			filepath.Join(dir, "tools", "TIAVersionHost.exe"),
			filepath.Join(dir, "TIAVersionHost.exe"),
			filepath.Join(dir, "..", "tools", "TIAVersionHost.exe"),
		)
	}
	if wd, err := os.Getwd(); err == nil {
		list = append(list, filepath.Join(wd, "build", "tia-host", "TIAVersionHost.exe"))
	}
	return list
}

// hostHintPath 调用方显式指定的宿主，优先于按 exe 位置推断。
// 独立 GUI 把内核放在自己的安装目录里，靠"同目录"找不到平台发布包的 tools，
// 所以它启动时把宿主路径传进来。
var hostHintPath string

// SetHostHint 指定转换宿主路径；空串表示恢复默认搜索
func SetHostHint(path string) {
	hostHintPath = strings.Trim(strings.TrimSpace(path), `"`)
}

// FindHost 找转换宿主
func FindHost(extra ...string) string {
	if hostHintPath != "" {
		if _, err := os.Stat(hostHintPath); err == nil {
			return hostHintPath
		}
	}
	for _, p := range hostCandidates(extra...) {
		if _, err := os.Stat(p); err == nil {
			return p
		}
	}
	return ""
}

// RunHost 同步执行宿主命令（version / export）
func RunHost(host string, timeout time.Duration, args ...string) (string, error) {
	if host == "" {
		host = FindHost()
	}
	if host == "" {
		return "", fmt.Errorf("未找到 TIAVersionHost.exe")
	}
	return RunProcess(host, timeout, args...)
}

// hasOpenness V20 及以下是 Siemens.Engineering.dll，V21 起拆成 Siemens.Engineering.Base.dll
func hasOpenness(dir string) bool {
	for _, dll := range []string{"Siemens.Engineering.dll", "Siemens.Engineering.Base.dll"} {
		if _, err := os.Stat(filepath.Join(dir, dll)); err == nil {
			return true
		}
	}
	return false
}

// RuntimeEnv 扫描安装与环境
func RuntimeEnv(hostHint ...string) Env {
	data := Env{Targets: Targets()}
	// 列本机每个精确版本：V18、V21、V21.1 各算一个，别把 V21 合到 V21.1 里
	for _, ver := range InstalledExactList() {
		api := installsExact[ver]
		root := api
		if i := strings.Index(strings.ToLower(root), `\publicapi\`); i > 0 {
			root = root[:i]
		}
		data.Installed = append(data.Installed, Install{Version: ver, Root: root, PublicAPI: api})
	}
	if n := len(data.Installed); n > 0 {
		data.Latest = data.Installed[n-1].Version
	}

	data.HostPath = PickHost(FindHost(hostHint...))
	if data.HostPath == "" {
		data.Notes = append(data.Notes, "未找到转换宿主 TIAVersionHost.exe，请确认发布包 tools 目录完整")
	} else {
		out, err := RunHost(data.HostPath, 20*time.Second, "version")
		if err == nil {
			var v struct {
				OK      bool   `json:"ok"`
				Version string `json:"version"`
			}
			if unmarshalLastJSON(out, &v) == nil && v.OK {
				data.HostOK = true
				data.HostVersion = v.Version
			}
		}
	}
	if len(data.Installed) == 0 {
		data.Notes = append(data.Notes, "本机未检测到 TIA Portal 安装，只能做工程体检，无法导出程序")
	} else {
		data.Notes = append(data.Notes, "导出统一用本机最高版本博途（"+data.Latest+"）执行，旧工程会先升级副本再导出")
	}
	data.Ready = data.HostOK && len(data.Installed) > 0
	return data
}

// ---------------------------------------------------------------- 工具

func lastJSONLine(s string) string {
	lines := strings.Split(strings.TrimSpace(s), "\n")
	for i := len(lines) - 1; i >= 0; i-- {
		l := strings.TrimSpace(lines[i])
		if strings.HasPrefix(l, "{") {
			return l
		}
	}
	return "{}"
}

func unmarshalLastJSON(s string, v any) error {
	return json.Unmarshal([]byte(lastJSONLine(s)), v)
}

// CopyTree 复制整个工程目录（跳过符号链接，避免把别处的盘带进来）
// CopyTree 复制整个工程目录（跳过符号链接，避免把别处的盘带进来）。
// 工程文件夹里若还留着上一次转换的输出（xxx_工程\项目1\项目1.apXX），这些嵌套工程
// 会被跳过：跟着拷只会越拷越深，最后整条路径超长、复制直接失败。
func CopyTree(src, dst string) error {
	return copyTreeInto(src, dst)
}

func copyTreeInto(src, dst string) error {
	ents, err := os.ReadDir(src)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(dst, 0o755); err != nil {
		return err
	}
	for _, e := range ents {
		from := filepath.Join(src, e.Name())
		to := filepath.Join(dst, e.Name())
		if e.IsDir() {
			if hasNestedProject(from) {
				continue
			}
			if err := copyTreeInto(from, to); err != nil {
				return err
			}
			continue
		}
		if e.Type()&os.ModeSymlink != 0 {
			continue
		}
		if err := copyOneFile(from, to); err != nil {
			return err
		}
	}
	return nil
}

// 嵌套工程的主文件：项目1.ap18 / 项目1.ap21_1 这种
var nestedProjectRe = regexp.MustCompile(`(?i)\.ap\d+(_\d+)?$`)

func hasNestedProject(dir string) bool {
	ents, err := os.ReadDir(dir)
	if err != nil {
		return false
	}
	for _, e := range ents {
		if !e.IsDir() && nestedProjectRe.MatchString(e.Name()) {
			return true
		}
	}
	return false
}

func copyOneFile(from, to string) error {
	in, err := os.Open(from)
	if err != nil {
		return err
	}
	defer in.Close()
	if err := os.MkdirAll(filepath.Dir(to), 0o755); err != nil {
		return err
	}
	out, err := os.Create(to)
	if err != nil {
		return err
	}
	if _, err := io.Copy(out, in); err != nil {
		out.Close()
		return err
	}
	return out.Close()
}

func readHead(path string, n int) []byte {
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()
	buf := make([]byte, n)
	m, _ := io.ReadFull(f, buf)
	return buf[:m]
}

// FileSHA256 文件摘要，报告与清单里用来核对包内容
func FileSHA256(path string) (string, error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer f.Close()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return "", err
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}

func truncate(s string, n int) string {
	if len(s) <= n {
		return s
	}
	return s[:n] + "…"
}
