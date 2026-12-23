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
	apps    *appBypass
	expiry  time.Time
}

func (b *broker) bypass() *appBypass {
	if b.apps == nil {
		b.apps = &appBypass{run: b.network.run, runtime: b.network.runtime, cgroups: "/sys/fs/cgroup", uid: os.Getenv("LOREVPN_DESKTOP_UID")}
	}
	return b.apps
}

// apply returns a non-fatal warning code next to the error.
func (b *broker) apply(ctx context.Context, req request) (string, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	now := time.Now()
	switch req.Action {
	case "direct":
		return "", b.bypass().ensure(ctx, true)
	case "up":
		if err := validateTunnel(req.Lease, req.PrivateKey, now); err != nil {
			return "", err
		}
		exclusions, err := validExclusions(req.Exclusions)
		if err != nil {
			return "", err
		}
		if len(req.Apps) != 0 {
			return "", errors.New("use lorevpn-direct for per-application routing")
		}
		// If a direct application is already running, install exclusions before
		// switching the default route. Keep them across tunnel reconnects.
		if err := b.bypass().ensure(ctx, false); err != nil {
			return "", err
		}
		b.expiry = req.Lease.LeaseExpires
		if err := b.network.up(ctx, req.Lease, req.PrivateKey, exclusions); err != nil {
			b.expiry = now
			b.cleanup()
			return "", err
		}
		return "", nil
	case "renew":
		if b.expiry.IsZero() || !b.expiry.After(now) || !validExpiry(req.ExpiresAt, now) {
			return "", errors.New("invalid renewal")
		}
		b.expiry = req.ExpiresAt
	case "down":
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
	if len(os.Args) > 1 && os.Args[1] == "--direct" {
		if err := launchDirect(os.Args[2:]); err != nil {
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
	(&appBypass{run: runCommand, runtime: *root, cgroups: "/sys/fs/cgroup", uid: os.Getenv("LOREVPN_DESKTOP_UID")}).stop(startup)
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
