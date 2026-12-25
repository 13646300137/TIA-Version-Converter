//go:build windows

package tia

import (
	"crypto/sha256"
	"encoding/base64"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/sys/windows/registry"
)

// opennessTools 只给自家这几个宿主登记，别把系统程序也塞进去。
var opennessTools = []string{"tiaversionhost", "tiaprojectbuilder", "tiaconv", "tia版本转换"}

// EnsureOpennessAllow 把 exe 预先登记进 TIA Openness 授权名单，省掉“Openness 访问”弹窗。
//
// 实测（V21.1）授权名单的真正结构是这个，三项缺一不可：
//
//	HKLM\SOFTWARE\Siemens\Automation\Openness\AllowList\<exe 文件名>\Entry
//	    Path         完整绝对路径
//	    DateModified 文件最后写入时间（UTC），格式 2006/01/02 15:04:05.000
//	    FileHash     文件内容 SHA-256 的 Base64
//
// V17/V19 的实测（点“全部确定”后查注册表）：它们不认 AllowList，而是在各自的
//   HKLM\SOFTWARE\Siemens\Automation\Openness\19.0\Whitelist\<exe 文件名>\Entry
// 下保存同样的 Path / DateModified / FileHash。只建同名的空键没用，V19 照旧弹
// “Openness access”，2 分钟不点就超时（TIAProjectBuilder19.exe 就是这么失败的）。
// 所以两处都要按当前文件重算并写入。
// 没有管理员权限时静默失败，调用方照常执行即可（用户手点一次“全部确定”也行）。
func EnsureOpennessAllow(exe string) bool {
	if exe == "" {
		return false
	}
	base := filepath.Base(exe)
	lower := strings.ToLower(base)
	if !strings.HasSuffix(lower, ".exe") || !opennessAllowedName(lower) {
		return false
	}
	abs, err := filepath.Abs(exe)
	if err != nil {
		return false
	}
	fi, err := os.Stat(abs)
	if err != nil || fi.IsDir() {
		return false
	}
	hash, err := fileSHA256Base64(abs)
	if err != nil {
		return false
	}
	when := fi.ModTime().UTC().Format("2006/01/02 15:04:05.000")

	// 已经登记且三项完全一致时，一律不碰注册表：
	// 实测在博途启动前写 Openness 注册表会让 TIA 判定授权状态变化，
	// 起来就报 NonRecoverableException: Connection to TiaPortal failed，
	// 而同一份 exe 手动跑却正常。所以先只读校验，对得上直接返回。
	// V17/V19 还必须有各自版本 Whitelist 下内容一致的 Entry，缺了照样弹窗。
	if alreadyAllowed(base, abs, when, hash) && versionWhitelistsMatch(base, abs, when, hash) {
		return true
	}

	const rootPath = `SOFTWARE\Siemens\Automation\Openness`
	root, err := registry.OpenKey(registry.LOCAL_MACHINE, rootPath, registry.READ|registry.WRITE)
	if err != nil {
		return false
	}
	defer root.Close()

	ok := true
	allow, _, err := registry.CreateKey(root, `AllowList`, registry.WRITE)
	if err != nil {
		return false
	}
	defer allow.Close()
	exeKey, _, err := registry.CreateKey(allow, base, registry.WRITE)
	if err != nil {
		return false
	}
	defer exeKey.Close()
	entry, _, err := registry.CreateKey(exeKey, `Entry`, registry.WRITE)
	if err != nil {
		return false
	}
	defer entry.Close()
	// 值已经对得上就别反复写，省得每次都改注册表
	curPath, _, _ := entry.GetStringValue("Path")
	curWhen, _, _ := entry.GetStringValue("DateModified")
	curHash, _, _ := entry.GetStringValue("FileHash")
	if !strings.EqualFold(curPath, abs) || curWhen != when || curHash != hash {
		if err := entry.SetStringValue("Path", abs); err != nil {
			ok = false
		}
		if err := entry.SetStringValue("DateModified", when); err != nil {
			ok = false
		}
		if err := entry.SetStringValue("FileHash", hash); err != nil {
			ok = false
		}
	}

	// 每个已装版本各有一份 Whitelist；V17/V19 只认这里带 Path/DateModified/FileHash 的 Entry
	if versions, err := root.ReadSubKeyNames(0); err == nil {
		for _, v := range versions {
			if v == "AllowList" || !looksLikeVersion(v) {
				continue
			}
			vk, err := registry.OpenKey(root, v+`\Whitelist`, registry.READ|registry.WRITE)
			if err != nil {
				if vk, _, err = registry.CreateKey(root, v+`\Whitelist`, registry.WRITE); err != nil {
					continue
				}
			}
			vexe, _, err := registry.CreateKey(vk, base, registry.WRITE)
			if err != nil {
				vk.Close()
				ok = false
				continue
			}
			ventry, _, err := registry.CreateKey(vexe, `Entry`, registry.WRITE)
			if err != nil {
				vexe.Close()
				vk.Close()
				ok = false
				continue
			}
			vp, _, _ := ventry.GetStringValue("Path")
			vw, _, _ := ventry.GetStringValue("DateModified")
			vh, _, _ := ventry.GetStringValue("FileHash")
			if !strings.EqualFold(vp, abs) || vw != when || vh != hash {
				if err := ventry.SetStringValue("Path", abs); err != nil {
					ok = false
				}
				if err := ventry.SetStringValue("DateModified", when); err != nil {
					ok = false
				}
				if err := ventry.SetStringValue("FileHash", hash); err != nil {
					ok = false
				}
			}
			ventry.Close()
			vexe.Close()
			vk.Close()
		}
	}
	return ok
}

