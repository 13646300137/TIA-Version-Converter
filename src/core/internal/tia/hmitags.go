package tia

// 屏变量表“绝对寻址”改写。
//
// 为什么需要：降版后目标工程里的屏连接不是“集成连接”（Openness 造不出带伙伴站的 HMI 连接，
// 界面自动化点“站”也无效），而屏变量表按符号寻址导入时博途会去解析控制器符号，
// 必报 "The controller tag X was not found." 并把整个导入拖死。
// TIA 的 HMI 变量本来就有“绝对寻址”模式（I/Q/M 地址、DBx.DBy 地址），不走符号解析，
// 不依赖连接的伙伴站，所以把符号引用改写成绝对地址后再导入即可。
//
// 改写规则：
//   - 直接引用 PLC 变量表里的变量：用变量表里的绝对地址（%I0.0 → I0.0，%MW10 → MW10）；
//   - 引用 DB 成员（DB名.成员[.子成员][[i]]）：按标准访问（非优化）布局算出偏移，
//     拼成 DB<n>.DBX<字节>.<位> / DBB / DBW / DBD；
//   - 被引用的 DB 如果是“优化的块访问”，没有绝对地址：把导出的 DB XML 里
//     <MemoryLayout>Optimized</MemoryLayout> 改成 Standard（语义不变，只是开放绝对地址）。
//     布局算不出来（未知类型等）的 DB 不切，相关变量按“未解析”处理（从变量表移除）。
//   - 解析不了的变量从变量表里移除并记入 Unresolved，不让一颗老鼠屎坏掉整张表的导入。

import (
	"encoding/xml"
	"fmt"
	"html"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
)

// ---------- 轻量 DOM（标准库够用） ----------

type xnode struct {
	XMLName xml.Name
	Attrs   []xml.Attr `xml:",any,attr"`
	Kids    []*xnode   `xml:",any"`
}

func (n *xnode) attr(name string) string {
	for _, a := range n.Attrs {
		if a.Name.Local == name {
			return a.Value
		}
	}
	return ""
}

func (n *xnode) child(name string) *xnode {
	for _, k := range n.Kids {
		if k.XMLName.Local == name {
			return k
		}
	}
	return nil
}

func decodeTree(raw []byte) (*xnode, error) {
	dec := xml.NewDecoder(strings.NewReader(string(raw)))
	dec.Strict = false
	var root *xnode
	var stack []*xnode
	for {
		tok, err := dec.Token()
		if err == io.EOF {
			break
		}
		if err != nil {
			return nil, err
		}
		switch t := tok.(type) {
		case xml.StartElement:
			n := &xnode{XMLName: t.Name, Attrs: t.Attr}
			if len(stack) == 0 {
				root = n
			} else {
				p := stack[len(stack)-1]
				p.Kids = append(p.Kids, n)
			}
			stack = append(stack, n)
		case xml.EndElement:
			if len(stack) > 0 {
				stack = stack[:len(stack)-1]
			}
		}
	}
	if root == nil {
		return nil, fmt.Errorf("空 XML")
	}
	return root, nil
}

// ---------- DB 接口模型 ----------

type hmiMember struct {
	name     string
	datatype string
	children []*hmiMember

	// 标准布局结果
	byteOff int
	bitOff  int
	addrable bool // 能给出绝对地址（叶子：基础类型 / 数组元素）
	// 数组信息
	isArray  bool
	arrLo    int
	arrHi    int
	elemType string
	elemSize int
}

type hmiDB struct {
	name     string
	file     string
	number   int
	layout   string // Standard / Optimized
	members  []*hmiMember
	layoutOK bool
}

func buildMembers(nodes []*xnode) []*hmiMember {
	var out []*hmiMember
	for _, n := range nodes {
		if n.XMLName.Local != "Member" {
			continue
		}
		m := &hmiMember{name: n.attr("Name"), datatype: n.attr("Datatype")}
		var kids []*xnode
		for _, k := range n.Kids {
			if k.XMLName.Local == "Member" {
				kids = append(kids, k)
			}
		}
		m.children = buildMembers(kids)
		out = append(out, m)
	}
	return out
}

// staticMembers 从一棵导入/数据块 XML 树里取 Interface → Sections → Section(Static) 的成员
func staticMembers(root *xnode) []*xnode {
	var iface *xnode
	var find func(n *xnode) bool
	find = func(n *xnode) bool {
		if n.XMLName.Local == "Interface" && iface == nil {
			iface = n
			return true
		}
		for _, k := range n.Kids {
			if find(k) {
				return true
			}
		}
		return false
	}
	if !find(root) || iface == nil {
		return nil
	}
	secs := iface.child("Sections")
	if secs == nil {
		// 有的版本 Interface 直接带 Section
		secs = iface
	}
	for _, s := range secs.Kids {
		if s.XMLName.Local == "Section" && s.attr("Name") == "Static" {
			return s.Kids
		}
	}
	return nil
}

// ---------- 标准布局（S7-300 兼容 / S7-1200 非优化 DB） ----------

type layCursor struct{ b, bit int }

func (c *layCursor) placeBool() (int, int) {
	by, bi := c.b, c.bit
	c.bit++
	if c.bit == 8 {
		c.b++
		c.bit = 0
	}
	return by, bi
}

func (c *layCursor) alignTo(a int) {
	if c.bit > 0 {
		c.b++
		c.bit = 0
	}
	if a > 1 && c.b%a != 0 {
		c.b += a - c.b%a
	}
}

func (c *layCursor) finishStruct() {
	if c.bit > 0 {
		c.b++
		c.bit = 0
	}
	if c.b%2 == 1 {
		c.b++
	}
}

type scalarInfo struct {
	size  int
	align int
}

