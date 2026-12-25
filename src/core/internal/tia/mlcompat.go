package tia

import (
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

// V19/V21 导出的块 XML 在 SW.Blocks.* / AttributeList 下带有空元素 <Namespace />。
// V17 的 Simatic ML 解析器不认识这个属性，导入会报：
//
//	The 'Namespace' attribute at the 'SW.Blocks.FC' object ... is not supported.
//	The 'Namespace' attribute at the 'SW.Blocks.GlobalDB' object ... is not supported.
//
// 实例 DB 因为依赖的 FB/FC 创建失败也跟着报 Block 'xxx' does not exist。
// 实测（2026-12-23，V21→V17，本机 V17 Openness）：只删掉这 28 个 <Namespace /> 后，
// 29 个 PLC 块与 3 台屏全部导入成功。V18 及以后认识该元素，不做处理。
var reMlNamespace = regexp.MustCompile(`(?m)^[ \t]*<Namespace\s*/>[ \t]*\r?\n?`)

// StripUnsupportedBlockAttrs 清理目标版本不认识的块 XML 属性，返回修改的文件数。
func StripUnsupportedBlockAttrs(outDir, target string) (int, error) {
	if MajorOf(target) >= 18 {
		return 0, nil
	}
	swDir := filepath.Join(outDir, "sw")
	if st, err := os.Stat(swDir); err != nil || !st.IsDir() {
		return 0, nil
	}
	changed := 0
	err := filepath.Walk(swDir, func(path string, info os.FileInfo, err error) error {
		if err != nil {
			return err
		}
		if info.IsDir() || !strings.HasSuffix(strings.ToLower(info.Name()), ".xml") {
			return nil
		}
		raw, rerr := os.ReadFile(path)
		if rerr != nil {
			return rerr
		}
		s := string(raw)
		if !strings.Contains(s, "<Namespace") {
			return nil
		}
		ns := reMlNamespace.ReplaceAllString(s, "")
		if ns == s {
			return nil
		}
		if werr := os.WriteFile(path, []byte(ns), 0o644); werr != nil {
			return werr
		}
		changed++
		return nil
	})
	return changed, err
}
