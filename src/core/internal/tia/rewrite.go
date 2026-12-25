package tia

import (
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
)

// 只改「博途版本戳」这两类，绝不碰 <Member Version="5.0"> 这种指令/库版本，
// 也不碰 schema 命名空间里的 v5 —— 那些是模型版本，改了反而导入不了。
// 小版本（V21.1）也要能认出来：V21.1 存出来的工程会写 version="V21.1"，只按 V\d+ 匹配会漏改。
var (
	engineeringVerRe = regexp.MustCompile(`(<Engineering\s+version\s*=\s*["'])(V\d+(?:\.\d+)?)(["'])`)
	displayVerRe     = regexp.MustCompile(`(<DisplayVersion>)(V\d+(?:\.\d+)?)(</DisplayVersion>)`)
	anyStampRe       = regexp.MustCompile(`<Engineering\s+version\s*=\s*["'](V\d+(?:\.\d+)?)["']`)
	schemaNsRe       = regexp.MustCompile(`http://www\.siemens\.com/automation/Openness/[A-Za-z0-9./_]+`)
)

// RewriteResult 改版本的结果，带改写前后的版本戳分布，直接进报告当证据
type RewriteResult struct {
	Rewritten    int
	ChangedFiles int
	Schemas      []string
	Risks        []Risk
	StampsBefore map[string]int
	StampsAfter  map[string]int
}

// alignSchema 把程序网络/接口的模型命名空间降到目标版本认的那一档。
// 各版本 PublicAPI\Vxx\Schemas 与 Bin\Siemens.Simatic.Lang.Openness.Internal.dll 实测对应关系：
//   V16：Interface/v4、FlgNet/v4、StructuredText/v1
//   V17/V18：Interface/v5 可用（V17 schema 为 v4，但实测 v5 也能导入）、FlgNet/v3、StructuredText/v3
//   V19/V20/V21：保持导出原样（FlgNet/v5、StructuredText/v4）
// V21 导出的是 Interface/v5 + FlgNet/v5 + StructuredText/v4，直接喂给 V18 会报
// "The namespace '.../NetworkSource/FlgNet/v5' is incorrect."；喂给 V16 会报
// "not supported namespace version ... Interface/v5"。按目标版本分别降档。
func alignSchema(txt, target string) string {
	n := MajorOf(target)
	if n == 0 || n > 18 {
		return txt
	}
	// V15.1 及以下（15/15.1）：接口、网络、SCL 都只认 v3/v3/v1 档
	if n <= 15 {
		for _, pair := range [][2]string{
			{"Interface/v5", "Interface/v3"},
			{"Interface/v4", "Interface/v3"},
			{"NetworkSource/FlgNet/v5", "NetworkSource/FlgNet/v3"},
			{"NetworkSource/FlgNet/v4", "NetworkSource/FlgNet/v3"},
			{"NetworkSource/StructuredText/v4", "NetworkSource/StructuredText/v1"},
			{"NetworkSource/StructuredText/v3", "NetworkSource/StructuredText/v1"},
		} {
			txt = strings.ReplaceAll(txt,
				"http://www.siemens.com/automation/Openness/SW/"+pair[0],
				"http://www.siemens.com/automation/Openness/SW/"+pair[1])
		}
		return txt
	}
	// V16：接口定义、LAD/FBD 网络、SCL 网络分别降一档/一档/两档
	if n == 16 {
		for _, pair := range [][2]string{
			{"Interface/v5", "Interface/v4"},
			{"NetworkSource/FlgNet/v5", "NetworkSource/FlgNet/v4"},
			{"NetworkSource/FlgNet/v3", "NetworkSource/FlgNet/v4"},
			{"NetworkSource/StructuredText/v4", "NetworkSource/StructuredText/v1"},
			{"NetworkSource/StructuredText/v3", "NetworkSource/StructuredText/v1"},
		} {
			txt = strings.ReplaceAll(txt,
				"http://www.siemens.com/automation/Openness/SW/"+pair[0],
				"http://www.siemens.com/automation/Openness/SW/"+pair[1])
		}
		return txt
	}
	for _, ns := range []string{
		"NetworkSource/FlgNet/",
		"NetworkSource/StructuredText/",
	} {
		for _, v := range []string{"v4", "v5"} {
			txt = strings.ReplaceAll(txt,
				"http://www.siemens.com/automation/Openness/SW/"+ns+v,
				"http://www.siemens.com/automation/Openness/SW/"+ns+"v3")
		}
	}
	return txt
}

