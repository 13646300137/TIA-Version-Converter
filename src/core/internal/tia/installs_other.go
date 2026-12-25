//go:build !windows

package tia

func registryAPIs(add func(ver, api string)) {}
