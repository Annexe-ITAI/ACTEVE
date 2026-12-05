using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private sealed record InstalledNetwork(int Method, string Name, string Type, string Id,
        string Version, string Service, string Database, string Hostname, string LocalHttps);
    private readonly Dictionary<int, InstalledNetwork> _installations = new();
    private readonly Dictionary<int, string> _verifiedAddresses = new();
    private int _selectedInstallation;
    private bool _selectingInstallation;
    private string _verificationDiagnostic = "";
    private const string InstallationProbe = """
import json, os, subprocess, pathlib, sqlite3
os.environ["PATH"]="/usr/sbin:/usr/bin:/sbin:/bin"
def run(*args):
    try:
        p = subprocess.run(args, capture_output=True, text=True, timeout=8)
        return p.returncode, p.stdout.strip()
    except Exception:
        return -1, ''
def load(path):
    try:
        with open(path) as f: return json.load(f)
    except Exception: return {}
def text(v):
    return str(v)[:300] if isinstance(v, (str,int)) else ''
result=[]
for method, base in [(2,'/opt/acteve'),(1,'/opt/acteve-docker')]:
    if method==2:
        rc,state=run('systemctl','show','-p','ActiveState','--value','acteve.service')
        _,loaded=run('systemctl','show','-p','LoadState','--value','acteve.service')
        if not os.path.lexists(base) and loaded!='loaded': continue
        service={'active':'Running','inactive':'Stopped','failed':'Failed'}.get(state,'Unknown')
        _,drops=run('systemctl','show','-p','DropInPaths','--value','acteve.service')
        local='5443' if '90-local-https.conf' in drops and service=='Running' else ''
    else:
        if not os.path.lexists(base): continue
        docker=['docker','--host','unix:///var/run/docker.sock']
        rc,state=run(*docker,'inspect','-f','{{.State.Status}}','acteve-docker-server')
        service={'running':'Running','exited':'Stopped','dead':'Failed','created':'Stopped','restarting':'Restarting'}.get(state,'Unknown')
        _,ports=run(*docker,'port','acteve-docker-server','5080/tcp')
        local='5444' if '127.0.0.1:5444' in ports.splitlines() and service=='Running' else ''
    config=load(base+'/config/production-config.json')
    network=config.get('Network',{})
    if not isinstance(network,dict): network={}
    deps=load(base+'/app/EAN.Server.deps.json')
    libs=deps.get('libraries',{})
    version=next((k.split('/',1)[1] for k in libs if k.startswith('EAN.Server/')), '') if isinstance(libs,dict) else ''
    database='Not verified'
    try:
        data=pathlib.Path(base+'/data')
        candidates=[]
        for p in data.iterdir():
            if p.is_file() and not p.is_symlink():
                try:
                    with p.open('rb') as f:
                        if f.read(16)==b'SQLite format 3\x00': candidates.append(p)
                except OSError: pass
        if candidates:
            database='SQLite file detected'
            # Read only; do not create files or change journal mode.
            for p in candidates:
                try:
                    with sqlite3.connect(p.as_uri()+'?mode=ro',uri=True,timeout=2) as db:
                        db.execute('PRAGMA query_only=ON')
                        if db.execute('PRAGMA quick_check(1)').fetchone()==('ok',):
                            database='SQLite check passed'
                            break
                except sqlite3.Error: pass
        else: database='No SQLite file detected'
    except OSError: pass
    result.append(dict(method=method,name=text(network.get('Name')),type=text(network.get('Type')),
        id=text(network.get('OrganizationId')),version=text(version),service=service,
        database=database,hostname=text(config.get('AllowedHosts')),localHttps=local))
print(json.dumps(result,ensure_ascii=True))
""";
    private void ResetInstallation()
    {
        _installations.Clear(); _verifiedAddresses.Clear(); _selectedInstallation = 0;
        _isWsl = false;
        _lastVerification = null; _verificationDiagnostic = ""; ClearOverviewSample();
        if (ServiceActionStatus is not null) ServiceActionStatus.Text = "";
        RenderInstallation();
    }
    private async void RefreshInstallation_Click(object sender, RoutedEventArgs e) { await RefreshInstallationAsync(true); await SampleOverviewAsync(); }
    private void DisconnectInstallation_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || _inspecting || _stagedPath is not null) return;
        CloseConnection(); _step = 0; ShowPage("setup");
    }
    private void OpenOverview_Click(object sender, RoutedEventArgs e) => ShowPage("overview");

    private async Task RefreshInstallationAsync(bool allowAuthorization)
    {
        if (_transferring || _inspecting || _connecting || _ssh is not { IsConnected: true } ssh || _closing) return;
        _transferring = true;
        _verifiedAddresses.Clear();
        _lastVerification = null;
        _verificationDiagnostic = "Checking installation…";
        RenderStep(); RenderInstallation();
        InstallResult.Text = "Checking installed network…";
        _lastVerification = null; OverviewVerificationTime.Text = "Checking installation…";
        try
        {
            string command = "/usr/bin/python3 -I -c " + ShellQuote(InstallationProbe.ReplaceLineEndings("\n"));
            async Task<List<InstalledNetwork>> ReadAsync(string prefix, string secret = "")
            {
                return await Task.Run(async () =>
                {
                    using var cmd = ssh.CreateCommand(prefix + command);
                    cmd.CommandTimeout = TimeSpan.FromSeconds(60);
                    if (prefix.Contains("-S"))
                    {
                        var task = cmd.ExecuteAsync(CancellationToken.None);
                        byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                        try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
                        await task;
                    }
                    else cmd.Execute();
                    if (cmd.ExitStatus != 0)
                        throw new InvalidOperationException($"Discovery command exited with status {cmd.ExitStatus}. " + DiagnosticTail(cmd.Error));
                    if (cmd.Result.Length > 32768) throw new InvalidOperationException("Discovery response exceeded the size limit.");
                    return JsonSerializer.Deserialize<List<InstalledNetwork>>(cmd.Result,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Discovery returned null.");
                });
            }
            var found = await ReadAsync("");
            bool Incomplete(List<InstalledNetwork> list) =>
                (_existingNative && !list.Any(x => x.Method == 2)) ||
                (_existingDocker && !list.Any(x => x.Method == 1)) ||
                list.Any(x => x.Name.Length == 0 || x.Version.Length == 0 || x.Service == "Unknown" || x.Database == "Not verified");
            if (Incomplete(found) && ssh.ConnectionInfo.Username != "root")
            {
                if (Incomplete(found) && !_closing)
                {
                    string? secret = await GetAdministratorAuthorizationAsync(ssh, allowAuthorization);
                    if (secret is not null)
                    {
                        var elevated = await ReadAsync(secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ", secret);
                        if (elevated.Count > 0) found = elevated;
                    }
                }
            }
            if (_closing || !ReferenceEquals(ssh,_ssh)) return;
            _installations.Clear();
            foreach (var item in found.Where(x => x.Method is 1 or 2)) _installations[item.Method] = item;
            // Retain discovered but unreadable installations, never report them as healthy.
            foreach (int method in new[] { 2, 1 })
                if ((method == 2 ? _existingNative : _existingDocker) && !_installations.ContainsKey(method))
                    _installations[method] = new(method,"","","","","Unknown","Not verified","","");
            _existingNative |= _installations.ContainsKey(2);
            _existingDocker |= _installations.ContainsKey(1);
            if (!_installations.ContainsKey(_selectedInstallation))
                _selectedInstallation = _installations.ContainsKey(2) ? 2 : _installations.Keys.FirstOrDefault();
            foreach (var item in _installations.Values)
            {
                if (item.Service != "Running") continue;
                string? address = null;
                if (_isWsl && (ssh.ConnectionInfo.Host is "localhost" or "127.0.0.1"))
                {
                    if ((item.Method == 2 && item.LocalHttps == "5443") || (item.Method == 1 && item.LocalHttps == "5444")) address = "https://localhost:" + item.LocalHttps;
                }
                else if (item.Method == 2 && ValidPublicName(item.Hostname))
                {
                    string domain = item.Hostname;
                    bool hostVerified = await Task.Run(() =>
                    {
                        using var cmd = ssh.CreateCommand("curl --noproxy '*' --max-time 8 -s -o /dev/null -w '%{http_code}' -X POST --resolve " +
                            ShellQuote(domain + ":443:127.0.0.1") + " " +
                            ShellQuote("https://" + domain + "/activity/negotiate?negotiateVersion=1"));
                        cmd.CommandTimeout = TimeSpan.FromSeconds(12);
                        return cmd.Execute().Trim() == "401" && cmd.ExitStatus == 0;
                    });
                    if (hostVerified) address = "https://" + domain;
                }
                if (address is not null && await CheckMemberEndpointAsync(address))
                    _verifiedAddresses[item.Method] = address;
            }
            if (_closing || !ReferenceEquals(ssh, _ssh)) return;
            _lastVerification = found.Any(x => x.Method is 1 or 2) ? DateTimeOffset.Now : null;
            _verificationDiagnostic = _installations.Count == 0 ? "No installation detected at the supported paths." :
                _installations.Values.Any(x => x.Name.Length == 0 || x.Id.Length == 0 || x.Version.Length == 0 || x.Service == "Unknown") ? "Installation detected but metadata is incomplete. Check host permissions." :
                _installations.Values.Any(x => x.Service == "Running" && !_verifiedAddresses.ContainsKey(x.Method)) ? "Installation detected. HTTPS verification incomplete; check Connectivity." : "Installation discovery completed.";
            InstallResult.Text = _installations.Count == 0 ? "No installation could be verified." :
                "Review your installed network and connection status.";
            if (_installations.TryGetValue(_selectedInstallation, out var selected) && ValidPublicName(selected.Hostname))
                HttpsDomainBox.Text = selected.Hostname;
        }
        catch (Exception ex)
        {
            if (!_closing && ReferenceEquals(ssh, _ssh))
            {
                _lastVerification = null;
                _verifiedAddresses.Clear();
                foreach (int method in new[] { 2, 1 })
                    if ((method == 2 ? _existingNative : _existingDocker) && !_installations.ContainsKey(method))
                        _installations[method] = new(method,"","","","","Unknown","Not verified","","");
                _verificationDiagnostic = "Verification failed; any retained details are stale. " + ex.GetType().Name + ": " + DiagnosticTail(ex.Message);
                InstallResult.Text = _verificationDiagnostic;
                if (!_installations.ContainsKey(_selectedInstallation))
                    _selectedInstallation = _installations.ContainsKey(2) ? 2 : _installations.Keys.FirstOrDefault();
            }
        }
        finally
        {
            _transferring = false;
            if (_closing) CloseConnection(); else { RenderStep(); RenderInstallation(); }
        }
    }

    private static async Task<bool> CheckMemberEndpointAsync(string address)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await http.PostAsync(address + "/activity/negotiate?negotiateVersion=1", new StringContent(""));
            return response.StatusCode == HttpStatusCode.Unauthorized;
        }
        catch { return false; }
    }
    private void InstallationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingInstallation || _transferring || InstallationSelector.SelectedItem is not ComboBoxItem { Tag: int method }) return;
        _selectedInstallation = method;
        ServiceActionStatus.Text = "";
        HttpsResult.Text = "";
        if (_installations.TryGetValue(method,out var item))
            HttpsDomainBox.Text = ValidPublicName(item.Hostname) ? item.Hostname : "";
        ClearOverviewSample("Waiting for next host sample");
        RenderInstallation(updateSelector: false); RefreshHttpsControls();
    }
    private void CopyMemberAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || !_verifiedAddresses.TryGetValue(_selectedInstallation,out var address) || _ssh?.IsConnected != true) return;
        var package = new DataPackage(); package.SetText(address); Clipboard.SetContent(package);
    }
    private void RenderInstallation(bool updateSelector = true)
    {
        if (InstallationSelector is null) return;
        if (updateSelector)
        {
            var desired = _installations.OrderBy(x => x.Key)
                .Select(pair => (Method: pair.Key, Label: (pair.Key == 1 ? "Docker Compose" : "Native Linux service") +
                    (pair.Value.Name.Length > 0 ? " — " + pair.Value.Name : ""))).ToArray();
            _selectingInstallation = true;
            try
            {
                // Preserve the existing item instances unless discovery actually changed.
                bool changed = InstallationSelector.Items.Count != desired.Length;
                for (int i = 0; !changed && i < desired.Length; i++)
                    changed = InstallationSelector.Items[i] is not ComboBoxItem existing ||
                        existing.Tag is not int method || method != desired[i].Method ||
                        !Equals(existing.Content, desired[i].Label);
                if (changed)
                {
                    InstallationSelector.Items.Clear();
                    foreach (var entry in desired)
                        InstallationSelector.Items.Add(new ComboBoxItem { Tag = entry.Method, Content = entry.Label });
                }
                var target = InstallationSelector.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => item.Tag is int method && method == _selectedInstallation);
                if (!ReferenceEquals(InstallationSelector.SelectedItem, target))
                    InstallationSelector.SelectedItem = target;
                InstallationSelector.IsEnabled = !_transferring && !_serviceAction && _installations.Count > 1;
            }
            finally { _selectingInstallation = false; }
        }
        _installations.TryGetValue(_selectedInstallation,out var selected);
        _verifiedAddresses.TryGetValue(_selectedInstallation,out var address);
        string name = selected is null ? "No installation connected" : selected.Name.Length == 0 ? "Network not verified" : selected.Name;
        CompleteNetwork.Text = OverviewNetwork.Text = name;
        OverviewVerificationTime.Text = _lastVerification is { } verified ? "Verification snapshot · " + verified.ToString("dd MMM HH:mm:ss") : "Not yet verified / stale";
        OverviewVerificationDiagnostic.Text = _verificationDiagnostic;
        CompleteAddress.Text = OverviewAddress.Text = address ?? "";
        CompleteCopyButton.IsEnabled = OverviewCopyButton.IsEnabled = !_transferring && address is not null && _ssh?.IsConnected == true;
        RefreshInstallationButton.IsEnabled = !_transferring && !_inspecting && !_maintenanceBusy && !_serviceAction && !_membersBusy && _stagedPath is null && _ssh?.IsConnected == true;
        DisconnectInstallationButton.IsEnabled = !_transferring && !_inspecting && _stagedPath is null && _ssh?.IsConnected == true;
        RenderServiceControls();
        RenderMaintenance();
        RenderMembers();
        foreach (var rows in new[] { CompleteVerificationRows, OverviewVerificationRows })
        {
            rows.Children.Clear();
            if (selected is null) continue;
            void Row(string label,string value,bool good = false)
            {
                var grid = new Grid { ColumnSpacing = 12 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
                var left = new TextBlock { Text = label, Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255,165,165,165)), TextWrapping = TextWrapping.Wrap };
                var right = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
                if (good) right.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255,24,197,104));
                Grid.SetColumn(right,1); grid.Children.Add(left); grid.Children.Add(right); rows.Children.Add(grid);
            }
            Row("Installed network", selected.Id.Length > 0 ? selected.Type + " · " + selected.Id : "Not verified",selected.Id.Length > 0 && selected.Name.Length > 0);
            Row("Deployment", selected.Method == 1 ? "Docker Compose" : "Native Linux service");
            Row("Server version", selected.Version.Length > 0 ? selected.Version : "Not verified",selected.Version.Length > 0);
            Row("Service", selected.Service, _lastVerification is not null && selected.Service == "Running");
            Row("Database", selected.Database, _lastVerification is not null && selected.Database == "SQLite check passed");
            Row("HTTPS", address is null ? "Not verified" : "Trusted protected endpoint reachable", address is not null);
            if (address is not null) Row("Member access", address.Contains("localhost") ? "Local test only" : "External reachability not tested");
        }
    }
}