// 基础类型字节数与对齐：S7 标准布局里最大只按 2 字节对齐（字/双字都落在偶数地址）
var stdScalars = map[string]scalarInfo{
	"byte": {1, 1}, "sbyte": {1, 1}, "usint": {1, 1}, "sint": {1, 1}, "char": {1, 1},
	"word": {2, 2}, "int": {2, 2}, "uint": {2, 2}, "wchar": {2, 2}, "date": {2, 2}, "s5time": {2, 2},
	"dword": {4, 2}, "dint": {4, 2}, "udint": {4, 2}, "real": {4, 2}, "time": {4, 2}, "time_of_day": {4, 2},
	"lreal": {8, 2}, "lint": {8, 2}, "ulint": {8, 2}, "lword": {8, 2},
	"date_and_time": {8, 2}, "dtl": {12, 2},
	"iec_timer": {16, 2}, "iec_ltimer": {24, 2},
	"iec_counter": {6, 2}, "iec_ucounter": {6, 2}, "iec_dcounter": {12, 2}, "iec_udcounter": {12, 2},
	"iec_scounter": {3, 1}, "iec_uscounter": {3, 1},
}

var reArrayRe = regexp.MustCompile(`(?i)^Array\s*\[\s*(-?\d+)\s*\.\.\s*(-?\d+)\s*\]\s*of\s+(.+)$`)
var reMultiArrayRe = regexp.MustCompile(`(?i)^Array\s*\[\s*([^\]]+)\s*\]\s*of\s+(.+)$`)
var reArrayDimRe = regexp.MustCompile(`^\s*(-?\d+)\s*\.\.\s*(-?\d+)\s*$`)
var reStringRe = regexp.MustCompile(`(?i)^(W?String)(?:\s*\[\s*(\d+)\s*\])?$`)

type layoutCtx struct {
	udts map[string][]*hmiMember // UDT 名 → 成员树（可复用，放置时现场克隆）
}

func (lc *layoutCtx) cloneMembers(src []*hmiMember) []*hmiMember {
	out := make([]*hmiMember, 0, len(src))
	for _, m := range src {
		c := *m
		if len(m.children) > 0 {
			c.children = lc.cloneMembers(m.children)
		}
		out = append(out, &c)
	}
	return out
}

// placeMember 放置成员并回填偏移；返回错误表示类型不认识（无法算出标准布局）
func (lc *layoutCtx) placeMember(m *hmiMember, c *layCursor) error {
	dt := strings.TrimSpace(m.datatype)
	low := strings.ToLower(dt)

	if low == "bool" {
		m.byteOff, m.bitOff = c.placeBool()
		m.addrable = true
		return nil
	}
	if low == "struct" || len(m.children) > 0 {
		c.alignTo(2)
		for _, k := range m.children {
			if err := lc.placeMember(k, c); err != nil {
				return err
			}
		}
		c.finishStruct()
		return nil
	}
	if sm := reStringRe.FindStringSubmatch(dt); sm != nil {
		n := 254
		if sm[2] != "" {
			n, _ = strconv.Atoi(sm[2])
		}
		if strings.HasPrefix(strings.ToLower(sm[1]), "w") {
			c.alignTo(2)
			m.byteOff = c.b
			c.b += 2*n + 4
		} else {
			c.alignTo(1)
			m.byteOff = c.b
			c.b += n + 2
		}
		m.addrable = true
		return nil
	}
	if mam := reMultiArrayRe.FindStringSubmatch(dt); mam != nil && strings.Contains(mam[1], ",") {
		total := 1
		okDims := true
		for _, part := range strings.Split(mam[1], ",") {
			dm := reArrayDimRe.FindStringSubmatch(part)
			if dm == nil {
				okDims = false
				break
			}
			lo, _ := strconv.Atoi(dm[1])
			hi, _ := strconv.Atoi(dm[2])
			if hi < lo {
				total = 0
			} else {
				total *= hi - lo + 1
			}
		}
		if okDims {
			el := strings.TrimSpace(mam[2])
			elLow := strings.ToLower(el)
			m.isArray = true
			m.addrable = false
			if elLow == "bool" {
				m.byteOff, m.bitOff = c.b, c.bit
				for i := 0; i < total; i++ {
					c.placeBool()
				}
				return nil
			}
			if si, ok := stdScalars[elLow]; ok {
				c.alignTo(si.align)
				m.byteOff = c.b
				m.elemSize = si.size
				c.b += si.size * total
				return nil
			}
			return fmt.Errorf("多维数组元素类型不支持：%s", el)
		}
	}
	if am := reArrayRe.FindStringSubmatch(dt); am != nil {
		lo, _ := strconv.Atoi(am[1])
		hi, _ := strconv.Atoi(am[2])
		el := strings.TrimSpace(am[3])
		cnt := hi - lo + 1
		if cnt < 0 {
			cnt = 0
		}
		m.isArray = true
		m.arrLo, m.arrHi, m.elemType = lo, hi, el
		elLow := strings.ToLower(el)
		if elLow == "bool" {
			m.byteOff, m.bitOff = c.b, c.bit
			for i := 0; i < cnt; i++ {
				c.placeBool()
			}
			m.addrable = true
			return nil
		}
		if si, ok := stdScalars[elLow]; ok {
			c.alignTo(si.align)
			m.byteOff = c.b
			m.elemSize = si.size
			c.b += si.size * cnt
			m.addrable = true
			return nil
		}
		if esm := reStringRe.FindStringSubmatch(el); esm != nil {
			n := 254
			if esm[2] != "" {
				n, _ = strconv.Atoi(esm[2])
			}
			if strings.HasPrefix(strings.ToLower(esm[1]), "w") {
				c.alignTo(2)
				m.byteOff = c.b
				m.elemSize = 2*n + 4
			} else {
				c.alignTo(1)
				m.byteOff = c.b
				m.elemSize = n + 2
			}
			c.bit = 0
			c.b += m.elemSize * cnt
			m.addrable = true
			return nil
		}
		// 数组元素是 Struct / UDT：逐元素按标准布局排（HMI 不会直接对整元素取绝对地址）
		elLow = strings.ToLower(el)
		start := c.b
		for i := 0; i < cnt; i++ {
			if elLow == "struct" {
				c.alignTo(2)
				c.finishStruct()
				continue
			}
			um := lc.udtMembers(el)
			if um == nil {
				return fmt.Errorf("数组元素类型不认识：%s", el)
			}
			c.alignTo(2)
			tmp := lc.cloneMembers(um)
			for _, k := range tmp {
				if err := lc.placeMember(k, c); err != nil {
					return err
				}
			}
			c.finishStruct()
		}
		m.byteOff = start
		m.addrable = false
		return nil
	}
	if si, ok := stdScalars[low]; ok {
		c.alignTo(si.align)
		m.byteOff = c.b
		m.bitOff = 0
		c.b += si.size
		m.addrable = true
		return nil
	}
	// 用户 UDT
	if um := lc.udtMembers(dt); um != nil {
		c.alignTo(2)
		m.byteOff = c.b
		// 字段偏移按本次放置重算并保留（子成员可寻址）
		kids := lc.cloneMembers(um)
		for _, k := range kids {
			if err := lc.placeMember(k, c); err != nil {
				return err
			}
		}
		c.finishStruct()
		m.children = kids
		m.addrable = false
		return nil
	}
	return fmt.Errorf("类型不认识：%s", dt)
}

