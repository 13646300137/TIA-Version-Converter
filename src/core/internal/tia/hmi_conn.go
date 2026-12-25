package tia

// V17/V18 的 Openness 不暴露 NetPro 层的 HMI 连接（实测 HmiTarget.Connections.Count=0），
// 但导出标签表里仍带有连接名（Connection_2 / Connection_3 / Connection_4）。不补一份
// connections.txt，构建器就建不出这些连接，Hmi.Tag.TagTable.Import 会报
// "Connection Connection_2 of the Fbk_Open_V1 tag was not found."，异常还会把整个
// TIA Portal 项目对象拖到 disposed，后续 PLC/HMI 编译全部失败。
// 这里从已导出的标签表收集连接名，并从 manifest 的 HMI 网络节点读取屏 IP，生成最小清单；
// 构建器 ImportConnections 会据此创建同名 Comfort 屏连接。已有非空 connections.txt 不覆盖。

import (
	"encoding/json"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
)

type manifestConnInfo struct {
	Devices []struct {
		Name string `json:"name"`
		Kind string `json:"kind"`
		Net  []struct {
			P  string `json:"p"`
			N  string `json:"n"`
			IP string `json:"ip"`
		} `json:"net"`
	} `json:"devices"`
}

var reTagConnectionName = regexp.MustCompile(`(?s)<Connection\b[^>]*>\s*<Name>([^<]+)</Name>`)

func SyncTagConnections(outDir string, rawManifest []byte) (int, []string, error) {
	var mf manifestConnInfo
	_ = json.Unmarshal(rawManifest, &mf)
	ipByDev := map[string]string{}
	for _, d := range mf.Devices {
		best := ""
		for _, n := range d.Net {
			if n.IP == "" {
				continue
			}
			if strings.HasPrefix(n.P, d.Name+"/") {
				best = n.IP
				break
			}
			if best == "" {
				best = n.IP
			}
		}
		if best != "" {
			ipByDev[d.Name] = best
		}
	}
	hmiRoot := filepath.Join(outDir, "hmi")
	ents, err := os.ReadDir(hmiRoot)
	if err != nil {
		return 0, nil, nil
	}
	written := 0
	missing := []string{}
	for _, e := range ents {
		if !e.IsDir() {
			continue
		}
		dev := e.Name()
		hdir := filepath.Join(hmiRoot, dev)
		connPath := filepath.Join(hdir, "connections.txt")
		if raw, err := os.ReadFile(connPath); err == nil && strings.TrimSpace(string(raw)) != "" {
			continue
		}
		names := map[string]bool{}
		tagsDir := filepath.Join(hdir, "tags")
		if files, err := os.ReadDir(tagsDir); err == nil {
			for _, f := range files {
				if f.IsDir() || !strings.HasSuffix(strings.ToLower(f.Name()), ".xml") {
					continue
				}
				b, err := os.ReadFile(filepath.Join(tagsDir, f.Name()))
				if err != nil {
					continue
				}
				for _, mm := range reTagConnectionName.FindAllStringSubmatch(string(b), -1) {
					n := strings.TrimSpace(mm[1])
					if n != "" {
						names[n] = true
					}
				}
			}
		}
		if len(names) == 0 {
			continue
		}
		ip := ipByDev[dev]
		if ip == "" {
			missing = append(missing, dev)
			continue
		}
		var ordered []string
		for n := range names {
			ordered = append(ordered, n)
		}
		sort.Strings(ordered)
		var lines []string
		for _, n := range ordered {
			// Builder ImportConnections 读的列：0 连接名、1 屏 IP、4 伙伴 PLC（空=首台 PLC）、9 对端 IP、10 驱动（空=默认）
			lines = append(lines, strings.Join([]string{n, ip, "", "", "", "", "", "", "", "", ""}, "|"))
		}
		if err := os.WriteFile(connPath, []byte(strings.Join(lines, "\n")+"\n"), 0o644); err != nil {
			return written, missing, err
		}
		written++
	}
	return written, missing, nil
}