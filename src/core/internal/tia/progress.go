package tia

// Progress 单文件进度：哪个阶段、第几个、共几个、正在处理哪个文件。
// Total 为 0 表示总数未知（Openness 导出阶段就这样，只能一个个数）。
type Progress struct {
	Step  string
	Index int
	Total int
	File  string
}

// ProgressFunc 进度回调；传 nil 表示不关心，所有 *P 函数都允许 nil。
type ProgressFunc func(Progress)

func emit(p ProgressFunc, pr Progress) {
	if p != nil {
		p(pr)
	}
}
