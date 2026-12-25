package tia

import (
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

// FixMissingHmiGraphicLists 处理降版后屏上引用了“缺失图形列表”的按钮。
//
// Openness 导出图形列表（GraphicLists）会让 TIA 内部对象立即 Dispose，所以导出侧一直跳过；
// 当源工程按钮使用 GraphicList 模式（例如 Sample 画面的 按钮_1/按钮_2 引用 Graphic_list_3）时，
// 目标工程里没有该图形列表，编译必报 "The graphics list for screen object 'XXX' is invalid."。
// 这里把引用缺失图形列表的按钮降级成文本按钮（保留位置/事件/变量绑定），并移除 PictureList 链接，
// 使工程可编译、按钮点击逻辑仍可用。
func FixMissingHmiGraphicLists(exportDir string) (int, error) {
	avail := map[string]bool{}
	hmiRoot := filepath.Join(exportDir, "hmi")
	glDir := ""
	filepath.WalkDir(hmiRoot, func(p string, d os.DirEntry, err error) error {
		if err != nil {
			return nil
		}
		if d.IsDir() && strings.EqualFold(d.Name(), "graphiclists") {
			glDir = p
			return filepath.SkipDir
		}
		return nil
	})
	if glDir != "" {
		reName := regexp.MustCompile(`<Name>([^<]+)</Name>`)
		filepath.WalkDir(glDir, func(p string, d os.DirEntry, err error) error {
			if err != nil || d.IsDir() || !strings.HasSuffix(strings.ToLower(d.Name()), ".xml") {
				return nil
			}
			if raw, rerr := os.ReadFile(p); rerr == nil {
				if m := reName.FindSubmatch(raw); m != nil {
					avail[strings.TrimSpace(string(m[1]))] = true
				}
			}
			return nil
		})
	}

	reButton := regexp.MustCompile(`(?s)<Hmi\.Screen\.Button\b[^>]*>.*?</Hmi\.Screen\.Button>`)
	rePicList := regexp.MustCompile(`(?s)\s*<PictureList\b[^>]*>\s*<Name>([^<]*)</Name>\s*</PictureList>`)
	reModeGL := regexp.MustCompile(`<Mode>\s*GraphicList\s*</Mode>`)
	reObjName := regexp.MustCompile(`<ObjectName>([^<]*)</ObjectName>`)

	fixed := 0
	err := filepath.WalkDir(hmiRoot, func(p string, d os.DirEntry, werr error) error {
		if werr != nil || d.IsDir() || !strings.HasSuffix(strings.ToLower(d.Name()), ".xml") {
			return nil
		}
		low := strings.ToLower(filepath.ToSlash(p))
		if !strings.Contains(low, "/screens/") && !strings.Contains(low, "/templates/") {
			return nil
		}
		raw, rerr := os.ReadFile(p)
		if rerr != nil {
			return rerr
		}
		txt := string(raw)
		if !strings.Contains(txt, "GraphicList") || !strings.Contains(txt, "<PictureList") {
			return nil
		}
		changed := false
		out := reButton.ReplaceAllStringFunc(txt, func(blk string) string {
			if !reModeGL.MatchString(blk) {
				return blk
			}
			pl := rePicList.FindStringSubmatch(blk)
			if pl == nil {
				return blk
			}
			glName := strings.TrimSpace(pl[1])
			if avail[glName] {
				return blk
			}
			nb := reModeGL.ReplaceAllString(blk, "<Mode>Text</Mode>")
			nb = rePicList.ReplaceAllString(nb, "")
			obj := ""
			if om := reObjName.FindStringSubmatch(blk); om != nil {
				obj = om[1]
			}
			_ = obj
			fixed++
			changed = true
			return nb
		})
		if changed {
			if werr := os.WriteFile(p, []byte(out), 0o644); werr != nil {
				return werr
			}
		}
		return nil
	})
	return fixed, err
}