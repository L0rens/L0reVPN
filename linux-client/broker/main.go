package main

import (
	"context"
	"errors"
	"flag"
	"log"
	"net"
	"os"
	"os/signal"
	"path/filepath"
	"sync"
	"syscall"
	"time"
)

type broker struct {
	mu      sync.Mutex
	network network
	apps    *appRouting
	expiry  time.Time
	selected bool
}

func (b *broker) routing() *appRouting {
	if b.apps == nil {
		b.apps = &appRouting{run: b.network.run, runtime: b.network.runtime, cgroups: "/sys/fs/cgroup", uid: os.Getenv("LOREVPN_DESKTOP_UID")}
	}
	return b.apps
}

// apply returns a non-fatal warning code next to the error.
func (b *broker) apply(ctx context.Context, req request) (string, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := time.Now()
	switch req.Action {
	case "selected":
		if !b.selected || !b.expiry.After(now) {
			return "",errors.New("connect in apps-only mode first")
		}
		return "", b.routing().ensure(ctx, true)
	case "up", "up-selected":
		if err := validateTunnel(req.Lease, req.PrivateKey, now); err != nil {
			return "", err
		}
		exclusions, err := validExclusions(req.Exclusions)
		if err != nil {
			return "", err
		}
		if len(req.Apps) != 0 {
			return "", errors.New("use lorevpn-run for per-application routing")
		}
		selected := req.Action == "up-selected"
		if selected && len(exclusions) != 0 {
			return "",errors.New("incompatible split modes")
		}
		b.expiry = req.Lease.LeaseExpires
		b.selected = false
		b.routing().stop(ctx)
		if selected {
			err = b.network.upSelected(ctx,req.Lease,req.PrivateKey)
			if err == nil {
				err = b.routing().ensure(ctx,false)
			}
		} else {
			err = b.network.up(ctx, req.Lease, req.PrivateKey, exclusions)
		}
		if err != nil {
			b.expiry = now
			b.cleanup()
			return "", err
		}
		b.selected = selected
		return "", nil
	case "renew":
		if b.expiry.IsZero() || !b.expiry.After(now) || !validExpiry(req.ExpiresAt, now) {
			return "", errors.New("invalid renewal")
		}
		b.expiry = req.ExpiresAt
	case "down":
		b.selected=false
		b.routing().stop(ctx)
		if err := b.network.down(ctx); err != nil {
			b.expiry = now
			return "", err
		}
		b.expiry = time.Time{}
	default:
		return "", errors.New("unknown action")
	}
	return "", nil
}

func (b *broker) cleanup() {
	ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	defer cancel()
	b.selected=false
	b.routing().stop(ctx)
	if err := b.network.down(ctx); err != nil {
		log.Print("Tunnel cleanup failed")
		return
	}
	b.expiry = time.Time{}
}

func (b *broker) watch(ctx context.Context) {
	ticker := time.NewTicker(2 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case now := <-ticker.C:
			b.mu.Lock()
			if !b.expiry.IsZero() && !b.expiry.After(now) {
				b.cleanup()
			}
			b.mu.Unlock()
		}
	}
}

func (b *broker) serveConnection(ctx context.Context, stream net.Conn) {
	defer stream.Close()
	_ = stream.SetReadDeadline(time.Now().Add(4 * time.Second))
	req, err := readFrame(stream)
	if err != nil {
		return
	}
	operation, cancel := context.WithTimeout(ctx, 19*time.Second)
	defer cancel()
	reply := response{OK: true}
	warning, err := b.apply(operation, req)
	reply.Warning = warning
	if err != nil {
		reply = response{Error: "broker_failure"}
		for _, known := range []error{errDNSUnavailable, errTunnelSetup, errNoHandshake} {
			if errors.Is(err, known) {
				reply.Error = known.Error()
				break
			}
		}
		log.Printf("Local VPN operation failed: %s", reply.Error)
	}
	_ = stream.SetWriteDeadline(time.Now().Add(2 * time.Second))
	_ = writeFrame(stream, reply)
}

func main() {
	if len(os.Args) > 1 && os.Args[1] == "--selected" {
		if err := launchSelected(os.Args[2:]); err != nil {
			log.Fatal(err)
		}
		return
	}
	mode := flag.String("driver", "auto", "auto, resolved, or networkmanager")
	root := flag.String("runtime-dir", "/run/lorevpn", "root-owned runtime directory")
	cleanup := flag.Bool("cleanup", false, "remove state from a previous broker")
	flag.Parse()
	if *mode != "auto" && *mode != "resolved" && *mode != "networkmanager" {
		log.Fatal("Unknown network driver")
	}
	device := network{runtime: *root, mode: *mode, run: runCommand}
	startup, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	err := device.down(startup)
	(&appRouting{run: runCommand, runtime: *root, cgroups: "/sys/fs/cgroup", uid: os.Getenv("LOREVPN_DESKTOP_UID")}).stop(startup)
	cancel()
	if err != nil {
		log.Fatal("Existing VPN tunnel could not be removed")
	}
	if *cleanup {
		return
	}
	address := filepath.Join(*root, "broker.sock")
	if err = os.Remove(address); err != nil && !errors.Is(err, os.ErrNotExist) {
		log.Fatal("Could not clear previous socket")
	}
	listener, err := net.Listen("unix", address)
	if err != nil {
		log.Fatal("Could not listen on the VPN socket")
	}
	defer listener.Close()
	if err = os.Chmod(address, 0660); err != nil {
		log.Fatal("Could not secure the VPN socket")
	}
	ctx, shutdown := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer shutdown()
	handler := broker{network: device}
	go handler.watch(ctx)
	go func() { <-ctx.Done(); _ = listener.Close() }()
	log.Print("L0reVPN broker is ready")
	for ctx.Err() == nil {
		stream, err := listener.Accept()
		if err != nil {
			if ctx.Err() == nil {
				log.Print("Could not accept local VPN request")
			}
			break
		}
		handler.serveConnection(ctx, stream)
	}
	handler.mu.Lock()
	defer handler.mu.Unlock()
	handler.cleanup()
}
