package tia

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// TestManualV21Patch 是手动验证 PLF 运行时语言改写函数用的测试，普通 `go test ./...` 默认跳过。
// 只有显式设置以下环境变量才会执行：
//   - PLF_PATCH_SRC=<只读样本工程目录>   在临时副本上验证改写结果；
//   - PLF_PATCH_TARGET=<目标工程目录>    直接在目标工程上验证（会修改目标工程，慎用）。
//
// 不在源码中保存任何本机测试路径或样本工程。
func TestManualV21Patch(t *testing.T) {
	src := strings.TrimSpace(os.Getenv("PLF_PATCH_SRC"))
	dst := strings.TrimSpace(os.Getenv("PLF_PATCH_TARGET"))
	if src == "" && dst == "" {
		t.Skip("manual test skipped: set PLF_PATCH_SRC and/or PLF_PATCH_TARGET to run")
	}
	if dst != "" {
		n, err := PatchRuntimeLanguages(dst, "zh-CN;en-US")
		if err != nil {
			t.Fatal(err)
		}
		t.Logf("patched target %s: %d objects", dst, n)
		return
	}
	if st, err := os.Stat(src); err != nil || !st.IsDir() {
		t.Fatalf("PLF_PATCH_SRC is not a readable directory: %s", src)
	}
	dst = t.TempDir()
	if err := os.MkdirAll(filepath.Join(dst, "plc", "System"), 0o755); err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"PEData.plf", "PEData.idx"} {
		b, err := os.ReadFile(filepath.Join(src, "plc", "System", n))
		if err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(dst, "plc", "System", n), b, 0o644); err != nil {
			t.Fatal(err)
		}
	}
	n, err := PatchRuntimeLanguages(dst, "zh-CN;en-US")
	if err != nil {
		t.Fatal(err)
	}
	if n == 0 {
		t.Fatal("no patched objects")
	}
	b, _ := os.ReadFile(filepath.Join(dst, "plc", "System", "PEData.plf"))
	if !strings.Contains(string(b), "zh-CN;en-US") {
		t.Fatal("patched language string not found")
	}
	t.Logf("patched %d objects", n)
}