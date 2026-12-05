using System;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _installationUncertain, _installationFinished;
    private bool CanInstallNative => _stageVerified && !_installationUncertain && (_deploymentPlan?.Method is 1 or 2) && _ssh?.IsConnected == true && _stagedPath is not null;
    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private async Task InstallNativeAsync()
    {
        if (_transferring || !CanInstallNative || _ssh is not { } ssh || _stagedPath is not { } stage || !StagePathValid(stage)) return;
        bool docker = _deploymentPlan?.Method == 1;
        _transferring = true; RenderStep();
        var password = new PasswordBox { Header = "Administrator password (sudo)" };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = docker ? "Install an independent ACTEVE Docker container in /opt/acteve-docker, with a separate database and loopback port 5081. Docker requires administrator privileges. Existing containers and the native ACTEVE service will not be modified. Only proceed with a trusted package." : "Install a new ACTEVE service in /opt/acteve and create a dedicated service account. The server will listen only on 127.0.0.1:5080. Existing installations are refused. No proxy or firewall changes will be made. Only proceed with a trusted package.", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
        content.Children.Add(password);
        content.Children.Add(new TextBlock { Text = "Leave empty only for root or passwordless sudo. Your password is not saved.", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap });
        var dialog = new ContentDialog { Title = "Authorise ACTEVE installation", Content = content, PrimaryButtonText = "Install", CloseButtonText = "Cancel", XamlRoot = NextButton.XamlRoot };
        bool attempted = false;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            string secret = password.Password; password.Password = "";
            if (secret.Contains('\n') || secret.Contains('\r')) { TransferStatus.Text = "Invalid sudo password input."; return; }
            if (_closing || !ssh.IsConnected) return;
            // Check elevation without changing the host before starting installation.
            bool root = ssh.ConnectionInfo.Username == "root";
            string elevate = root ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            async Task<(int? ExitStatus, string Output, string Error)> RunAsync(string body, TimeSpan timeout)
            {
                return await Task.Run(async () =>
                {
                    using var cmd = ssh.CreateCommand(elevate + "/bin/bash -c " + ShellQuote(body));
                    cmd.CommandTimeout = timeout;
                    var task = cmd.ExecuteAsync(CancellationToken.None);
                    if (!root && secret.Length != 0)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                        try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                    await task;
                    return (cmd.ExitStatus, cmd.Result.Trim(), cmd.Error.Trim());
                });
            }
            TransferStatus.Text = "Checking administrator permissions…";
            var authorization = await RunAsync("[[ $(id -u) == 0 ]] && printf '%s\\n' ACTEVE_AUTH_OK", TimeSpan.FromSeconds(30));
            if (authorization.ExitStatus != 0 || authorization.Output != "ACTEVE_AUTH_OK")
            {
                if (!_closing) TransferStatus.Text = secret.Length == 0
                    ? "Passwordless authorisation failed. Enter your administrator password and try again. Package retained."
                    : "Administrator authorisation failed. Check your password and sudo permissions, then try again. Package retained.";
                return;
            }
            if (_closing || !ssh.IsConnected) return;
            TransferStatus.Text = "Installing ACTEVE…";
            attempted = true; _installationFinished = false;
            string script = (docker ? DockerInstallScript : NativeScript).Replace("__STAGE__", stage);
            var result = await RunAsync(script, TimeSpan.FromMinutes(docker ? 12 : 3));
            _installationFinished = result.ExitStatus.HasValue;
            if (result.Item1 != 0 || !result.Item2.EndsWith("ACTEVE_INSTALL_OK", StringComparison.Ordinal))
            {
                _installationUncertain = true;
                if (!_closing) TransferStatus.Text = "Installation failed (exit " + result.ExitStatus + "). Package retained. " + DiagnosticTail(result.Output + "\n" + result.Error) + "\nStaging: " + stage + (docker ? "\nInspect Docker before retrying." : "\nUse Check retry safety to inspect the host.");
                return;
            }
            bool cleaned = await TryRemoveStageAsync(ssh,stage);
            _stageVerified = false;
            if (cleaned) _stagedPath = null;
            if (!_closing)
            {
                InstallResult.Text = (docker ? "ACTEVE Docker container installed and running on 127.0.0.1:5081. HTTPS is not configured for this container. Native service is unchanged." : "ACTEVE service installed, enabled and listening on 127.0.0.1:5080. Production HTTPS protection remains enabled. Select Configure HTTPS to continue.") + (cleaned ? " Staging files removed." : " Staging cleanup failed: " + stage);
                if (docker) _existingDocker = true; else _existingNative = true;
                CompleteHttpsButton.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                _step = 4;
                _selectedInstallation = docker ? 1 : 2;
            }
        }
        catch { if (attempted) _installationUncertain = true; if (!_closing) TransferStatus.Text = attempted ? "Installation outcome is unknown. Verify the remote command has finished before reconnecting; do not remove staging files. Staging: " + stage : "Authorisation could not be verified. Check the connection and try again. Package retained."; }
        finally { password.Password = ""; _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
        if (!_closing && _step == 4) await RefreshInstallationAsync(true);
    }

    private const string NativeScript = """
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 027
stage=__STAGE__
base=/opt/acteve
unit=/etc/systemd/system/acteve.service
# Fail closed before modifying any existing installation.
[[ $(id -u) == 0 && $(ps -p 1 -o comm=) == systemd ]]
exec 9>/run/acteve-native-deployment.lock
flock -n 9 || { echo "Another ACTEVE installation is in progress." >&2; exit 1; }
[[ -d "$stage/app" && -f "$stage/production-config.json" && -f "$stage/app/EAN.Server" ]]
[[ ! -e "$base" && ! -L "$base" && ! -e "$unit" && ! -L "$unit" ]] || { echo "Existing installation path or unit; refusing to overwrite." >&2; exit 1; }
if getent passwd acteve >/dev/null; then
  [[ $(getent passwd acteve | cut -d: -f6,7) == "$base/data:/usr/sbin/nologin" && $(id -gn acteve) == acteve && $(id -u acteve) -lt 1000 && $(id -u acteve) -gt 0 ]] || { echo 'Unexpected existing acteve account; refusing.' >&2; exit 1; }
else
  ! getent group acteve >/dev/null || { echo 'Unexpected existing acteve group; refusing.' >&2; exit 1; }
fi
[[ $(systemctl show -p LoadState --value acteve.service) == not-found ]]
command -v ss >/dev/null
command -v curl >/dev/null
ldconfig -p | grep -F libicuuc.so >/dev/null || { echo "Missing ICU: prepare host before deployment." >&2; exit 1; }
[[ -z $(ss -H -ltn 'sport = :5080') ]]
# Reject links and non-regular files before copying. The SSH administrator must trust the package.
[[ -z $(find "$stage" ! -type f ! -type d -print -quit) ]]
created=0
unitcreated=0
accountcreated=0
rollback() {
  rc=$?
  trap - EXIT
  if [[ $rc != 0 ]]; then
    if [[ $unitcreated == 1 ]]; then systemctl disable --now acteve.service >/dev/null 2>&1 || true; rm -f -- "$unit"; systemctl daemon-reload || true; fi
    # Retain any data already created for diagnosis rather than silently delete it.
    if [[ $created == 1 ]]; then echo 'Installation directory retained for inspection.' >&2; fi
    if [[ $accountcreated == 1 ]]; then echo 'Service account retained for inspection.' >&2; fi
  fi
  exit "$rc"
}
trap rollback EXIT
mkdir -m 0750 "$base"
created=1
if ! getent passwd acteve >/dev/null; then
 useradd --system --user-group --no-create-home --home-dir "$base/data" --shell /usr/sbin/nologin acteve
 accountcreated=1
fi
chown root:acteve "$base"
install -d -m 0750 -o root -g acteve "$base/app" "$base/config"
install -d -m 0750 -o acteve -g acteve "$base/data"
cp -R --no-preserve=ownership,mode -- "$stage/app/." "$base/app/"
chown -R root:acteve "$base/app"
find "$base/app" -type d -exec chmod 0750 {} +
find "$base/app" -type f -exec chmod 0640 {} +
chmod 0750 "$base/app/EAN.Server"
if [[ -f "$base/app/createdump" ]]; then chmod 0750 "$base/app/createdump"; fi
install -m 0640 -o root -g acteve "$stage/production-config.json" "$base/config/production-config.json"
# noclobber prevents replacing a concurrently created unit.
(set -o noclobber; cat > "$unit" <<'UNIT'
[Unit]
Description=ACTEVE Activity Network
After=network-online.target
Wants=network-online.target
[Service]
Type=simple
User=acteve
Group=acteve
WorkingDirectory=/opt/acteve/app
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=ASPNETCORE_URLS=http://127.0.0.1:5080
Environment=ACTEVE_CONFIG_FILE=/opt/acteve/config/production-config.json
ExecStart=/opt/acteve/app/EAN.Server
Restart=on-failure
RestartSec=5
UMask=0027
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/opt/acteve/data
[Install]
WantedBy=multi-user.target
UNIT
)
unitcreated=1
chmod 0644 "$unit"
systemctl daemon-reload
systemctl enable --now acteve.service
# Production rejects plaintext requests; 403 is expected. Verify listener belongs to the service.
for i in $(seq 1 45); do
  pid=$(systemctl show -p MainPID --value acteve.service)
  if systemctl is-active --quiet acteve.service && [[ "$pid" != 0 ]] && ss -H -ltnp 'sport = :5080' | grep -F '127.0.0.1:5080' | grep -F "pid=$pid," >/dev/null; then
    code=$(curl --noproxy '*' -s -o /dev/null -w '%{http_code}' --max-time 2 -H 'Host: localhost' http://127.0.0.1:5080/ || true)
    if [[ "$code" == 403 || "$code" == 400 ]]; then echo ACTEVE_INSTALL_OK; exit 0; fi
  fi
  sleep 1
done
echo "Service startup verification failed. Recent startup journal:" >&2
journalctl -u acteve.service -n 12 --no-pager -o cat >&2 || true
exit 1
""";
}