// V17 及以下的 SW.Blocks.InstanceDB 不接受 <Namespace /> 属性（V18 反而要求必须有该标识）：
// V21 导出的实例 DB 都带这一项，直接把 MB_SERVER_DB 之类导不进 V17。
// 只对 InstanceDB 块摘掉该属性，其他块（V17 能正常导入）不动。
var instanceDBRe = regexp.MustCompile(`(?s)<SW\.Blocks\.InstanceDB\b.*?</SW\.Blocks\.InstanceDB>`)
var namespaceElemRe = regexp.MustCompile(`(?m)^[ \t]*<Namespace\s*/>[ \t]*\r?\n|[ \t]*<Namespace\s*>\s*</Namespace>[ \t]*`)

func stripUnsupportedAttrs(txt, target string) string {
	n := MajorOf(target)
	if n == 0 || n >= 18 {
		return txt
	}
	return instanceDBRe.ReplaceAllStringFunc(txt, func(block string) string {
		return namespaceElemRe.ReplaceAllString(block, "")
	})
}

// 系统库实例 DB 的版本也必须落在目标版本自带的系统库范围内。
// 实测：V17 工程里的 MB_SERVER_DB 标记 OfSystemLibVersion=5.3，
// 而 V16 lib\Combining\content.xml 里 MB_SERVER 最高只有 V5.2；V16 导入会报
// "The library element 'DVER:MB_SERVER:V5.3' cannot be found"。
// 把实例 DB 的引用版本降到目标版本存在的 V5.2 后，V16 才能用自带系统库重建该实例 DB。
var mbServerLibRe = regexp.MustCompile(`(<OfSystemLibElement>MB_SERVER</OfSystemLibElement>\s*<OfSystemLibVersion>)([^<]+)(</OfSystemLibVersion>)`)

// MB_SERVER V5.3 的接口比 V16 自带的 V5.2 多出 overflow_buffer / overflow_size_bytes 两个静态成员；
// 只把版本降成 5.2 但保留这两个成员，V16 会报
// "Element 'overflow_buffer' cannot be found. Please check the consistency of the type used."。
// 实测删掉这两个成员后，V16 重建 MB_SERVER_DB.xml 通过（20 个块 0 失败）。
var mbServerOverflowRe = regexp.MustCompile(`[ \t]*<Member Name="(?:overflow_buffer|overflow_size_bytes)"[^>]*/>\r?\n?`)

// V15.1 的 MB_SERVER V5.1 还没有 V5.2 引入的 BytesReceived 成员；不删会报
// "Element 'BytesReceived' cannot be found"。实测删掉后 V15.1 重建 20 个块、1 台屏成功。
var mbServerBytesRe = regexp.MustCompile(`[ \t]*<Member Name="BytesReceived"[^>]*/>\r?\n?`)

func alignSystemLibs(txt, target string) string {
	n := MajorOf(target)
	if n == 0 || n >= 17 {
		return txt
	}
	// V16 lib\Combining\content.xml 的 MB_SERVER 最高 V5.2；V15.1 最高 V5.1
	ver := "5.2"
	if n <= 15 {
		ver = "5.1"
	}
	txt = mbServerLibRe.ReplaceAllString(txt, "${1}"+ver+"${3}")
	txt = mbServerOverflowRe.ReplaceAllString(txt, "")
	if n <= 15 {
		txt = mbServerBytesRe.ReplaceAllString(txt, "")
	}
	return txt
}

// V15.1 及以下的 SCL 编译器不接受 Byte/Word/DWord（位串）作为 CASE 选择表达式：
// 实测 V17→V15.1 的 Lib_Scale 编译报 "Invalid data type for CASE expression."，
// 其源码是 CASE Mode OF，Mode 在接口里声明为 Byte。西门子 S7-1200 手册注明
// “TIA 博图软件从 V16 版本开始支持位序列数据类型的变量”用于 CASE，因此仅对
// V15 及以下把选择器包一层 BYTE_TO_INT / WORD_TO_UINT / DWORD_TO_UDINT。
// Openness 导出的 SCL 令牌结构（V15.1 实测格式）：
//   <Access Scope="Call"><Instruction Name="BYTE_TO_INT"><Token Text="(" />
//   <NamelessParameter><Access Scope="LocalVariable">...</Access></NamelessParameter>
//   <Token Text=")" /></Instruction></Access>
var sclCaseSelRe = regexp.MustCompile(`(?s)<Token Text="CASE"[^>]*/>\s*(?:<Blank[^>]*/>\s*)*<Access Scope="LocalVariable" UId="(\d+)">\s*<Symbol[^>]*>\s*<Component Name="([^"]+)"[^>]*/>\s*</Symbol>\s*</Access>\s*(?:<Blank[^>]*/>\s*)*<Token Text="OF"[^>]*/>`)
var xmlUidRe = regexp.MustCompile(`UId="(\d+)"`)