// versionWhitelistsMatch 只读检查所有已装版本的 <版本>\Whitelist\<exe>\Entry 是否都与当前文件一致
func versionWhitelistsMatch(base, abs, when, hash string) bool {
	root, err := registry.OpenKey(registry.LOCAL_MACHINE, `SOFTWARE\Siemens\Automation\Openness`, registry.READ)
	if err != nil {
		return false
	}
	defer root.Close()
	versions, err := root.ReadSubKeyNames(0)
	if err != nil {
		return false
	}
	for _, v := range versions {
		if v == "AllowList" || !looksLikeVersion(v) {
			continue
		}
		k, err := registry.OpenKey(root, v+`\Whitelist\`+base+`\Entry`, registry.READ)
		if err != nil {
			return false
		}
		curPath, _, _ := k.GetStringValue("Path")
		curWhen, _, _ := k.GetStringValue("DateModified")
		curHash, _, _ := k.GetStringValue("FileHash")
		k.Close()
		if !strings.EqualFold(curPath, abs) || curWhen != when || curHash != hash {
			return false
		}
	}
	return true
}

// alreadyAllowed 只读检查授权名单里这一条是否已经和当前文件完全对得上
func alreadyAllowed(base, abs, when, hash string) bool {
	k, err := registry.OpenKey(registry.LOCAL_MACHINE,
		`SOFTWARE\Siemens\Automation\Openness\AllowList\`+base+`\Entry`, registry.READ)
	if err != nil {
		return false
	}
	defer k.Close()
	curPath, _, _ := k.GetStringValue("Path")
	curWhen, _, _ := k.GetStringValue("DateModified")
	curHash, _, _ := k.GetStringValue("FileHash")
	return strings.EqualFold(curPath, abs) && curWhen == when && curHash == hash
}

// fileSHA256Base64 算文件哈希，TIA 存的是 SHA-256 的 Base64
func fileSHA256Base64(path string) (string, error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer f.Close()
	h := sha256.New()
	if _, err := io.Copy(h, f); err != nil {
		return "", err
	}
	return base64.StdEncoding.EncodeToString(h.Sum(nil)), nil
}

func opennessAllowedName(lowerBase string) bool {
	for _, p := range opennessTools {
		if strings.HasPrefix(lowerBase, p) {
			return true
		}
	}
	return false
}

// looksLikeVersion 版本键形如 18.0 / 21 / 21.1
func looksLikeVersion(s string) bool {
	if s == "" {
		return false
	}
	for _, r := range s {
		if (r < '0' || r > '9') && r != '.' {
			return false
		}
	}
	return true
}

var _ = time.Now