func (lc *layoutCtx) udtMembers(name string) []*hmiMember {
	if lc.udts == nil {
		return nil
	}
	clean := strings.Trim(strings.TrimSpace(name), `"`)
	if v, ok := lc.udts[clean]; ok {
		return v
	}
	return nil
}

func layoutMembers(lc *layoutCtx, members []*hmiMember) error {
	c := &layCursor{}
	for _, m := range members {
		if err := lc.placeMember(m, c); err != nil {
			return err
		}
	}
	return nil
}

// ---------- 从导出目录读 PLC 变量表 / DB / UDT ----------

var (
	rePlcTagBlock = regexp.MustCompile(`(?s)<SW\.Tags\.PlcTag\b[^>]*>.*?</SW\.Tags\.PlcTag>`)
	reXmlName     = regexp.MustCompile(`<Name>([^<]*)</Name>`)
	reLogAddrTag  = regexp.MustCompile(`<LogicalAddress>([^<]*)</LogicalAddress>`)
	reDBLayout    = regexp.MustCompile(`<MemoryLayout>\s*([A-Za-z]+)\s*</MemoryLayout>`)
	reDBNumber    = regexp.MustCompile(`<Number>(\d+)</Number>`)
	// 优化 DB 独有：<MemoryReserve>0</MemoryReserve>（连同它前面的缩进和后面的换行一起删）
	reMemoryReserve = regexp.MustCompile(`[ \t]*<MemoryReserve>[^<]*</MemoryReserve>\r?\n?`)
)

// loadPlcTagAddrs 读导出目录下所有 *.tags.xml：变量名 → 绝对地址（去掉 % 前缀）
func loadPlcTagAddrs(swDir string) map[string]string {
	out := map[string]string{}
	filepath.Walk(swDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		if !strings.HasSuffix(strings.ToLower(p), ".tags.xml") {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return nil
		}
		for _, blk := range rePlcTagBlock.FindAllString(string(raw), -1) {
			nm := reXmlName.FindStringSubmatch(blk)
			ad := reLogAddrTag.FindStringSubmatch(blk)
			if nm == nil || ad == nil {
				continue
			}
			addr := strings.TrimSpace(html.UnescapeString(ad[1]))
			addr = strings.TrimPrefix(addr, "%")
			name := strings.TrimSpace(html.UnescapeString(nm[1]))
			if name != "" && addr != "" {
				out[name] = addr
			}
		}
		return nil
	})
	return out
}

// loadUDTs 读 *.udt.xml 的接口成员（供 DB 布局里遇到 UDT 时展开）
func loadUDTs(swDir string) map[string][]*hmiMember {
	out := map[string][]*hmiMember{}
	filepath.Walk(swDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		if !strings.HasSuffix(strings.ToLower(p), ".udt.xml") {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return nil
		}
		root, derr := decodeTree(raw)
		if derr != nil {
			return nil
		}
		secs := staticMembers(root)
		if len(secs) == 0 {
			return nil
		}
		name := strings.TrimSuffix(filepath.Base(p), ".udt.xml")
		// 文档里的 <Name> 更准（文件名可能被清洗过）
		if m := regexp.MustCompile(`<Name>([^<]+)</Name>\s*</AttributeList>`).FindStringSubmatch(string(raw)); m != nil {
			_ = m
		}
		out[name] = buildMembers(secs)
		return nil
	})
	return out
}

func loadDBs(swDir string, lc *layoutCtx) []*hmiDB {
	var dbs []*hmiDB
	filepath.Walk(swDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		low := strings.ToLower(p)
		if !strings.HasSuffix(low, ".xml") || strings.HasSuffix(low, ".tags.xml") || strings.HasSuffix(low, ".udt.xml") {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return nil
		}
		txt := string(raw)
		if !strings.Contains(txt, "<SW.Blocks.GlobalDB") {
			return nil
		}
		root, derr := decodeTree(raw)
		if derr != nil {
			return nil
		}
		db := &hmiDB{file: p, layout: "Optimized"}
		if m := reDBLayout.FindStringSubmatch(txt); m != nil {
			db.layout = m[1]
		}
		if m := reDBNumber.FindStringSubmatch(txt); m != nil {
			db.number, _ = strconv.Atoi(m[1])
		}
		db.name = strings.TrimSuffix(filepath.Base(p), ".xml")
		// 文档里的 Name 更权威
		if i := strings.Index(txt, "</Interface>"); i > 0 {
			tail := txt[i:]
			if nm := regexp.MustCompile(`<Name>([^<]+)</Name>`).FindStringSubmatch(tail); nm != nil {
				db.name = strings.TrimSpace(html.UnescapeString(nm[1]))
			}
		}
		secs := staticMembers(root)
		db.members = buildMembers(secs)
		if strings.EqualFold(db.layout, "Standard") {
			if lerr := layoutMembers(lc, db.members); lerr == nil {
				db.layoutOK = true
			}
		}
		dbs = append(dbs, db)
		return nil
	})
	return dbs
}

