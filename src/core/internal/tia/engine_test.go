package tia

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const sampleA = `<?xml version="1.0" encoding="utf-8"?>
<Document>
  <Engineering version="V21" />
  <DocumentInfo><ExportSetting>None</ExportSetting></DocumentInfo>
  <SW.Blocks.FC Name="FB_Motor">
    <AttributeList>
      <DisplayVersion>V21</DisplayVersion>
      <Member Name="mb_master" Datatype="Modbus_Master" Version="6.0" />
    </AttributeList>
  </SW.Blocks.FC>
</Document>`

const sampleB = `<?xml version="1.0" encoding="utf-8"?>
<Document>
  <Engineering version="V21" />
  <SW.Types.Struct Name="UDT_Motor"><AttributeList /></SW.Types.Struct>
</Document>`

func writeSample(t *testing.T, dir string) []File {
	t.Helper()
	os.MkdirAll(filepath.Join(dir, "程序"), 0o755)
	if err := os.WriteFile(filepath.Join(dir, "程序", "a.xml"), []byte(sampleA), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "程序", "b.xml"), []byte(sampleB), 0o644); err != nil {
		t.Fatal(err)
	}
	return []File{{Path: "程序/a.xml"}, {Path: "程序/b.xml"}}
}

func TestRewriteAndVerify(t *testing.T) {
	dir := t.TempDir()
	files := writeSample(t, dir)

	rw, err := Rewrite(dir, files, "V20")
	if err != nil {
		t.Fatalf("rewrite: %v", err)
	}
	if rw.Rewritten != 3 {
		t.Fatalf("改写处数 = %d，期望 3（两处 Engineering + 一处 DisplayVersion）", rw.Rewritten)
	}
	if rw.StampsBefore["V21"] != 2 || rw.StampsAfter["V20"] != 2 {
		t.Fatalf("版本戳统计不对：before=%v after=%v", rw.StampsBefore, rw.StampsAfter)
	}

	raw, _ := os.ReadFile(filepath.Join(dir, "程序", "a.xml"))
	txt := string(raw)
	if strings.Contains(txt, `version="V21"`) || strings.Contains(txt, "<DisplayVersion>V21</DisplayVersion>") {
		t.Fatal("还有 V21 残留")
	}
	if !strings.Contains(txt, `Version="6.0"`) {
		t.Fatal("指令/库版本 Version=\"6.0\" 被误改，这会破坏导入")
	}

	vr, err := Verify(dir, files, "V20")
	if err != nil {
		t.Fatalf("verify: %v", err)
	}
	for _, c := range vr.Checks {
		if !c.OK {
			t.Fatalf("校验项未通过：%s（%s）", c.Name, c.Detail)
		}
	}
	if vr.Higher != 0 {
		t.Fatalf("高于目标的版本戳应为 0，实际 %d", vr.Higher)
	}
}

func TestVerifyCatchesHigherResidue(t *testing.T) {
	dir := t.TempDir()
	files := writeSample(t, dir)
	if _, err := Rewrite(dir, files, "V20"); err != nil {
		t.Fatal(err)
	}
	// 人为塞回一处高版本戳，模拟"漏改一个文件"
	if err := os.WriteFile(filepath.Join(dir, "程序", "b.xml"), []byte(sampleB), 0o644); err != nil {
		t.Fatal(err)
	}
	vr, err := Verify(dir, files, "V20")
	if err != nil {
		t.Fatal(err)
	}
	if vr.Higher == 0 {
		t.Fatal("漏改的 V21 应该被抓出来")
	}
	failed := 0
	for _, c := range vr.Checks {
		if !c.OK {
			failed++
		}
	}
	if failed == 0 {
		t.Fatal("有高版本残留时不应该全部通过")
	}
}

func TestMajorOf(t *testing.T) {
	cases := map[string]int{"V21": 21, "v20": 20, "21.0.0.0": 21, "V15.1": 15, "": 0}
	for in, want := range cases {
		if got := MajorOf(in); got != want {
			t.Fatalf("MajorOf(%q) = %d，期望 %d", in, got, want)
		}
	}
}
