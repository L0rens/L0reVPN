package main

import (
	"archive/zip"
	"bytes"
	_ "embed"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"os/user"
	"path/filepath"
	"regexp"
	"syscall"
	"unsafe"
)

//go:embed payload.zip
var payload []byte

var errUpdateCanceled = errors.New("setup canceled")

var sidPattern = regexp.MustCompile("^S-1-[0-9]+(-[0-9]+)+$")

func dialog(message string, flags uintptr) {
	body, _ := syscall.UTF16PtrFromString(message)
	title, _ := syscall.UTF16PtrFromString("L0reVPN Setup")
	syscall.NewLazyDLL("user32.dll").NewProc("MessageBoxW").Call(
		0, uintptr(unsafe.Pointer(body)), uintptr(unsafe.Pointer(title)), flags,
	)
}

type shellExecuteInfo struct {
	Size       uint32
	Mask       uint32
	Window     syscall.Handle
	Verb       *uint16
	File       *uint16
	Parameters *uint16
	Directory  *uint16
	Show       int32
	Instance   syscall.Handle
	IDList     uintptr
	Class      *uint16
	ClassKey   syscall.Handle
	HotKey     uint32
	Icon       syscall.Handle
	Process    syscall.Handle
}

func elevate(update bool) error {
	account, err := user.Current()
	if err != nil {
		return err
	}
	if !sidPattern.MatchString(account.Uid) {
		return fmt.Errorf("could not identify the Windows account")
	}
	file, err := os.Executable()
	if err != nil {
		return err
	}
	verb, _ := syscall.UTF16PtrFromString("runas")
	target, _ := syscall.UTF16PtrFromString(file)
	if update {
		return elevateUpdate(verb, target, account.Uid)
	}
	args, _ := syscall.UTF16PtrFromString("--install " + account.Uid)
	result, _, _ := syscall.NewLazyDLL("shell32.dll").NewProc("ShellExecuteW").Call(
		0, uintptr(unsafe.Pointer(verb)), uintptr(unsafe.Pointer(target)),
		uintptr(unsafe.Pointer(args)), 0, 1,
	)
	if result <= 32 {
		return fmt.Errorf("Windows did not start elevated setup (code %d)", result)
	}
	return nil
}

func elevateUpdate(verb, target *uint16, sid string) error {
	args, _ := syscall.UTF16PtrFromString("--install-update " + sid)
	info := shellExecuteInfo{Mask: 0x40 | 0x100, Verb: verb, File: target, Parameters: args, Show: 1}
	info.Size = uint32(unsafe.Sizeof(info))
	ok, _, err := syscall.NewLazyDLL("shell32.dll").NewProc("ShellExecuteExW").Call(uintptr(unsafe.Pointer(&info)))
	if ok == 0 {
		if errors.Is(err, syscall.Errno(1223)) {
			return errUpdateCanceled
		}
		return fmt.Errorf("Windows did not start elevated setup: %w", err)
	}
	if info.Process == 0 {
		return fmt.Errorf("Windows did not return the setup process")
	}
	defer syscall.CloseHandle(info.Process)
	if _, err := syscall.WaitForSingleObject(info.Process, syscall.INFINITE); err != nil {
		return err
	}
	var result uint32
	if err := syscall.GetExitCodeProcess(info.Process, &result); err != nil {
		return err
	}
	if result != 0 {
		// Elevated setup already displayed any installation error.
		return errUpdateCanceled
	}
	programFiles := os.Getenv("ProgramFiles")
	if !filepath.IsAbs(programFiles) {
		return fmt.Errorf("Windows program folder could not be located")
	}
	app := exec.Command(filepath.Join(programFiles, "L0reVPN", "App", "LoreVpn.exe"))
	if err := app.Start(); err != nil {
		return err
	}
	return app.Process.Release()
}

func extractFile(file *zip.File, root string) error {
	relative := filepath.FromSlash(file.Name)
	if !filepath.IsLocal(relative) {
		return fmt.Errorf("invalid file path in setup package: %q", file.Name)
	}
	target := filepath.Join(root, relative)
	if file.FileInfo().IsDir() {
		return os.MkdirAll(target, 0700)
	}
	if !file.Mode().IsRegular() {
		return fmt.Errorf("unsupported file in setup package: %q", file.Name)
	}
	if err := os.MkdirAll(filepath.Dir(target), 0700); err != nil {
		return err
	}
	source, err := file.Open()
	if err != nil {
		return err
	}
	defer source.Close()
	output, err := os.OpenFile(target, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, copyErr := io.Copy(output, source)
	closeErr := output.Close()
	if copyErr != nil {
		return copyErr
	}
	return closeErr
}

func install(sid string) error {
	if !sidPattern.MatchString(sid) {
		return fmt.Errorf("invalid Windows account SID")
	}
	programFiles := os.Getenv("ProgramFiles")
	systemRoot := os.Getenv("SystemRoot")
	if !filepath.IsAbs(programFiles) || !filepath.IsAbs(systemRoot) {
		return fmt.Errorf("Windows system folders could not be located")
	}
	root, err := os.MkdirTemp(programFiles, "L0reVPN-Setup-")
	if err != nil {
		return err
	}
	defer os.RemoveAll(root)
	archive, err := zip.NewReader(bytes.NewReader(payload), int64(len(payload)))
	if err != nil {
		return err
	}
	for _, file := range archive.File {
		if err := extractFile(file, root); err != nil {
			return err
		}
	}
	powershell := filepath.Join(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
	cmd := exec.Command(powershell, "-NoProfile", "-STA", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-File", filepath.Join(root, "install.ps1"), "-AppSource", filepath.Join(root, "publish", "app"),
		"-ServiceSource", filepath.Join(root, "publish", "service"), "-UserSid", sid,
	)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	output, err := cmd.CombinedOutput()
	if err != nil {
		var exit *exec.ExitError
		if errors.As(err, &exit) && exit.ExitCode() == 21 {
			return errUpdateCanceled
		}
		return fmt.Errorf("%w\n%s", err, output)
	}
	return nil
}

func main() {
	update := len(os.Args) == 2 && os.Args[1] == "--update"
	if len(os.Args) == 1 || update {
		if err := elevate(update); err != nil && !errors.Is(err, errUpdateCanceled) {
			dialog(err.Error(), 0x10)
		}
		return
	}
	if len(os.Args) != 3 || (os.Args[1] != "--install" && os.Args[1] != "--install-update") {
		dialog("Invalid setup arguments.", 0x10)
		os.Exit(1)
	}
	if err := install(os.Args[2]); err != nil {
		if errors.Is(err, errUpdateCanceled) {
			os.Exit(21)
		}
		dialog("Installation failed.\n\n"+err.Error(), 0x10)
		os.Exit(1)
	}
	if os.Args[1] == "--install" {
		dialog("L0reVPN is installed. Open it from the Start menu.", 0x40)
	}
}
