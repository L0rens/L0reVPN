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

const maxFrame = 8192

var hostPattern = regexp.MustCompile("^([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\.)+[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$")

type lease struct {
	Endpoint     string    `json:"endpoint"`
	ServerKey    string    `json:"server_public_key"`
	Addresses    []string  `json:"addresses"`
	AllowedIPs   []string  `json:"allowed_ips"`
	DNS          []string  `json:"dns"`
	Keepalive    int       `json:"keepalive_seconds"`
	LeaseExpires time.Time `json:"lease_expires_at"`
}

type request struct {
	Action     string    `json:"action"`
	Lease      *lease    `json:"lease"`
	PrivateKey string    `json:"private_key"`
	ExpiresAt  time.Time `json:"expires_at"`
}

type response struct {
	OK    bool   `json:"ok"`
	Error string `json:"error,omitempty"`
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
	dns, err := netip.ParseAddr(spec.DNS[0])
	if err != nil || !dns.Is4() {
		return errors.New("invalid DNS address")
	}
	return nil
}

func renderConfig(spec *lease, key string, includeDNS bool) string {
	dns := ""
	if includeDNS {
		dns = fmt.Sprintf("DNS = %s\n", spec.DNS[0])
	}
	return fmt.Sprintf("[Interface]\nPrivateKey = %s\nAddress = %s\n%s\n[Peer]\nPublicKey = %s\nEndpoint = %s\nAllowedIPs = %s\nPersistentKeepalive = 25\n",
		key, strings.Join(spec.Addresses, ", "), dns, spec.ServerKey, spec.Endpoint, strings.Join(spec.AllowedIPs, ", "))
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
