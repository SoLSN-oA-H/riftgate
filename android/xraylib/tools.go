//go:build tools

// gomobile bind が使う部品を go.mod に残しておくため（ビルドには入らない）
package xraylib

import _ "golang.org/x/mobile/bind"
