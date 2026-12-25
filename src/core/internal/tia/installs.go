package tia

import (
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
)

// portalAPI 从 Portal V* 目录里取 Openness 程序集所在目录
// 小版本目录（V21.1）里 PublicAPI 有时仍叫 V21，两种都试
func portalAPI(portal, ver string) string {
	ver = strings.ReplaceAll(ver, "_", ".")
	vers := []string{ver}
	if n := MajorOf(ver); n > 0 {
		if major := "V" + strconv.Itoa(n); major != ver {
			vers = append(vers, major)
		}
	}
	for _, v := range vers {
		for _, cand := range []string{
			filepath.Join(portal, "PublicAPI", v, "net48"),
			filepath.Join(portal, "PublicAPI", v),
		} {
			for _, dll := range []string{"Siemens.Engineering.dll", "Siemens.Engineering.Base.dll"} {
				if _, err := os.Stat(filepath.Join(cand, dll)); err == nil {
					return cand
				}
			}
		}
	}
	return ""
}

// fixedDrives 枚举本机所有盘符；装到哪个盘都能找到
func fixedDrives() []string {
	var out []string
	for c := 'C'; c <= 'Z'; c++ {
		p := string(c) + `:\`
		if _, err := os.Stat(p); err == nil {
			out = append(out, string(c))
		}
	}
	return out
}

// normRaw 把注册表/目录名里的版本号统一成 21 / 21.1 这种形式（去掉前缀 V 和多余的 .0）
func normRaw(v string) string {
	v = strings.TrimSpace(strings.TrimPrefix(strings.ToUpper(strings.TrimSpace(v)), "V"))
	v = strings.ReplaceAll(v, "_", ".")
	if strings.HasSuffix(v, ".0") {
		v = strings.TrimSuffix(v, ".0")
	}
	return v
}

// minorOf 版本号的次版本，用于在小版本之间挑最高的一份（V21.1 优先于 V21）
func minorOf(v string) int {
	v = normRaw(v)
	if i := strings.Index(v, "."); i >= 0 {
		n, _ := strconv.Atoi(v[i+1:])
		return n
	}
	return 0
}

// scanInstalls 大版本号 → Openness 目录
// 注册表登记优先（安装到自定义目录也准），其次扫所有盘的标准安装位置
func scanInstalls() map[int]string {
	out := map[int]string{}
	add := func(ver, api string) {
		n := MajorOf(ver)
		if n == 0 || api == "" {
			return
		}
		ver = normRaw(ver)
		// 每个精确版本各记一份：V21 和 V21.1 是两套 API、两类工程后缀，不能合成一个
		if key := "V" + ver; installsExact[key] == "" {
			installsExact[key] = api
		}
		if _, ok := out[n]; !ok {
			out[n] = api
			installsRaw[n] = ver
			return
		}
		if minorOf(ver) > minorOf(installsRaw[n]) {
			out[n] = api
			installsRaw[n] = ver
		}
	}
	registryAPIs(add)
	for _, drive := range fixedDrives() {
		for _, base := range []string{`:\Program Files\Siemens\Automation`, `:\Program Files (x86)\Siemens\Automation`} {
			root := drive + base
			entries, err := os.ReadDir(root)
			if err != nil {
				continue
			}
			for _, e := range entries {
				if !e.IsDir() || !strings.HasPrefix(e.Name(), "Portal V") {
					continue
				}
				ver := normRaw(strings.TrimPrefix(e.Name(), "Portal "))
				add("V"+ver, portalAPI(filepath.Join(root, e.Name()), "V"+ver))
			}
		}
	}
	return out
}

var (
	installsOnce  sync.Once
	installs      map[int]string
	installsRaw   = map[int]string{}
	installsExact = map[string]string{}
)

// Installs 本机 Openness 目录（按大版本），带缓存
func Installs() map[int]string {
	installsOnce.Do(func() { installs = scanInstalls() })
	return installs
}

// InstalledExactList 本机装着的每个精确版本，升序：V18、V21、V21.1
func InstalledExactList() []string {
	Installs()
	out := make([]string, 0, len(installsExact))
	for v := range installsExact {
		out = append(out, v)
	}
	sort.Slice(out, func(i, j int) bool { return VersionValue(out[i]) < VersionValue(out[j]) })
	return out
}

// HighestAPI 本机最高精确版本的 Openness 程序集目录，导出统一用它
func HighestAPI() string {
	list := InstalledExactList()
	if len(list) == 0 {
		return ""
	}
	return InstalledAPI(list[len(list)-1])
}

// RawVersion 大版本对应的实际安装版本，装的是 V21.1 就返回 21.1，只装 V21 返回 21
func RawVersion(major int) string {
	Installs()
	if v := installsRaw[major]; v != "" {
		return v
	}
	return strconv.Itoa(major)
}

// VersionLabel 带 V 的显示名：V21.1 / V21
func VersionLabel(major int) string { return "V" + RawVersion(major) }

// InstalledVersions 本机装着的版本，升序：V15、V18、V21、V21.1
func InstalledVersions() []string {
	m := Installs()
	var ns []int
	for n := range m {
		ns = append(ns, n)
	}
	for i := 0; i < len(ns); i++ {
		for j := i + 1; j < len(ns); j++ {
			if ns[j] < ns[i] {
				ns[i], ns[j] = ns[j], ns[i]
			}
		}
	}
	out := make([]string, 0, len(ns))
	for _, n := range ns {
		out = append(out, VersionLabel(n))
	}
	return out
}
