package tia

import (
	"bytes"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
)

// apExtRe 工程文件扩展名里的版本；V21.1 起是 .ap21_1 这种「大版本_次版本」写法
// compatRe 索引里的兼容版本
var (
	apExtRe  = regexp.MustCompile(`(?i)\.ap(\d{2})(?:_(\d+))?$`)
	compatRe = regexp.MustCompile(`ProjectCompatibilityVersion\s*=\s*"([^"]+)"`)
)

// InspectData 工程体检结果
type InspectData struct {
	Path          string   `json:"path"`
	Name          string   `json:"name"`
	Folder        string   `json:"folder"`
	ExtVersion    string   `json:"extVersion"`
	SourceVersion string   `json:"sourceVersion"`
	CompatVersion string   `json:"compatVersion"`
	MinRequired   string   `json:"minRequired"`
	SizeBytes     int64    `json:"sizeBytes"`
	SHA256        string   `json:"sha256"`
	Kind          string   `json:"kind"`
	HasProjectDB  bool     `json:"hasProjectDb"`
	UsedProducts  []string `json:"usedProducts"`
	Targets       []string       `json:"targets"`
	TargetOptions []TargetOption `json:"targetOptions"`
	Warnings      []string `json:"warnings"`
	Blockers      []string `json:"blockers"`
}


// MajorOf 把 "V21" / "21.0.0.0" 之类转成整数主版本，认不出来返回 0
func MajorOf(v string) int {
	v = strings.TrimSpace(strings.TrimPrefix(strings.ToUpper(strings.TrimSpace(v)), "V"))
	if i := strings.IndexAny(v, "."); i >= 0 {
		v = v[:i]
	}
	n, _ := strconv.Atoi(v)
	return n
}

// TargetFromExt 从工程文件名（xxx.ap18 / xxx.ap21_1）推出规范目标版本 V18 / V21.1；
// 认不出来返回空串。直接拿 "ap18" 去 CanonicalTarget 会变成 "AP18"（MajorOf 只认数字开头），所以单独走这条。
func TargetFromExt(path string) string {
	m := apExtRe.FindStringSubmatch(filepath.Clean(strings.TrimSpace(path)))
	if m == nil {
		return ""
	}
	v := "V" + m[1]
	if m[2] != "" {
		v += "." + m[2]
	}
	return v
}

// CanonicalTarget 规范成 V<大版本>[.<次版本>]：V21 还是 V21，V21.1 就是 V21.1。
// 两者后缀（.ap21 / .ap21_1）互不通用，不能收敛成同一个版本。
func CanonicalTarget(v string) string {
	n := MajorOf(v)
	if n == 0 {
		return strings.ToUpper(strings.TrimSpace(v))
	}
	if m := MinorOfVersion(v); m > 0 {
		return "V" + strconv.Itoa(n) + "." + strconv.Itoa(m)
	}
	return "V" + strconv.Itoa(n)
}