// ---------- 寻址解析 ----------

type fieldSeg struct {
	name     string
	hasIndex bool
	index    int
}

// splitControllerTag 解析 "DB".Read."Gate Way"[1] 这类控制器符号路径
func splitControllerTag(s string) []fieldSeg {
	var segs []fieldSeg
	i := 0
	n := len(s)
	for i < n {
		// 跳过空白与点
		for i < n && (s[i] == '.' || s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n') {
			i++
		}
		if i >= n {
			break
		}
		var sb strings.Builder
		if s[i] == '"' {
			i++
			for i < n && s[i] != '"' {
				sb.WriteByte(s[i])
				i++
			}
			if i < n {
				i++ // 收引号
			}
		} else {
			for i < n && s[i] != '.' && s[i] != '[' && s[i] != ' ' && s[i] != '\t' && s[i] != '\r' && s[i] != '\n' {
				sb.WriteByte(s[i])
				i++
			}
		}
		seg := fieldSeg{name: sb.String()}
		// 可选的 [n] 下标
		for i < n && s[i] == ' ' {
			i++
		}
		if i < n && s[i] == '[' {
			j := strings.IndexByte(s[i:], ']')
			if j > 0 {
				num, _ := strconv.Atoi(strings.TrimSpace(s[i+1 : i+j]))
				seg.hasIndex = true
				seg.index = num
				i += j + 1
			}
		}
		segs = append(segs, seg)
	}
	return segs
}

func addrKind(dt string) string {
	low := strings.ToLower(strings.TrimSpace(dt))
	switch {
	case low == "bool":
		return "X"
	case low == "byte" || low == "sbyte" || low == "usint" || low == "sint" || low == "char":
		return "B"
	case low == "word" || low == "int" || low == "uint" || low == "wchar" || low == "date" || low == "s5time":
		return "W"
	case low == "dword" || low == "dint" || low == "udint" || low == "real" || low == "time" || low == "time_of_day":
		return "D"
	}
	if reStringRe.MatchString(dt) {
		return "B"
	}
	return ""
}

var reHmiDataTypeName = regexp.MustCompile(`(?s)(<HmiDataType\b[^>]*>\s*<Name>)([^<]*)(</Name>)`)
var reHmiTagLength = regexp.MustCompile(`<Length>\d+</Length>`)

// dbFieldType 取 DB 成员路径末端成员的 PLC 数据类型（String / WString[n] 等）
func dbFieldType(db *hmiDB, segs []fieldSeg) string {
	if db == nil {
		return ""
	}
	cur := db.members
	var leaf *hmiMember
	for _, seg := range segs {
		var hit *hmiMember
		for _, m := range cur {
			if m.name == seg.name {
				hit = m
				break
			}
		}
		if hit == nil {
			return ""
		}
		leaf = hit
		if len(hit.children) > 0 {
			cur = hit.children
		}
	}
	if leaf == nil {
		return ""
	}
	return leaf.datatype
}

// alignHmiStringType 把屏变量的 HMI 字符串参数对齐到 DB 成员的实际字符串类型。
// 符号寻址时博途按符号走，两者不一致也编得过；改成绝对寻址后要按 HMI 类型校验地址区域。
// 注意：WinCC Comfort 只有 WString 这个 HMI 字符串类型，写成 String 导入会直接报
// "The HMI data type String was not found." 并把工程 Dispose；所以 HmiDataType 必须保持 WString，
// 只按 DB 成员长度调整 Length。
func alignHmiStringType(block, leafType string) string {
	sm := reStringRe.FindStringSubmatch(strings.TrimSpace(leafType))
	if sm == nil {
		return block
	}
	want := "WString"
	maxLen := 254
	if sm[2] != "" {
		maxLen, _ = strconv.Atoi(sm[2])
	}
	m := reHmiDataTypeName.FindStringSubmatch(block)
	if m == nil {
		return block
	}
	cur := strings.TrimSpace(m[2])
	if !strings.EqualFold(cur, "string") && !strings.EqualFold(cur, "wstring") {
		return block
	}
	if strings.EqualFold(cur, want) {
		return block
	}
	out := reHmiDataTypeName.ReplaceAllString(block, "${1}"+want+"${3}")
	if maxLen > 0 {
		out = reHmiTagLength.ReplaceAllString(out, fmt.Sprintf("<Length>%d</Length>", maxLen))
	}
	return out
}

