package tia

import (
	"archive/zip"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
)

// Pack 打导入包：程序 XML 按原目录结构放 "程序/" 下，另附报告与导入说明。
func Pack(pkg, outDir string, files []File, report *Report) error {
	return PackP(pkg, outDir, files, report, nil)
}

// PackP 带逐文件进度回调
func PackP(pkg, outDir string, files []File, report *Report, prog ProgressFunc) error {
	f, err := os.Create(pkg)
	if err != nil {
		return err
	}
	defer f.Close()
	zw := zip.NewWriter(f)
	defer zw.Close()

	for i, item := range files {
		emit(prog, Progress{Step: "pack", Index: i + 1, Total: len(files), File: item.Path})
		src := filepath.Join(outDir, filepath.FromSlash(item.Path))
		in, err := os.Open(src)
		if err != nil {
			return err
		}
		w, err := zw.Create("程序/" + item.Path)
		if err != nil {
			in.Close()
			return err
		}
		if _, err := io.Copy(w, in); err != nil {
			in.Close()
			return err
		}
		in.Close()
	}

	rep, _ := json.MarshalIndent(report, "", "  ")
	if w, err := zw.Create("转换报告.json"); err == nil {
		_, _ = w.Write(rep)
	}
	if w, err := zw.Create("导入说明.md"); err == nil {
		_, _ = w.Write([]byte(BuildReadme(report)))
	}
	return nil
}

// UnzipTo 把 zip 解到目录，供转换节点回传工程用
func UnzipTo(zipPath, dst string) error {
	zr, err := zip.OpenReader(zipPath)
	if err != nil {
		return err
	}
	defer zr.Close()
	if err := os.MkdirAll(dst, 0o755); err != nil {
		return err
	}
	for _, f := range zr.File {
		rc, err := f.Open()
		if err != nil {
			return err
		}
		target := filepath.Join(dst, filepath.FromSlash(f.Name))
		if f.FileInfo().IsDir() {
			_ = os.MkdirAll(target, 0o755)
			rc.Close()
			continue
		}
		if err := os.MkdirAll(filepath.Dir(target), 0o755); err != nil {
			rc.Close()
			return err
		}
		out, err := os.Create(target)
		if err != nil {
			rc.Close()
			return err
		}
		_, err = io.Copy(out, rc)
		out.Close()
		rc.Close()
		if err != nil {
			return err
		}
	}
	return nil
}

// zipTree 把目录原样打进一个 zip（工程直出后供下载/拷贝用）
func zipTree(zipPath, srcDir, prefix string) (int64, error) {
	f, err := os.Create(zipPath)
	if err != nil {
		return 0, err
	}
	defer f.Close()
	zw := zip.NewWriter(f)
	err = filepath.Walk(srcDir, func(path string, info os.FileInfo, err error) error {
		if err != nil || info == nil || info.IsDir() {
			return err
		}
		rel, err := filepath.Rel(srcDir, path)
		if err != nil {
			return err
		}
		name := filepath.ToSlash(filepath.Join(prefix, rel))
		w, err := zw.Create(name)
		if err != nil {
			return err
		}
		in, err := os.Open(path)
		if err != nil {
			return err
		}
		// 这里不能 defer：Walk 一次走完上万文件，句柄会全堆到函数结束才释放
		_, err = io.Copy(w, in)
		if cerr := in.Close(); err == nil {
			err = cerr
		}
		return err
	})
	if err != nil {
		zw.Close()
		return 0, err
	}
	if err := zw.Close(); err != nil {
		return 0, err
	}
	if fi, err := os.Stat(zipPath); err == nil {
		return fi.Size(), nil
	}
	return 0, nil
}

// BuildReadme 生成包里的导入说明
func BuildReadme(r *Report) string {
	var b strings.Builder
	b.WriteString("# " + r.Project + "　" + r.SourceVersion + " → " + r.TargetVersion + " 程序导入说明\n\n")
	b.WriteString("本包由 TIA Version Converter 生成，内容是用 TIA Portal Openness 导出的 SimaticML 程序对象，")
	b.WriteString("版本标记已改写为 " + r.TargetVersion + "。\n\n")
	b.WriteString("## 一、先决条件\n\n")
	b.WriteString("- 安装 TIA Portal " + r.TargetVersion + "（或更高，但导入后会被升级）。\n")
	b.WriteString("- 目标工程里已经有对应设备（硬件组态不随本包迁移，请按下方设备清单重建）。\n\n")
	b.WriteString("## 二、导入步骤\n\n")
	b.WriteString("1. 在 " + r.TargetVersion + " 里新建/打开目标工程，建好设备与 PLC。\n")
	b.WriteString("2. 打开「程序块」→ 右键「外部源文件」→「从文件添加」，选中 `程序/` 下的 XML。\n")
	b.WriteString("3. 全选外部源文件 → 右键「从源生成块」，逐个生成；数据类型同理。\n")
	b.WriteString("4. 变量表用「从文件导入」，编译并检查报错。\n\n")
	b.WriteString("## 三、本次转换统计\n\n")
	b.WriteString(fmt.Sprintf("- 设备 %d 个，程序块 %d 个，数据类型 %d 个，变量表 %d 个\n", r.DeviceCount, r.BlockCount, r.TypeCount, r.TagTableCount))
	b.WriteString(fmt.Sprintf("- 版本戳分布：%s → %s\n", StampsText(r.StampsBefore), StampsText(r.StampsAfter)))
	b.WriteString(fmt.Sprintf("- 改写版本标记 %d 处，涉及 %d 个文件；模型版本：%s\n\n", r.Rewritten, r.ChangedFiles, strings.Join(r.SchemaVersion, ", ")))
	b.WriteString("## 四、校验结果\n\n")
	for _, c := range r.Checks {
		mark := "通过"
		if !c.OK {
			mark = "未通过"
		}
		b.WriteString("- [" + mark + "] " + c.Name + "（" + c.Detail + "）\n")
	}
	b.WriteString("\n## 五、风险\n\n")
	if len(r.Risks) == 0 {
		b.WriteString("- 未扫到明确的高版本专有元素，但仍需在目标版本实机导入验证。\n")
	}
	for _, k := range r.Risks {
		b.WriteString("- [" + k.Level + "] " + k.Title + "：" + k.Detail + "\n")
	}
	b.WriteString("\n> 说明：博途没有官方降版本通道，本工具做的是「导出—改版本—导入」这条路。\n")
	b.WriteString("> 用到高版本专有指令的部分，目标版本一定导入失败，需要在源工程里改掉再转。\n")
	return b.String()
}

// StampsText 把 {"V21":23} 排成 "V21 ×23"
func StampsText(m map[string]int) string {
	if len(m) == 0 {
		return "—"
	}
	keys := make([]string, 0, len(m))
	for k := range m {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	parts := make([]string, 0, len(keys))
	for _, k := range keys {
		parts = append(parts, fmt.Sprintf("%s ×%d", k, m[k]))
	}
	return strings.Join(parts, "，")
}
