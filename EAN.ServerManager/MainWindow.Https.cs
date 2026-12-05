using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _existingNative, _existingDocker, _httpsDockerLocal;
    private bool _httpsLocal, _httpsPublicReady;
    private bool _httpsDedicated, _httpsDedicatedRunning;
    private void RefreshHttpsControls()
    {
        if (HttpsInspectButton is null) return;
        bool connected = _ssh?.IsConnected == true;
        bool installed = connected && (_existingNative || _existingDocker);
        bool busy = _transferring || _inspecting || _connecting || _maintenanceBusy || _serviceAction || _membersBusy;
        bool ready = installed && !busy;
        bool localTest = _isWsl && (_ssh?.ConnectionInfo.Host is "localhost" or "127.0.0.1");
        HttpsLocalPanel.Visibility = connected && localTest ? Visibility.Visible : Visibility.Collapsed;
        HttpsPublicPanel.Visibility = connected && !localTest ? Visibility.Visible : Visibility.Collapsed;
        HttpsInspectButton.IsEnabled = ready;
        HttpsDomainBox.IsEnabled = ready;
        HttpsIpBox.IsEnabled = ready;
        HttpsLocalButton.IsEnabled = ready && localTest && _selectedInstallation != 1 && _existingNative && _httpsLocal;
        HttpsDockerLocalButton.IsEnabled = ready && localTest && _selectedInstallation != 2 && _existingDocker && _httpsDockerLocal;
        HttpsPublicButton.IsEnabled = ready && !localTest && !_isWsl && _selectedInstallation != 1 && _existingNative && _httpsPublicReady;
        HttpsVerifyButton.IsEnabled = ready && !localTest && _selectedInstallation != 1 && _existingNative;
        string status = !installed ? "Connect to an installed ACTEVE service." :
            _httpsDedicatedRunning && !localTest && _selectedInstallation == 2 ? "Dedicated ACTEVE HTTPS service running." :
            _existingNative && _existingDocker ? "Native and Docker installations detected." :
            _existingDocker ? "Docker installation detected." : "Native service detected.";
        HttpsHostStatus.Text = installed && busy ? status + " Checking host; controls temporarily unavailable…" : status;
        HttpsPublicButton.Visibility = _httpsDedicated ? Visibility.Collapsed : Visibility.Visible;
        HttpsSetupHint.Text = _httpsDedicated && !localTest ?
            "An existing dedicated HTTPS service was detected. Verify its certificate and protected endpoint; no new proxy setup is required while it is running." :
            "Public DNS must point to this host. Dedicated setup requires Caddy to be installed but not running, and TCP ports 80 and 443 to be available. Existing reverse proxies are not modified.";
        if (!installed) { _httpsLocal = _httpsPublicReady = _httpsDockerLocal = _httpsDedicated = _httpsDedicatedRunning = false; HttpsResult.Text = ""; }
    }
    private void OpenHttps_Click(object sender, RoutedEventArgs e)
    {
        if (_deploymentPlan is { } plan) HttpsDomainBox.Text = plan.Hostname;
        ShowPage("connectivity"); RefreshHttpsControls();
    }
    private const string HttpsProbe = """
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
if systemctl is-active --quiet acteve.service; then echo native=running; fi
if command -v docker >/dev/null && [ "$(docker --host unix:///var/run/docker.sock inspect -f '{{.State.Running}}' acteve-docker-server 2>/dev/null)" = true ]; then
 echo docker=running
 docker --host unix:///var/run/docker.sock port acteve-docker-server 5080/tcp 2>/dev/null | grep -qx '127.0.0.1:5444' && echo dockerlocal=yes
fi
printf 'drops=%s\n' "$(systemctl show -p DropInPaths --value acteve.service)"
printf 'ports=%s\n' "$(ss -H -ltn | awk '{print $4}' | sed 's/.*://' | sort -nu | paste -sd, -)"
for name in nginx caddy traefik apache2 httpd haproxy; do
 if pgrep -x "$name" >/dev/null 2>&1 || systemctl is-active --quiet "$name.service"; then printf 'proxy=%s\n' "$name"; fi
done
if [ -x /usr/bin/caddy ]; then echo caddy=yes; else echo caddy=no; fi
if [ -e /etc/systemd/system/acteve-https.service ]; then echo dedicated=yes; fi
if systemctl is-active --quiet acteve-https.service; then echo dedicatedrunning=yes; fi
if grep -qi microsoft /proc/sys/kernel/osrelease; then echo wsl=yes; fi
echo probe=ok
""";
    private async void InspectHttps_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || !(_existingNative || _existingDocker) || _ssh is not { IsConnected: true } ssh) return;
        _transferring = true; _httpsLocal = _httpsPublicReady = _httpsDockerLocal = _httpsDedicated = _httpsDedicatedRunning = false; RefreshHttpsControls();
        HttpsResult.Text = "Inspecting HTTPS configuration…";
        try
        {
            string result = await Task.Run(() => { using var cmd = ssh.CreateCommand(HttpsProbe.ReplaceLineEndings("\n")); cmd.CommandTimeout = TimeSpan.FromSeconds(15); var r = cmd.Execute(); if (cmd.ExitStatus != 0) throw new InvalidOperationException(); return r; });
            if (_closing) return;
            var lines = result.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToArray();
            if (!lines.Contains("probe=ok")) throw new InvalidOperationException();
            string drops = lines.FirstOrDefault(x => x.StartsWith("drops=")) ?? "unknown";
            var ports = (lines.FirstOrDefault(x => x.StartsWith("ports=")) ?? "ports=")[6..].Split(',');
            var proxies = lines.Where(x => x.StartsWith("proxy=")).Select(x => x[6..]).ToArray();
            _httpsDedicated = lines.Contains("dedicated=yes") || lines.Contains("dedicatedrunning=yes");
            _httpsDedicatedRunning = lines.Contains("dedicatedrunning=yes");
            _httpsDockerLocal = lines.Contains("wsl=yes") && lines.Contains("dockerlocal=yes") && ports.Contains("5444") && (ssh.ConnectionInfo.Host is "127.0.0.1" or "localhost");
            _httpsLocal = lines.Contains("native=running") && lines.Contains("wsl=yes") && drops.Contains("90-local-https.conf") && ports.Contains("5443") && (ssh.ConnectionInfo.Host is "127.0.0.1" or "localhost");
            _httpsPublicReady = lines.Contains("native=running") && drops == "drops=" && ports.Contains("5080") && !ports.Contains("80") && !ports.Contains("443") && proxies.Length == 0 && lines.Contains("caddy=yes") && !lines.Contains("wsl=yes") && !lines.Contains("dedicated=yes");
            HttpsResult.Text = _httpsDedicatedRunning ? "Dedicated ACTEVE HTTPS service is running. Select Verify public HTTPS to check the trusted certificate and protected endpoint from this computer." : _httpsDedicated ? "Dedicated ACTEVE HTTPS service exists but is not running. Inspect its service logs before making changes. Automatic setup is disabled." : _httpsLocal ? "Local test HTTPS detected. Verify the existing certificate and SignalR endpoint from Windows." : _httpsPublicReady ? "Dedicated Caddy setup available. Confirm public DNS and firewall access before proceeding." : "Automatic setup unavailable. Existing proxy, service override, occupied ports, missing Caddy or local test host detected. Existing services will not be modified. For an existing reverse proxy, configure an ACTEVE HTTPS site targeting 127.0.0.1:5080 and arrange explicit trusted-proxy configuration before verification.";
            if (!lines.Contains("wsl=yes") && !lines.Contains("caddy=yes")) HttpsResult.Text += "\nCaddy is not installed. Install it before dedicated HTTPS setup; ensure its default service is stopped before reinspecting.";
            if (_existingDocker) HttpsResult.Text += _httpsDockerLocal ? "\nDocker local HTTPS detected on port 5444." : "\nDocker HTTPS is not verified; public Docker provisioning is not available.";
            HttpsResult.Text += "\nListening TCP ports: " + string.Join(", ", ports) + "\nActive proxy indicators: " + (proxies.Length == 0 ? "None" : string.Join(", ", proxies));
            if (!lines.Contains("wsl=yes") && string.IsNullOrWhiteSpace(HttpsIpBox.Text))
            {
                string domain = HttpsDomainBox.Text.Trim().ToLowerInvariant();
                if (_installations.TryGetValue(2, out var native) && ValidPublicName(native.Hostname))
                {
                    if (domain.Length == 0) HttpsDomainBox.Text = domain = native.Hostname;
                    if (string.Equals(domain, native.Hostname, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var addresses = (await Dns.GetHostAddressesAsync(domain).WaitAsync(TimeSpan.FromSeconds(8))).Distinct().ToArray();
                            if (!_closing && ReferenceEquals(ssh, _ssh) && HttpsDomainBox.Text.Trim().Equals(domain, StringComparison.OrdinalIgnoreCase) &&
                                string.IsNullOrWhiteSpace(HttpsIpBox.Text) && addresses.Length == 1 && addresses[0].AddressFamily == AddressFamily.InterNetwork)
                            {
                                HttpsIpBox.Text = addresses[0].ToString();
                                HttpsResult.Text += "\nIPv4 populated from public hostname resolution; confirm against your hosting provider before setup.";
                            }
                        }
                        catch { /* DNS suggestion is optional; do not fail host inspection. */ }
                    }
                }
            }
        }
        catch { if (!_closing) HttpsResult.Text = "HTTPS inspection failed. Check that ACTEVE is running and reconnect."; }
        finally { _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
    }
    private static bool ValidPublicName(string name) => name.Length <= 253 && name.Contains('.') && !name.EndsWith('.') && !name.EndsWith(".local") && !name.EndsWith(".localhost") && Uri.CheckHostName(name) == UriHostNameType.Dns && name.Split('.').All(x => x.Length is >= 1 and <= 63 && System.Text.RegularExpressions.Regex.IsMatch(x, "^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$"));
    private async void VerifyDockerLocalHttps_Click(object sender, RoutedEventArgs e) => await VerifyHttpsAsync("https://localhost:5444");
    private async void VerifyLocalHttps_Click(object sender, RoutedEventArgs e) => await VerifyHttpsAsync("https://localhost:5443");
    private async void VerifyPublicHttps_Click(object sender, RoutedEventArgs e)
    {
        string domain = HttpsDomainBox.Text.Trim().ToLowerInvariant();
        if (!ValidPublicName(domain)) { HttpsResult.Text = "Enter a valid public DNS hostname."; return; }
        await VerifyHttpsAsync("https://" + domain);
    }
    private async Task VerifyHttpsAsync(string address)
    {
        if (_transferring || !(_existingNative || _existingDocker) || _ssh?.IsConnected != true) return;
        _verifiedAddresses.Remove(address == "https://localhost:5444" ? 1 : 2);
        _transferring = true; RefreshHttpsControls(); RenderInstallation(); HttpsResult.Text = "Checking certificate and SignalR endpoint…";
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
            using var response = await http.PostAsync(address + "/activity/negotiate?negotiateVersion=1", new StringContent(""));
            if (response.StatusCode != HttpStatusCode.Unauthorized) throw new InvalidOperationException("Unexpected response from protected endpoint.");
            if (!_closing)
            {
                int method = address == "https://localhost:5444" ? 1 : 2;
                if (_installations.TryGetValue(method, out var installed) && installed.Service == "Running" &&
                    (address == "https://localhost:" + installed.LocalHttps))
                    _verifiedAddresses[method] = address;
                RenderInstallation();
            }
            if (!_closing) HttpsResult.Text = "Trusted HTTPS verified from this Windows computer; protected SignalR endpoint rejects unauthenticated requests: " + address + "\nThis check does not test authenticated member sign-in.";
        }
        catch { if (!_closing) HttpsResult.Text = "HTTPS verification failed. Check DNS, certificate trust, reverse proxy and ACTEVE service. Certificate validation has not been bypassed."; }
        finally { _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
        if (!_closing && !address.StartsWith("https://localhost:", StringComparison.Ordinal))
        {
            await RefreshInstallationAsync(false);
            if (!_closing && _ssh?.IsConnected == true)
            {
                if (_verifiedAddresses.TryGetValue(2, out var verified) && string.Equals(verified, address, StringComparison.OrdinalIgnoreCase))
                    HttpsResult.Text = "Trusted HTTPS verified on the host and from this Windows computer: " + address + "\nProtected SignalR endpoint rejects unauthenticated requests (HTTP 401). Authenticated member sign-in is a separate Client test.";
                else
                    HttpsResult.Text = "Full installation HTTPS verification was not confirmed. Check the configured hostname, local proxy and external endpoint, then verify again.";
                RefreshHttpsControls();
            }
        }
    }
    private async void ConfigurePublicHttps_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || !_httpsPublicReady || _ssh is not { IsConnected: true } ssh) return;
        string domain = HttpsDomainBox.Text.Trim().ToLowerInvariant(), ip = HttpsIpBox.Text.Trim();
        if (!ValidPublicName(domain) || !IPAddress.TryParse(ip, out var expected) || expected.AddressFamily != AddressFamily.InterNetwork) { HttpsResult.Text = "Enter the public DNS hostname and host public IPv4 address."; return; }
        var octets = expected.GetAddressBytes();
        if (octets[0] is 0 or 10 or 127 or >= 224 || octets[0] == 192 && octets[1] == 168 || octets[0] == 172 && octets[1] is >= 16 and <= 31 || octets[0] == 169 && octets[1] == 254 || octets[0] == 100 && octets[1] is >= 64 and <= 127) { HttpsResult.Text = "Enter a publicly routable IPv4 address."; return; }
        _verifiedAddresses.Remove(2);
        _transferring = true; RefreshHttpsControls(); RenderInstallation();
        var password = new PasswordBox { Header = "Administrator password (sudo)" };
        try
        {
            HttpsResult.Text = "Checking public DNS…";
            var addresses = await Dns.GetHostAddressesAsync(domain).WaitAsync(TimeSpan.FromSeconds(15));
            if (addresses.Length == 0 || addresses.Any(x => !x.Equals(expected))) { HttpsResult.Text = "DNS must resolve only to the supplied public IPv4 address for this initial setup. Correct DNS records and retry."; return; }
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = "Confirm you control this hostname and TCP 80/443 reach this host. Create a dedicated Caddy service and restart ACTEVE with an explicitly trusted loopback proxy. Do not use on a host with untrusted local users. Existing proxy services are not changed. Certificate provisioning may fail if DNS or firewall settings are incorrect.", TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(password);
            var dialog = new ContentDialog { Title = "Authorise public HTTPS", Content = panel, PrimaryButtonText = "Configure", CloseButtonText = "Cancel", XamlRoot = NextButton.XamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closing) return;
            string secret = password.Password; password.Password = "";
            if (secret.Contains('\r') || secret.Contains('\n')) return;
            string elevate = ssh.ConnectionInfo.Username == "root" ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            HttpsResult.Text = "Configuring dedicated HTTPS service…";
            var result = await Task.Run(async () => {
                using var cmd = ssh.CreateCommand(elevate + "/bin/bash -c " + ShellQuote(PublicHttpsScript.Replace("__DOMAIN__", domain)));
                cmd.CommandTimeout = TimeSpan.FromMinutes(4);
                var task = cmd.ExecuteAsync(CancellationToken.None);
                if (elevate.Contains("-S")) { byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n"); try { using var input = cmd.CreateInputStream(); input.Write(bytes); } finally { CryptographicOperations.ZeroMemory(bytes); } }
                await task; return (Ok: cmd.ExitStatus == 0 && cmd.Result.Trim().EndsWith("ACTEVE_HTTPS_OK", StringComparison.Ordinal), Pending: cmd.ExitStatus == 0 && cmd.Result.Trim().EndsWith("ACTEVE_HTTPS_PENDING", StringComparison.Ordinal), Detail: DiagnosticTail(cmd.Error));
            });
            _httpsPublicReady = false;
            if (!_closing) HttpsResult.Text = result.Ok ? "Dedicated HTTPS configured and verified on host. Select Verify public HTTPS to test from Windows." : result.Pending ? "HTTPS service running; certificate or endpoint verification pending. Use Verify public HTTPS after checking DNS. Configuration retained." : "HTTPS setup failed. Reinspect before retrying. " + result.Detail;
        }
        catch { _httpsPublicReady = false; if (!_closing) HttpsResult.Text = "HTTPS setup could not be confirmed. Reinspect the host before retrying."; }
        finally { password.Password = ""; _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
    }
    private const string PublicHttpsScript = """
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 027
domain=__DOMAIN__
base=/opt/acteve
unit=/etc/systemd/system/acteve-https.service
dropdir=/etc/systemd/system/acteve.service.d
drop=$dropdir/91-acteve-proxy.conf
conf=$base/config/acteve.Caddyfile
[[ $(id -u) == 0 && -x /usr/bin/caddy ]]
if grep -qi microsoft /proc/sys/kernel/osrelease; then exit 1; fi
systemctl is-active --quiet acteve.service
[[ $(systemctl show -p FragmentPath --value acteve.service) == /etc/systemd/system/acteve.service && $(systemctl show -p User --value acteve.service) == acteve ]]
[[ -z $(systemctl show -p DropInPaths --value acteve.service) ]]
for path in "$unit" "$dropdir" "$conf"; do [[ ! -e "$path" && ! -L "$path" ]]; done
if [[ -e /var/lib/acteve-https || -L /var/lib/acteve-https ]]; then
 [[ -L /var/lib/acteve-https && $(readlink /var/lib/acteve-https) == private/acteve-https && -d /var/lib/private/acteve-https && ! -L /var/lib/private/acteve-https ]] || { echo "Unexpected HTTPS state directory; inspect manually." >&2; exit 1; }
fi
for name in nginx caddy traefik apache2 httpd haproxy; do
 if pgrep -x "$name" >/dev/null || systemctl is-active --quiet "$name.service"; then echo "Existing reverse proxy; refusing." >&2; exit 1; fi
done
for port in 80 443; do [[ -z $(ss -H -ltn "sport = :$port") ]]; done
[[ $(ss -H -ltn 'sport = :5080' | awk '{print $4}') == 127.0.0.1:5080 ]]
python3 - "$domain" "$base/config/production-config.json" <<'PY'
import json,sys
with open(sys.argv[2]) as f: c=json.load(f)
assert c['AllowedHosts']==sys.argv[1] and not c['Security']['TrustedProxies']
PY
madeunit=0; madedrop=0; madeconf=0
rollback() {
 rc=$?; trap - EXIT
 if [[ $rc != 0 ]]; then
   if [[ $madeunit == 1 ]]; then systemctl disable --now acteve-https.service || true; rm -f "$unit"; fi
   if [[ $madedrop == 1 ]]; then rm -f "$drop"; rmdir "$dropdir" || true; fi
   if [[ $madeconf == 1 ]]; then rm -f "$conf"; fi
   systemctl daemon-reload || true
   if [[ $madedrop == 1 ]]; then systemctl restart acteve.service || true; fi
 fi
 exit "$rc"
}
trap rollback EXIT
# Config must be readable by dynamic Caddy user; no secrets in this file.
# Use a separate root-owned directory accessible outside the restricted ACTEVE tree.
conf=/etc/acteve-https.Caddyfile
[[ ! -e "$conf" && ! -L "$conf" ]]
(set -o noclobber; printf '{\n admin off\n}\n%s {\n reverse_proxy 127.0.0.1:5080\n}\n' "$domain" > "$conf")
madeconf=1; chmod 0644 "$conf"
/usr/bin/caddy validate --config "$conf" --adapter caddyfile
mkdir -m 0755 "$dropdir"
(set -o noclobber; printf '[Service]\nEnvironment="Security__TrustedProxies__0=127.0.0.1"\n' > "$drop")
madedrop=1; chmod 0644 "$drop"
(set -o noclobber; cat > "$unit" <<'UNIT'
[Unit]
Description=ACTEVE dedicated HTTPS proxy
After=network-online.target acteve.service
Wants=network-online.target
[Service]
DynamicUser=true
StateDirectory=acteve-https
Environment=HOME=/var/lib/acteve-https
Environment=XDG_DATA_HOME=/var/lib/acteve-https
Environment=XDG_CONFIG_HOME=/var/lib/acteve-https
ExecStart=/usr/bin/caddy run --config /etc/acteve-https.Caddyfile --adapter caddyfile
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
Restart=on-failure
RestartSec=5
[Install]
WantedBy=multi-user.target
UNIT
)
madeunit=1; chmod 0644 "$unit"
systemctl daemon-reload
systemctl restart acteve.service
systemctl enable --now acteve-https.service
for i in $(seq 1 60); do
 if systemctl is-active --quiet acteve.service && systemctl is-active --quiet acteve-https.service; then
   code=$(curl --noproxy '*' --resolve "$domain:443:127.0.0.1" --max-time 2 -s -o /dev/null -w '%{http_code}' -X POST "https://$domain/activity/negotiate?negotiateVersion=1" || true)
   if [[ $code == 401 ]]; then echo ACTEVE_HTTPS_OK; exit 0; fi
 fi
 sleep 1
done
if systemctl is-active --quiet acteve.service && systemctl is-active --quiet acteve-https.service; then echo ACTEVE_HTTPS_PENDING; exit 0; fi
echo "HTTPS service failed to start; inspect its system journal." >&2
exit 1
""";
}
