package tia

import "strings"

// Hint 把 Openness 抛出来的英文异常翻成一句能照着做的中文提示。
// 认不出来返回空串，调用方就把原话原样带出去。
func Hint(msg string) string {
	s := strings.ToLower(msg)
	switch {
	case strings.Contains(s, "owner") && strings.Contains(s, "member"):
		return "当前 Windows 用户不在『Siemens TIA Openness』用户组：compmgmt.msc → 本地用户和组 → 组 → Siemens TIA Openness → 添加该用户，注销重新登录后再转"
	case strings.Contains(s, "security") && (strings.Contains(s, "timed out") || strings.Contains(s, "timeout")):
		return "博途还没授权给本程序：第一次转换时屏幕上会弹『Openness 访问』窗，点『全部确定』；如果根本没弹窗，说明当前 Windows 用户不在 Siemens TIA Openness 用户组里"
	case strings.Contains(s, "access is denied") || strings.Contains(s, "access denied"):
		return "本程序没有 Openness 权限：把当前 Windows 用户加入 Siemens TIA Openness 用户组，注销重新登录再试"
	case strings.Contains(s, "connection to tiaportal failed") || (strings.Contains(s, "tiaportal") && strings.Contains(s, "connect")):
		return "连不上博途：程序不能放在网络盘、映射盘或指向别处的快捷文件夹里，请放到本机硬盘（桌面、D 盘）再试；同时确认源的博途版本能打开这个工程"
	case strings.Contains(s, "being used") || strings.Contains(s, "already open") || strings.Contains(s, "被占用"):
		return "工程正被另一个博途实例打开：先把博途关干净再转换"
	case strings.Contains(s, "cannot be opened") || strings.Contains(s, "cannot open"):
		return "博途打不开这个工程：多半是本机博途版本低于工程版本，或工程文件已损坏"
	}
	return ""
}

// WithHint 给业务错误补一句人话提示
func WithHint(prefix, detail string) error {
	msg := prefix + detail
	if h := Hint(detail); h != "" {
		msg = prefix + h
	}
	return Business(msg)
}
