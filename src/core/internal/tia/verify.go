package tia

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/xml"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
)

// VerifyResult 校验结果：四项检查 + 实测文件清单 + 版本戳分布
type VerifyResult struct {
	Checks []Check
	Files  []ExportedFile
	Stamps map[string]int
	Higher int // 高于目标版本的版本戳处数，必须为 0
}

// Verify 对导出目录做四项检查。
//
// 这里刻意用"文件级 + 处级"两重口径：只看第一个版本戳会漏掉同一文件里的第二处；
// 只看总数又会漏掉"少改一个文件"。两项都过，才算真的改到位。
func Verify(outDir string, files []File, target string) (VerifyResult, error) {
	return VerifyP(outDir, files, target, nil)
}

// VerifyP 带逐文件进度回调。校验是纯读操作，按核数并行，工程越大越省时间。
func VerifyP(outDir string, files []File, target string, prog ProgressFunc) (VerifyResult, error) {
	target = CanonicalTarget(target)
	res := VerifyResult{Stamps: map[string]int{}}
	if len(files) == 0 {
		res.Checks = []Check{{Name: "导出清单非空", OK: false, Detail: "0 个文件"}}
		return res, Business("导出清单为空，没有可校验的对象")
	}
	tm := MajorOf(target)

	type fileChk struct {
		present bool
		xmlOK   bool
		stamps  []string
		file    ExportedFile
	}
	outs := make([]fileChk, len(files))
	var mu sync.Mutex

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
				emit(prog, Progress{Step: "verify", Index: i + 1, Total: len(files), File: files[i].Path})
				mu.Unlock()

				full := filepath.Join(outDir, filepath.FromSlash(files[i].Path))
				raw, err := os.ReadFile(full)
				if err != nil || len(raw) == 0 {
					continue
				}
				var c fileChk
				c.present = true

				dec := xml.NewDecoder(strings.NewReader(string(raw)))
				dec.Strict = false
				c.xmlOK = true
				for {
					if _, err := dec.Token(); err != nil {
						if err == io.EOF {
							break
						}
						c.xmlOK = false
						break
					}
				}
				for _, m := range anyStampRe.FindAllStringSubmatch(string(raw), -1) {
					c.stamps = append(c.stamps, m[1])
				}
				sum := sha256.Sum256(raw)
				c.file = ExportedFile{Path: files[i].Path, Size: int64(len(raw)), SHA256: hex.EncodeToString(sum[:])}
				outs[i] = c
			}
		}()
	}
	wg.Wait()

	present, xmlOK, fileStampOK := 0, 0, 0
	stampTotal, stampOK := 0, 0
	for _, c := range outs {
		if !c.present {
			continue
		}
		present++
		if c.xmlOK {
			xmlOK++
		}
		fileOK := len(c.stamps) > 0
		for _, v := range c.stamps {
			res.Stamps[v]++
			stampTotal++
			if MajorOf(v) == tm {
				stampOK++
			} else {
				fileOK = false
				if MajorOf(v) > tm {
					res.Higher++
				}
			}
		}
		if fileOK {
			fileStampOK++
		}
		res.Files = append(res.Files, c.file)
	}

	n := len(files)
	res.Checks = []Check{
		{Name: "文件齐全且非空", OK: present == n, Detail: fmt.Sprintf("%d / %d", present, n)},
		{Name: "XML 可解析", OK: xmlOK == n, Detail: fmt.Sprintf("%d / %d", xmlOK, n)},
		{Name: "每个文件的版本戳都是 " + target, OK: fileStampOK == n, Detail: fmt.Sprintf("%d / %d 个文件", fileStampOK, n)},
		{Name: "无高于 " + target + " 的版本戳残留", OK: res.Higher == 0, Detail: fmt.Sprintf("%d 处，改写 %d / %d 处", res.Higher, stampOK, stampTotal)},
	}
	return res, nil
}

// HigherStamps 返回高于目标版本的版本戳分布，排障时能直接看出残留的是哪个版本
func (r VerifyResult) HigherStamps(target string) map[string]int {
	tm := MajorOf(target)
	out := map[string]int{}
	for v, c := range r.Stamps {
		if MajorOf(v) > tm {
			out[v] += c
		}
	}
	return out
}
