//go:build !windows

package tia

import (
	"os"
	"path/filepath"
)

// IsLinkedPath 非 Windows 平台用 EvalSymlinks 前后是否一致来判断。
func IsLinkedPath(p string) bool {
	if p == "" {
		return false
	}
	real, err := filepath.EvalSymlinks(p)
	if err != nil {
		return false
	}
	a, err1 := os.Stat(real)
	if err1 != nil {
		return false
	}
	b, err2 := os.Stat(p)
	if err2 != nil {
		return false
	}
	return !os.SameFile(a, b)
}
