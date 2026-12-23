package main

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"
)

// Selection is by explicit user launch. The broker never receives argv, a PID,
// or a user-supplied cgroup path. It never needs access to a game's process.
const (
	appRoutes = "51909"
	appSlice = "lorevpnapps.slice"
	appMark  = "0x4c305650"
	appPref  = "5209"
	appTable = "lorevpn_apps"
)

type appRouting struct {
	run runner
	runtime, cgroups, uid string
	active os.FileInfo
}

func (a *appRouting) group() string {
	uid, err := strconv.ParseUint(a.uid, 10, 32)
	if err != nil || uid == 0 || strconv.FormatUint(uid, 10) != a.uid {
		return ""
	}
	return "user.slice/user-" + a.uid + ".slice/user@" + a.uid + ".service/" + appSlice
}

// Select only sockets owned by the configured user below the dedicated slice.
// A route hook re-runs policy routing. SNAT corrects a source address already
// chosen on the physical interface. Restore marks on replies for reverse path filtering.
func (a *appRouting) rules() string {
	return `table inet ` + appTable + ` {
	chain output {
		type route hook output priority mangle; policy accept;
		oifname "lo" return
		meta skuid ` + a.uid + ` socket cgroupv2 level 4 "` + a.group() + `" counter meta mark set ` + appMark + ` ct mark set ` + appMark + `
	}
	chain guard {
		type filter hook postrouting priority mangle; policy accept;
		meta mark ` + appMark + ` oifname != "` + tunnelName + `" counter drop
	}
	chain prerouting {
		type filter hook prerouting priority mangle; policy accept;
		ct mark ` + appMark + ` meta mark set ` + appMark + `
	}
	chain postrouting {
		type nat hook postrouting priority srcnat; policy accept;
		meta mark ` + appMark + ` oifname "` + tunnelName + `" counter masquerade
	}
}
`
}

// Empty slices may disappear and be recreated with a different kernel id.
// Re-check the inode on launch and reconnect, not on a polling timer.
func (a *appRouting) ensure(ctx context.Context, required bool) error {
	group := a.group()
	if group == "" {
		return errors.New("desktop uid missing")
	}
	info, err := os.Stat(filepath.Join(a.cgroups, group))
	if errors.Is(err, os.ErrNotExist) && !required {
		return nil
	}
	if err != nil || !info.IsDir() {
		return errors.New("application user slice missing")
	}
	if a.active != nil && os.SameFile(info, a.active) {
		if _,err:=a.run(ctx,"nft","list","table","inet",appTable); err==nil {
			return nil
		}
	}
	rules := filepath.Join(a.runtime, "apps.nft")
	if err := os.WriteFile(rules, []byte(a.rules()), 0600); err != nil {
		return err
	}
	defer os.Remove(rules)
	if a.active != nil {
		a.stop(ctx)
	}
	for _, version := range []string{"-4", "-6"} {
		if _, err := a.run(ctx, "ip", version, "rule", "add", "fwmark", appMark, "lookup", appRoutes, "pref", appPref); err != nil {
			a.stop(ctx)
			return err
		}
	}
	if _, err := a.run(ctx, "nft", "-f", rules); err != nil {
		a.stop(ctx)
		return err
	}
	a.active = info
	return nil
}

func (a *appRouting) stop(ctx context.Context) {
	a.active = nil
	_, _ = a.run(ctx, "nft", "delete", "table", "inet", appTable)
	for _, version := range []string{"-4", "-6"} {
		_, _ = a.run(ctx, "ip", version, "rule", "del", "fwmark", appMark, "lookup", appRoutes, "pref", appPref)
	}
}

// Run unprivileged inside the scope. Do not start the target on routing error.
func launchSelected(args []string) error {
	uid := os.Getuid()
	if uid == 0 || os.Geteuid() != uid || len(args) == 0 {
		return errors.New("usage: lorevpn-run PROGRAM [ARGS...] (as desktop user)")
	}
	group := (&appRouting{uid: strconv.Itoa(uid)}).group()
	raw, err := os.ReadFile("/proc/self/cgroup")
	if err != nil || !strings.HasPrefix(string(raw), "0::/"+group+"/") {
		return errors.New("expected a systemd user scope in lorevpnapps.slice")
	}
	path, err := exec.LookPath(args[0])
	if err != nil {
		return err
	}
	if err = registerSelected(); err != nil {
		return fmt.Errorf("application routing unavailable (check nftables and lorevpn-broker): %w", err)
	}
	return syscall.Exec(path, args, os.Environ())
}

func registerSelected() error {
	conn, err := net.DialTimeout("unix", "/run/lorevpn/broker.sock", 4*time.Second)
	if err != nil {
		return err
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(25*time.Second))
	payload := []byte(`{"action":"selected"}`)
	if err = binary.Write(conn, binary.LittleEndian, uint32(len(payload))); err != nil {
		return err
	}
	if _, err = conn.Write(payload); err != nil {
		return err
	}
	var size uint32
	if err = binary.Read(conn, binary.LittleEndian, &size); err != nil || size > maxFrame {
		return errors.New("invalid broker response")
	}
	data := make([]byte, size)
	var reply response
	if _, err = io.ReadFull(conn, data); err != nil || json.Unmarshal(data, &reply) != nil || !reply.OK {
		return errors.New("broker refused application launch")
	}
	return nil
}
