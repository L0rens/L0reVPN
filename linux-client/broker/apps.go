package main

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode"
)

// Per-program split tunnelling on Linux: matching processes are moved into a dedicated cgroup v2,
// nftables marks their packets with the WireGuard fwmark so policy routing sends them through the
// main table, and masquerade gives them the physical address.
const (
	maxApps       = 64
	bypassCgroup  = "lorevpn-bypass"
	bypassMark    = "0xca6c"
	bypassPref    = "5209"
	bypassTable   = "lorevpn_bypass"
	warnAppsSetup = "split_apps_unsupported"
)

func bypassRuleset(tunnel string) string {
	return `table inet ` + bypassTable + ` {
	chain output {
		type route hook output priority mangle; policy accept;
		socket cgroupv2 level 1 "` + bypassCgroup + `" meta mark set ` + bypassMark + ` ct mark set ` + bypassMark + `
	}
	chain prerouting {
		type filter hook prerouting priority mangle; policy accept;
		ct mark ` + bypassMark + ` meta mark set ` + bypassMark + `
	}
	chain postrouting {
		type nat hook postrouting priority srcnat; policy accept;
		ct mark ` + bypassMark + ` oifname != "` + tunnel + `" masquerade
	}
}
`
}

func validApps(values []string) ([]string, error) {
	if len(values) > maxApps {
		return nil, errors.New("too many apps")
	}
	for _, value := range values {
		if len(value) == 0 || len(value) > 4096 || !filepath.IsAbs(value) || filepath.Clean(value) != value ||
			strings.IndexFunc(value, unicode.IsControl) >= 0 {
			return nil, errors.New("invalid app path")
		}
	}
	return values, nil
}

type appBypass struct {
	mu      sync.Mutex
	run     runner
	runtime string
	cgroups string
	proc    string
	apps    map[string]bool
	cancel  context.CancelFunc
	done    chan struct{}
}

func (a *appBypass) group() string { return filepath.Join(a.cgroups, bypassCgroup) }

// start returns a warning code when per-program exclusion could not be set up; the tunnel stays up.
func (a *appBypass) start(ctx context.Context, apps []string) string {
	a.stop(ctx)
	if len(apps) == 0 {
		return ""
	}
	if _, err := os.Stat(filepath.Join(a.cgroups, "cgroup.controllers")); err != nil {
		return warnAppsSetup
	}
	if err := os.Mkdir(a.group(), 0755); err != nil && !errors.Is(err, os.ErrExist) {
		return warnAppsSetup
	}
	rules := filepath.Join(a.runtime, "bypass.nft")
	if err := os.WriteFile(rules, []byte(bypassRuleset(tunnelName)), 0600); err != nil {
		return warnAppsSetup
	}
	_, _ = a.run(ctx, "nft", "delete", "table", "inet", bypassTable)
	if _, err := a.run(ctx, "nft", "-f", rules); err != nil {
		a.stop(ctx)
		return warnAppsSetup
	}
	for _, version := range []string{"-4", "-6"} {
		if _, err := a.run(ctx, "ip", version, "rule", "add", "fwmark", bypassMark, "lookup", "main", "pref", bypassPref); err != nil {
			a.stop(ctx)
			return warnAppsSetup
		}
	}
	a.mu.Lock()
	a.apps = map[string]bool{}
	for _, app := range apps {
		a.apps[app] = true
	}
	watch, cancel := context.WithCancel(context.Background())
	a.cancel = cancel
	a.done = make(chan struct{})
	done := a.done
	a.mu.Unlock()
	a.scan()
	go func() {
		defer close(done)
		ticker := time.NewTicker(2 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-watch.Done():
				return
			case <-ticker.C:
				a.scan()
			}
		}
	}()
	return ""
}

// scan moves running copies of the chosen programs into the bypass cgroup (children follow by
// themselves) and returns processes of programs no longer on the list.
func (a *appBypass) scan() {
	a.mu.Lock()
	apps := a.apps
	a.mu.Unlock()
	if len(apps) == 0 {
		return
	}
	member := map[string]bool{}
	if raw, err := os.ReadFile(filepath.Join(a.group(), "cgroup.procs")); err == nil {
		for _, line := range strings.Fields(string(raw)) {
			member[line] = true
		}
	}
	entries, err := os.ReadDir(a.proc)
	if err != nil {
		return
	}
	for _, entry := range entries {
		pid := entry.Name()
		if _, err := strconv.Atoi(pid); err != nil {
			continue
		}
		exe, err := os.Readlink(filepath.Join(a.proc, pid, "exe"))
		if err != nil {
			continue
		}
		exe = strings.TrimSuffix(exe, " (deleted)")
		switch {
		case apps[exe] && !member[pid]:
			_ = os.WriteFile(filepath.Join(a.group(), "cgroup.procs"), []byte(pid), 0)
		case !apps[exe] && member[pid] && !a.inheritedFromApp(pid, apps):
			_ = os.WriteFile(filepath.Join(a.cgroups, "cgroup.procs"), []byte(pid), 0)
		}
	}
}

// inheritedFromApp keeps helper processes started by a chosen program (a game launched from a launcher).
func (a *appBypass) inheritedFromApp(pid string, apps map[string]bool) bool {
	for depth := 0; depth < 32; depth++ {
		raw, err := os.ReadFile(filepath.Join(a.proc, pid, "stat"))
		if err != nil {
			return false
		}
		text := string(raw)
		closing := strings.LastIndexByte(text, ')')
		fields := strings.Fields(text[closing+1:])
		if closing < 0 || len(fields) < 2 || fields[1] == "0" || fields[1] == "1" {
			return false
		}
		pid = fields[1]
		if exe, err := os.Readlink(filepath.Join(a.proc, pid, "exe")); err == nil && apps[strings.TrimSuffix(exe, " (deleted)")] {
			return true
		}
	}
	return false
}

func (a *appBypass) stop(ctx context.Context) {
	a.mu.Lock()
	cancel, done := a.cancel, a.done
	a.cancel, a.done, a.apps = nil, nil, nil
	a.mu.Unlock()
	if cancel != nil {
		cancel()
		<-done
	}
	_, _ = a.run(ctx, "nft", "delete", "table", "inet", bypassTable)
	for _, version := range []string{"-4", "-6"} {
		output, err := a.run(ctx, "ip", version, "rule", "show", "pref", bypassPref)
		if err != nil {
			continue
		}
		for _, line := range strings.Split(output, "\n") {
			if strings.TrimSpace(line) == "" {
				continue
			}
			if _, err := a.run(ctx, "ip", version, "rule", "del", "pref", bypassPref); err != nil {
				break
			}
		}
	}
	if raw, err := os.ReadFile(filepath.Join(a.group(), "cgroup.procs")); err == nil {
		for _, pid := range strings.Fields(string(raw)) {
			_ = os.WriteFile(filepath.Join(a.cgroups, "cgroup.procs"), []byte(pid), 0)
		}
	}
	_ = os.Remove(a.group())
}
