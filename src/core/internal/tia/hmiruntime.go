package tia

// 源工程 HMI 运行设置读取 & 系统实例 DB 过滤。
//
// 起始画面 / 运行语言只在源工程 System\PEData.plf 里留有明文记录：
//   Administrator.ScreenView ... <起始画面名> ... DeviceProxy_StandardTP700_PE2001
//   HmiLanguageAndFontSettingsData ... zh-CN;en-US
// 这里只读取它们生成 GUI 计划（TiaGuiFix.exe 的 plan 文件），绝不修改 PLF；
// 目标工程由 TIA 自己的 GUI 会话写入并保存，属于 TIA 认可的方式。

import (
	"encoding/json"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
)

// HmiPlanEntry 一台屏需要写入的运行设置。
type HmiPlanEntry struct {
	Device      string
	StartScreen string
	Languages   string
}

type rawManifestDevice struct {
	Name string `json:"name"`
	Kind string `json:"kind"`
	HW   []struct {
		T string `json:"t"`
	} `json:"hw"`
}

var (
	reEngVersion  = regexp.MustCompile(`<Engineering\s+version="[^"]+"\s*/>`)
	rePlfName     = regexp.MustCompile(`[A-Za-z0-9_][A-Za-z0-9_ ()\-\.]{1,60}`)
	rePlfModel    = regexp.MustCompile(`DeviceProxy_Standard(K?TP\d+)`)
	rePlfCultures = regexp.MustCompile(`[a-z]{2}-[A-Z]{2}(?:;[a-z]{2}-[A-Z]{2})*`)
)

// 追加 SetLanguage 事件里用到的语言（保持顺序、去重）
func mergeRuntimeLangs(base string, exportedDir, device string) string {
	seen := map[string]bool{}
	var list []string
	add := func(s string) {
		for _, x := range strings.Split(s, ";") {
			x = strings.TrimSpace(x)
			if x == "" || seen[x] {
				continue
			}
			seen[x] = true
			list = append(list, x)
		}
	}
	add(base)
	dir := filepath.Join(exportedDir, "hmi", device)
	_ = filepath.Walk(dir, func(path string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() || !strings.EqualFold(filepath.Ext(path), ".xml") {
			return nil
		}
		raw, rerr := os.ReadFile(path)
		if rerr != nil || !strings.Contains(string(raw), "SetLanguage") {
			return nil
		}
		// 逐处扫 SetLanguage 事件的 CultureInfo 参数值（如 en-US），不依赖复杂正则
		for rest := string(raw); ; {
			k := strings.Index(rest, "SetLanguage")
			if k < 0 {
				break
			}
			rest = rest[k+len("SetLanguage"):]
			c := strings.Index(rest, `CultureInfo">`)
			if c < 0 || c > 1200 {
				continue
			}
			v := rest[c+len(`CultureInfo">`):]
			if len(v) >= 5 && v[2] == '-' && ((v[0] >= 'a' && v[0] <= 'z') || (v[0] >= 'A' && v[0] <= 'Z')) {
				add(v[:5])
			}
		}
		return nil
	})
	return strings.Join(list, ";")
}

// FilterSysxInstanceDBs 从系统块 XML 目录里挑出系统实例 DB，改写入目标版本后放到 dstDir。
// 系统 FB/FC 的程序体由目标版本库提供，不导入；只有 MB_SERVER_DB / T_CONFIG_DB 这类
// 实例 DB 需要随工程一起导入（已在 V21.1→V21 实测：导入后 PLC 编译错误从 4 条降到 0）。
func FilterSysxInstanceDBs(srcDir, dstDir, target string) (int, error) {
	entries, err := os.ReadDir(srcDir)
	if err != nil {
		return 0, err
	}
	if err := os.MkdirAll(dstDir, 0o755); err != nil {
		return 0, err
	}
	ver := strings.TrimSpace(target)
	if ver == "" {
		return 0, nil
	}
	n := 0
	for _, e := range entries {
		if e.IsDir() || !strings.EqualFold(filepath.Ext(e.Name()), ".xml") {
			continue
		}
		raw, rerr := os.ReadFile(filepath.Join(srcDir, e.Name()))
		if rerr != nil {
			continue
		}
		txt := string(raw)
		if !strings.Contains(txt, "<SW.Blocks.InstanceDB") {
			continue
		}
		out := reEngVersion.ReplaceAllString(txt, `<Engineering version="`+ver+`" />`)
		// 系统实例 DB 从源版本单独导出，不在主 manifest 流程里；这里也必须走与主
		// 导出文件相同的命名空间/系统库对齐。V21.1→V15.1 实测：漏掉 MB_SERVER 版本
		// 降档会报 "The library element 'DVER:MB_SERVER:V5.3' cannot be found"。
		out = alignSchema(out, target)
		out = stripUnsupportedAttrs(out, target)
		out = fixSclCaseSelectors(out, target)
		out = alignSystemLibs(out, target)
		if werr := os.WriteFile(filepath.Join(dstDir, e.Name()), []byte(out), 0o644); werr != nil {
			return n, werr
		}
		n++
	}
	return n, nil
}

