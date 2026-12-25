//go:build windows

package tia

import (
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"
)

// IsLinkedPath 判断路径上任何一层是不是“被链接过去的”（junction / 符号链接 / 挂载点）。
//
// 为什么需要：工程副本放在 junction 或映射盘下面时，博途能打开工程，
// 但一调 Export 就报 “Connection to TiaPortal failed” 或块全部导出失败，
// 表面看像是 Openness 授权问题，实际是路径问题。这里按目录属性逐层查。
func IsLinkedPath(p string) bool {
	if p == "" {
		return false
	}
	abs, err := filepath.Abs(p)
	if err != nil {
		abs = p
	}
	vol := filepath.VolumeName(abs)
	rest := strings.TrimPrefix(abs, vol)
	cur := vol + string(filepath.Separator)
	for _, seg := range strings.Split(rest, string(filepath.Separator)) {
		if seg == "" {
			continue
		}
		cur = filepath.Join(cur, seg)
		attrs, err := windows.GetFileAttributes(windows.StringToUTF16Ptr(cur))
		if err != nil {
			// 路径还不存在就到头了：剩下的层等建出来再说，不算链接
			break
		}
		if attrs&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
			return true
		}
	}
	return false
}
