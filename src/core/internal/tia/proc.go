package tia

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"time"
)

// syncBuf exec 会用两个 goroutine 分别把 stdout/stderr 写进来，
// strings.Builder 不支持并发写，这里加锁包一层，避免偶发的输出串行或崩溃。
type syncBuf struct {
	mu sync.Mutex
	b  strings.Builder
}

func (s *syncBuf) Write(p []byte) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.b.Write(p)
}

func (s *syncBuf) String() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.b.String()
}

// RunProcess 执行外部程序并收集输出，超时强杀。参数分开传，避免路径带空格被拆开。
func RunProcess(exe string, timeout time.Duration, args ...string) (string, error) {
	// 先把宿主登记进 Openness 授权名单，否则 TIA 会弹出"Openness 访问"确认框把流程卡死
	EnsureOpennessAllow(exe)
	out, err := runPipe(exe, timeout, args...)
	// 实测：宿主直接被本进程 CreateProcess 起来时，个别机器上博途实例起不来，
	// 回执是 NonRecoverableException: Connection to TiaPortal failed，
	// 几秒内就返回；同一份 exe 从资源管理器/命令行手动跑却正常。
	// 这种情况再走一层 cmd /c start，等于换一个干净的父进程与标准句柄再试一次。
	if isPortalConnectFail(out) {
		if out2, err2 := runViaCmd(exe, timeout, args...); err2 == nil || !isPortalConnectFail(out2) {
			return out2, err2
		}
	}
	return out, err
}

// isPortalConnectFail 判断回执是不是"连不上博途"这一类瞬失败
func isPortalConnectFail(out string) bool {
	return strings.Contains(out, "Connection to TiaPortal failed")
}

// runViaCmd 经 cmd.exe 转一手起宿主：标准输出落到临时文件，父进程换成 cmd，
// 避免某些安全软件/会话策略只拦住"直接从宿主程序派生"的博途实例。
func runViaCmd(exe string, timeout time.Duration, args ...string) (string, error) {
	// 临时文件放宿主同目录：这台机器上 %TEMP% 对宿主进程不一定可写（实测 Access denied）
	dir := filepath.Dir(exe)
	tmp, err := os.CreateTemp(dir, "tiahost-*.log")
	if err != nil {
		if tmp, err = os.CreateTemp("", "tiahost-*.log"); err != nil {
			return "", err
		}
	}
	tmpPath := tmp.Name()
	tmp.Close()
	defer os.Remove(tmpPath)

	var line strings.Builder
	line.WriteString(`"`)
	line.WriteString(exe)
	line.WriteString(`"`)
	for _, a := range args {
		line.WriteString(` "`)
		line.WriteString(strings.ReplaceAll(a, `"`, `""`))
		line.WriteString(`"`)
	}
	line.WriteString(` > "`)
	line.WriteString(tmpPath)
	line.WriteString(`" 2>&1`)

	cmd := exec.Command("cmd", "/c", line.String())
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	if err := cmd.Start(); err != nil {
		return "", err
	}
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	select {
	case err := <-done:
		raw, _ := os.ReadFile(tmpPath)
		return string(raw), err
	case <-time.After(timeout):
		if cmd.Process != nil {
			_ = cmd.Process.Kill()
		}
		raw, _ := os.ReadFile(tmpPath)
		return string(raw), fmt.Errorf("进程超时（%s）：%s", timeout, exe)
	}
}

// runPipe 常规通道：管道收输出，超时强杀
func runPipe(exe string, timeout time.Duration, args ...string) (string, error) {
	cmd := exec.Command(exe, args...)
	var sb syncBuf
	cmd.Stdout = &sb
	cmd.Stderr = &sb
	if err := cmd.Start(); err != nil {
		return "", err
	}
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	select {
	case err := <-done:
		return sb.String(), err
	case <-time.After(timeout):
		if cmd.Process != nil {
			_ = cmd.Process.Kill()
		}
		// 等它真的退出再读缓冲，否则和复制 goroutine 抢同一块内存
		select {
		case <-done:
		case <-time.After(5 * time.Second):
		}
		return sb.String(), fmt.Errorf("进程超时（%s）：%s", timeout, exe)
	}
}