func fixSclCaseSelectors(txt, target string) string {
	if MajorOf(target) == 0 || MajorOf(target) > 15 || !strings.Contains(txt, `Text="CASE"`) {
		return txt
	}
	maxUID := 0
	for _, m := range xmlUidRe.FindAllStringSubmatch(txt, -1) {
		if v, err := strconv.Atoi(m[1]); err == nil && v > maxUID {
			maxUID = v
		}
	}
	return sclCaseSelRe.ReplaceAllStringFunc(txt, func(full string) string {
		m := sclCaseSelRe.FindStringSubmatch(full)
		if len(m) < 3 {
			return full
		}
		varName := m[2]
		// 取本块接口里同名成员的数据类型（整块接口只在这个文件里）
		memRe := regexp.MustCompile(`<Member Name="` + regexp.QuoteMeta(varName) + `" Datatype="([^"]+)"`)
		mm := memRe.FindStringSubmatch(txt)
		if len(mm) < 2 {
			return full
		}
		var conv string
		switch strings.ToLower(mm[1]) {
		case "byte":
			conv = "BYTE_TO_INT"
		case "word":
			conv = "WORD_TO_UINT"
		case "dword":
			conv = "DWORD_TO_UDINT"
		default:
			return full
		}
		oldAccess := m[0][strings.Index(m[0], "<Access Scope=\"LocalVariable\""):]
		oldAccess = oldAccess[:strings.Index(oldAccess, "</Access>")+len("</Access>")]
		prefix := m[0][:strings.Index(m[0], "<Access Scope=\"LocalVariable\"")]
		suffix := m[0][strings.Index(m[0], "<Access Scope=\"LocalVariable\"")+len(oldAccess):]
		base := maxUID
		maxUID += 5
		wrapped := "<Access Scope=\"Call\" UId=\"" + strconv.Itoa(base+1) + "\"><Instruction Name=\"" + conv + "\" UId=\"" + strconv.Itoa(base+2) + "\"><Token Text=\"(\" UId=\"" + strconv.Itoa(base+3) + "\" /><NamelessParameter UId=\"" + strconv.Itoa(base+4) + "\">" + oldAccess + "</NamelessParameter><Token Text=\")\" UId=\"" + strconv.Itoa(base+5) + "\" /></Instruction></Access>"
		return prefix + wrapped + suffix
	})
}

// Rewrite 把导出目录里的 SimaticML 版本标记改到 target，并扫描高版本专有元素
func Rewrite(outDir string, files []File, target string) (RewriteResult, error) {
	return RewriteP(outDir, files, target, nil)
}

// RewriteP 带逐文件进度回调，界面据此显示正在改哪个文件。
// 文件之间互不依赖，按 CPU 核数并行处理，大工程文件多时能明显省时间。
func RewriteP(outDir string, files []File, target string, prog ProgressFunc) (RewriteResult, error) {
	target = CanonicalTarget(target)
	res := RewriteResult{StampsBefore: map[string]int{}, StampsAfter: map[string]int{}}
	schemas := map[string]bool{}
	riskHits := map[string]int{}

	type fileOut struct {
		before, after []string
		schemas       []string
		risk          []string
		rewritten     int
		changed       bool
	}
	outs := make([]fileOut, len(files))
	var mu sync.Mutex
	var firstErr error

	workers := runtime.NumCPU()
	if workers > 8 {
		workers = 8
	}
	if workers > len(files) {
		workers = len(files)
	}
	if workers < 1 {
		workers = 1
	}

	next := int32(-1)
	var wg sync.WaitGroup
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				i := int(atomic.AddInt32(&next, 1))
				if i >= len(files) {
					return
				}
				mu.Lock()
				stop := firstErr != nil
				if !stop {
					emit(prog, Progress{Step: "rewrite", Index: i + 1, Total: len(files), File: files[i].Path})
				}
				mu.Unlock()
				if stop {
					return
				}

				o, err := rewriteOne(outDir, files[i], target)
				mu.Lock()
				if err != nil {
					if firstErr == nil {
						firstErr = err
					}
				} else {
					outs[i] = o
				}
				mu.Unlock()
			}
		}()
	}
	wg.Wait()
	if firstErr != nil {
		return res, firstErr
	}

	for _, o := range outs {
		for _, v := range o.before {
			res.StampsBefore[v]++
		}
		for _, v := range o.after {
			res.StampsAfter[v]++
		}
		for _, s := range o.schemas {
			schemas[s] = true
		}
		for _, k := range o.risk {
			riskHits[k]++
		}
		res.Rewritten += o.rewritten
		if o.changed {
			res.ChangedFiles++
		}
	}

	for k := range schemas {
		res.Schemas = append(res.Schemas, k)
	}
	sort.Strings(res.Schemas)
	res.Risks = scanRisks(riskHits, target)
	return res, nil
}