// resolveDBField 把 DB 成员路径解析成绝对地址
func resolveDBField(db *hmiDB, segs []fieldSeg) (string, error) {
	if db == nil {
		return "", fmt.Errorf("DB 不存在")
	}
	if !db.layoutOK {
		return "", fmt.Errorf("DB %s 是优化访问，无法算标准布局", db.name)
	}
	cur := db.members
	var leaf *hmiMember
	elemByte, elemBit := 0, 0
	for k, seg := range segs {
		var hit *hmiMember
		for _, m := range cur {
			if m.name == seg.name {
				hit = m
				break
			}
		}
		if hit == nil {
			return "", fmt.Errorf("成员 %s 不存在", seg.name)
		}
		last := k == len(segs)-1
		if seg.hasIndex {
			if !hit.isArray {
				return "", fmt.Errorf("%s 不是数组", seg.name)
			}
			if strings.ToLower(hit.elemType) == "bool" {
				if !hit.addrable {
					return "", fmt.Errorf("布尔数组不可寻址")
				}
				if seg.index < hit.arrLo || seg.index > hit.arrHi {
					return "", fmt.Errorf("下标 %d 越界", seg.index)
				}
				bitIdx := hit.bitOff + (seg.index - hit.arrLo)
				elemByte = hit.byteOff + bitIdx/8
				elemBit = bitIdx % 8
				if last {
					return fmt.Sprintf("DB%d.DBX%d.%d", db.number, elemByte, elemBit), nil
				}
				return "", fmt.Errorf("不支持的数组元素访问")
			}
			if !hit.addrable || hit.elemSize <= 0 {
				return "", fmt.Errorf("%s 数组不可绝对寻址", seg.name)
			}
			if seg.index < hit.arrLo || seg.index > hit.arrHi {
				return "", fmt.Errorf("下标 %d 越界", seg.index)
			}
			elemByte = elemByte + hit.byteOff + (seg.index-hit.arrLo)*hit.elemSize
			if last {
				kind := addrKind(hit.elemType)
				if kind == "" {
					return "", fmt.Errorf("数组元素类型 %s 不可寻址", hit.elemType)
				}
				if kind == "X" {
					return fmt.Sprintf("DB%d.DBX%d.%d", db.number, elemByte, 0), nil
				}
				if reStringRe.MatchString(strings.TrimSpace(hit.elemType)) {
					// V21 的 HMI 字符串绝对地址必须写成 DBx.DBX<起始字节>.0，
					// DBx.DBB<字节> 会被判为地址无效。
					return fmt.Sprintf("DB%d.DBX%d.0", db.number, elemByte), nil
				}
				return fmt.Sprintf("DB%d.DB%s%d", db.number, kind, elemByte), nil
			}
			return "", fmt.Errorf("不支持的数组元素访问")
		}
		if last {
			leaf = hit
			break
		}
		if len(hit.children) == 0 {
			return "", fmt.Errorf("%s 没有子成员", seg.name)
		}
		cur = hit.children
		_ = last
	}
	_ = elemBit
	if leaf == nil {
		return "", fmt.Errorf("路径为空")
	}
	if !leaf.addrable {
		return "", fmt.Errorf("%s 是结构/复杂类型，不能整块绝对寻址", leaf.name)
	}
	kind := addrKind(leaf.datatype)
	if kind == "" {
		return "", fmt.Errorf("类型 %s 不可绝对寻址", leaf.datatype)
	}
	base := leaf.byteOff // 非数组叶子不走 elemByte
	if kind == "X" {
		return fmt.Sprintf("DB%d.DBX%d.%d", db.number, base, leaf.bitOff), nil
	}
	if reStringRe.MatchString(strings.TrimSpace(leaf.datatype)) {
		// V21 的 HMI 字符串绝对地址必须写成 DBx.DBX<起始字节>.0，
		// DBx.DBB<字节> 会被判为地址无效。
		return fmt.Sprintf("DB%d.DBX%d.0", db.number, base), nil
	}
	return fmt.Sprintf("DB%d.DB%s%d", db.number, kind, base), nil
}

// ---------- 屏变量表改写 ----------

var (
	reHmiTagBlock   = regexp.MustCompile(`(?s)<Hmi\.Tag\.Tag\b[^>]*>.*?</Hmi\.Tag\.Tag>`)
	reAddrModeElem  = regexp.MustCompile(`<AddressAccessMode>([^<]*)</AddressAccessMode>`)
	reLogAddrSelf   = regexp.MustCompile(`<LogicalAddress\s*/>`)
	reLogAddrElem   = regexp.MustCompile(`<LogicalAddress>[^<]*</LogicalAddress>`)
	reControllerTag = regexp.MustCompile(`(?s)\s*<ControllerTag\b[^>]*>\s*<Name>([^<]*)</Name>\s*</ControllerTag>`)
)

// HmiRewriteResult 屏变量绝对寻址改写的结果（进日志 / 报告）
type HmiRewriteResult struct {
	Devices      int
	Total        int      // 参与改写的符号寻址变量数
	Rewritten    int      // 成功改成绝对地址的
	Removed      []string // 解析不了、已从变量表移除的变量
	DBSwitched   []string // 从优化访问切成标准访问的 DB
	FilesChanged int
	Unresolved   []string // 被引用但缺 DB / 成员的引用明细
}

