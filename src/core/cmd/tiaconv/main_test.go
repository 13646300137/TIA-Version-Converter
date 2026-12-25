package main

import (
	"testing"

	"tiaconv/internal/tia"
)

func TestCompileDiagFailed(t *testing.T) {
	cases := []struct {
		name string
		c    tia.CompileDiag
		want bool
	}{
		{"success zero errors", tia.CompileDiag{State: "Success", Errors: 0}, false},
		{"warning zero errors", tia.CompileDiag{State: "Warning", Errors: 0}, false},
		{"error count", tia.CompileDiag{State: "Success", Errors: 2}, true},
		{"exception state with zero count", tia.CompileDiag{State: "Error", Errors: 0}, true},
		{"empty state unknown", tia.CompileDiag{State: "", Errors: 0}, true},
	}
	for _, tc := range cases {
		if got := compileDiagFailed(tc.c); got != tc.want {
			t.Errorf("%s: compileDiagFailed(%+v)=%v, want %v", tc.name, tc.c, got, tc.want)
		}
	}
}