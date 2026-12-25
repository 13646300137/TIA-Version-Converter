package tia

// 屏连接补站：降版时唯一必须过界面的那一步。
//
// 为什么必须过界面（实测结论，勿再试错）：
//   - 屏变量按"符号寻址"，必须挂在一台"有伙伴站的集成 HMI 连接"上才能解析出 controller tag；
//   - Openness 的 HmiTarget.Connections.Import 只能造出"非集成连接"，Connection 类型没有
//     可写的伙伴属性（set_Station 不支持）；
//   - V20 及更早的 Openness 整族没有 CommunicationConnections；
//     V21+ 有 ConnectionComposition.Create<T>(Node, DeviceItem, Node)，但对 Comfort 屏实测抛异常。
//
// 所以流程是：Openness 建工程（含连接对象与 IP）→ 界面里每台屏把"站"选成对应 PLC → 保存关闭
// → Openness 用 --op tags 把变量表补导进同一工程。这里只做后两步的编排。

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"time"
)

// StationPlan 一台屏需要补的一条站
type StationPlan struct {
	Device     string // 屏名，如 HMI_2
	Connection string // 连接名，如 Connection_2
	Partner    string // 应选的站（PLC 名），源工程没记录时为空
}

// ReadStationPlan 从导出目录读出补站清单。
// hmi\<屏>\connections.txt 每行格式：连接名|屏IP|屏接口|屏端口|伙伴PLC|伙伴端口|...
func ReadStationPlan(xmlDir string) []StationPlan {
	var out []StationPlan
	dir := filepath.Join(xmlDir, "hmi")
	ents, err := os.ReadDir(dir)
	if err != nil {
		return out
	}
	var names []string
	for _, e := range ents {
		if e.IsDir() {
			names = append(names, e.Name())
		}
	}
	sort.Strings(names)
	for _, n := range names {
		b, err := os.ReadFile(filepath.Join(dir, n, "connections.txt"))
		if err != nil {
			continue
		}
		for _, line := range strings.Split(string(b), "\n") {
			line = strings.TrimSpace(line)
			if line == "" {
				continue
			}
			f := strings.Split(line, "|")
			p := StationPlan{Device: n}
			if len(f) > 0 {
				p.Connection = strings.TrimSpace(f[0])
			}
			if len(f) > 4 {
				p.Partner = strings.TrimSpace(f[4])
			}
			if p.Connection == "" {
				continue
			}
			out = append(out, p)
		}
	}
	return out
}

// DescribeStationPlan 生成给人看的补站清单
func DescribeStationPlan(plans []StationPlan) string {
	if len(plans) == 0 {
		return ""
	}
	devs := map[string]bool{}
	var b strings.Builder
	for _, p := range plans {
		devs[p.Device] = true
	}
	fmt.Fprintf(&b, "屏连接补站清单（%d 台屏，每台点一次）：\n", len(devs))
	for _, p := range plans {
		partner := p.Partner
		if partner == "" {
			partner = "对应 PLC"
		}
		fmt.Fprintf(&b, "  · %s → %s → 站=%s\n", p.Device, p.Connection, partner)
	}
	return b.String()
}

// TIAGui 按版本找 TIA Portal 界面程序
func TIAGui(version string) string {
	for _, in := range RuntimeEnv().Installed {
		if !strings.EqualFold(in.Version, version) {
			continue
		}
		exe := filepath.Join(in.Root, "bin", "Siemens.Automation.Portal.exe")
		if _, err := os.Stat(exe); err == nil {
			return exe
		}
	}
	return ""
}

// PortalRunning 本机是否有博途界面在跑（只有 Windows 有意义）
func PortalRunning() bool {
	if runtime.GOOS != "windows" {
		return false
	}
	out, err := exec.Command("tasklist", "/FI", "IMAGENAME eq Siemens.Automation.Portal.exe", "/NH").Output()
	if err != nil {
		return false
	}
	return strings.Contains(strings.ToLower(string(out)), "siemens.automation.portal")
}

// OpenProjectInTIA 用对应版本的博途界面打开工程，返回用到的 exe
func OpenProjectInTIA(version, project string) (string, error) {
	exe := TIAGui(version)
	if exe == "" {
		return "", Business("本机找不到 TIA Portal " + version + " 的界面程序")
	}
	cmd := exec.Command(exe, project)
	if err := cmd.Start(); err != nil {
		return exe, err
	}
	go func() { _ = cmd.Wait() }()
	return exe, nil
}

// WaitPortalClosed 等用户补完站、保存并关闭博途。
// 返回 true 表示已关闭（可以继续补导变量表）。
func WaitPortalClosed(timeout time.Duration) bool {
	if runtime.GOOS != "windows" {
		return false
	}
	deadline := time.Now().Add(timeout)
	time.Sleep(20 * time.Second) // 等界面起来，避免刚启动就判定"没在跑"
	for time.Now().Before(deadline) {
		if !PortalRunning() {
			return true
		}
		time.Sleep(3 * time.Second)
	}
	return false
}
