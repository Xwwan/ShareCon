// dmgpack builds a macOS HFS+ UDIF image on Windows, Linux, or macOS.
// The Windows file system does not carry the Unix executable bit, so modes
// for the published macOS binaries are assigned explicitly below.
package main

import (
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/leaanthony/dmg/hfsplus"
	"github.com/leaanthony/dmg/udif"
)

func main() {
	if len(os.Args) != 3 {
		fmt.Fprintln(os.Stderr, "usage: dmgpack <bundle-stage-dir> <output.dmg>")
		os.Exit(2)
	}
	stage, output := os.Args[1], os.Args[2]
	host := filepath.Join(stage, "ShareCon.app", "Contents", "MacOS", "ShareCon.App")
	if _, err := os.Stat(host); err != nil {
		fatal(fmt.Errorf("missing macOS apphost: %w", err))
	}
	children, err := walk(stage, "")
	if err != nil {
		fatal(err)
	}
	children = append(children, &hfsplus.Entry{
		Name: "Applications", Kind: hfsplus.KindSymlink, Target: "/Applications",
	})
	volume := &hfsplus.Volume{Name: "ShareCon", CreatedAt: time.Now(), Children: children}
	image, err := hfsplus.Build(volume)
	if err != nil {
		fatal(err)
	}
	file, err := os.Create(output)
	if err != nil {
		fatal(err)
	}
	if err = udif.Build(file, image, "whole disk (Apple_HFS : 0)"); err != nil {
		file.Close()
		os.Remove(output)
		fatal(err)
	}
	if err = file.Close(); err != nil {
		fatal(err)
	}
	fmt.Println("Built", output)
}

func walk(dir, relative string) ([]*hfsplus.Entry, error) {
	items, err := os.ReadDir(dir)
	if err != nil {
		return nil, err
	}
	result := make([]*hfsplus.Entry, 0, len(items))
	for _, item := range items {
		path := filepath.Join(dir, item.Name())
		rel := filepath.ToSlash(filepath.Join(relative, item.Name()))
		info, err := os.Lstat(path)
		if err != nil {
			return nil, err
		}
		switch {
		case info.Mode()&fs.ModeSymlink != 0:
			target, err := os.Readlink(path)
			if err != nil {
				return nil, err
			}
			result = append(result, &hfsplus.Entry{
				Name: item.Name(), Kind: hfsplus.KindSymlink, Target: target,
			})
		case info.IsDir():
			nested, err := walk(path, rel)
			if err != nil {
				return nil, err
			}
			result = append(result, &hfsplus.Entry{
				Name: item.Name(), Kind: hfsplus.KindDir, Mode: 0755, Children: nested,
			})
		default:
			data, err := os.ReadFile(path)
			if err != nil {
				return nil, err
			}
			mode := uint16(0644)
			if rel == "ShareCon.app/Contents/MacOS/ShareCon.App" ||
				rel == "ShareCon.app/Contents/MacOS/createdump" ||
				strings.HasSuffix(strings.ToLower(rel), ".dylib") {
				mode = 0755
			}
			result = append(result, &hfsplus.Entry{
				Name: item.Name(), Kind: hfsplus.KindFile, Mode: mode, Data: data,
			})
		}
	}
	return result, nil
}

func fatal(err error) {
	fmt.Fprintln(os.Stderr, "dmgpack:", err)
	os.Exit(1)
}