// rewriteOne 处理单个文件，返回统计结果（不共享状态，可并发调用）
func rewriteOne(outDir string, f File, target string) (struct {
	before, after []string
	schemas       []string
	risk          []string
	rewritten     int
	changed       bool
}, error) {
	var o struct {
		before, after []string
		schemas       []string
		risk          []string
		rewritten     int
		changed       bool
	}
	full := filepath.Join(outDir, filepath.FromSlash(f.Path))
	raw, err := os.ReadFile(full)
	if err != nil {
		return o, err
	}
	txt := string(raw)
	for _, m := range anyStampRe.FindAllStringSubmatch(txt, -1) {
		o.before = append(o.before, m[1])
	}
	for _, kw := range []string{"NamedValueConstant", "SoftwareUnit", "S7_1200_G2", "SW.Blocks.SoftwareUnit"} {
		if strings.Contains(txt, kw) {
			o.risk = append(o.risk, kw)
		}
	}

	n := 0
	txt = engineeringVerRe.ReplaceAllStringFunc(txt, func(s string) string {
		m := engineeringVerRe.FindStringSubmatch(s)
		if m[2] == target {
			return s
		}
		n++
		return m[1] + target + m[3]
	})
	if fixed := alignSchema(txt, target); fixed != txt {
		txt = fixed
		n++
	}
	txt = displayVerRe.ReplaceAllStringFunc(txt, func(s string) string {
		m := displayVerRe.FindStringSubmatch(s)
		if m[2] == target {
			return s
		}
		n++
		return m[1] + target + m[3]
	})
	if fixed := alignSchema(txt, target); fixed != txt {
		txt = fixed
		n++
	}
	if fixed := fixSclCaseSelectors(txt, target); fixed != txt {
		txt = fixed
		n++
	}
	if fixed := stripUnsupportedAttrs(txt, target); fixed != txt {
		txt = fixed
		n++
	}
	if fixed := alignSystemLibs(txt, target); fixed != txt {
		txt = fixed
		n++
	}
	if n > 0 {
		if err := os.WriteFile(full, []byte(txt), 0o644); err != nil {
			return o, err
		}
		o.rewritten = n
		o.changed = true
	}
	o.schemas = schemaNsRe.FindAllString(txt, -1)
	for _, m := range anyStampRe.FindAllStringSubmatch(txt, -1) {
		o.after = append(o.after, m[1])
	}
	return o, nil
}

// scanRisks 高版本专有元素。判断依据是源码里出现的标记名与引入版本，
// 命中就点名到块级别，让用户知道哪类对象会卡在导入那一步。
func scanRisks(hits map[string]int, target string) []Risk {
	tm := MajorOf(target)
	var risks []Risk
	if hits["NamedValueConstant"] > 0 && tm < 19 {
		risks = append(risks, Risk{Level: "block", Title: "使用了命名值类型（V19 起）",
			Detail: "目标版本低于 V19，命名值常量无法识别，导入会失败。请先在源工程改用普通常量。", Hit: hits["NamedValueConstant"]})
	}
	if hits["SoftwareUnit"] > 0 && tm < 19 {
		risks = append(risks, Risk{Level: "warn", Title: "含软件单元（V19 起）",
			Detail: "软件单元结构在 V18 及以下没有对应概念，导入后可能被拍平到主程序。", Hit: hits["SoftwareUnit"]})
	}
	if hits["S7_1200_G2"] > 0 && tm < 20 {
		risks = append(risks, Risk{Level: "block", Title: "含 S7-1200 G2 设备（V20 起）",
			Detail: "G2 机型在更低版本不存在，相关块无法落地。", Hit: hits["S7_1200_G2"]})
	}
	if tm < 17 {
		risks = append(risks, Risk{Level: "warn", Title: "V16 及以下对 LAD/FBD 新指令支持有限",
			Detail: "V17 引入的部分指令与数据类型在 V15/V16 不存在，导入前建议先在目标版本建空工程试导。", Hit: 0})
	} else if tm < 18 {
		risks = append(risks, Risk{Level: "warn", Title: "目标 V17 的对象模型比 V18 少一层",
			Detail: "软件单元、部分变量表属性在 V17 没有对应结构，导入后会被拍平或忽略，需在目标版本实测。", Hit: 0})
	}
	return risks
}