// RewriteHmiTags 就地改写导出目录里屏变量表：符号寻址 → 绝对寻址。
// 同时会把被引用的优化 DB 的导出 XML 改成标准访问（这样才能算偏移）。
func RewriteHmiTags(exportDir string) (HmiRewriteResult, error) {
	var res HmiRewriteResult
	swDir := filepath.Join(exportDir, "sw")
	hmiDir := filepath.Join(exportDir, "hmi")
	if st, err := os.Stat(hmiDir); err != nil || !st.IsDir() {
		return res, nil
	}
	plcTags := loadPlcTagAddrs(swDir)
	lc := &layoutCtx{udts: loadUDTs(swDir)}
	dbs := loadDBs(swDir, lc)
	dbByName := map[string]*hmiDB{}
	for _, db := range dbs {
		dbByName[db.name] = db
	}

	// 收集所有要改写的变量表文件
	type tagFile struct {
		path string
		txt  string
	}
	var files []tagFile
	filepath.Walk(hmiDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		if !strings.HasSuffix(strings.ToLower(p), ".xml") {
			return nil
		}
		if filepath.Base(filepath.Dir(p)) != "tags" {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return nil
		}
		txt := string(raw)
		if !strings.Contains(txt, "Symbolic") || (!strings.Contains(txt, "<ControllerTag") && !strings.Contains(txt, "<Connection")) {
			return nil
		}
		files = append(files, tagFile{path: p, txt: txt})
		return nil
	})
	if len(files) == 0 {
		return res, nil
	}
	devSeen := map[string]bool{}
	for _, f := range files {
		dev := filepath.Base(filepath.Dir(filepath.Dir(f.path)))
		devSeen[dev] = true
	}
	res.Devices = len(devSeen)

	// 先看哪些优化 DB 被引用了：能算出标准布局的就切 Standard
	needDB := map[string]bool{}
	for _, f := range files {
		for _, blk := range reHmiTagBlock.FindAllString(f.txt, -1) {
			m := reControllerTag.FindStringSubmatch(blk)
			if m != nil {
				ct := strings.TrimSpace(html.UnescapeString(m[1]))
				if strings.Contains(ct, ".") {
					segs := splitControllerTag(ct)
					if len(segs) > 1 {
						needDB[segs[0].name] = true
					}
				}
				continue
			}
			// 缺 ControllerTag 的 Basic 屏变量：按“DB名_成员名”反推被引用的 DB
			if !strings.Contains(blk, "<Connection") {
				continue
			}
			nm := reHmiTagName.FindStringSubmatch(blk)
			if nm == nil {
				continue
			}
			tagName := strings.TrimSpace(html.UnescapeString(nm[1]))
			for dn := range dbByName {
				if strings.HasPrefix(tagName, dn+"_") {
					needDB[dn] = true
				}
			}
		}
	}
	for name := range needDB {
		db := dbByName[name]
		if db == nil {
			continue
		}
		if strings.EqualFold(db.layout, "Standard") {
			if !db.layoutOK {
				// 标准 DB 但布局算不出来：原因记下
				if lerr := layoutMembers(lc, db.members); lerr != nil {
					res.Unresolved = append(res.Unresolved, fmt.Sprintf("DB %s 标准布局无法计算：%v", name, lerr))
				} else {
					db.layoutOK = true
				}
			}
			continue
		}
		if lerr := layoutMembers(lc, db.members); lerr != nil {
			res.Unresolved = append(res.Unresolved, fmt.Sprintf("DB %s 不能切标准访问：%v", name, lerr))
			continue
		}
		raw, rerr := os.ReadFile(db.file)
		if rerr != nil {
			continue
		}
		old := reDBLayout.FindString(string(raw))
		if old == "" {
			continue
		}
		newTxt := strings.Replace(string(raw), old, "<MemoryLayout>Standard</MemoryLayout>", 1)
		// 优化 DB 的导出带 <MemoryReserve>0</MemoryReserve>，而标准 DB 的导出没有这个元素；
		// 带着它导入，博途会报 'set_MemoryReserve' is not supported（MemoryReserve 只读）。
		newTxt = reMemoryReserve.ReplaceAllString(newTxt, "")
		if werr := os.WriteFile(db.file, []byte(newTxt), 0o644); werr != nil {
			res.Unresolved = append(res.Unresolved, fmt.Sprintf("DB %s 布局改写失败：%v", name, werr))
			continue
		}
		db.layout = "Standard"
		db.layoutOK = true
		res.DBSwitched = append(res.DBSwitched, fmt.Sprintf("%s（DB%d）优化访问→标准访问", db.name, db.number))
	}

	// 逐文件改写变量
	for _, f := range files {
		var missing []string
		changed := false
		outTxt := reHmiTagBlock.ReplaceAllStringFunc(f.txt, func(block string) string {
			modeM := reAddrModeElem.FindStringSubmatch(block)
			if modeM == nil || !strings.EqualFold(modeM[1], "Symbolic") {
				return block
			}
			ctM := reControllerTag.FindStringSubmatch(block)
			ct := ""
			if ctM != nil {
				ct = strings.TrimSpace(html.UnescapeString(ctM[1]))
			} else {
				// V21 Basic 面板（KTP900 Basic PN 实测）导出的屏变量表可能是符号寻址但缺少 <ControllerTag>，
				// 只在 <Connection> 非空时按外部变量处理，并从变量自身 <Name> 反查 PLC 变量/DB 成员。
				if !strings.Contains(block, "<Connection") {
					return block
				}
				nm := reHmiTagName.FindStringSubmatch(block)
				if nm == nil {
					return block
				}
				ct = strings.TrimSpace(html.UnescapeString(nm[1]))
			}
			res.Total++
			addr := ""
			leafType := ""
			if strings.Contains(ct, ".") {
				segs := splitControllerTag(ct)
				if len(segs) > 1 {
					db := dbByName[segs[0].name]
					leafType = dbFieldType(db, segs[1:])
					a, aerr := resolveDBField(db, segs[1:])
					if aerr != nil {
						res.Unresolved = append(res.Unresolved, fmt.Sprintf("%s：%v", ct, aerr))
						missing = append(missing, ct)
					} else {
						addr = a
					}
				}
			} else if a, ok := plcTags[ct]; ok {
				addr = a
			} else {
				// 兜底：DB 成员变量在屏里常命名为“DB名_成员名”（如 DB_Set_Press1_Scale、Statistics_BitSum）。
				// 按 DB 名从长到短匹配前缀，余下部分按 DB 成员路径解析绝对地址。
				dbNames := make([]string, 0, len(dbByName))
				for dn := range dbByName {
					dbNames = append(dbNames, dn)
				}
				for i := 0; i < len(dbNames); i++ {
					for j := i + 1; j < len(dbNames); j++ {
						if len(dbNames[j]) > len(dbNames[i]) {
							dbNames[i], dbNames[j] = dbNames[j], dbNames[i]
						}
					}
				}
				for _, dn := range dbNames {
					prefix := dn + "_"
					if !strings.HasPrefix(ct, prefix) {
						continue
					}
					segs := splitControllerTag(ct[len(prefix):])
					if len(segs) == 0 {
						continue
					}
					db := dbByName[dn]
					if a, aerr := resolveDBField(db, segs); aerr == nil {
						addr = a
						leafType = dbFieldType(db, segs)
						break
					}
				}
				if addr == "" {
					res.Unresolved = append(res.Unresolved, fmt.Sprintf("%s：PLC 变量表/DB 里没有这个变量", ct))
					missing = append(missing, ct)
				}
			}
			if addr == "" {
				changed = true
				return "" // 解析不了：从变量表里拿掉，别让整张表导不进去
			}
			nb := strings.Replace(block, modeM[0], "<AddressAccessMode>Absolute</AddressAccessMode>", 1)
			if reLogAddrSelf.MatchString(nb) {
				nb = reLogAddrSelf.ReplaceAllString(nb, "<LogicalAddress>"+addr+"</LogicalAddress>")
			} else if reLogAddrElem.MatchString(nb) {
				nb = reLogAddrElem.ReplaceAllString(nb, "<LogicalAddress>"+addr+"</LogicalAddress>")
			}
			nb = reControllerTag.ReplaceAllString(nb, "")
			// 字符串变量：HMI 类型与 Length 必须对齐 DB 成员实际的 S7 String / WString，
			// 否则绝对寻址编译报 "The address for tag ... is invalid."
			if leafType != "" {
				nb = alignHmiStringType(nb, leafType)
			}
			res.Rewritten++
			changed = true
			return nb
		})
		res.Removed = append(res.Removed, missing...)
		if !changed {
			continue
		}
		// 压缩因移除变量产生的连续空行（不影响 XML 语义）
		outTxt = regexp.MustCompile(`(\r?\n){3,}`).ReplaceAllString(outTxt, "\n\n")
		if werr := os.WriteFile(f.path, []byte(outTxt), 0o644); werr != nil {
			return res, werr
		}
		res.FilesChanged++
	}
	return res, nil
}

