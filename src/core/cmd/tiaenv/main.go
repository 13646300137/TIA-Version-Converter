//go:build windows

// TIA 环境检查：在目标电脑上双击运行，把博途安装、Openness 程序集、授权白名单、
// 用户权限组、转换宿主这几项一次列清楚，用来定位"转换失败"到底卡在哪一环。
package main

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"sort"
	"strings"
	"syscall"
	"time"

	"golang.org/x/sys/windows/registry"

	"tiaconv/internal/tia"
)

func cp() {
	k := syscall.NewLazyDLL("kernel32.dll")
	k.NewProc("SetConsoleOutputCP").Call(65001)
}

func line(s string) {
	fmt.Println(s)
}

func head(n int, s string) {
	fmt.Printf("\n[%d] %s\n", n, s)
}

func out(cmd string, args ...string) string {
	c := exec.Command(cmd, args...)
	c.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	b, err := c.Output()
	if err != nil {
		return ""
	}
	return string(b)
}

// whitelist 列出某大版本的授权登记：exe 名 → 条目
func whitelist(ver string) map[string][]string {
	res := map[string][]string{}
	root, err := registry.OpenKey(registry.LOCAL_MACHINE,
		fmt.Sprintf(`SOFTWARE\Siemens\Automation\Openness\%s.0\Whitelist`, ver), registry.READ)
	if err != nil {
		return res
	}
	defer root.Close()
	exes, _ := root.ReadSubKeyNames(-1)
	for _, exe := range exes {
		k, err := registry.OpenKey(root, exe, registry.READ)
		if err != nil {
			continue
		}
		ents, _ := k.ReadSubKeyNames(-1)
		sort.Strings(ents)
		for _, e := range ents {
			ek, err := registry.OpenKey(k, e, registry.READ)
			if err != nil {
				continue
			}
			p, _, _ := ek.GetStringValue("Path")
			d, _, _ := ek.GetStringValue("DateModified")
			h, _, _ := ek.GetStringValue("FileHash")
			if len(h) > 18 {
				h = h[:18] + "…"
			}
			res[exe] = append(res[exe], fmt.Sprintf("%s | %s | %s", p, d, h))
			ek.Close()
		}
		k.Close()
	}
	return res
}

func main() {
	cp()
	now := time.Now().Format("2006-01-02 15:04:05")
	line("======== TIA 版本转换 · 环境检查 ========")
	fmt.Printf("时间：%s\n", now)
	host, _ := os.Hostname()
	u := os.Getenv("USERNAME")
	dom := os.Getenv("USERDOMAIN")
	fmt.Printf("电脑：%s    用户：%s\\%s\n", host, dom, u)

	inst := tia.Installs()
	head(1, "博途安装（注册表 + 全盘扫描）")
	if len(inst) == 0 {
		line("  没有找到任何带 Openness 的博途版本")
	}
	var ns []int
	for n := range inst {
		ns = append(ns, n)
	}
	sort.Ints(ns)
	for _, n := range ns {
		fmt.Printf("  V%d   %s\n", n, inst[n])
	}
	if len(ns) > 0 {
		fmt.Printf("  可转换目标：%s\n", strings.Join(tia.Targets(), " "))
	}

	head(2, "Openness 程序集")
	for _, n := range ns {
		api := inst[n]
		hit := ""
		for _, dll := range []string{"Siemens.Engineering.Base.dll", "Siemens.Engineering.dll"} {
			if st, err := os.Stat(filepath.Join(api, dll)); err == nil {
				hit = fmt.Sprintf("%s（%.0f KB, %s）", dll, float64(st.Size())/1024, st.ModTime().Format("2006-01-02"))
				break
			}
		}
		if hit == "" {
			hit = "缺 Siemens.Engineering(.Base).dll —— 安装时没选 TIA Openness"
		}
		fmt.Printf("  V%d   %s\n", n, hit)
	}

	head(3, "Openness 授权白名单（首次运行会弹窗登记到这里）")
	for _, n := range ns {
		w := whitelist(fmt.Sprint(n))
		if len(w) == 0 {
			fmt.Printf("  V%d   白名单为空：第一次转换一定会弹『Openness 访问』窗\n", n)
		}
		for exe, ents := range w {
			fmt.Printf("  V%d   %s\n", n, exe)
			for _, e := range ents {
				fmt.Printf("        %s\n", e)
			}
		}
	}

	head(4, "当前用户权限组")
	g := out("whoami", "/groups")
	if strings.Contains(strings.ToLower(g), "openness") {
		for _, l := range strings.Split(g, "\n") {
			if strings.Contains(strings.ToLower(l), "openness") {
				fmt.Printf("  %s\n", strings.TrimSpace(l))
			}
		}
	} else {
		line("  当前用户不在 Siemens TIA Openness 用户组 —— 会报 Access denied")
		line("  处理：compmgmt.msc → 本地用户和组 → 组 → Siemens TIA Openness → 添加当前用户 → 注销重登")
	}

	head(5, "转换宿主")
	base := filepath.Join(os.Getenv("LOCALAPPDATA"), "TIAVersionConverter")
	tools := filepath.Join(base, "tools")
	for _, name := range []string{"TIAVersionHost.exe", "TIAVersionHost18.exe", "TIAProjectBuilder.exe", "TIAProjectBuilder21.exe"} {
		p := filepath.Join(tools, name)
		if st, err := os.Stat(p); err == nil {
			fmt.Printf("  %-26s %.0f KB\n", name, float64(st.Size())/1024)
		} else {
			fmt.Printf("  %-26s 缺失（被杀软删了？）\n", name)
		}
	}
	if hp := tia.PickHost(tia.FindHost(filepath.Join(tools, "TIAVersionHost.exe"))); hp != "" {
		fmt.Printf("  选用：%s\n", hp)
		t0 := time.Now()
		v, err := tia.RunHost(hp, 60*time.Second, "version")
		if err == nil {
			fmt.Printf("  自检：%s（%.1fs）\n", strings.TrimSpace(v), time.Since(t0).Seconds())
		} else {
			fmt.Printf("  自检失败：%v\n", err)
		}
	} else {
		line("  没找到宿主：请先运行一次 TIA版本转换.exe 让它释放组件")
	}

	head(6, "下一步")
	line("  ① 到这里一切正常但转换仍失败 → 把软件状态栏的原话截图／抄下来")
	line("  ② 白名单为空且没弹窗 → 看是否有安全软件拦窗，或换个管理员账号跑一次")
	fmt.Println("\n按回车退出…")
	var s string
	fmt.Scanln(&s)
}
