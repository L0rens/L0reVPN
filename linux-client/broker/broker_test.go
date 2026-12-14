package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"time"
)

func testLease(expires time.Time) (*lease, string) {
	key := base64.StdEncoding.EncodeToString(bytes.Repeat([]byte{22}, 32))
	return &lease{Endpoint: "lt.vpn.test:51820", ServerKey: key, Addresses: []string{"10.1.0.2/32", "fd64:7669:7076:1::2/128"},
		AllowedIPs: []string{"0.0.0.0/0", "::/0"}, DNS: []string{"10.1.0.1"}, Keepalive: 25, LeaseExpires: expires}, key
}

func TestValidationAndFrameLimit(t *testing.T) {
	now := time.Now()
	spec, key := testLease(now.Add(90 * time.Second))
	if err := validateTunnel(spec, key, now); err != nil {
		t.Fatal(err)
	}
	spec.DNS = []string{"10.1.0.1\nPostUp = value"}
	if err := validateTunnel(spec, key, now); err == nil {
		t.Fatal("expected invalid DNS")
	}
	buffer := &bytes.Buffer{}
	if err := binary.Write(buffer, binary.LittleEndian, uint32(maxFrame+1)); err != nil {
		t.Fatal(err)
	}
	if _, err := readFrame(buffer); err == nil {
		t.Fatal("expected invalid frame length")
	}
}

func TestRenderConfigUsesTheAddressEncodedInAnSslipHostname(t *testing.T) {
	spec, key := testLease(time.Now().Add(time.Minute))
	for endpoint, want := range map[string]string{
		"13-140-197-161.sslip.io:51820": "13.140.197.161:51820",
		"example.sslip.io:51820":        "example.sslip.io:51820",
		"lt.vpn.test:51820":             "lt.vpn.test:51820",
	} {
		spec.Endpoint = endpoint
		if !strings.Contains(renderConfig(spec, key, false), "Endpoint = "+want+"\n") {
			t.Errorf("incorrect endpoint for %s", endpoint)
		}
	}
}

func TestRoutesDNSAndCleanup(t *testing.T) {
	for _, mode := range []string{"resolved", "networkmanager"} {
		t.Run(mode, func(t *testing.T) {
			spec, key := testLease(time.Now().Add(time.Minute))
			var invoked []string
			n := network{runtime: t.TempDir(), mode: mode, run: func(_ context.Context, name string, args ...string) (string, error) {
				invoked = append(invoked, name+" "+strings.Join(args, " "))
				if name == "wg" {
					return spec.ServerKey + "\t100", nil
				}
				return "", nil
			}}
			ctx := context.Background()
			if err := n.up(ctx, spec, key, []netip.Prefix{netip.MustParsePrefix("10.0.0.0/8"),
				netip.MustParsePrefix("2001:db8::/32")}); err != nil {
				t.Fatal(err)
			}
			config, marker := n.paths()
			raw, err := os.ReadFile(config)
			if err != nil || !bytes.Contains(raw, []byte("AllowedIPs = 0.0.0.0/0, ::/0")) {
				t.Fatal("expected IPv4 and IPv6 full tunnel", err)
			}
			info, err := os.Stat(config)
			if err != nil || info.Mode().Perm() != 0600 {
				t.Fatal("expected a private temporary config", err)
			}
			if err := n.down(ctx); err != nil {
				t.Fatal(err)
			}
			for _, name := range []string{config, marker} {
				if _, err := os.Stat(name); !errors.Is(err, os.ErrNotExist) {
					t.Fatal("state was not removed")
				}
			}
			expected := []string{"resolvectl dns l0revpn 10.1.0.1", "resolvectl domain l0revpn ~.",
				"ip -4 rule add to 10.0.0.0/8 lookup main pref 5210", "ip -6 rule add to 2001:db8::/32 lookup main pref 5210",
				"ip -4 rule show pref 5210",
				"resolvectl revert l0revpn", "wg-quick down " + config}
			if mode == "networkmanager" {
				expected = []string{"nmcli connection import --temporary type wireguard file " + config,
					"ip -4 rule add to 10.0.0.0/8 lookup main pref 5210",
					"nmcli connection up id l0revpn", "nmcli connection delete id l0revpn"}
			}
			for _, command := range expected {
				if !slices.Contains(invoked, command) {
					t.Errorf("missing %q", command)
				}
			}
		})
	}
}

func TestIPCAndExpiredLease(t *testing.T) {
	runtime := t.TempDir()
	spec, key := testLease(time.Now().Add(700 * time.Millisecond))
	ops := network{runtime: runtime, mode: "resolved", run: func(_ context.Context, name string, args ...string) (string, error) {
		if name == "wg" {
			return spec.ServerKey + "\t100", nil
		}
		return "", nil
	}}
	b := &broker{network: ops}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	in, out := net.Pipe()
	go b.serveConnection(ctx, in)
	defer out.Close()
	_ = out.SetDeadline(time.Now().Add(3 * time.Second))
	data, err := json.Marshal(request{Action: "up", Lease: spec, PrivateKey: key})
	if err != nil {
		t.Fatal(err)
	}
	if err = binary.Write(out, binary.LittleEndian, uint32(len(data))); err != nil {
		t.Fatal(err)
	}
	if _, err = out.Write(data); err != nil {
		t.Fatal(err)
	}
	var length uint32
	if err = binary.Read(out, binary.LittleEndian, &length); err != nil || length > maxFrame {
		t.Fatal(err, length)
	}
	payload := make([]byte, length)
	var result response
	if _, err = io.ReadFull(out, payload); err != nil {
		t.Fatal(err)
	}
	if err = json.Unmarshal(payload, &result); err != nil || !result.OK {
		t.Fatal(err, result)
	}

	go b.watch(ctx)
	deadline := time.Now().Add(4 * time.Second)
	for time.Now().Before(deadline) {
		if _, err := os.Stat(filepath.Join(runtime, "driver")); errors.Is(err, os.ErrNotExist) {
			return
		}
		time.Sleep(30 * time.Millisecond)
	}
	t.Fatal("VPN outlived its lease")
}

