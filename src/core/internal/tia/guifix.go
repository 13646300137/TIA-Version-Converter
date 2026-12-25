package tia

// TiaGuiFix.exe 调用封装：用真实 TIA Portal GUI 会话写入起始画面和运行系统语言。
// 计划文件由 BuildHmiPlan/WriteHmiPlan 生成（目标工程 *_屏变量源/屏设置计划.txt）。

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// GuiFixResult 是 TiaGuiFix.exe 最后一行 JSON 回执。
type GuiFixResult struct {
	OK      bool     `json:"ok"`
	Devices []string `json:"devices"`
	Saved   bool     `json:"saved"`
	Error   string   `json:"error"`
	Raw     string   `json:"-"`
}

// GuiFixPathFor 定位 TiaGuiFix.exe。
// 发布版：宿主/构建器与它同在 %LOCALAPPDATA%\TIAVersionConverter\tools；
// 开发时也可用环境变量 TIA_GUI_FIX 指定。
func GuiFixPathFor(hostHint ...string) string {
	var cands []string
	if env := strings.Trim(strings.TrimSpace(os.Getenv("TIA_GUI_FIX")), `"`); env != "" {
		cands = append(cands, env)
	}
	if host := FindHost(hostHint...); host != "" {
		cands = append(cands, filepath.Join(filepath.Dir(host), "TiaGuiFix.exe"))
	}
	if exe, err := os.Executable(); err == nil {
		dir := filepath.Dir(exe)
		cands = append(cands,
			filepath.Join(dir, "TiaGuiFix.exe"),
			filepath.Join(dir, "tools", "TiaGuiFix.exe"),
			filepath.Join(dir, "..", "tools", "TiaGuiFix.exe"),
		)
	}
	if local := os.Getenv("LOCALAPPDATA"); local != "" {
		cands = append(cands, filepath.Join(local, "TIAVersionConverter", "tools", "TiaGuiFix.exe"))
	}
	if wd, err := os.Getwd(); err == nil {
		cands = append(cands, filepath.Join(wd, "src", "host", "TiaGuiFix.exe"))
	}
	for _, c := range cands {
		if c != "" {
			if st, err := os.Stat(c); err == nil && !st.IsDir() {
				return c
			}
		}
	}
	return ""
}

// DirectGuiFix 直接起 TiaGuiFix.exe。
type DirectGuiFix struct {
	Path    string
	APIDir  string
	Timeout time.Duration
	LogPath string
}

func isASCIIPath(s string) bool {
	for _, r := range s {
		if r > 127 {
			return false
		}
	}
	return true
}

// ensureASCIIExe 博途 Openness 在含中文的 exe 路径下会直接报 Connection to TiaPortal failed，
// 所以路径含非 ASCII 时复制到纯英文临时目录再运行。
func ensureASCIIExe(exe string) string {
	if isASCIIPath(exe) {
		return exe
	}
	dir := filepath.Join(os.TempDir(), "TIAVersionConverter", "guifix")
	if err := os.MkdirAll(dir, 0o755); err != nil {
		return exe
	}
	dst := filepath.Join(dir, "TiaGuiFix.exe")
	raw, err := os.ReadFile(exe)
	if err != nil {
		return exe
	}
	if cur, err := os.ReadFile(dst); err != nil || len(cur) != len(raw) {
		if werr := os.WriteFile(dst, raw, 0o755); werr != nil {
			return exe
		}
	}
	return dst
}

// Run 运行 GUI 写入。target 仅用于定位 Openness API 目录。
func (g DirectGuiFix) Run(target, project, plan string) (GuiFixResult, string, error) {
	var r GuiFixResult
	exe := g.Path
	if exe == "" {
		exe = GuiFixPathFor()
	}
	if exe == "" {
		return r, "", Business("未找到屏运行设置写入组件 TiaGuiFix.exe，请重新安装完整发布包")
	}
	exe = ensureASCIIExe(exe)
	api := g.APIDir
	if api == "" {
		api = InstalledAPI(target)
	}
	if api == "" {
		return r, "", Business("本机没有安装 TIA Portal " + target + "，无法写入屏运行设置")
	}
	timeout := g.Timeout
	if timeout <= 0 {
		timeout = 12 * time.Minute
	}
	logPath := g.LogPath
	if logPath == "" {
		if cache, err := os.UserCacheDir(); err == nil {
			_ = os.MkdirAll(filepath.Join(cache, "TIAVersionConverter"), 0o755)
			logPath = filepath.Join(cache, "TIAVersionConverter", "guifix.log")
		}
	}
	args := []string{"--api", api, "--project", project, "--plan", plan,
		"--timeout", strconv.Itoa(int(timeout / time.Second))}
	if logPath != "" {
		args = append(args, "--log", logPath)
	}
	// 全屏调试截图默认关闭，只有显式设置诊断开关时才落盘，避免默认保存用户桌面画面。
	if strings.TrimSpace(os.Getenv("TIACONV_DEBUG_SHOTS")) == "1" {
		args = append(args, "--shots")
	}
	out, err := RunProcess(exe, timeout+2*time.Minute, args...)
	r.Raw = out
	line := lastJSONLine(out)
	if line == "" || json.Unmarshal([]byte(line), &r) != nil {
		detail := strings.TrimSpace(out)
		if len(detail) > 400 {
			detail = detail[len(detail)-400:]
		}
		return r, out, Business("屏运行设置写入没有返回结果：" + detail)
	}
	if !r.OK {
		why := r.Error
		if strings.TrimSpace(why) == "" {
			why = "GUI 写入失败"
		}
		return r, out, Business("屏运行设置写入失败：" + why)
	}
	return r, out, err
}