// BuildHmiPlan 读取源工程 PLF + 导出清单，生成每台屏的起始画面/运行语言计划。
// exportedDir 是导出目录（含 hmi/<设备>/screens 与 tags）。
func BuildHmiPlan(projectFile string, manifestRaw []byte, exportedDir string) []HmiPlanEntry {
	var raw rawManifestDeviceList
	_ = json.Unmarshal(manifestRaw, &raw)

	// 设备名 -> 型号（TP700 / TP900 / TP1200 ...），来自 manifest 里硬件项订货号
	devModel := map[string]string{}
	models := map[string][]string{}
	for _, d := range raw.Devices {
		kl := strings.ToLower(d.Kind)
		if !(strings.Contains(kl, "hmi") || strings.Contains(kl, "comfort") || strings.Contains(kl, "unified") || strings.Contains(kl, "wincc")) {
			continue
		}
		m := ""
		for _, h := range d.HW {
			if mm := modelFromOrder(h.T); mm != "" {
				m = mm
				break
			}
		}
		devModel[d.Name] = m
		if m != "" {
			models[m] = append(models[m], d.Name)
		}
	}

	// 源 PLF 里读每台屏的起始画面与运行语言（只读）
	plfScreen := map[string]string{}
	plfLangs := ""
	plfPath := filepath.Join(filepath.Dir(projectFile), "System", "PEData.plf")
	if data, err := os.ReadFile(plfPath); err == nil && len(data) > 0 {
		s := string(data)
		const sv = "Administrator.ScreenView"
		const lf = "HmiLanguageAndFontSettingsData"
		for from := 0; ; {
			i := strings.Index(s[from:], sv)
			if i < 0 {
				break
			}
			i += from
			end := i + 260
			if end > len(s) {
				end = len(s)
			}
			seg := s[i+len(sv) : end]
			model := ""
			if j := rePlfModel.FindStringSubmatchIndex(seg); j != nil {
				model = seg[j[2]:j[3]]
			}
			name := ""
			for _, m := range rePlfName.FindAllString(seg, -1) {
				t := strings.TrimSpace(m)
				if t == "" || t == "Administrator" || strings.HasPrefix(t, "Siemens") || strings.Contains(t, "DeviceProxy") || strings.Contains(t, "Administrator.ScreenView") {
					continue
				}
				name = t
				break
			}
			if model != "" && name != "" {
				plfScreen[strings.ToUpper(model)] = name
			}
			from = i + len(sv)
		}
		if plfLangs == "" {
			for from := 0; ; {
				i := strings.Index(s[from:], lf)
				if i < 0 {
					break
				}
				i += from
				end := i + 300
				if end > len(s) {
					end = len(s)
				}
				if m := rePlfCultures.FindString(s[i+len(lf) : end]); m != "" && strings.Contains(m, "-") {
					plfLangs = m
					break
				}
				from = i + len(lf)
			}
		}
		if plfLangs == "" {
			if m := rePlfCultures.FindString(s); m != "" && strings.Contains(m, "-") {
				plfLangs = m
			}
		}
	}
	if plfLangs == "" {
		plfLangs = "zh-CN;en-US"
	}

	// 每台设备的实际画面文件名，用来校正 PLF 里明文名字尾部多出来的二进制字符
	screens := map[string][]string{}
	for _, d := range raw.Devices {
		dir := filepath.Join(exportedDir, "hmi", d.Name, "screens")
		ents, _ := os.ReadDir(dir)
		for _, e := range ents {
			if !e.IsDir() && strings.EqualFold(filepath.Ext(e.Name()), ".xml") {
				screens[d.Name] = append(screens[d.Name], strings.TrimSuffix(e.Name(), filepath.Ext(e.Name())))
			}
		}
		sort.Strings(screens[d.Name])
	}

	var out []HmiPlanEntry
	for _, d := range raw.Devices {
		kl := strings.ToLower(d.Kind)
		if !(strings.Contains(kl, "hmi") || strings.Contains(kl, "comfort") || strings.Contains(kl, "unified") || strings.Contains(kl, "wincc")) {
			continue
		}
		model := strings.ToUpper(devModel[d.Name])
		cand := plfScreen[model]
		start := matchScreenName(cand, screens[d.Name])
		if start == "" && len(screens[d.Name]) > 0 {
			// 优先 Home(1-8) 这类常规起始画面，其次按名称取第一个
			for _, sn := range screens[d.Name] {
				if strings.HasPrefix(strings.ToLower(sn), "home") {
					start = sn
					break
				}
			}
			if start == "" {
				start = screens[d.Name][0]
			}
		}
		if start == "" {
			continue
		}
		out = append(out, HmiPlanEntry{Device: d.Name, StartScreen: start, Languages: mergeRuntimeLangs(plfLangs, exportedDir, d.Name)})
	}
	// 按设备名倒序写：GUI 从项目树最下面那台开始处理，展开子节点不会影响上面设备的行位置
	sort.Slice(out, func(i, j int) bool { return out[i].Device > out[j].Device })
	return out
}

