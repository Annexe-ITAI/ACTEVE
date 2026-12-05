# ACTEVE beta.3 native Linux packaging

Add these three files to the existing ACTEVE-Beta-Packaging directory. No existing files are replaced. Build-Beta.ps1 remains unchanged. The native builder consumes the trusted local portable ZIPs in ACTEVE-Release-0.1.0-beta.3/dist, not the source or production server. Run only with your own verified builds.

## Debian / Ubuntu (including Ubuntu WSL)

From the solution directory in Ubuntu WSL:

```sh
sudo apt update
sudo apt install python3 dpkg-dev
bash ACTEVE-Beta-Packaging/Build-Linux.sh deb linux-x64
bash ACTEVE-Beta-Packaging/Build-Linux.sh deb linux-arm64
```

ARM64 package creation does not require an ARM64 build host; runtime testing does. On Windows use `wsl -d Ubuntu` (replace Ubuntu with your installed distribution name, shown by `wsl -l -v`). Windows C: is normally /mnt/c in WSL. Use `bash` to launch the script; no chmod needed. If Windows has changed its line endings, run `sed -i 's/\r$//' ACTEVE-Beta-Packaging/Build-Linux.sh` in WSL first.

## Arch Linux (or Arch WSL)

Use an x86_64 Arch environment with an ordinary non-root user. Install build tools with `sudo pacman -Syu --needed base-devel python zstd`. Then from the solution directory run:

```sh
bash ACTEVE-Beta-Packaging/Build-Linux.sh pacman linux-x64
```

The script uses makepkg without installing runtime dependencies on the build host. It generates a local PKGBUILD with the staged trusted ZIP content, not an AUR submission. Packages are unsigned; follow your distribution's local-package trust policy, do not disable signature checks globally. Review licensing before public redistribution.

## Install and test on real Linux desktops

```sh
sudo apt install ./acteve_0.1.0~beta3-1_amd64.deb
# or on Arch:
sudo pacman -U ./acteve-0.1.0beta3-1-x86_64.pkg.tar.zst
```

Launch `acteve` as a normal desktop user or use the application menu. The ARM64 Debian file is acteve_0.1.0~beta3-1_arm64.deb. Test on Ubuntu 24.04 and Debian 13, and current Arch; dependencies are a starting baseline, not verified across all distros. Optional functionality requires a working Secret Service keyring, relevant idle backend, tray support and audio tools. On Arch optional dependencies are not automatically installed. Use the same server address as the portable client. Test sign-in, saved credentials, idle detection, notifications, menu icon, upgrade and uninstall. Do not run the GUI as root.

Remove with `sudo apt remove acteve` or `sudo pacman -R acteve`. Per-user settings, credentials and any previously enabled per-user autostart entry are intentionally not removed. Disable ACTEVE startup in Settings before uninstalling. Packages share /opt/acteve and the same application name; install only one architecture/package at a time. Portable installations are not automatically removed. Native package output and SHA256SUMS.txt are written to the existing dist folder. Keep ZIPs as fallback. Re-running Build-Beta.ps1 may regenerate checksums excluding native packages; run native builder last or regenerate checksums for all packages.
