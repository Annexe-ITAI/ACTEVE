using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private sealed record MemberRow(long CharacterId, string Name, string Generation)
    {
        public override string ToString() => Name;
    }
    private MemberRow[] _memberRows = Array.Empty<MemberRow>();
    private string _membersIdentity = "";
    private SshClient? _membersConnection;
    private bool _membersLoaded, _membersBusy;
    private const string MemberAdminScript = """
import os, sys, pathlib, json, socket, stat, subprocess
os.environ['PATH']='/usr/sbin:/usr/bin:/sbin:/bin'
method, kind, org, action, character, generation = sys.argv[1:7]
if os.geteuid()!=0 or method not in ('1','2') or kind not in ('alliance','corporation') or action not in ('list','remove') or not org.isdecimal(): raise RuntimeError('Invalid administrator request')
base=pathlib.Path('/opt/acteve' if method=='2' else '/opt/acteve-docker')
for p in (base,base/'config',base/'data'):
    if p.is_symlink() or not p.is_dir() or p.resolve()!=p: raise RuntimeError('Unexpected installation path')
config=base/'config/production-config.json'
if config.is_symlink() or not config.is_file(): raise RuntimeError('Unexpected configuration file')
network=json.loads(config.read_text())['Network']
if str(network['OrganizationId'])!=org or network['Type'].lower()!=kind: raise RuntimeError('Network identity changed; refresh verification')
def run(args):
    p=subprocess.run(args,capture_output=True,text=True,timeout=10)
    if p.returncode: raise RuntimeError('Cannot verify running installation')
    return p.stdout.strip()
if method=='2':
    if run(['systemctl','show','-p','FragmentPath','--value','acteve.service'])!='/etc/systemd/system/acteve.service' or run(['systemctl','show','-p','ActiveState','--value','acteve.service'])!='active': raise RuntimeError('Start the verified native service first')
else:
    info=json.loads(run(['docker','--host','unix:///var/run/docker.sock','inspect','acteve-docker-server']))[0]
    labels=info['Config']['Labels']
    if not info['State']['Running'] or labels.get('com.docker.compose.project')!='acteve-docker' or labels.get('com.docker.compose.service')!='server' or not any(m['Source']==str(base/'data') and m['Destination']=='/data' and m['RW'] for m in info['Mounts']): raise RuntimeError('Start the verified Docker service first')
path=base/'data/member-admin.sock'
if not path.exists() or not stat.S_ISSOCK(path.lstat().st_mode): raise RuntimeError('Member administration unavailable; install the updated ACTEVE server and start it')
request=dict(action=action,networkType=kind,organizationId=int(org),characterId=int(character),generation=generation)
with socket.socket(socket.AF_UNIX,socket.SOCK_STREAM) as client:
    client.settimeout(40)
    client.connect(str(path))
    client.sendall((json.dumps(request)+'\n').encode())
    with client.makefile('rb') as f: result=f.readline(8*1024*1024+1)
if not result.endswith(b'\n') or len(result)>8*1024*1024: raise RuntimeError('Incomplete member administration response')
print(json.dumps(json.loads(result)))
""";

    private void RenderMembers()
    {
        if (MembersTarget is null || MembersProgress is null || MembersList is null || MembersSearch is null || MembersStatus is null || MembersCount is null || MembersRefreshButton is null) return;
        _installations.TryGetValue(_selectedInstallation, out var item);
        var ssh = _ssh;
        string identity = item is null || ssh?.IsConnected != true ? "" : $"{ssh.ConnectionInfo.Host}:{ssh.ConnectionInfo.Port}/{item.Method}/{item.Type}/{item.Id}";
        if (_membersIdentity != identity || !ReferenceEquals(_membersConnection, ssh))
        {
            _membersIdentity = identity; _membersConnection = ssh;
            _memberRows = Array.Empty<MemberRow>(); _membersLoaded = false;
            MembersList.Children.Clear(); MembersSearch.Text = "";
            MembersCount.Text = "Refresh to load registered profiles."; MembersStatus.Text = "";
        }
        MembersTarget.Text = item is null || identity.Length == 0 ? "Select a verified installation in Overview." : $"{item.Name} · {(item.Method == 2 ? "Native Linux service" : "Docker Compose")}";
        bool ready = MaintenanceReady && item?.Service == "Running" && !_membersBusy;
        MembersRefreshButton.IsEnabled = ready;
        foreach (var grid in MembersList.Children.OfType<Grid>())
            foreach (var button in grid.Children.OfType<Button>())
                button.IsEnabled = ready && _membersLoaded;
        MembersSearch.IsEnabled = !_membersBusy;
        MembersProgress.IsActive = _membersBusy;
        MembersProgress.Visibility = _membersBusy ? Visibility.Visible : Visibility.Collapsed;
    }
    private void FilterMembers()
    {
        if (MembersList is null || MembersSearch is null || MembersCount is null) return;
        string term = MembersSearch.Text.Trim();
        var filtered = _memberRows.Where(r => r.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || r.CharacterId.ToString().Contains(term, StringComparison.Ordinal)).ToArray();
        MembersList.Children.Clear();
        foreach (var row in filtered)
        {
            var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 6, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = row.Name, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var remove = new HandButton { Content = "Remove", Tag = row, IsEnabled = false,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 170, 170)) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "Remove " + row.Name);
            remove.Click += MemberRemove_Click;
            Grid.SetColumn(remove, 1);
            grid.Children.Add(name);
            grid.Children.Add(remove);
            MembersList.Children.Add(grid);
        }
        MembersCount.Text = _membersLoaded ? $"{filtered.Length} shown · {_memberRows.Length} registered members" : "Refresh to load registered profiles.";
        RenderMembers();
    }
    private void MembersSearch_Changed(object sender, TextChangedEventArgs e) => FilterMembers();
    private async void MembersRefresh_Click(object sender, RoutedEventArgs e) => await RunMemberAdminAsync(null);
    private async void MemberRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MemberRow row } && _membersLoaded && _memberRows.Contains(row)) await RunMemberAdminAsync(row);
    }
    private async Task RunMemberAdminAsync(MemberRow? remove)
    {
        if (!MaintenanceReady || _membersBusy || _ssh is not { IsConnected: true } ssh || !_installations.TryGetValue(_selectedInstallation, out var item) || item.Service != "Running") return;
        _membersBusy = _maintenanceBusy = _transferring = true;
        RenderStep();
        bool Current() => !_closing && ReferenceEquals(ssh, _ssh) && ssh.IsConnected && item.Method == _selectedInstallation && _installations.TryGetValue(item.Method, out var now) && now.Id == item.Id && now.Type == item.Type;
        try
        {
            if (remove is not null)
            {
                var dialog = new ContentDialog { Title = "Remove registered member?", Content = new TextBlock { Text = $"{remove.Name} (ID {remove.CharacterId})\n{item.Name}\n\nDelete this ACTEVE profile and its linked characters, preferences and applicable invitation records? Current sessions will be revoked. This is not a ban: eligible clients can register again automatically. Existing backups are not erased. EVE characters are unaffected.", TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return;
            }
            string? secret = await GetAdministratorAuthorizationAsync(ssh, true);
            if (secret is null || !Current()) { if (!_closing) MembersStatus.Text = "Administrator access unavailable."; return; }
            bool root = ssh.ConnectionInfo.Username == "root";
            async Task<JsonDocument> Send(string action, MemberRow? target)
            {
                string prefix = root ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
                string command = prefix + "/usr/bin/python3 -I -c " + ShellQuote(MemberAdminScript) + " " + item.Method + " " + ShellQuote(item.Type.ToLowerInvariant()) + " " + ShellQuote(item.Id) + " " + ShellQuote(action) + " " + ShellQuote((target?.CharacterId ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)) + " " + ShellQuote(target?.Generation ?? "");
                var result = await Task.Run(async () =>
                {
                    using var cmd = ssh.CreateCommand(command); cmd.CommandTimeout = TimeSpan.FromSeconds(60);
                    var task = cmd.ExecuteAsync(CancellationToken.None);
                    if (!root && secret.Length > 0)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                        try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                    await task; return (Ok: cmd.ExitStatus == 0, Output: cmd.Result, Error: cmd.Error);
                });
                if (!result.Ok)
                {
                    string error = result.Error?.Trim().Split('\n').LastOrDefault() ?? "";
                    throw new InvalidOperationException(error.Length > 300 ? error[..300] : error);
                }
                var doc = JsonDocument.Parse(result.Output);
                if (!doc.RootElement.GetProperty("ok").GetBoolean())
                {
                    string error = doc.RootElement.GetProperty("error").GetString() ?? "Request refused.";
                    doc.Dispose(); throw new InvalidOperationException(error);
                }
                return doc;
            }
            string message = "Member list refreshed.";
            MembersStatus.Text = remove is null ? "Loading registered members…" : "Removing profile…";
            if (remove is not null)
            {
                // Invalidate the snapshot before issuing a destructive request, even if transport fails.
                _membersLoaded = false; _memberRows = Array.Empty<MemberRow>(); FilterMembers();
                using var reply = await Send("remove", remove);
                if (!Current()) return;
                message = reply.RootElement.GetProperty("message").GetString() ?? "Profile removed.";
                MembersStatus.Text = message;
            }
            using var list = await Send("list", null);
            if (!Current()) return;
            _memberRows = list.RootElement.GetProperty("members").EnumerateArray().Select(r => new MemberRow(r.GetProperty("characterId").GetInt64(), r.GetProperty("name").GetString() ?? "", r.GetProperty("generation").GetString() ?? "")).ToArray();
            _membersLoaded = true; FilterMembers(); MembersStatus.Text = message;
        }
        catch (Exception ex)
        {
            if (Current()) { _membersLoaded = false; _memberRows = Array.Empty<MemberRow>(); FilterMembers(); MembersStatus.Text = "Operation failed or was not confirmed. Refresh before retrying. " + ex.Message; }
        }
        finally
        {
            _membersBusy = _maintenanceBusy = _transferring = false;
            if (_closing) CloseConnection(); else RenderStep();
        }
    }
}