type rawManifestDeviceList struct {
	Devices []rawManifestDevice `json:"devices"`
}

func matchScreenName(cand string, stems []string) string {
	c := strings.TrimSpace(cand)
	if c == "" {
		return ""
	}
	if len(stems) == 0 {
		return c
	}
	for _, s := range stems {
		if strings.EqualFold(s, c) {
			return s
		}
	}
	// PLF 中名字后常紧跟一个二进制字节，按最长前缀匹配实际画面文件名
	best := ""
	for _, s := range stems {
		if s != "" && len(s) < len(c) && strings.EqualFold(c[:len(s)], s) && len(s) > len(best) {
			best = s
		}
	}
	if best != "" {
		return best
	}
	for _, s := range stems {
		if s != "" && (strings.HasPrefix(strings.ToLower(c), strings.ToLower(s)) || strings.HasPrefix(strings.ToLower(s), strings.ToLower(c))) {
			return s
		}
	}
	return ""
}

func modelFromOrder(t string) string {
	u := strings.ToUpper(strings.ReplaceAll(t, " ", ""))
	switch {
	case strings.Contains(u, "6AV2124-0GC01"):
		return "TP700"
	case strings.Contains(u, "6AV2124-0JC01"):
		return "TP900"
	case strings.Contains(u, "6AV2124-0MC01"):
		return "TP1200"
	case strings.Contains(u, "6AV2124-0KC01"):
		return "TP1500"
	case strings.Contains(u, "6AV2124-0QC01"):
		return "TP1900"
	case strings.Contains(u, "6AV2124-0UC02"):
		return "TP2200"
	case strings.Contains(u, "6AV2123-2GB03"):
		return "KTP700"
	case strings.Contains(u, "6AV2123-2JB03"):
		return "KTP900"
	case strings.Contains(u, "6AV2123-2MB03"):
		return "KTP1200"
	case strings.Contains(u, "6AV2123-2DB03"):
		return "KTP400"
	}
	return ""
}

// PlcDeviceCount 统计 manifest 里的 PLC 设备数（GUI 助手据此定位项目树中 HMI 从第几行开始）。
func PlcDeviceCount(manifestRaw []byte) int {
	var raw rawManifestDeviceList
	_ = json.Unmarshal(manifestRaw, &raw)
	n := 0
	for _, d := range raw.Devices {
		kl := strings.ToLower(d.Kind)
		if strings.Contains(kl, "plc") || strings.Contains(kl, "cpu") || strings.Contains(kl, "s7") {
			n++
		}
	}
	return n
}

// WriteHmiPlan 把计划写成 TiaGuiFix 的 plan.txt（设备\t起始画面\t语言），返回文件路径。
func WriteHmiPlan(hmiSrc string, plan []HmiPlanEntry, plcCount int) (string, error) {
	if len(plan) == 0 {
		return "", nil
	}
	path := filepath.Join(hmiSrc, "屏设置计划.txt")
	var sb strings.Builder
	sb.WriteString("# 设备名\t起始画面\t运行语言（源工程 PEData.plf 只读提取；目标由 TIA GUI 写入）\n")
	sb.WriteString("#PLC\t" + strconv.Itoa(plcCount) + "\n")
	for _, p := range plan {
		sb.WriteString(p.Device + "\t" + p.StartScreen + "\t" + p.Languages + "\n")
	}
	if err := os.WriteFile(path, []byte(sb.String()), 0o644); err != nil {
		return "", err
	}
	return path, nil
}