var (
	reHmiTagID          = regexp.MustCompile(`<Hmi\.Tag\.Tag\b[^>]*\bID="([^"]*)"`)
	reHmiTagName        = regexp.MustCompile(`(?s)<Name>([^<]*)</Name>`)
	reAnyControllerTag  = regexp.MustCompile(`(?s)\s*<ControllerTag\b[^>]*>.*?</ControllerTag>`)
	reAnyControllerSelf = regexp.MustCompile(`<ControllerTag\b[^>]*/\s*>`)
	reLogAddrValue      = regexp.MustCompile(`<LogicalAddress>\s*([^<]+?)\s*</LogicalAddress>`)
)

// HmiSanitizeResult 屏变量表导入前的最后一道保险结果。
type HmiSanitizeResult struct {
	Files     int
	Tags      int
	Dropped   int
	Stripped  int
	Resolved  int
	Sample    []string
}

// SanitizeHmiTags 在屏变量表导入博途之前做最后一道清洗。
// 目的：不管前面的绝对寻址改写因为什么格式差异漏掉了，导入的文件里都不能再出现
// <ControllerTag> 或非绝对寻址的变量——否则 V17 的 Hmi.Tag.TagTable.Import 会抛
// NonRecoverableException，并把整个 Openness Project 拖到 dispose。
// 规则：
//   - 带 ControllerTag 且仍是 Absolute 的：删掉 ControllerTag 保留；
//   - 没有 ControllerTag、也没有逻辑地址的 Symbolic 变量：HMI 内部变量，原样保留；
//   - 带 ControllerTag 但非 Absolute 的：整条变量删掉（不再让博途解析符号/块）；
//   - 其余非 Absolute、或没有有效 LogicalAddress 的外部变量：整条变量删掉。
func SanitizeHmiTags(rootDir, plcDir string) (HmiSanitizeResult, error) {
	var res HmiSanitizeResult
	hmiDir := filepath.Join(rootDir, "hmi")
	if st, err := os.Stat(hmiDir); err != nil || !st.IsDir() {
		return res, nil
	}
	if plcDir == "" {
		plcDir = rootDir
	}
	var dbByName map[string]*hmiDB
	plcTags := map[string]string{}
	if st, err := os.Stat(filepath.Join(plcDir, "sw")); err == nil && st.IsDir() {
		swDir := filepath.Join(plcDir, "sw")
		plcTags = loadPlcTagAddrs(swDir)
		lc := &layoutCtx{udts: loadUDTs(swDir)}
		dbs := loadDBs(swDir, lc)
		dbByName = map[string]*hmiDB{}
		for _, db := range dbs {
			dbByName[db.name] = db
		}
		for name, db := range dbByName {
			if strings.EqualFold(db.layout, "Standard") && !db.layoutOK {
				if layoutMembers(lc, db.members) == nil {
					db.layoutOK = true
				}
				_ = name
			}
		}
	}
	var errs []string
	walkErr := filepath.Walk(hmiDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		if !strings.HasSuffix(strings.ToLower(p), ".xml") || filepath.Base(filepath.Dir(p)) != "tags" {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			errs = append(errs, fmt.Sprintf("%s: %v", p, rerr))
			return nil
		}
		txt := string(raw)
		if !strings.Contains(txt, "<Hmi.Tag.Tag") {
			return nil
		}
		res.Files++
		out := reHmiTagBlock.ReplaceAllStringFunc(txt, func(block string) string {
			res.Tags++
			idM := reHmiTagID.FindStringSubmatch(block)
			id := ""
			if idM != nil {
				id = idM[1]
			}
			name := ""
			if nm := reHmiTagName.FindStringSubmatch(block); nm != nil {
				name = html.UnescapeString(strings.TrimSpace(nm[1]))
			}
			hasCtrl := strings.Contains(block, "<ControllerTag")
			modeM := reAddrModeElem.FindStringSubmatch(block)
			abs := modeM != nil && strings.EqualFold(strings.TrimSpace(modeM[1]), "Absolute")
			hasAddr := reLogAddrValue.MatchString(block)
			if hasCtrl && abs && hasAddr {
				nb := reAnyControllerTag.ReplaceAllString(block, "")
				nb = reAnyControllerSelf.ReplaceAllString(nb, "")
				res.Stripped++
				return nb
			}
			if abs && !hasCtrl && hasAddr {
				return block
			}
			// HMI 内部变量（如“内部变量”表里的 设置画面编号 / ConnectionIP）：没有 ControllerTag、
			// 也没有逻辑地址、寻址方式为 Symbolic，这是正常定义，绝不能当坏变量删掉。
			// 真正的 PLC 符号寻址变量一定带 ControllerTag；带 ControllerTag 的坏变量才需要清洗。
			if !hasCtrl && !hasAddr {
				return block
			}
			// 还有符号引用的：尽量用同工程的 DB/PLC 变量表解析成绝对地址，保住这条变量
			if hasCtrl && dbByName != nil {
				if cm := reControllerTag.FindStringSubmatch(block); cm != nil {
					ct := strings.TrimSpace(html.UnescapeString(cm[1]))
					addr, leafType := "", ""
					if strings.Contains(ct, ".") {
						segs := splitControllerTag(ct)
						if len(segs) > 1 {
							db := dbByName[segs[0].name]
							leafType = dbFieldType(db, segs[1:])
							if a, aerr := resolveDBField(db, segs[1:]); aerr == nil {
								addr = a
							}
						}
					} else if a, ok := plcTags[ct]; ok {
						addr = a
					}
					if addr != "" {
						nb := block
						if modeM != nil {
							nb = strings.Replace(nb, modeM[0], "<AddressAccessMode>Absolute</AddressAccessMode>", 1)
						}
						if reLogAddrSelf.MatchString(nb) {
							nb = reLogAddrSelf.ReplaceAllString(nb, "<LogicalAddress>"+addr+"</LogicalAddress>")
						} else if reLogAddrElem.MatchString(nb) {
							nb = reLogAddrElem.ReplaceAllString(nb, "<LogicalAddress>"+addr+"</LogicalAddress>")
						}
						nb = reControllerTag.ReplaceAllString(nb, "")
						if leafType != "" {
							nb = alignHmiStringType(nb, leafType)
						}
						res.Resolved++
						return nb
					}
				}
			}
			res.Dropped++
			if len(res.Sample) < 20 {
				ref := ""
				if cm := reControllerTag.FindStringSubmatch(block); cm != nil {
					ref = " ref=" + html.UnescapeString(strings.TrimSpace(cm[1]))
				}
				res.Sample = append(res.Sample, fmt.Sprintf("ID=%s name=%s mode=%s ctrl=%v addr=%v%s", id, name, strings.TrimSpace(modeFunc(modeM)), hasCtrl, hasAddr, ref))
			}
			return ""
		})
		// 兜底：删除块外残留的 ControllerTag
		out2 := reAnyControllerTag.ReplaceAllString(out, "")
		out2 = reAnyControllerSelf.ReplaceAllString(out2, "")
		if out2 != txt {
			out2 = regexp.MustCompile(`(\r?\n){3,}`).ReplaceAllString(out2, "\n\n")
			if werr := os.WriteFile(p, []byte(out2), 0o644); werr != nil {
				errs = append(errs, fmt.Sprintf("%s: %v", p, werr))
			}
		}
		return nil
	})
	if walkErr != nil {
		errs = append(errs, walkErr.Error())
	}
	if len(errs) > 0 {
		return res, fmt.Errorf("屏变量表清洗失败：%s", strings.Join(errs, "；"))
	}
	// 记录到临时目录，便于另一台电脑直接把结果发回来定位
	if res.Files > 0 {
		var sb strings.Builder
		fmt.Fprintf(&sb, "files=%d tags=%d dropped=%d stripped=%d resolved=%d\n", res.Files, res.Tags, res.Dropped, res.Stripped, res.Resolved)
		for _, s := range res.Sample {
			sb.WriteString("  " + s + "\n")
		}
		_ = os.WriteFile(filepath.Join(os.TempDir(), "tiaconv-hmitags.log"), []byte(sb.String()), 0o644)
	}
	return res, nil
}

