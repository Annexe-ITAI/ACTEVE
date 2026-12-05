using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _inspecting, _inspectionReady, _isWsl;
    private int _recommendedDeployment;
    private bool _dockerSupported, _nativeSupported;
    // Constant script only; no user input is interpolated into remote commands.
    private const string Probe = """
        export LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin
        emit() { printf '%s=%s\n' "$1" "$2"; }
        if [ -r /etc/os-release ]; then
          . /etc/os-release
          emit os "${PRETTY_NAME:-unknown}"
          emit id "${ID:-unknown}"
          emit version "${VERSION_ID:-unknown}"
        fi
        emit arch "$(uname -m)"
        emit cpu "$(getconf _NPROCESSORS_ONLN 2>/dev/null)"
        emit ram "$(awk '/^MemTotal:/ {print $2}' /proc/meminfo 2>/dev/null)"
        emit available "$(awk '/^MemAvailable:/ {print $2}' /proc/meminfo 2>/dev/null)"
        emit disk "$(df -Pk /opt 2>/dev/null | awk 'NR==2 {print $4}')"
        emit pid1 "$(ps -p 1 -o comm= 2>/dev/null)"
        if [ "$(id -u)" = 0 ]; then emit privilege root
        elif command -v sudo >/dev/null 2>&1; then
          if sudo -n -l >/dev/null 2>&1; then emit privilege 'sudo policy accessible (scope unverified)'
          else emit privilege 'sudo present; elevation unverified'; fi
        else emit privilege 'no sudo detected'; fi
        if command -v docker >/dev/null 2>&1; then
          emit docker "$(docker --version 2>/dev/null)"
          if docker compose version >/dev/null 2>&1; then emit compose yes; else emit compose no; fi
          if timeout 5 docker info >/dev/null 2>&1; then emit daemon yes; else emit daemon unknown; fi
        else emit docker absent; emit compose no; emit daemon no; fi
        for name in nginx caddy traefik apache2 httpd; do
          if command -v "$name" >/dev/null 2>&1 || pgrep -x "$name" >/dev/null 2>&1; then emit proxy "$name"; fi
        done
        if command -v ss >/dev/null 2>&1; then
          emit ports "$(ss -H -ltn 2>/dev/null | awk '{print $4}' | sed 's/.*://' | sort -nu | paste -sd, -)"
        else emit ports unknown; fi
        if [ -e /opt/acteve ] || [ -e /etc/systemd/system/acteve.service ]; then emit existing detected
        else emit existing 'not detected at default paths'; fi
        if [ "$(systemctl show -p LoadState --value acteve.service 2>/dev/null)" = loaded ]; then emit nativeinstalled yes; else emit nativeinstalled no; fi
        if [ -f /etc/systemd/system/acteve.service.d/90-local-https.conf ]; then emit localtls yes; fi
        if [ -e /opt/acteve-docker ] || [ -L /opt/acteve-docker ]; then emit dockerinstalled yes; fi
        if grep -qi microsoft /proc/sys/kernel/osrelease; then emit wsl yes; fi
        if [ -S /var/run/docker.sock ]; then emit dockersocket yes; fi
        missing=""
        for p in python3 curl ss sha256sum flock; do command -v "$p" >/dev/null 2>&1 || missing="$missing $p"; done
        ldconfig -p 2>/dev/null | grep -F libicuuc.so >/dev/null || missing="$missing ICU"
        ldconfig -p 2>/dev/null | grep -F libssl.so.3 >/dev/null || missing="$missing OpenSSL"
        emit dependencies "${missing:-ready}"
        command -v python3 >/dev/null && command -v sha256sum >/dev/null && emit transferready yes || emit transferready no
        command -v caddy >/dev/null && emit caddy installed || emit caddy missing
        command -v ufw >/dev/null && emit ufw installed || emit ufw missing
        if [ "$(id -u)" = 0 ]; then
          emit firewall "$(ufw status 2>/dev/null | head -n 1)"
          emit sshpolicy "$(sshd -T 2>/dev/null | grep -E '^(permitrootlogin|passwordauthentication|pubkeyauthentication|kbdinteractiveauthentication) ' | paste -sd ";" -)"
        fi
        emit autoupdates "$(apt-config dump 2>/dev/null | grep -F 'APT::Periodic::Unattended-Upgrade "1";' >/dev/null && echo enabled || echo unknown-or-disabled)"
        emit complete yes
        """;

    private async void InspectAgain_Click(object sender, RoutedEventArgs e) => await InspectHostAsync();

    private async Task InspectHostAsync()
    {
        var ssh = _ssh;
        if (_transferring || _inspecting || ssh is null || !ssh.IsConnected || _closing) return;
        _inspecting = true; _inspectionReady = false; _canPrepareUbuntu = false; PreparationStatus.Text = "";
        InspectionRows.Children.Clear(); InspectionRecommendation.Text = ""; InspectionWarnings.Text = "";
        InspectionStatus.Text = "Inspecting host…"; RenderStep();
        try
        {
            var result = await Task.Run(() => {
                using var cmd = ssh.CreateCommand(Probe.ReplaceLineEndings("\n"));
                cmd.CommandTimeout = TimeSpan.FromSeconds(30);
                var output = cmd.Execute();
                if (cmd.ExitStatus != 0) throw new InvalidOperationException($"Inspection exited with status {cmd.ExitStatus}. " + DiagnosticTail(cmd.Error));
                if (output.Length > 65536) throw new InvalidOperationException("Inspection response exceeded the size limit.");
                return output;
            });
            if (_closing || !ReferenceEquals(ssh, _ssh)) return;
            var values = new Dictionary<string,string>(StringComparer.Ordinal);
            var proxies = new List<string>();
            foreach (var line in result.Split('\n'))
            {
                int eq = line.IndexOf('='); if (eq <= 0) continue;
                string key = line[..eq], value = line[(eq+1)..].Trim();
                if (key == "proxy") proxies.Add(value); else values[key] = value;
            }
            string Get(string key) => values.TryGetValue(key, out var value) && value.Length > 0 ? value : "Unknown";
            double Number(string key) => double.TryParse(Get(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0;
            string GiB(string key) => Number(key) > 0 ? $"{Number(key)/1048576:0.00} GiB" : "Unknown";
            if (Get("complete") != "yes") throw new InvalidOperationException("Inspection did not return its completion marker.");
            AddInspectionRow("Operating system", Get("os"));
            AddInspectionRow("Architecture", Get("arch"));
            _hostArchitecture = Get("arch");
            AddInspectionRow("Logical CPUs", Get("cpu"));
            AddInspectionRow("Total / available RAM", GiB("ram") + " / " + GiB("available"));
            AddInspectionRow("Available storage (/opt)", GiB("disk"));
            AddInspectionRow("Permissions", Get("privilege"));
            AddInspectionRow("Init system", Get("pid1"));
            AddInspectionRow("Docker", Get("docker"));
            AddInspectionRow("Compose / daemon access", Get("compose") + " / " + Get("daemon"));
            AddInspectionRow("Proxy indicators", proxies.Count == 0 ? "None detected" : string.Join(", ", proxies));
            AddInspectionRow("Listening TCP ports", Get("ports"));
            AddInspectionRow("Existing ACTEVE", Get("existing"));
            bool os = (Get("id") == "ubuntu" && (Get("version") == "24.04" || Get("version") == "22.04")) || (Get("id") == "debian" && (Get("version") == "12" || Get("version") == "13"));
            bool arch = Get("arch") is "x86_64" or "aarch64";
            bool docker = Get("compose") == "yes" && Get("dockersocket") == "yes" && (Get("daemon") == "yes" || Get("privilege") != "no sudo detected");
            bool native = Get("pid1") == "systemd";
            bool resources = Number("ram") >= 900000 && Number("disk") >= 2097152;
            bool existing = Get("existing") == "detected";
            _existingNative = existing || Get("nativeinstalled") == "yes";
            _isWsl = Get("wsl") == "yes";
            bool dockerInstalled = Get("dockerinstalled") == "yes";
            _existingDocker = dockerInstalled;
            bool sideBySide = Get("wsl") == "yes" && _existingNative && !dockerInstalled;
            _dockerSupported = docker && !dockerInstalled && (!existing || sideBySide); _nativeSupported = native && !existing && !dockerInstalled;
            _recommendedDeployment = docker ? 1 : 2;
            _inspectionReady = os && arch && resources && (_dockerSupported || _nativeSupported);
            _canPrepareUbuntu = Get("id") == "ubuntu" && (Get("version") is "24.04" or "22.04") && !existing && !dockerInstalled && !_isWsl && native;
            AddInspectionRow("Native dependencies", Get("dependencies"));
            AddInspectionRow("Caddy / UFW", Get("caddy") + " / " + Get("ufw"));
            AddInspectionRow("Automatic security updates", Get("autoupdates"));
            AddInspectionRow("Firewall status (root inspection)", Get("firewall"));
            AddInspectionRow("SSH policy (root inspection)", Get("sshpolicy"));
            PreparationStatus.Text = _canPrepareUbuntu ? "Optional preparation for a dedicated fresh Ubuntu VPS. Review and approve package installation. SSH and firewall policy are not changed automatically." : "Automated preparation is available for fresh Ubuntu 22.04/24.04 VPS hosts only. Existing hosts are not modified.";
            if (Get("dependencies") != "ready") { _nativeSupported = false; _inspectionReady = os && arch && resources && _dockerSupported; }
            if (Get("transferready") != "yes") { _dockerSupported = _nativeSupported = _inspectionReady = false; }
            _recommendedDeployment = _dockerSupported ? 1 : 2;
            AddInspectionRow("Docker ACTEVE", dockerInstalled ? "Installation directory detected" : "Not detected");
            InspectionStatus.Text = "Host inspection complete.";
            InspectionRecommendation.Text = _inspectionReady ? (docker ? "Recommended: Docker Compose" : "Recommended: Native Linux service") : "No compatible installation method found.";
            InspectionWarnings.Text = "Installation permissions and HTTPS will be checked separately. Existing services may not all be detected." + (existing ? (sideBySide ? " Local WSL: separate Docker test permitted; native service is preserved." : " Existing ACTEVE detected.") : "") + (!resources ? " RAM or disk below preliminary threshold (approximately 1 GiB RAM and 2 GiB free disk), or unknown." : "") + (!os || !arch ? " OS or architecture outside initial target matrix." : "");
        }
        catch (Exception ex) { if (!_closing && ReferenceEquals(ssh, _ssh)) InspectionStatus.Text = "Inspection failed: " + ex.GetType().Name + ": " + DiagnosticTail(ex.Message); }
        finally { _inspecting = false; if (!_closing) RenderStep(); }
        if (!_closing && (_existingNative || _existingDocker) && ReferenceEquals(ssh, _ssh))
        {
            ShowPage("overview", refreshOverview: false);
            await RefreshInstallationAsync(true);
            await SampleOverviewAsync();
        }
    }

    private void AddInspectionRow(string label, string value)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(8, 4, 8, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var name = new TextBlock { Text = label, Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255,165,165,165)), TextWrapping = TextWrapping.Wrap };
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1); grid.Children.Add(name); grid.Children.Add(text); InspectionRows.Children.Add(grid);
    }
}
