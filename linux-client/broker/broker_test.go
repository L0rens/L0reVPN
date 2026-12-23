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

func TestSelectedSliceRouting(t *testing.T) {
	ctx := context.Background()
	var invoked []string
	var rules string
	a := &appRouting{uid:"1000", cgroups:t.TempDir(), runtime:t.TempDir()}
	a.run = func(_ context.Context, name string, args ...string) (string,error) {
		invoked = append(invoked,name+" "+strings.Join(args," "))
		if name=="nft" && args[0]=="-f" {
			raw, err := os.ReadFile(args[1])
			if err!=nil { t.Fatal(err) }
			rules=string(raw)
		}
		return "",nil
	}
	if err:=a.ensure(ctx,false); err!=nil || len(invoked)!=0 { t.Fatal("ordinary use needs no slice",err) }
	if err:=a.ensure(ctx,true); err==nil { t.Fatal("missing user slice accepted") }
	const group="user.slice/user-1000.slice/user@1000.service/lorevpnapps.slice"
	dir:=filepath.Join(a.cgroups,group)
	if err:=os.MkdirAll(dir,0755); err!=nil { t.Fatal(err) }
	if err:=a.ensure(ctx,true); err!=nil { t.Fatal(err) }
	for _,fragment:=range []string{"meta skuid 1000 socket cgroupv2 level 4 \""+group+"\"", "type route hook output", "counter masquerade", "ct mark set "+appMark} {
		if !strings.Contains(rules,fragment) { t.Fatalf("missing %s in %s",fragment,rules) }
	}
	if err:=a.ensure(ctx,true); err!=nil || len(invoked)!=4 { t.Fatal("duplicate setup",invoked) }
	if err:=os.Rename(dir,dir+".old");err!=nil { t.Fatal(err) }
	if err:=os.Mkdir(dir,0755);err!=nil {t.Fatal(err)}
	if err:=a.ensure(ctx,false);err!=nil || len(invoked)!=10 { t.Fatal("stale slice",invoked) }
	a.stop(ctx)
	for _,v:=range []string{"-4","-6"} {
		for _,op:=range []string{"add","del"} {
			want:="ip "+v+" rule "+op+" fwmark "+appMark+" lookup 51909 pref 5209"
			if !slices.Contains(invoked,want) { t.Fatal(want,invoked) }
		}
	}
}

func TestSelectedSetupRollback(t *testing.T) {
	for _,uid:=range []string{"0","-1","01","1000/../../root","1000\n",""} {
		if (&appRouting{uid:uid}).group()!="" { t.Fatal(uid) }
	}
	a:=&appRouting{uid:"1000",cgroups:t.TempDir(),runtime:t.TempDir()}
	if err:=os.MkdirAll(filepath.Join(a.cgroups,a.group()),0755);err!=nil {t.Fatal(err)}
	deleted:=0
	a.run=func(_ context.Context,name string,args ...string)(string,error){
		if name=="ip" && args[2]=="del" { deleted++ }
		if name=="nft" && args[0]=="-f" {return "",errors.New("nft failure")}
		return "",nil
	}
	if err:=a.ensure(context.Background(),true);err==nil || deleted!=2 || a.active!=nil {t.Fatal("failed setup not rolled back")}
}

func TestSelectedRulesOutput(t *testing.T) {
	if file:=os.Getenv("LOREVPN_TEST_RULEFILE"); file!="" {
		a:=appRouting{uid:"1000"}
		if err:=os.WriteFile(file,[]byte(a.rules()),0600);err!=nil {t.Fatal(err)}
	}
}

func TestOnlySelectedNeverInstallsGlobalVPN(t *testing.T) {
	for _,awg:=range []bool{false,true} {
		spec,key:=testLease(time.Now().Add(time.Minute))
		if awg { spec.Amnezia=&amneziaProfile{Jc:1,H1:6,H2:7,H3:8,H4:9} }
		n:=network{runtime:t.TempDir(),run:func(ctx context.Context,name string,args ...string)(string,error){
			cmd:=name+" "+strings.Join(args," ")
			if name=="resolvectl" || name=="nmcli" || strings.Contains(cmd,"rule add") {t.Fatal(cmd)}
			if name=="sysctl" { return "0",nil }
			if name=="awg" || name=="wg" {return spec.ServerKey+" 100",nil}
			if strings.Contains(cmd,"route show table 51909") { return "default dev l0revpn scope link",nil }
			return "",nil
		}}
		ctx:=context.Background()
		b:=broker{network:n,apps:&appRouting{uid:"1000",runtime:n.runtime,cgroups:t.TempDir(),run:n.run}}
		if _,err:=b.apply(ctx,request{Action:"selected"});err==nil {t.Fatal("launch without VPN")}
		if _,err:=b.apply(ctx,request{Action:"up-selected",Lease:spec,PrivateKey:key});err!=nil {t.Fatal(err)}
		cfg,_:=n.paths()
		buf,err:=os.ReadFile(cfg)
		if err!=nil || !strings.Contains(string(buf),"Table = 51909\n") || strings.Contains(string(buf),"DNS =") {t.Fatal("global routing")}
		if _,err:=b.apply(ctx,request{Action:"down"});err!=nil || b.selected {t.Fatal(err)}
	}
}
