package tia

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"time"
)

// Exporter 导出通道。两种实现共用同一份下游逻辑（改版本、校验、打包），
// 独立版只换导出通道，不会出现"平台能转、独立版转坏"的两份代码。
type Exporter interface {
	// Export 把工程里的程序对象导出到 outDir，返回清单与原始输出（原始输出进日志排错）
	Export(project, outDir string) (Manifest, string, error)
}

// QueueExporter 平台用法：写请求文件 + 触发计划任务，由登录会话里常驻的助手进程导出。
// 服务进程是 LocalSystem，看不到 Openness 授权窗，所以必须借登录会话的手。
type QueueExporter struct {
	QueueDir string        // 请求/结果目录
	TaskName string        // 计划任务名
	Wait     time.Duration // 最长等待
	Trigger  func() error  // 可选：自定义触发方式，默认 schtasks /run
	OnFile   func(name string, n int) // 可选：每导出一个对象回调一次（读助手日志走）
}

// Export 实现 Exporter
func (q QueueExporter) Export(project, outDir string) (Manifest, string, error) {
	var m Manifest
	if err := os.MkdirAll(q.QueueDir, 0o755); err != nil {
		return m, "", err
	}
	reqPath := filepath.Join(q.QueueDir, "request.json")
	resPath := filepath.Join(q.QueueDir, "result.json")
	_ = os.Remove(resPath)
	body, _ := json.Marshal(map[string]string{"project": project, "out": outDir})
	tmp := reqPath + ".tmp"
	if err := os.WriteFile(tmp, body, 0o644); err != nil {
		return m, "", err
	}
	if err := os.Rename(tmp, reqPath); err != nil {
		return m, "", err
	}

	trigger := q.Trigger
	if trigger == nil {
		trigger = func() error { return exec.Command("schtasks", "/run", "/tn", q.TaskName).Run() }
	}
	_ = trigger()

	// 宿主空闲会自己退出（不占进程与博途实例），计划任务又是 IgnoreNew：
	// 上一轮宿主正在退出时触发可能被忽略，这里按节奏补触发几次，确保请求一定被接走。
	lastTrigger := time.Now()
	retrigger := func() {
		if time.Since(lastTrigger) < 12*time.Second {
			return
		}
		lastTrigger = time.Now()
		_ = trigger()
	}

	wait := q.Wait
	if wait <= 0 {
		wait = 25 * time.Minute
	}
	deadline := time.Now().Add(wait)
	logPath := filepath.Join(q.QueueDir, "host.log")
	// 日志是跨任务累积的，从当前末尾往后读，否则会把历史对象也算进这一次
	var logOff int64
	if fi, err := os.Stat(logPath); err == nil {
		logOff = fi.Size()
	}
	seen := 0
	for time.Now().Before(deadline) {
		if raw, err := os.ReadFile(resPath); err == nil && len(raw) > 2 {
			_ = os.Remove(resPath)
			return parseManifest(string(raw), q.TaskName)
		}
		// 导出阶段没有结果文件，只能看助手日志：每导出一个对象会写一行 "block 名字 -> 字节"
		if q.OnFile != nil {
			seen = scanBlockLog(logPath, &logOff, seen, q.OnFile)
		}
		retrigger()
		time.Sleep(1500 * time.Millisecond)
	}
	return m, "", Business(fmt.Sprintf("转换助手没有响应：请确认计划任务 %s 已创建，并在桌面弹出的 Openness 授权窗点『是』", q.TaskName))
}

// DirectExporter 独立版用法：直接起宿主进程做单次导出，不依赖计划任务。
// 进程必须跑在已登录的交互会话里，否则同样看不到授权窗。
type DirectExporter struct {
	HostPath string
	APIDir   string // 源工程自己版本的 Openness，有就用它，避免新版本产品去开旧工程
	Timeout  time.Duration
}

