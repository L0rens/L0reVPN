// This entry point is built with the MIT-licensed amneziawg-windows service.
package main

import (
	"log"
	"os"
	"path/filepath"
	"unsafe"

	"github.com/amnezia-vpn/amneziawg-windows/v3/conf"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
)

func main() {
	root, err := windows.KnownFolderPath(windows.FOLDERID_ProgramData, 0)
	if err != nil {
		log.Fatal(err)
	}
	state := filepath.Join(root, "L0reVPN")
	conf.PresetRootDirectory(state)
	encrypted, err := os.ReadFile(filepath.Join(state, "l0revpn.awg.dpapi"))
	if err != nil || len(encrypted) == 0 {
		log.Fatal("Could not read the protected tunnel configuration")
	}
	input := windows.DataBlob{Size: uint32(len(encrypted)), Data: &encrypted[0]}
	var output windows.DataBlob
	if err := windows.CryptUnprotectData(&input, nil, nil, 0, nil, 1, &output); err != nil {
		log.Fatal("Could not decrypt the tunnel configuration")
	}
	defer windows.LocalFree(windows.Handle(unsafe.Pointer(output.Data)))
	config := string(unsafe.Slice(output.Data, output.Size))
	UseFixedGUIDInsteadOfDeterministic = true
	if err := svc.Run("AmneziaWGTunnel$l0revpn", &tunnelService{ConfString: config, TunnelName: "l0revpn"}); err != nil {
		log.Fatal(err)
	}
}