func TestExclusionsMustBeCanonicalAndNarrow(t *testing.T) {
	if got, err := validExclusions([]string{"10.0.0.0/8", "203.0.113.9/32", "2001:db8::/32"}); err != nil || len(got) != 3 {
		t.Fatal(err, got)
	}
	for _, bad := range []string{"10.1.0.0/8", "0.0.0.0/0", "1.0.0.0/7", "::/0", "10.0.0.0/8; reboot", "127.0.0.1/32", "fe80::1%eth0/128"} {
		if _, err := validExclusions([]string{bad}); err == nil {
			t.Errorf("accepted %q", bad)
		}
	}
	if _, err := validExclusions(make([]string, maxExclusions+1)); err == nil {
		t.Error("accepted too many exclusions")
	}
}

func TestDownRemovesEveryBypassRule(t *testing.T) {
	var deleted int
	n := network{runtime: t.TempDir(), mode: "resolved", run: func(_ context.Context, name string, args ...string) (string, error) {
		command := name + " " + strings.Join(args, " ")
		switch command {
		case "ip -4 rule show pref 5210":
			return "5210:\tfrom all to 10.0.0.0/8 lookup main\n5210:\tfrom all to 1.2.3.4 lookup main", nil
		case "ip -4 rule del pref 5210":
			deleted++
		}
		return "", nil
	}}
	if err := n.down(context.Background()); err != nil {
		t.Fatal(err)
	}
	if deleted != 2 {
		t.Fatalf("deleted %d rules", deleted)
	}
}

func TestAppPathsAreValidated(t *testing.T) {
	if _, err := validApps([]string{"/usr/bin/firefox", "/home/user/Games/game.x86_64"}); err != nil {
		t.Fatal(err)
	}
	for _, bad := range []string{"firefox", "/usr/bin/../bin/sh", "/usr/bin/x\nrm", ""} {
		if _, err := validApps([]string{bad}); err == nil {
			t.Errorf("accepted %q", bad)
		}
	}
}

func TestChosenProgramsMoveIntoTheBypassCgroup(t *testing.T) {
	root := t.TempDir()
	cgroups, proc, runtime := filepath.Join(root, "cgroup"), filepath.Join(root, "proc"), filepath.Join(root, "run")
	for _, dir := range []string{cgroups, proc, runtime} {
		if err := os.MkdirAll(dir, 0755); err != nil {
			t.Fatal(err)
		}
	}
	if err := os.WriteFile(filepath.Join(cgroups, "cgroup.controllers"), nil, 0644); err != nil {
		t.Fatal(err)
	}
	process := func(pid, exe, parent string) {
		dir := filepath.Join(proc, pid)
		if err := os.MkdirAll(dir, 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.Symlink(exe, filepath.Join(dir, "exe")); err != nil {
			t.Fatal(err)
		}
		_ = os.WriteFile(filepath.Join(dir, "stat"), []byte(pid+" (x y) S "+parent+" 1 1"), 0644)
	}
	process("100", "/opt/game/game", "1")
	process("200", "/usr/bin/firefox", "1")
	var invoked []string
	bypass := &appBypass{runtime: runtime, cgroups: cgroups, proc: proc,
		run: func(_ context.Context, name string, args ...string) (string, error) {
			invoked = append(invoked, name+" "+strings.Join(args, " "))
			return "", nil
		}}
	if warning := bypass.start(context.Background(), []string{"/opt/game/game"}); warning != "" {
		t.Fatal(warning)
	}
	moved, err := os.ReadFile(filepath.Join(cgroups, bypassCgroup, "cgroup.procs"))
	if err != nil || string(moved) != "100" {
		t.Fatalf("expected the game in the bypass cgroup, got %q %v", moved, err)
	}
	rules, _ := os.ReadFile(filepath.Join(runtime, "bypass.nft"))
	if !strings.Contains(string(rules), `socket cgroupv2 level 1 "lorevpn-bypass"`) || !strings.Contains(string(rules), "masquerade") {
		t.Fatal("unexpected ruleset", string(rules))
	}
	for _, command := range []string{"nft -f " + filepath.Join(runtime, "bypass.nft"),
		"ip -4 rule add fwmark 0xca6c lookup main pref 5209", "ip -6 rule add fwmark 0xca6c lookup main pref 5209"} {
		if !slices.Contains(invoked, command) {
			t.Errorf("missing %q", command)
		}
	}
	bypass.stop(context.Background())
	if !slices.Contains(invoked, "nft delete table inet lorevpn_bypass") {
		t.Error("ruleset not removed")
	}
	if warning := (&appBypass{runtime: runtime, cgroups: t.TempDir(), proc: proc, run: bypass.run}).start(
		context.Background(), []string{"/opt/game/game"}); warning != warnAppsSetup {
		t.Error("expected a warning without cgroup v2")
	}
}