// Export 实现 Exporter
func (d DirectExporter) Export(project, outDir string) (Manifest, string, error) {
	var m Manifest
	host := d.HostPath
	if host == "" {
		host = FindHost()
	}
	host = PickHost(host)
	api := d.APIDir
	if api == "" {
		api = HighestAPI()
	}
	host = HostForAPI(host, api)
	if host == "" {
		return m, "", Business("未找到 TIAVersionHost.exe")
	}
	timeout := d.Timeout
	if timeout <= 0 {
		timeout = 25 * time.Minute
	}
	// 导出必须用本机最高精确版本的 Openness：V21.1 的工程 (.ap21_1) 只有 V21.1 的 API 认，
	// 交给 V21 的 API 打开会报“指定的路径无效”。宿主自己按路径字典序挑会挑错，这里明确指定。
	out, err := RunHost(host, timeout, "export", "--api", api, "--project", project, "--out", outDir)
	if os.Getenv("TIA_CONV_DEBUG") != "" {
		fmt.Fprintf(os.Stderr, "DEBUG host=%s api=%s project=%s outLen=%d err=%v\nDEBUG out=%q\n", host, api, project, len(out), err, truncate(out, 400))
	}
	if err != nil && lastJSONLine(out) == "{}" {
		return m, out, WithHint("Openness 导出失败：", err.Error())
	}
	return parseManifest(out, "")
}

// blockLogRe 匹配助手日志里的单对象导出行：09:40:57 block FB_Motor -> 186543
var blockLogRe = regexp.MustCompile(`^\d\d:\d\d:\d\d\s+block\s+(\S+)\s+->\s+(\d+)\s*$`)

// scanBlockLog 增量读助手日志，把新出现的导出对象名依次回调；返回累计对象数
func scanBlockLog(path string, off *int64, seen int, onFile func(string, int)) int {
	f, err := os.Open(path)
	if err != nil {
		return seen
	}
	defer f.Close()
	fi, err := f.Stat()
	if err != nil || fi.Size() <= *off {
		return seen
	}
	if _, err := f.Seek(*off, io.SeekStart); err != nil {
		return seen
	}
	buf := make([]byte, fi.Size()-*off)
	n, _ := f.Read(buf)
	buf = buf[:n]
	// 只处理完整行，最后半行留给下一轮
	cut := bytes.LastIndexByte(buf, '\n')
	if cut < 0 {
		return seen
	}
	*off += int64(cut + 1)
	for _, line := range strings.Split(string(buf[:cut]), "\n") {
		if m := blockLogRe.FindStringSubmatch(strings.TrimSpace(line)); m != nil {
			seen++
			onFile(m[1], seen)
		}
	}
	return seen
}

// parseManifest 解析宿主输出，并把"导出了 0 个对象"挡在这里
func parseManifest(out, taskName string) (Manifest, string, error) {
	var m Manifest
	line := lastJSONLine(out)
	if err := json.Unmarshal([]byte(line), &m); err != nil {
		return m, out, Business("解析导出结果失败：" + err.Error() + " / " + truncate(line, 300))
	}
	if !m.OK {
		msg := m.Error
		if msg == "" {
			msg = "宿主未返回 ok"
		}
		return m, out, WithHint("Openness 导出失败：", msg)
	}
	if len(m.Files) == 0 {
		return m, out, Business("工程里没有可导出的 PLC 程序（可能只有 HMI 或只有硬件）")
	}
	_ = taskName
	return m, out, nil
}

// HostErrorText 从宿主最后一行 JSON 里取出 error 文本；没有就返回空。
// 宿主已经把原因翻译成人话了，界面只该显示这句话，不该把整串 JSON 甩给用户。
func HostErrorText(out string) string {
	line := lastJSONLine(out)
	if line == "" || line == "{}" {
		return ""
	}
	var r struct {
		Error string `json:"error"`
	}
	if err := json.Unmarshal([]byte(line), &r); err == nil {
		return strings.TrimSpace(r.Error)
	}
	return ""
}

// IsParam 判断是否参数类错误，平台据此回 400
func IsParam(err error) bool {
	e, ok := err.(*Error)
	return ok && e.Kind == "param"
}

// IsNotFound 判断是否找不到
func IsNotFound(err error) bool {
	e, ok := err.(*Error)
	return ok && e.Kind == "notfound"
}


