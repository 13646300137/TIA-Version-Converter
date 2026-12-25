package tia

import (
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// LatestInstalled 本机装着的最高版本，没有则返回空
func LatestInstalled() string {
	for i := len(targets) - 1; i >= 0; i-- {
		if TargetAPI(targets[i]) != "" {
			return targets[i]
		}
	}
	return ""
}

// versionedExe 在 dir 里挑 <prefix><版本号>.exe：
// 优先同大版本；没有就挑不高于目标版本里最高的那份（用旧版本编的件能向上绑定，反过来不行）；
// 都没有时挑最低的一份兜底。
func versionedExe(dir, prefix string, want int) string {
	if dir == "" {
		return ""
	}
	entries, err := os.ReadDir(dir)
	if err != nil {
		return ""
	}
	low := ""
	lowMajor := 1 << 30
	best := ""
	bestMajor := -1
	for _, e := range entries {
		name := e.Name()
		if e.IsDir() || !strings.HasPrefix(name, prefix) || !strings.HasSuffix(strings.ToLower(name), ".exe") {
			continue
		}
		mid := strings.TrimSuffix(strings.TrimPrefix(name, prefix), filepath.Ext(name))
		if mid == "" {
			continue
		}
		n, err := strconv.Atoi(mid)
		if err != nil {
			continue
		}
		if n == want {
			return filepath.Join(dir, name)
		}
		if n <= want && n > bestMajor {
			bestMajor, best = n, filepath.Join(dir, name)
		}
		if n < lowMajor {
			lowMajor, low = n, filepath.Join(dir, name)
		}
	}
	if best != "" {
		return best
	}
	return low
}

// APISuffix Openness 程序集目录对应的版本后缀：...\PublicAPI\V21.1\net48 → 211，V18 → 18。
// 宿主是按某个版本的 Openness 编出来的，必须拿同版本那份，
// 否则程序集引用对不上（V21 起还拆成 Siemens.Engineering.Base.dll），一加载就失败。
func APISuffix(apiDir string) string {
	for _, seg := range strings.Split(apiDir, string(os.PathSeparator)) {
		if len(seg) >= 2 && (seg[0] == 'V' || seg[0] == 'v') && seg[1] >= '0' && seg[1] <= '9' {
			v := seg[1:]
			return strings.Replace(v, ".", "", -1)
		}
	}
	return ""
}

// HostForAPI 挑和这套 Openness 同版本编出来的导出宿主
func HostForAPI(base, apiDir string) string {
	if base == "" {
		return ""
	}
	if suf := APISuffix(apiDir); suf != "" {
		if n, err := strconv.Atoi(suf); err == nil {
			if exe := versionedExe(filepath.Dir(base), "TIAVersionHost", n); exe != "" {
				return exe
			}
		}
	}
	return PickHost(base)
}

// BuilderForAPI 挑和这套 Openness 同版本编出来的工程构建器
func BuilderForAPI(base, apiDir string) string {
	if base == "" {
		return ""
	}
	if suf := APISuffix(apiDir); suf != "" {
		if n, err := strconv.Atoi(suf); err == nil {
			if exe := versionedExe(filepath.Dir(base), "TIAProjectBuilder", n); exe != "" {
				return exe
			}
		}
	}
	return base
}

// PickHost 按本机安装的最高版本挑导出宿主。
// V21 起 Openness 拆成 Siemens.Engineering.Base.dll，宿主必须按版本编；
// 用错版本的宿主要在程序集加载阶段就失败，所以约定 tools 目录里放多份 TIAVersionHost<版本号>.exe。
func PickHost(base string) string {
	if base == "" {
		return ""
	}
	want := MajorOf(LatestInstalled())
	if want == 0 {
		return base
	}
	if want >= 21 {
		// 通用那份就是按 V21 的 Openness 编的；沿用它的路径，免得新文件名再触发一次授权窗
		return base
	}
	// V15–V20 的 Openness 布局一样，共用一份按最低版本编的宿主
	legacy := filepath.Join(filepath.Dir(base), "TIAVersionHost18.exe")
	if _, err := os.Stat(legacy); err == nil {
		return legacy
	}
	return base
}