func modeFunc(m []string) string {
	if m == nil || len(m) < 2 {
		return "(无)"
	}
	return m[1]
}

// SaveHmiSource 把改写后的屏变量表另存一份到 sidecar 目录（<工程>_屏变量源/hmi/<屏>/tags/*.xml），
// 供『屏转换』（tiaconv hmi）补导。同时带上 connections.txt，保留屏连接清单。
func SaveHmiSource(exportDir, dstDir string) error {
	srcHmi := filepath.Join(exportDir, "hmi")
	if st, err := os.Stat(srcHmi); err != nil || !st.IsDir() {
		return fmt.Errorf("导出目录里没有屏内容")
	}
	if err := os.RemoveAll(dstDir); err != nil {
		return err
	}
	n := 0
	err := filepath.Walk(srcHmi, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		rel, rerr := filepath.Rel(srcHmi, p)
		if rerr != nil {
			return nil
		}
		parts := strings.Split(filepath.ToSlash(rel), "/")
		// 保留 <dev>/tags/<file>.xml 以及 <dev>/connections.txt
		isTag := len(parts) == 3 && parts[1] == "tags" && strings.HasSuffix(strings.ToLower(p), ".xml")
		isConn := len(parts) == 2 && parts[1] == "connections.txt"
		if !isTag && !isConn {
			return nil
		}
		var dst string
		if isTag {
			dst = filepath.Join(dstDir, "hmi", filepath.FromSlash(parts[0]), "tags", parts[2])
		} else {
			dst = filepath.Join(dstDir, "hmi", filepath.FromSlash(parts[0]), "connections.txt")
		}
		if merr := os.MkdirAll(filepath.Dir(dst), 0o755); merr != nil {
			return merr
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return rerr
		}
		if werr := os.WriteFile(dst, raw, 0o644); werr != nil {
			return werr
		}
		n++
		return nil
	})
	if err != nil {
		return err
	}
	if n == 0 {
		return fmt.Errorf("没有可另存的屏变量表")
	}
	return nil
}

// HmiSourceDir 由工程目录推屏变量源目录：<工程容器>_屏变量源
func HmiSourceDir(projectDir string) string {
	return filepath.Clean(projectDir) + "_屏变量源"
}
