//go:build !windows

package tia

// EnsureOpennessAllow 非 Windows 上没有 Openness 授权名单，直接当成功处理。
func EnsureOpennessAllow(exe string) bool { return false }