// Inspect 体检一个 .apXX 工程
func Inspect(path string) (*InspectData, error) {
	path = filepath.Clean(strings.Trim(strings.TrimSpace(path), `"`))
	info, err := os.Stat(path)
	if err != nil {
		return nil, Param("找不到工程文件：" + path)
	}
	if info.IsDir() {
		return nil, Param("请选择 .apXX 工程文件（在工程文件夹里）")
	}
	d := &InspectData{Path: path, Name: strings.TrimSuffix(filepath.Base(path), filepath.Ext(path)), Folder: filepath.Dir(path), SizeBytes: info.Size()}
	if m := apExtRe.FindStringSubmatch(path); m != nil {
		d.ExtVersion = "V" + m[1]
		if m[2] != "" {
			d.ExtVersion += "." + m[2]
		}
	}
	d.SHA256, _ = FileSHA256(path)

	head := readHead(path, 4096)
	// 博途存盘时会给 .apXX 加 UTF-8 BOM，判断格式前先剥掉
	head = bytes.TrimPrefix(head, []byte{0xEF, 0xBB, 0xBF})
	switch {
	case strings.HasPrefix(string(head), "<?xml"):
		d.Kind = "xml"
	case strings.HasPrefix(string(head), "SQLite format 3"):
		d.Kind = "sqlite"
	case len(head) > 3 && head[0] == 'P' && head[1] == 'K':
		d.Kind = "zip"
	default:
		d.Kind = "binary"
	}
	if d.Kind == "xml" {
		// 只读文件头，不能整篇 Unmarshal（大工程会截断）；用属性正则取索引版本
		if m := compatRe.FindSubmatch(head); m != nil {
			d.CompatVersion = string(m[1])
		}
	}
	if _, err := os.Stat(filepath.Join(d.Folder, "System", "PEData.plf")); err == nil {
		d.HasProjectDB = true
	}
	// ProjectInfo.txt 里记了真正的最低版本与用到的产品
	if raw, err := os.ReadFile(filepath.Join(d.Folder, "ProjectInfo.txt")); err == nil {
		txt := string(raw)
		// LastUsed 是这套工程上次存盘用的版本，比「最低要求版本」更贴近实际
		if v := regexp.MustCompile(`LastUsed:\s*\r?\n\s*-\s*Version:\s*(V[\d.]+)`).FindStringSubmatch(txt); v != nil {
			d.SourceVersion = v[1]
		}
		if v := regexp.MustCompile(`MinimumRequired:\s*\r?\n\s*-\s*Version:\s*(V[\d.]+)`).FindStringSubmatch(txt); v != nil {
			d.MinRequired = v[1]
		}
		for _, m := range regexp.MustCompile(`- Name:\s*(.+?)\s*\r?\n\s*Version:\s*(V[\d.]+)`).FindAllStringSubmatch(txt, -1) {
			d.UsedProducts = append(d.UsedProducts, strings.TrimSpace(m[1])+" "+m[2])
		}
	}
	// ProjectInfo.txt 只有 V19 以后才写，更早的工程靠索引里的 ProjectCompatibilityVersion 认版本
	if d.SourceVersion == "" && d.CompatVersion != "" {
		d.SourceVersion = CanonicalTarget(d.CompatVersion)
	}
	if d.SourceVersion == "" {
		d.SourceVersion = d.MinRequired
	}
	// 扩展名只在工程内部没有版本信息时兜底；有内部记录时，大版本一律以内部为准，
	// 只有同一大版本的次版本（.ap21_1 这类）才采信扩展名。
	// 否则把 V17 的工程改名成 .ap18，就会被当成 V18 去"降版"，实际是升级，直接报兼容性错误。
	if d.SourceVersion == "" {
		d.SourceVersion = d.ExtVersion
	} else if d.ExtVersion != "" {
		if MajorOf(d.ExtVersion) == MajorOf(d.SourceVersion) {
			if VersionValue(d.ExtVersion) > VersionValue(d.SourceVersion) {
				d.SourceVersion = d.ExtVersion
			}
		} else if MajorOf(d.ExtVersion) != 0 {
			d.Warnings = append(d.Warnings, "扩展名是 "+d.ExtVersion+"，工程内部记录是 "+d.SourceVersion+"，按工程内部版本处理")
		}
	}
	if d.SourceVersion != "" {
		d.SourceVersion = CanonicalTarget(d.SourceVersion)
	}

	if d.Kind != "xml" || !d.HasProjectDB {
		d.Blockers = append(d.Blockers, "工程结构不完整：缺少 .apXX 索引或 System/PEData.plf 数据，建议先归档/另存一份再转")
	}
	if d.SourceVersion == "" {
		d.Blockers = append(d.Blockers, "无法识别源版本")
	} else {
		// 候选目标不区分升/降：只要在产品支持区间内就列出来，能不能落地看本机有没有装那个版本
		d.TargetOptions = Options(d.SourceVersion)
		for _, opt := range d.TargetOptions {
			d.Targets = append(d.Targets, opt.Version)
		}
		if len(d.Targets) == 0 {
			d.Blockers = append(d.Blockers, "源版本不在转换支持区间（V15–V21）内，没有可用的目标版本")
		}
	}
	d.Warnings = append(d.Warnings,
		"转换只保证语法结构兼容，用到目标版本没有的新指令/新对象时，导入会在目标版本报错",
		"硬件组态（设备、模块、固件）不随程序对象迁移，需在目标版本按设备清单重建",
		"升版走“用目标版本打开旧工程再另存”，整套组态和对象原样保留；降版才走“导出 SimaticML → 按目标版本改写 → 重建工程”",
	)
	return d, nil
}


