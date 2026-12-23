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

// Exclusion is by explicit user launch. The broker never receives argv, a PID,
// or a user-supplied cgroup path. It never needs access to a game's process.
const (
	directSlice = "lorevpndirect.slice"
	bypassMark  = "0x4c305650"
	bypassPref  = "5209"
	bypassTable = "lorevpn_bypass"
)

type appBypass struct {
	run runner
	runtime, cgroups, uid string
	active os.FileInfo
}

func (a *appBypass) group() string {
	uid, err := strconv.ParseUint(a.uid, 10, 32)
	if err != nil || uid == 0 || strconv.FormatUint(uid, 10) != a.uid {
		return ""
	}
	return "user.slice/user-" + a.uid + ".slice/user@" + a.uid + ".service/" + directSlice
}

// Select only sockets owned by the configured user below the dedicated slice.
// A route hook re-runs policy routing. SNAT corrects a source address already
// chosen from the VPN. Restore marks on replies for reverse path filtering.
func (a *appBypass) rules() string {
	return `table inet ` + bypassTable + ` {
	chain output {
		type route hook output priority mangle; policy accept;
		oifname "lo" return
		meta skuid ` + a.uid + ` socket cgroupv2 level 4 "` + a.group() + `" counter meta mark set ` + bypassMark + ` ct mark set ` + bypassMark + `
	}
	chain prerouting {
		type filter hook prerouting priority mangle; policy accept;
		ct mark ` + bypassMark + ` meta mark set ` + bypassMark + `
	}
	chain postrouting {
		type nat hook postrouting priority srcnat; policy accept;
		meta mark ` + bypassMark + ` oifname != "` + tunnelName + `" counter masquerade
	}
}
`
}

// Empty slices may disappear and be recreated with a different kernel id.
// Re-check the inode on launch and reconnect, not on a polling timer.
func (a *appBypass) ensure(ctx context.Context, required bool) error {
	group := a.group()
	if group == "" {
		if required {
			return errors.New("desktop uid missing")
		}
		return nil
	}
	info, err := os.Stat(filepath.Join(a.cgroups, group))
	if errors.Is(err, os.ErrNotExist) && !required {
		return nil
	}
	if err != nil || !info.IsDir() {
		return errors.New("direct user slice missing")
	}
	if a.active != nil && os.SameFile(info, a.active) {
		return nil
	}
	rules := filepath.Join(a.runtime, "bypass.nft")
	if err := os.WriteFile(rules, []byte(a.rules()), 0600); err != nil {
		return err
	}
	defer os.Remove(rules)
	if a.active != nil {
		a.stop(ctx)
	}
	for _, version := range []string{"-4", "-6"} {
		if _, err := a.run(ctx, "ip", version, "rule", "add", "fwmark", bypassMark, "lookup", "main", "pref", bypassPref); err != nil {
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

func (a *appBypass) stop(ctx context.Context) {
	a.active = nil
	_, _ = a.run(ctx, "nft", "delete", "table", "inet", bypassTable)
	for _, version := range []string{"-4", "-6"} {
		_, _ = a.run(ctx, "ip", version, "rule", "del", "fwmark", bypassMark, "lookup", "main", "pref", bypassPref)
	}
}

// Run unprivileged inside the scope. Do not start the target on routing error.
func launchDirect(args []string) error {
	uid := os.Getuid()
	if uid == 0 || os.Geteuid() != uid || len(args) == 0 {
		return errors.New("usage: lorevpn-direct PROGRAM [ARGS...] (as desktop user)")
	}
	group := (&appBypass{uid: strconv.Itoa(uid)}).group()
	raw, err := os.ReadFile("/proc/self/cgroup")
	if err != nil || !strings.HasPrefix(string(raw), "0::/"+group+"/") {
		return errors.New("expected a systemd user scope in lorevpndirect.slice")
	}
	path, err := exec.LookPath(args[0])
	if err != nil {
		return err
	}
	if err = registerDirect(); err != nil {
		return fmt.Errorf("direct routing unavailable (check nftables and lorevpn-broker): %w", err)
	}
	return syscall.Exec(path, args, os.Environ())
}

func registerDirect() error {
	conn, err := net.DialTimeout("unix", "/run/lorevpn/broker.sock", 4*time.Second)
	if err != nil {
		return err
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(25*time.Second))
	payload := []byte(`{"action":"direct"}`)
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
		return errors.New("broker refused direct launch")
	}
	return nil
}
