package tia

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

var langListRe = regexp.MustCompile(`^[A-Za-z]{2}-[A-Za-z]{2}(;[A-Za-z]{2}-[A-Za-z]{2})*$`)

// PatchRuntimeLanguages 用 PLF 对象块二进制补丁的方式，把工程里每台 HMI 的
// 运行系统语言对象（PEData.plf 中 type=0xc8100f 的块）改成指定语言串（如 zh-CN;en-US）。
// 做法：按块格式重建该对象，追加到 .plf 末尾，再改写 .idx 对应记录的偏移（保持原块不动）。
// 返回实际打补丁的对象数。
func PatchRuntimeLanguages(projectDir, langs string) (int, error) {
	if langs == "" {
		langs = "zh-CN;en-US"
	}
	var plfs []string
	filepath.WalkDir(projectDir, func(path string, d os.DirEntry, err error) error {
		if err == nil && !d.IsDir() && strings.EqualFold(d.Name(), "PEData.plf") {
			if _, e := os.Stat(strings.TrimSuffix(path, ".plf") + ".idx"); e == nil {
				plfs = append(plfs, path)
			}
		}
		return nil
	})
	total := 0
	for _, p := range plfs {
		n, err := patchOneLanguagePlf(p, langs)
		if err != nil {
			return total, fmt.Errorf("%s: %w", p, err)
		}
		total += n
	}
	return total, nil
}

func patchOneLanguagePlf(plfPath, langs string) (int, error) {
	data, err := os.ReadFile(plfPath)
	if err != nil {
		return 0, err
	}
	idxPath := strings.TrimSuffix(plfPath, ".plf") + ".idx"
	idx, err := os.ReadFile(idxPath)
	if err != nil {
		return 0, err
	}
	type blk struct {
		off, size  int
		typ        uint32
		id         uint64
		guid       []byte
		lastOffset uint32
	}
	var targets []blk
	for off := 98; off+76 <= len(data); {
		size := int(binary.LittleEndian.Uint32(data[off:]))
		if size < 44 || off+size > len(data) {
			break
		}
		typ := binary.LittleEndian.Uint32(data[off+4:])
		id := binary.LittleEndian.Uint64(data[off+8:])
		if typ == 0xc8100f {
			targets = append(targets, blk{off, size, typ, id, data[off+28 : off+44], 0})
		}
		off += size + 32
	}
	out := append([]byte{}, data...)
	outIdx := append([]byte{}, idx...)
	count := 0
	for _, t := range targets {
		raw := data[t.off : t.off+t.size]
		// payload 内的语言串格式：1 字节 varint 长度（= 字符串长度+1），后跟 ASCII 语言串。
		// 位置随版本略有差别（V18 在块偏移 303，V21 在 304），按内容扫描而不是写死偏移。
		p := -1
		for i := 44; i+2 < len(raw); i++ {
			l0 := int(raw[i])
			// 长度字节 = ASCII 语言串字节数 + 1（自身占 1 字节，不是 NUL 结尾）
			if l0 < 5 || l0 >= 80 || i+l0 > len(raw) {
				continue
			}
			if langListRe.MatchString(string(raw[i+1 : i+l0])) {
				p = i
				break
			}
		}
		if p < 0 {
			continue
		}
		l0 := int(raw[p])
		old := string(raw[p+1 : p+l0])
		if old == langs {
			continue
		}
		nb := append([]byte{byte(len(langs) + 1)}, []byte(langs)...)
		delta := len(nb) - l0
		b := make([]byte, 0, len(raw)+delta)
		b = append(b, raw[:p]...)
		b = append(b, nb...)
		b = append(b, raw[p+l0:]...)
		binary.LittleEndian.PutUint32(b[0:], uint32(len(b)))
		binary.LittleEndian.PutUint32(b[68:], binary.LittleEndian.Uint32(b[68:])+uint32(delta))
		binary.LittleEndian.PutUint32(b[84:], binary.LittleEndian.Uint32(b[84:])+uint32(delta))
		binary.LittleEndian.PutUint32(b[283:], binary.LittleEndian.Uint32(b[283:])+uint32(delta))
		newOff := len(out)
		out = append(out, b...)
		sum := sha256.Sum256(b)
		out = append(out, sum[:]...)
		// 更新 idx 中 (type,id,guid) 匹配记录的最新块偏移
		for q := 98; q+38 <= len(outIdx); q += 38 {
			if binary.LittleEndian.Uint32(outIdx[q:]) == t.typ &&
				binary.LittleEndian.Uint64(outIdx[q+4:]) == t.id &&
				bytes.Equal(outIdx[q+12:q+28], t.guid) {
				binary.LittleEndian.PutUint32(outIdx[q+29:], uint32(newOff))
				break
			}
		}
		count++
	}
	if count == 0 {
		return 0, nil
	}
	if err := os.WriteFile(plfPath, out, 0o644); err != nil {
		return 0, err
	}
	if err := os.WriteFile(idxPath, outIdx, 0o644); err != nil {
		return 0, err
	}
	return count, nil
}