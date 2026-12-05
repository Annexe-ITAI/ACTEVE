using System;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _canPrepareUbuntu;
    private static string DiagnosticTail(string value)
    {
        // Diagnostics remain in the administrator UI; never write them to an ACTEVE log.
        value = value.Trim();
        if (value.Length == 0) return "No additional script diagnostics returned.";
        return value.Length <= 1800 ? value : "…" + value[^1800..];
    }

    private static async Task<(int? Exit, string Output, string Error)> RunPreparationAsync(SshClient ssh, string secret, string body, TimeSpan timeout)
    {
        return await Task.Run(async () =>
        {
            string elevate = ssh.ConnectionInfo.Username == "root" ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            using var cmd = ssh.CreateCommand(elevate + "/bin/bash -c " + ShellQuote(body));
            cmd.CommandTimeout = timeout;
            var task = cmd.ExecuteAsync(CancellationToken.None);
            if (elevate.Contains("-S"))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            await task;
            return (cmd.ExitStatus, cmd.Result.Trim(), cmd.Error.Trim());
        });
    }

    private async void PrepareHost_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || _inspecting || !_canPrepareUbuntu || _step != 1 || _ssh is not { IsConnected: true } ssh) return;
        _transferring = true; RenderStep();
        try
        {
            var caddy = new CheckBox { Content = "Install Caddy (dedicated HTTPS; leave default service stopped)", IsChecked = true };
            var updates = new CheckBox { Content = "Enable unattended security updates", IsChecked = true };
            var upgrade = new CheckBox { Content = "Apply currently available Ubuntu package upgrades", IsChecked = false };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = "Use only on a dedicated fresh Ubuntu VPS. Install missing .NET libraries, Python, curl, UFW and transfer tools. Package installation may update dependencies. Existing ACTEVE installations are refused. Firewall policy and SSH authentication remain unchanged; use your provider console to safely configure them.", TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(caddy); panel.Children.Add(updates); panel.Children.Add(upgrade);
            var confirm = new ContentDialog { Title = "Approve host preparation", Content = panel, PrimaryButtonText = "Prepare host", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closing) return;
            string? secret = await GetAdministratorAuthorizationAsync(ssh, true);
            if (secret is null || _closing || !ReferenceEquals(ssh, _ssh)) return;
            PreparationStatus.Text = "Installing approved host prerequisites…";
            var result = await RunPreparationAsync(ssh, secret, PrepareUbuntuScript.Replace("__CADDY__", caddy.IsChecked == true ? "1" : "0").Replace("__UPDATES__", updates.IsChecked == true ? "1" : "0").Replace("__UPGRADE__", upgrade.IsChecked == true ? "1" : "0"), TimeSpan.FromMinutes(30));
            if (!_closing) PreparationStatus.Text = result.Exit == 0 && result.Output.EndsWith("ACTEVE_PREPARE_OK", StringComparison.Ordinal) ? "Preparation completed. Inspect host again. Verify firewall and SSH security before public HTTPS." : "Preparation did not complete. Inspect before retrying. " + DiagnosticTail(result.Output + "\n" + result.Error);
        }
        catch { if (!_closing) PreparationStatus.Text = "Preparation interrupted or timed out. Inspect the host and package manager before retrying."; }
        finally { _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
    }

    private const string PrepareUbuntuScript = """
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C DEBIAN_FRONTEND=noninteractive
[[ $(id -u) == 0 && $(ps -p 1 -o comm=) == systemd ]]
. /etc/os-release
[[ $ID == ubuntu && ( $VERSION_ID == 22.04 || $VERSION_ID == 24.04 ) ]]
if grep -qi microsoft /proc/sys/kernel/osrelease; then exit 1; fi
for p in /opt/acteve /opt/acteve-docker /etc/systemd/system/acteve.service /etc/systemd/system/acteve-https.service; do [[ ! -e "$p" && ! -L "$p" ]] || { echo 'Existing ACTEVE path; preparation refused.' >&2; exit 1; }; done
if [[ $VERSION_ID == 24.04 ]]; then libs='libicu74 libssl3t64'; else libs='libicu70 libssl3'; fi
apt-get -o DPkg::Lock::Timeout=60 update
if [[ __UPGRADE__ == 1 ]]; then apt-get -o DPkg::Lock::Timeout=60 -y upgrade; fi
apt-get -o DPkg::Lock::Timeout=60 -y install $libs libgssapi-krb5-2 libstdc++6 libgcc-s1 zlib1g ca-certificates tzdata python3 curl iproute2 coreutils util-linux ufw
if [[ __UPDATES__ == 1 ]]; then
 apt-get -o DPkg::Lock::Timeout=60 -y install unattended-upgrades
 printf 'unattended-upgrades unattended-upgrades/enable_auto_updates boolean true\n' | debconf-set-selections
 dpkg-reconfigure -f noninteractive unattended-upgrades
fi
if [[ __CADDY__ == 1 ]] && ! command -v caddy >/dev/null; then
 for name in nginx caddy traefik apache2 httpd haproxy; do
  if pgrep -x "$name" >/dev/null || systemctl is-active --quiet "$name.service"; then echo "Existing proxy; Caddy installation refused." >&2; exit 1; fi
 done
 for port in 80 443; do [[ -z $(ss -H -ltn "sport = :$port") ]]; done
 [[ ! -e /etc/systemd/system/caddy.service && ! -L /etc/systemd/system/caddy.service ]]
 # Prevent the newly installed default service from binding public ports.
 systemctl mask caddy.service
 trap 'systemctl unmask caddy.service >/dev/null 2>&1 || true' EXIT
 apt-get -o DPkg::Lock::Timeout=60 -y install caddy
 systemctl disable caddy.service
 systemctl unmask caddy.service
 trap - EXIT
fi
if [[ -f /var/run/reboot-required ]]; then echo 'Ubuntu reports a reboot is required.'; fi
echo ACTEVE_PREPARE_OK
""";

    private async void RetrySafety_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || !_installationUncertain || !_installationFinished || !_stageVerified || _deploymentPlan?.Method != 2 || _ssh is not { IsConnected: true } ssh || _stagedPath is not { } stage || !StagePathValid(stage)) return;
        _transferring = true; RenderStep();
        try
        {
            var confirm = new ContentDialog { Title = "Check installation retry safety", Content = "Only continue if the previous installation command has finished. This checks that no ACTEVE service is installed, no process is listening on port 5080, and any partial installation has no data. A recognised empty-data partial tree may be moved aside, never deleted. The verified upload is retained. Existing services or data cause refusal.", PrimaryButtonText = "Check and preserve partial files", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closing) return;
            string? secret = await GetAdministratorAuthorizationAsync(ssh, true);
            if (secret is null || _closing || !ReferenceEquals(ssh, _ssh)) return;
            var result = await RunPreparationAsync(ssh, secret, RetryScript.Replace("__STAGE__", stage), TimeSpan.FromSeconds(30));
            if (!_closing && result.Exit == 0 && result.Output.EndsWith("ACTEVE_RETRY_OK", StringComparison.Ordinal))
            { _installationUncertain = false; TransferStatus.Text = "Retry checks passed. Verified package retained; select Install ACTEVE again. " + result.Output.Replace("ACTEVE_RETRY_OK", ""); }
            else if (!_closing) TransferStatus.Text = "Retry not approved. No existing data will be overwritten. " + DiagnosticTail(result.Output + "\n" + result.Error);
        }
        catch { if (!_closing) TransferStatus.Text = "Retry safety check could not be confirmed. Inspect host before proceeding."; }
        finally { _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
    }

    private const string RetryScript = """
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
base=/opt/acteve
stage=__STAGE__
[[ $(id -u) == 0 && -d "$stage/app" && -f "$stage/production-config.json" ]]
exec 9>/run/acteve-native-deployment.lock
flock -n 9 || { echo "Installation still running." >&2; exit 1; }
[[ $(systemctl show -p LoadState --value acteve.service) == not-found && ! -e /etc/systemd/system/acteve.service && ! -L /etc/systemd/system/acteve.service && ! -e /etc/systemd/system/acteve.service.d && ! -L /etc/systemd/system/acteve.service.d ]]
[[ -z $(ss -H -ltn 'sport = :5080') ]]
if pgrep -x EAN.Server >/dev/null; then echo "ACTEVE process still running." >&2; exit 1; fi
if [[ -e "$base" || -L "$base" ]]; then
 [[ -d "$base" && ! -L "$base" && $(stat -c %u "$base") == 0 ]]
 [[ -z $(find "$base" -mindepth 1 -maxdepth 1 ! -name app ! -name config ! -name data -print -quit) ]]
 [[ -z $(find "$base" -type l -print -quit) ]]
 if [[ -e "$base/data" ]]; then [[ -d "$base/data" && -z $(find "$base/data" -mindepth 1 -print -quit) ]]; fi
 # Require the expected production config, if present, to match the verified stage.
 if [[ -e "$base/config" ]]; then [[ -d "$base/config" && -f "$base/config/production-config.json" ]] && cmp -s "$base/config/production-config.json" "$stage/production-config.json"; fi
 target=$(mktemp -d /opt/acteve-failed.XXXXXXXXXXXX)
 mv -T "$base" "$target/installation"
 echo "Partial installation preserved at $target/installation"
fi
echo ACTEVE_RETRY_OK
""";
}
