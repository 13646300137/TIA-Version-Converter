package tia

import (
	"os"
	"path/filepath"
	"testing"
)

// 扩展名被改过时，源版本必须按工程内部记录算：
// 把 V17 的工程改名成 .ap18，不能当成 V18 去“降版”，否则博途报兼容性错误。
func TestInspectTrustsInternalVersion(t *testing.T) {
	dir := t.TempDir()
	if err := os.MkdirAll(filepath.Join(dir, "System"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "System", "PEData.plf"), []byte("x"), 0o644); err != nil {
		t.Fatal(err)
	}
	index := `<?xml version="1.0" encoding="utf-8"?>` + "\n" +
		`<Data Type="Project" Name="plc" ProjectCompatibilityVersion="17.0.1.0" />`
	ap := filepath.Join(dir, "plc.ap18")
	if err := os.WriteFile(ap, []byte(index), 0o644); err != nil {
		t.Fatal(err)
	}

	// 只有索引里的兼容版本
	d, err := Inspect(ap)
	if err != nil {
		t.Fatal(err)
	}
	if d.SourceVersion != "V17" {
		t.Fatalf("想看 V17，实际 %q", d.SourceVersion)
	}

	// ProjectInfo 有 LastUsed 时以它为准（真实存盘版本）
	info := "TiaPortal:\n  MinimumRequired:\n  - Version: V16.0\n  LastUsed:\n  - Version: V17.0\n"
	if err := os.WriteFile(filepath.Join(dir, "ProjectInfo.txt"), []byte(info), 0o644); err != nil {
		t.Fatal(err)
	}
	d, err = Inspect(ap)
	if err != nil {
		t.Fatal(err)
	}
	if d.SourceVersion != "V17" {
		t.Fatalf("想看 V17，实际 %q", d.SourceVersion)
	}
}

// .ap21_1 是 V21.1 存出来的，ProjectInfo 里的最低版本可能写 V21.0，次版本要采信扩展名
func TestInspectKeepsMinorFromExtension(t *testing.T) {
	dir := t.TempDir()
	if err := os.MkdirAll(filepath.Join(dir, "System"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "System", "PEData.plf"), []byte("x"), 0o644); err != nil {
		t.Fatal(err)
	}
	ap := filepath.Join(dir, "项目1.ap21_1")
	if err := os.WriteFile(ap, []byte(`<?xml version="1.0"?><Data Type="Project" />`), 0o644); err != nil {
		t.Fatal(err)
	}
	info := "TiaPortal:\n  MinimumRequired:\n  - Version: V21.0\n  LastUsed:\n  - Version: V21.1\n"
	if err := os.WriteFile(filepath.Join(dir, "ProjectInfo.txt"), []byte(info), 0o644); err != nil {
		t.Fatal(err)
	}
	d, err := Inspect(ap)
	if err != nil {
		t.Fatal(err)
	}
	if d.SourceVersion != "V21.1" {
		t.Fatalf("想看 V21.1，实际 %q", d.SourceVersion)
	}
}
