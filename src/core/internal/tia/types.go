package tia

// 报告与清单的数据结构。字段名即平台接口的 JSON 字段，独立版 CLI 也原样输出，
// 这样后期做独立 exe 时，前端和报告格式都不用改。
type (
	// File 导出清单里的一个文件
	File struct {
		Path   string `json:"path"`
		Size   int64  `json:"size"`
		SHA256 string `json:"sha256"`
	}

	// Device 导出的一个 PLC 设备
	Device struct {
		Name      string `json:"name"`
		Kind      string `json:"kind"`
		Blocks    int    `json:"blocks"`
		Types     int    `json:"types"`
		TagTables int    `json:"tagTables"`
	}

	// Manifest 转换宿主导出完成后的清单
	Manifest struct {
		OK         bool     `json:"ok"`
		Error      string   `json:"error"`
		TIAVersion string   `json:"tiaVersion"`
		Project    string   `json:"project"`
		Devices    []Device `json:"devices"`
		Files      []File   `json:"files"`
		Warnings   []string `json:"warnings"`
	}

	// Risk 风险项。level=block 表示目标版本一定导入失败，warn 表示可能变形
	Risk struct {
		Level  string `json:"level"`
		Title  string `json:"title"`
		Detail string `json:"detail"`
		Hit    int    `json:"hit"`
	}

	// Check 校验项
	Check struct {
		Name   string `json:"name"`
		OK     bool   `json:"ok"`
		Detail string `json:"detail"`
	}

	// ExportedFile 校验后的文件（带实际大小与摘要）
	ExportedFile struct {
		Path   string `json:"path"`
		Size   int64  `json:"size"`
		SHA256 string `json:"sha256"`
	}

	// Report 转换报告
	Report struct {
		Project       string         `json:"project"`
		SourceVersion string         `json:"sourceVersion"`
		TargetVersion string         `json:"targetVersion"`
		DeviceCount   int            `json:"deviceCount"`
		BlockCount    int            `json:"blockCount"`
		TypeCount     int            `json:"typeCount"`
		TagTableCount int            `json:"tagTableCount"`
		FileCount     int            `json:"fileCount"`
		Rewritten     int            `json:"rewritten"`
		ChangedFiles  int            `json:"changedFiles"`
		StampsBefore  map[string]int `json:"stampsBefore"`
		StampsAfter   map[string]int `json:"stampsAfter"`
		SchemaVersion []string       `json:"schemaVersions"`
		Risks         []Risk         `json:"risks"`
		Checks        []Check        `json:"checks"`
		Files         []ExportedFile `json:"files"`
		Warnings      []string       `json:"warnings"`
		ElapsedMs     int64          `json:"elapsedMs"`
	}
)
