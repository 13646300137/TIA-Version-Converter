package tia

// 导出清单里的路径来自宿主程序的 stdout。宿主被 GUI 或 Windows 服务以"无控制台 + 重定向"
// 方式启动时，控制台代码页是 936，中文文件名会按 GBK 写出去，调用方按 UTF-8 读就成了乱码，
// 于是改写阶段报 "open ...: 系统找不到指定的文件"，整次转换白跑。
//
// 这里的做法是：清单里打不开的条目，按"同目录 + 同大小 + 同后缀"回到磁盘上找真实文件名。
// 中文名乱码只会发生在编码这一层，路径结构、大小、扩展名都是可靠的，足够唯一定位。

import (
	"encoding/json"
	"os"
	"path"
	"path/filepath"
	"strings"
)

// extKey 取用于匹配的扩展名串：.tags.xml / .udt.xml / .xml 各自独立成档
func extKey(name string) string {
	l := strings.ToLower(name)
	switch {
	case strings.HasSuffix(l, ".tags.xml"):
		return ".tags.xml"
	case strings.HasSuffix(l, ".udt.xml"):
		return ".udt.xml"
	}
	return strings.ToLower(filepath.Ext(name))
}

// RepairPaths 把清单里磁盘上不存在的路径换成真实文件名，返回修正后的清单与被修正的条数。
// 找不到唯一候选的条目原样保留，让后续步骤照常报错，不掩盖其它问题。
func RepairPaths(outDir string, files []File) ([]File, int) {
	type key struct {
		dir  string
		size int64
	}
	idx := map[key][]string{}
	_ = filepath.Walk(outDir, func(p string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return nil
		}
		rel, rerr := filepath.Rel(outDir, p)
		if rerr != nil {
			return nil
		}
		k := key{dir: filepath.ToSlash(path.Dir(filepath.ToSlash(rel))), size: info.Size()}
		idx[k] = append(idx[k], filepath.Base(rel))
		return nil
	})

	fixed := 0
	out := make([]File, len(files))
	copy(out, files)
	for i := range out {
		full := filepath.Join(outDir, filepath.FromSlash(out[i].Path))
		if _, err := os.Stat(full); err == nil {
			continue
		}
		dir := path.Dir(out[i].Path)
		cands := idx[key{dir: dir, size: out[i].Size}]
		pick := ""
		want := extKey(path.Base(out[i].Path))
		for _, name := range cands {
			if extKey(name) == want {
				pick = name
				break
			}
		}
		if pick == "" && len(cands) == 1 {
			pick = cands[0]
		}
		if pick == "" {
			continue
		}
		if dir == "." || dir == "" {
			out[i].Path = pick
		} else {
			out[i].Path = dir + "/" + pick
		}
		fixed++
	}
	return out, fixed
}

// PatchManifest 把宿主原始清单里的文件路径替换成修正后的路径，其余字段原样保留。
// 不重新构造清单：宿主清单里除了统计数字，还带着构建宿主导入时要用的对象树，
// 用结构体回写会把这些细节丢掉（实测会导致重建出 0 个对象）。
func PatchManifest(raw string, files []File) (string, error) {
	var doc map[string]any
	if err := json.Unmarshal([]byte(lastJSONLine(raw)), &doc); err != nil {
		return raw, err
	}
	arr, _ := doc["files"].([]any)
	for i := range arr {
		if i >= len(files) {
			break
		}
		if m, ok := arr[i].(map[string]any); ok {
			m["path"] = files[i].Path
		}
	}
	out, err := json.MarshalIndent(doc, "", "  ")
	if err != nil {
		return raw, err
	}
	return string(out) + "\n", nil
}
