//go:build windows

package tia

import (
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"golang.org/x/sys/windows/registry"
)

// registryAPIs 读 HKLM\SOFTWARE\Siemens\Automation\Openness\<大版本>\PublicAPI\<API 版本>\net48
// 里的 Siemens.Engineering(.Base) 值，这个值就是安装后 Openness 程序集的真实位置
func registryAPIs(add func(ver, api string)) {
	root, err := registry.OpenKey(registry.LOCAL_MACHINE, `SOFTWARE\Siemens\Automation\Openness`, registry.READ)
	if err != nil {
		return
	}
	defer root.Close()

	vers, err := root.ReadSubKeyNames(-1)
	if err != nil {
		return
	}
	for _, v := range vers {
		api, err := registry.OpenKey(root, v+`\PublicAPI`, registry.READ)
		if err != nil {
			continue
		}
		apis, _ := api.ReadSubKeyNames(-1)
		// 一个 Portal 下面可能登记多套 API（V21.1 里同时有 21.0.0.0 和 21.1.0.0），取最高的那套
		if api1 := highestAPI(api, apis); api1 != "" {
			add(v, api1)
		}
		api.Close()
	}
}

// highestAPI 在 Openness\<ver>\PublicAPI 下挑版本号最大的 net48 目录
func highestAPI(api registry.Key, apis []string) string {
	bestVer, best := "", ""
	for _, av := range apis {
		// V16 及以下把值直接写在 PublicAPI\<版本> 下，V21 起才多一层 net48；两种都查
		for _, rel := range []string{av + `\net48`, av} {
			nk, err := registry.OpenKey(api, rel, registry.READ)
			if err != nil {
				continue
			}
			dir := ""
			for _, name := range []string{"Siemens.Engineering.Base", "Siemens.Engineering"} {
				val, _, err := nk.GetStringValue(name)
				if err != nil || val == "" {
					continue
				}
				if _, statErr := os.Stat(val); statErr == nil {
					dir = filepath.Dir(val)
					break
				}
			}
			nk.Close()
			if dir == "" {
				continue
			}
			if best == "" || cmpDotted(av, bestVer) > 0 {
				best, bestVer = dir, av
			}
		}
	}
	return best
}

// cmpDotted 比较 21.1.0.0 这种点分版本号
func cmpDotted(a, b string) int {
	as := strings.Split(a, ".")
	bs := strings.Split(b, ".")
	for i := 0; i < len(as) || i < len(bs); i++ {
		x, y := 0, 0
		if i < len(as) {
			x, _ = strconv.Atoi(as[i])
		}
		if i < len(bs) {
			y, _ = strconv.Atoi(bs[i])
		}
		if x != y {
			if x > y {
				return 1
			}
			return -1
		}
	}
	return 0
}
