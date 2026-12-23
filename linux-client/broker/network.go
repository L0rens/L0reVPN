package main

import (
	"context"
	"errors"
	"fmt"
	"net/netip"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

const tunnelName = "l0revpn"

var (
	errDNSUnavailable = errors.New("broker_dns_unavailable")
	errTunnelSetup    = errors.New("broker_tunnel_setup")
	errNoHandshake    = errors.New("broker_no_handshake")
)

type runner func(context.Context, string, ...string) (string, error)

type network struct {
	runtime string
	mode    string
	run     runner
}

func runCommand(parent context.Context, name string, args ...string) (string, error) {
	ctx, cancel := context.WithTimeout(parent, 8*time.Second)
	defer cancel()
	process := exec.CommandContext(ctx, name, args...)
	process.Env = append(os.Environ(), "LC_ALL=C")
	output, err := process.Output()
	return strings.TrimSpace(string(output)), err
}

func (n network) choose(ctx context.Context) (string, error) {
	if n.mode == "resolved" || n.mode == "networkmanager" {
		return n.mode, nil
	}
	if _, err := n.run(ctx, "resolvectl", "status"); err == nil {
		return "resolved", nil
	}
	if state, err := n.run(ctx, "nmcli", "-t", "-f", "RUNNING", "general"); err == nil && state == "running" {
		return "networkmanager", nil
	}
	return "", errDNSUnavailable
}

func (n network) paths() (string, string) {
	return filepath.Join(n.runtime, tunnelName+".conf"), filepath.Join(n.runtime, "driver")
}

func family(prefix netip.Prefix) string {
	if prefix.Addr().Is4() {
		return "-4"
	}
	return "-6"
}

// bypass sends the excluded prefixes through the main routing table, ahead of the tunnel's policy rules.
func (n network) bypass(ctx context.Context, exclusions []netip.Prefix) error {
	for _, prefix := range exclusions {
		if _, err := n.run(ctx, "ip", family(prefix), "rule", "add", "to", prefix.String(), "lookup", "main",
			"pref", exclusionPref); err != nil {
			return fmt.Errorf("%w: ip rule", errTunnelSetup)
		}
	}
	return nil
}

func (n network) clearBypass(ctx context.Context) {
	for _, version := range []string{"-4", "-6"} {
		output, err := n.run(ctx, "ip", version, "rule", "show", "pref", exclusionPref)
		if err != nil {
			continue
		}
		for _, line := range strings.Split(output, "\n") {
			if strings.TrimSpace(line) == "" {
				continue
			}
			if _, err := n.run(ctx, "ip", version, "rule", "del", "pref", exclusionPref); err != nil {
				break
			}
		}
	}
}

func (n network) up(ctx context.Context, spec *lease, key string, exclusions []netip.Prefix) error {
	mode := "amneziawg"
	quick, tool := "awg-quick", "awg"
	var err error
	if spec.Amnezia == nil {
		mode, err = n.choose(ctx)
		if err != nil {
			return err
		}
		quick, tool = "wg-quick", "wg"
	} else if _, err := n.run(ctx, "resolvectl", "status"); err != nil {
		return errDNSUnavailable
	}
	if err = n.down(ctx); err != nil {
		return err
	}
	config, marker := n.paths()
	if err = os.WriteFile(config, []byte(renderConfig(spec, key, mode == "networkmanager")), 0600); err != nil {
		return err
	}
	if err = os.WriteFile(marker, []byte(mode), 0600); err != nil {
		_ = os.Remove(config)
		return err
	}

	if mode == "resolved" || mode == "amneziawg" {
		if _, err = n.run(ctx, quick, "up", config); err != nil {
			return fmt.Errorf("%w: %s up", errTunnelSetup, quick)
		}
		for _, arguments := range [][]string{
			{"dns", tunnelName, spec.DNS[0]}, {"domain", tunnelName, "~."},
			{"default-route", tunnelName, "yes"},
		} {
			if _, err = n.run(ctx, "resolvectl", arguments...); err != nil {
				return errDNSUnavailable
			}
		}
	} else {
		for _, arguments := range [][]string{
			{"connection", "import", "--temporary", "type", "wireguard", "file", config},
			{"connection", "modify", "--temporary", "id", tunnelName,
				"connection.autoconnect", "no", "ipv4.dns", spec.DNS[0], "ipv4.dns-priority", "-42",
				"ipv4.dns-search", "~.", "ipv4.ignore-auto-dns", "yes", "ipv6.ignore-auto-dns", "yes",
				"wireguard.ip4-auto-default-route", "true", "wireguard.ip6-auto-default-route", "true"},
			{"connection", "up", "id", tunnelName},
		} {
			if _, err = n.run(ctx, "nmcli", arguments...); err != nil {
				return fmt.Errorf("%w: nmcli", errTunnelSetup)
			}
		}
	}
	if err = n.bypass(ctx, exclusions); err != nil {
		return err
	}
	return n.waitHandshake(ctx, spec.ServerKey, tool)
}

// An explicit numeric Table prevents wg-quick/awg-quick from installing their
// global default policy or DNS. Nobody uses this table until the app mark matches.
func (n network) upSelected(ctx context.Context, spec *lease, key string) error {
	if err := n.down(ctx); err != nil {return err}
	mode,quick,tool := "select-awg","awg-quick","awg"
	if spec.Amnezia==nil { mode,quick,tool="select-wg","wg-quick","wg" }
	config,marker:=n.paths()
	data:=strings.Replace(renderConfig(spec,key,false),"[Interface]\n","[Interface]\nTable = "+appRoutes+"\n",1)
	if err:=os.WriteFile(config,[]byte(data),0600);err!=nil {return err}
	if err:=os.WriteFile(marker,[]byte(mode),0600);err!=nil {
		_ = os.Remove(config)
		return err
	}
	if _,err:=n.run(ctx,quick,"up",config);err!=nil {return fmt.Errorf("%w: %s up",errTunnelSetup,quick)}
	if err:=n.enableMarkedReplies(ctx); err!=nil {return fmt.Errorf("%w: reply routing",errTunnelSetup)}
	for _,v:=range []string{"-4","-6"} {
		routes,err:=n.run(ctx,"ip",v,"route","show","table",appRoutes,"default")
		if err!=nil || !strings.Contains(routes,"default dev "+tunnelName) {
			return fmt.Errorf("%w: missing app route",errTunnelSetup)
		}
	}
	return n.waitHandshake(ctx,spec.ServerKey,tool)
}

func (n network) waitHandshake(ctx context.Context, key, tool string) error {
	deadline := time.Now().Add(8 * time.Second)
	for time.Now().Before(deadline) {
		output, err := n.run(ctx, tool, "show", tunnelName, "latest-handshakes")
		if err == nil {
			for _, line := range strings.Split(output, "\n") {
				fields := strings.Fields(line)
				if len(fields) == 2 && fields[0] == key {
					seen, _ := strconv.ParseInt(fields[1], 10, 64)
					if seen > 0 {
						return nil
					}
				}
			}
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(350 * time.Millisecond):
		}
	}
	return errNoHandshake
}

const validMark = "net.ipv4.conf.all.src_valid_mark"

// Strict reverse-path filtering must use the reply mark. Like wg-quick, set
// src_valid_mark, but remember when we changed it and undo it on teardown.
func (n network) enableMarkedReplies(ctx context.Context) error {
	status, err := n.run(ctx, "sysctl", "-n", validMark)
	if err != nil { return err }
	if status == "1" {return nil}
	if status != "0" {return errTunnelSetup}
	if err := os.WriteFile(filepath.Join(n.runtime,"restore-src-valid-mark"),[]byte("0"),0600); err != nil {return err}
	_,err=n.run(ctx,"sysctl","-qw",validMark+"=1")
	return err
}

func (n network) down(ctx context.Context) error {
	restore:=filepath.Join(n.runtime,"restore-src-valid-mark")
	if _,err:=os.Stat(restore);err==nil {
		if _,err=n.run(ctx,"sysctl","-qw",validMark+"=0");err==nil {
			_ = os.Remove(restore)
		}
	}
	n.clearBypass(ctx)
	config, marker := n.paths()
	mode, err := os.ReadFile(marker)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	switch string(mode) {
	case "resolved", "amneziawg", "select-awg", "select-wg":
		quick, tool := "wg-quick", "wg"
		if string(mode) == "amneziawg" || string(mode) == "select-awg" {
			quick, tool = "awg-quick", "awg"
		}
		if !strings.HasPrefix(string(mode), "select-") {
			_, _ = n.run(ctx, "resolvectl", "revert", tunnelName)
		}
		if _, err = n.run(ctx, quick, "down", config); err != nil {
			output, check := n.run(ctx, tool, "show", "interfaces")
			if check != nil || containsName(output) {
				return fmt.Errorf("WireGuard cleanup failed: %w", err)
			}
		}
	case "networkmanager":
		if _, err = n.run(ctx, "nmcli", "connection", "delete", "id", tunnelName); err != nil {
			profiles, check := n.run(ctx, "nmcli", "-t", "-f", "NAME", "connection", "show")
			if check != nil || slicesContainsLine(profiles, tunnelName) {
				return fmt.Errorf("NetworkManager cleanup failed: %w", err)
			}
		}
	default:
		return errors.New("invalid cleanup marker")
	}
	if err = os.Remove(config); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return os.Remove(marker)
}

func containsName(output string) bool {
	for _, name := range strings.Fields(output) {
		if name == tunnelName {
			return true
		}
	}
	return false
}

func slicesContainsLine(value, wanted string) bool {
	for _, line := range strings.Split(value, "\n") {
		if line == wanted {
			return true
		}
	}
	return false
}
