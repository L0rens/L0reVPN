package main

import (
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"
)

const maxFrame = 65536

// Split tunnelling: prefixes that bypass the tunnel. The app resolves domains; only prefixes reach root.
const (
	maxExclusions = 512
	exclusionPref = "5210"
)

var hostPattern = regexp.MustCompile("^([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\.)+[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$")

type amneziaProfile struct {
	Jc   int
	Jmin int
	Jmax int
	S1   int
	S2   int
	H1   uint32
	H2   uint32
	H3   uint32
	H4   uint32
}

func (p amneziaProfile) valid() bool {
	if p.Jc < 1 || p.Jc > 16 || p.Jmin < 0 || p.Jmax < p.Jmin || p.Jmax > 256 ||
		p.S1 < 0 || p.S1 > 64 || p.S2 < 0 || p.S2 > 64 {
		return false
	}
	seen := map[uint32]bool{}
	for _, header := range []uint32{p.H1, p.H2, p.H3, p.H4} {
		if header < 5 || seen[header] {
			return false
		}
		seen[header] = true
	}
	return true
}

type lease struct {
	Endpoint     string          `json:"endpoint"`
	ServerKey    string          `json:"server_public_key"`
	Addresses    []string        `json:"addresses"`
	AllowedIPs   []string        `json:"allowed_ips"`
	DNS          []string        `json:"dns"`
	Keepalive    int             `json:"keepalive_seconds"`
	LeaseExpires time.Time       `json:"lease_expires_at"`
	Amnezia      *amneziaProfile `json:"amnezia"`
}

type request struct {
	Action     string    `json:"action"`
	Lease      *lease    `json:"lease"`
	PrivateKey string    `json:"private_key"`
	ExpiresAt  time.Time `json:"expires_at"`
	Exclusions []string  `json:"exclusions"`
	Apps       []string  `json:"apps"`
}

type response struct {
	OK      bool   `json:"ok"`
	Error   string `json:"error,omitempty"`
	Warning string `json:"warning,omitempty"`
}

func validExpiry(expiry, now time.Time) bool {
	remaining := expiry.Sub(now)
	return remaining > 0 && remaining <= 110*time.Second
}

func validKey(key string) bool {
	decoded, err := base64.StdEncoding.Strict().DecodeString(key)
	return err == nil && len(decoded) == 32 && base64.StdEncoding.EncodeToString(decoded) == key &&
		slices.ContainsFunc(decoded, func(b byte) bool { return b != 0 })
}

func validEndpoint(value string) bool {
	host, port, err := net.SplitHostPort(value)
	if err != nil || len(host) > 253 || !hostPattern.MatchString(host) {
		return false
	}
	number, err := strconv.Atoi(port)
	return err == nil && port == strconv.Itoa(number) && number > 0 && number <= 65535
}

// Node enrollment encodes the node's IPv4 address in its sslip.io hostname.
// Keep other DNS names intact, since their addresses can legitimately change.
func literalSslipEndpoint(endpoint string) string {
	host, port, err := net.SplitHostPort(endpoint)
	if err != nil {
		return endpoint
	}
	encoded, ok := strings.CutSuffix(strings.ToLower(host), ".sslip.io")
	if !ok {
		return endpoint
	}
	address, err := netip.ParseAddr(strings.ReplaceAll(encoded, "-", "."))
	if err != nil || !address.Is4() {
		return endpoint
	}
	return net.JoinHostPort(address.String(), port)
}

func validAddresses(values []string) bool {
	if len(values) != 2 {
		return false
	}
	ipv4, err4 := netip.ParsePrefix(values[0])
	ipv6, err6 := netip.ParsePrefix(values[1])
	return err4 == nil && err6 == nil && ipv4.Addr().Is4() && ipv4.Bits() == 32 &&
		ipv6.Addr().Is6() && !ipv6.Addr().Is4In6() && ipv6.Bits() == 128
}

func validateTunnel(spec *lease, key string, now time.Time) error {
	if spec == nil || !validExpiry(spec.LeaseExpires, now) || !validKey(key) ||
		!validKey(spec.ServerKey) || !validEndpoint(spec.Endpoint) || !validAddresses(spec.Addresses) ||
		!slices.Equal(spec.AllowedIPs, []string{"0.0.0.0/0", "::/0"}) || spec.Keepalive != 25 || len(spec.DNS) != 1 {
		return errors.New("invalid tunnel parameters")
	}
	if spec.Amnezia != nil && !spec.Amnezia.valid() {
		return errors.New("invalid AmneziaWG profile")
	}
	dns, err := netip.ParseAddr(spec.DNS[0])
	if err != nil || !dns.Is4() {
		return errors.New("invalid DNS address")
	}
	return nil
}

// validExclusions accepts only canonical prefixes, never a huge share of the address space.
func validExclusions(values []string) ([]netip.Prefix, error) {
	if len(values) > maxExclusions {
		return nil, errors.New("too many exclusions")
	}
	prefixes := make([]netip.Prefix, 0, len(values))
	for _, value := range values {
		prefix, err := netip.ParsePrefix(value)
		if err != nil || prefix.Masked() != prefix || prefix.String() != value || prefix.Addr().Zone() != "" ||
			prefix.Addr().Is4In6() || prefix.Addr().IsLoopback() || prefix.Addr().IsUnspecified() && prefix.Bits() < 32 {
			return nil, errors.New("invalid exclusion")
		}
		if prefix.Addr().Is4() && prefix.Bits() < 8 || prefix.Addr().Is6() && prefix.Bits() < 16 {
			return nil, errors.New("exclusion too wide")
		}
		prefixes = append(prefixes, prefix)
	}
	return prefixes, nil
}

func renderConfig(spec *lease, key string, includeDNS bool) string {
	dns := ""
	if includeDNS {
		dns = fmt.Sprintf("DNS = %s\n", spec.DNS[0])
	}
	if spec.Amnezia != nil {
		p := spec.Amnezia
		dns += fmt.Sprintf("Jc = %d\nJmin = %d\nJmax = %d\nS1 = %d\nS2 = %d\nH1 = %d\nH2 = %d\nH3 = %d\nH4 = %d\n", p.Jc, p.Jmin, p.Jmax, p.S1, p.S2, p.H1, p.H2, p.H3, p.H4)
	}
	return fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = %s\n%s\n[Peer]\nPublicKey = %s\nEndpoint = %s\nAllowedIPs = %s\nPersistentKeepalive = 25\n",
		key, strings.Join(spec.Addresses, ", "), dns, spec.ServerKey, literalSslipEndpoint(spec.Endpoint), strings.Join(spec.AllowedIPs, ", "))
}

func readFrame(reader io.Reader) (request, error) {
	var req request
	var length uint32
	if err := binary.Read(reader, binary.LittleEndian, &length); err != nil {
		return req, err
	}
	if length == 0 || length > maxFrame {
		return req, errors.New("invalid frame length")
	}
	buffer := make([]byte, length)
	if _, err := io.ReadFull(reader, buffer); err != nil {
		return req, err
	}
	return req, json.Unmarshal(buffer, &req)
}

func writeFrame(writer io.Writer, value response) error {
	buffer, err := json.Marshal(value)
	if err != nil {
		return err
	}
	if err = binary.Write(writer, binary.LittleEndian, uint32(len(buffer))); err != nil {
		return err
	}
	_, err = writer.Write(buffer)
	return err
}
