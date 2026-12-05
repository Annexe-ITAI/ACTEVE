# Installing ACTEVE beta.3

Use the correct architecture (`uname -m` on Linux: x86_64 or aarch64). Verify the downloaded file against SHA256SUMS.txt from a trusted release. Packages are self-contained; separate .NET installation is not required. Linux desktop compatibility is experimental.

## Windows x64

Run ACTEVE-Client-Setup-0.1.0-beta.3.exe. Launch ACTEVE from Start. The Avalonia installer is separate from the old WinUI client; disable its startup or uninstall the old client once the new network works. Uninstall via Windows Settings.

## Debian / Ubuntu / Mint

From the download directory:

```sh
sudo apt install ./acteve_0.1.0~beta3-1_amd64.deb
# ARM64 alternative:
sudo apt install ./acteve_0.1.0~beta3-1_arm64.deb
```

Launch `acteve` or use the menu. Remove with `sudo apt remove acteve`.

## Arch Linux x64

```sh
sudo pacman -U ./acteve-0.1.0beta3-1-x86_64.pkg.tar.zst
acteve
```

Remove with `sudo pacman -R acteve`. Derivative distributions may have different dependency versions. Do not disable package signature policy globally; obtain a trusted package and verify its checksum.

## Portable Linux

Extract the matching ZIP to a stable directory, then run `chmod +x EAN.Client.Avalonia` and `./EAN.Client.Avalonia` from there. Native packages declare system dependencies; ZIP users need compatible desktop and .NET native libraries. Secure remembered sign-in requires Secret Service and secret-tool. Optional X11 idle uses xprintidle; GNOME/Wayland support varies; audio may use paplay or aplay. If automatic idle is unsupported use manual availability expiry.

## Connecting and updating

Enter the HTTPS address provided by your network administrator, accept the privacy notice and sign in with an eligible EVE character. For upgrades install the newer matching package, coordinating protocol changes with your operator. Uninstalling does not necessarily erase settings or keyring entries; sign out and remove saved credentials first if desired.
