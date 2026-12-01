// Package xraylib は、Android の友達用アプリから Xray を動かすための小さな入口。
// gomobile で .aar にして、Kotlin から呼ぶ（Start / Stop / Running / Version）。
//
// 全部のアプリの通信を通すとき、Android の VpnService が作った仮想ネットワークの番号（fd）を受け取り、
// Xray の tun 入口に渡す（Xray は環境変数 XRAY_TUN_FD を読む。fd はアプリ側が持ったまま）。
package xraylib

import (
	"errors"
	"os"
	"strconv"
	"strings"
	"sync"

	"github.com/xtls/xray-core/core"
	"github.com/xtls/xray-core/infra/conf/serial"
	_ "github.com/xtls/xray-core/main/distro/all"
)

var (
	mu   sync.Mutex
	inst *core.Instance
)

// Start は、設定（JSON）で Xray を動かす。tunFd が 0 より大きければ、tun 入口がそれを使う。
// assetDir は geoip.dat / geosite.dat を置いたフォルダ。すでに動いていれば、止めてから動かし直す
func Start(configJSON string, tunFd int32, assetDir string) error {
	mu.Lock()
	defer mu.Unlock()
	if inst != nil {
		_ = inst.Close()
		inst = nil
	}
	if assetDir != "" {
		os.Setenv("XRAY_LOCATION_ASSET", assetDir)
		os.Setenv("xray.location.asset", assetDir)
	}
	fd := "0"
	if tunFd > 0 {
		fd = strconv.Itoa(int(tunFd))
	}
	os.Setenv("XRAY_TUN_FD", fd)
	os.Setenv("xray.tun.fd", fd)

	cfg, err := serial.LoadJSONConfig(strings.NewReader(configJSON))
	if err != nil {
		return err
	}
	i, err := core.New(cfg)
	if err != nil {
		return err
	}
	if err := i.Start(); err != nil {
		_ = i.Close()
		return err
	}
	inst = i
	return nil
}

// Stop は、動いている Xray を止める（動いていなければ何もしない）
func Stop() error {
	mu.Lock()
	defer mu.Unlock()
	if inst == nil {
		return nil
	}
	err := inst.Close()
	inst = nil
	return err
}

// Running は、今 Xray が動いているか
func Running() bool {
	mu.Lock()
	defer mu.Unlock()
	return inst != nil && inst.IsRunning()
}

// Version は、中の Xray の版（例：26.11.9）
func Version() string { return core.Version() }

// Check は、設定（JSON）が読めるかだけを確かめる（動かさない）。おかしければ理由を返す
func Check(configJSON string) error {
	if strings.TrimSpace(configJSON) == "" {
		return errors.New("empty config")
	}
	cfg, err := serial.LoadJSONConfig(strings.NewReader(configJSON))
	if err != nil {
		return err
	}
	_, err = core.New(cfg)
	return err
}
