using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _maintenanceBusy;
    private DispatcherTimer? _maintenanceTimer;
    private string _maintenanceIdentity = "";
    private string _rawLogs = "";
    private sealed record BackupEntry(string Name, long Size)
    {
        public override string ToString() => $"{Name}  ·  {Size / 1024.0:N1} KiB";
    }
    private const string MaintenanceScript = """
import os, sys, subprocess, json, pathlib, sqlite3, datetime, re, hashlib, base64, stat, tempfile, fcntl
os.environ['PATH']='/usr/sbin:/usr/bin:/sbin:/bin'
os.umask(0o077)
method, action, org, arg = sys.argv[1:5]
if os.geteuid()!=0 or method not in ('1','2'): raise RuntimeError('Administrator access required')
base=pathlib.Path('/opt/acteve' if method=='2' else '/opt/acteve-docker')
def run(args, timeout=30):
    p=subprocess.run(args,capture_output=True,text=True,timeout=timeout)
    if p.returncode: raise RuntimeError('Host command failed: '+args[0])
    return p.stdout

def safe_dir(p):
    if p.is_symlink() or not p.is_dir() or p.resolve()!=p: raise RuntimeError('Unexpected directory layout')
    return p
safe_dir(base); safe_dir(base/'config')
config=base/'config/production-config.json'
if config.is_symlink(): raise RuntimeError('Unexpected configuration file')
network=json.loads(config.read_text())['Network']
if str(network['OrganizationId'])!=org: raise RuntimeError('Network identity changed; refresh verification')
if method=='2':
    if run(['systemctl','show','-p','FragmentPath','--value','acteve.service']).strip()!='/etc/systemd/system/acteve.service': raise RuntimeError('Unexpected service')
    def stopped(): return run(['systemctl','show','-p','ActiveState','--value','acteve.service']).strip()=='inactive'
else:
    docker=['docker','--host','unix:///var/run/docker.sock']
    info=json.loads(run(docker+['inspect','acteve-docker-server']))[0]
    labels=info['Config']['Labels']
    if labels.get('com.docker.compose.project')!='acteve-docker' or labels.get('com.docker.compose.service')!='server': raise RuntimeError('Unexpected container')
    if not any(m['Source']==str(base/'data') and m['Destination']=='/data' and m['RW'] for m in info['Mounts']): raise RuntimeError('Unexpected database mount')
    target=info['Id']
    def stopped(): return run(docker+['inspect','-f','{{.State.Status}}',target]).strip() in ('exited','created')
if action=='logs':
    n=int(arg)
    if n not in (100,250,500,1000): raise RuntimeError('Invalid log limit')
    # Read ACTEVE's restricted operational log only, never the raw journal/container output.
    folder=base/'data'/'logs'
    allowed={
        'ACTEVE network configured.', 'ACTEVE service started.', 'ACTEVE service stopping.',
        'Administrator removed a registered member profile.', 'Local member administration unavailable.',
        'Local member administration request failed.', 'Member administration operation failed.',
        'Member removed; refresh broadcast failed.',
        'Scheduled database backup completed and passed integrity check.',
        'Scheduled database backup or retention failed; retry in five minutes.',
        'File log retention failed.', 'Invitation expiry sweep failed.'}
    lines=[]
    if folder.exists():
        safe_dir(folder)
        files=sorted((p for p in folder.iterdir() if re.fullmatch(r'acteve-\d{8}-\d{4,}\.log',p.name) and not p.is_symlink() and p.is_file()),key=lambda p:p.name,reverse=True)
        for p in files:
            # Bound read size, and accept only fixed, identity-free messages.
            with p.open('rb') as f:
                f.seek(max(0,p.stat().st_size-500000)); chunk=f.read(500000).decode('utf-8','replace')
            for line in reversed(chunk.splitlines()):
                match=re.fullmatch(r'(\d{4}-\d{2}-\d{2}T[0-9:.+Z-]+) \[(Information|Warning|Error|Critical)\] [A-Za-z0-9_.+`]+ event=-?\d+ (.*?)(?: exception=[A-Za-z0-9_]+)?',line)
                if match and match[3] in allowed: lines.append(f'{match[1]} [{match[2]}] {match[3]}')
                if len(lines)>=n: break
            if len(lines)>=n: break
    output='\n'.join(reversed(lines)) or 'No approved operational log entries available. Check service status or host diagnostics if startup failed.'
    print(json.dumps({'text':output})); sys.exit(0)
data=safe_dir(base/'data')
paths=[]
for p in data.iterdir():
    if p.is_symlink() or not p.is_file(): continue
    with p.open('rb') as f:
        if f.read(16)==b'SQLite format 3\x00': paths.append(p)
if len(paths)!=1: raise RuntimeError('Expected exactly one SQLite database; maintenance refused')
db=paths[0]
# Never follow SQLite sidecar symlinks.
for suffix in ('-wal','-shm','-journal'):
    if pathlib.Path(str(db)+suffix).is_symlink(): raise RuntimeError('Unexpected database sidecar')
root=base/'backups'
root.mkdir(mode=0o700,exist_ok=True); safe_dir(root)
if root.stat().st_uid!=0 or root.stat().st_mode & 0o077: raise RuntimeError('Backup directory must be private and root-owned')
key=hashlib.sha256(json.dumps([method,str(network.get('Type')),org,db.name]).encode()).hexdigest()[:24]
folder=root/key; folder.mkdir(mode=0o700,exist_ok=True); safe_dir(folder)
if folder.stat().st_uid!=0 or folder.stat().st_mode & 0o077: raise RuntimeError('Unsafe backup directory')
lock=os.open(root/'.lock',os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600)
fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
def connect(p,mode='ro'):
    c=sqlite3.connect(p.as_uri()+'?mode='+mode,uri=True,timeout=10)
    c.execute('PRAGMA trusted_schema=OFF')
    return c
def check(c):
    return c.execute('PRAGMA integrity_check').fetchall()==[('ok',)]
def backup(kind):
    name=datetime.datetime.now(datetime.timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')+'-'+kind+'.sqlite'
    fd,tmp=tempfile.mkstemp(prefix='.partial-',dir=folder); os.close(fd)
    try:
        with connect(db) as src, sqlite3.connect(tmp) as dst:
            src.backup(dst,pages=256,sleep=.05)
            if not check(dst): raise RuntimeError('Backup integrity check failed')
        # SQLite context manager does not close connections.
        src.close(); dst.close()
        os.chmod(tmp,0o600)
        with open(tmp,'rb') as f: os.fsync(f.fileno())
        os.replace(tmp,folder/name)
        return name
    finally:
        if os.path.exists(tmp): os.unlink(tmp)
def backups():
    return sorted([p for p in folder.iterdir() if re.fullmatch(r'\d{8}T\d{12}Z-(manual|scheduled|safety)\.sqlite',p.name) and p.is_file() and not p.is_symlink()],reverse=True)
def selected():
    for p in backups():
        if p.name==arg: return p
    raise RuntimeError('Backup not found')
unit='acteve-backup-'+('native' if method=='2' else 'docker')
script= root/'scheduled.py'
policy=root/'retention.json'
def status():
    try: return run(['systemctl','is-enabled',unit+'.timer']).strip()=='enabled' and run(['systemctl','is-active',unit+'.timer']).strip()=='active'
    except RuntimeError: return False
message=''
if action=='info' or action=='check' or action=='optimize':
    if action=='optimize':
        if not stopped(): raise RuntimeError('Stop the selected service before optimization')
        with connect(db,'rw') as c: c.execute('PRAGMA optimize')
        c.close(); message='SQLite optimization completed.'
    with connect(db) as c:
        integrity='Passed' if (check(c) if action=='check' else c.execute('PRAGMA quick_check(1)').fetchone()==('ok',)) else 'Failed'
        tables=c.execute("SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").fetchall()
        stats=[]
        for (name,) in tables[:100]:
            quoted='"'+name.replace('"','""')+'"'
            stats.append({'name':name,'rows':c.execute('SELECT count(*) FROM '+quoted).fetchone()[0]})
        page=c.execute('PRAGMA page_size').fetchone()[0]; pages=c.execute('PRAGMA page_count').fetchone()[0]; free=c.execute('PRAGMA freelist_count').fetchone()[0]
    c.close()
    print(json.dumps(dict(text=f'{db}\nFile: {db.stat().st_size:,} bytes | SQLite pages: {page*pages:,} bytes | Free pages: {free:,}\nIntegrity: {integrity}\n'+ '\n'.join(f"{s['name']}: {s['rows']:,} rows" for s in stats),message=message))); sys.exit(0)
elif action=='backup': message='Verified backup created: '+backup('manual')
elif action=='restore':
    p=selected()
    if not stopped(): raise RuntimeError('Stop the selected service before restoring')
    with connect(p) as src:
        if not check(src): raise RuntimeError('Backup integrity check failed')
    src.close()
    safety=backup('safety')
    if not stopped(): raise RuntimeError('Service state changed; restoration refused')
    with connect(p) as src, connect(db,'rw') as dst: src.backup(dst,pages=256,sleep=.05)
    src.close(); dst.close()
    with connect(db) as c:
        if not check(c): raise RuntimeError('Restore integrity check failed; safety backup: '+safety)
    c.close(); message='Restored. Service remains stopped. Safety backup: '+safety
elif action=='delete': selected().unlink(); message='Backup deleted.'
elif action=='download':
    p=selected()
    if p.stat().st_size>32*1024*1024: raise RuntimeError('Backup exceeds 32 MiB download limit')
    print(json.dumps(dict(data=base64.b64encode(p.read_bytes()).decode()))); sys.exit(0)
elif action=='schedule':
    days=int(arg)
    if days not in (0,7,14,30,90): raise RuntimeError('Invalid retention')
    if days==0:
        run(['systemctl','disable','--now',unit+'.timer']); message='Automatic backups disabled.'
    else:
        source=base64.b64decode(sys.argv[5],validate=True)
        # Private, root-owned location; replace rather than follow existing files.
        def put(p,content):
            fd,tmp=tempfile.mkstemp(dir=p.parent)
            with os.fdopen(fd,'wb') as f: f.write(content)
            os.replace(tmp,p)
        put(script,source); put(policy,json.dumps({'days':days}).encode())
        if not re.fullmatch(r'\d+',org): raise RuntimeError('Invalid organization ID')
        system=pathlib.Path('/etc/systemd/system')
        put(system/(unit+'.service'),f'[Unit]\nDescription=ACTEVE SQLite scheduled backup\n[Service]\nType=oneshot\nExecStart=/usr/bin/python3 -I {script} {method} scheduled {org} 0\n'.encode())
        put(system/(unit+'.timer'),f'[Unit]\nDescription=ACTEVE daily backup\n[Timer]\nOnCalendar=daily\nPersistent=true\nUnit={unit}.service\n[Install]\nWantedBy=timers.target\n'.encode())
        run(['systemctl','daemon-reload']); run(['systemctl','enable','--now',unit+'.timer']); message=f'Daily backups enabled; scheduled backups retained for {days} days.'
elif action=='scheduled':
    backup('scheduled'); days=int(json.loads(policy.read_text())['days'])
    if days not in (7,14,30,90): raise RuntimeError('Invalid retention policy')
    cutoff=datetime.datetime.now().timestamp()-days*86400
    for p in backups():
        if p.name.endswith('-scheduled.sqlite') and p.stat().st_mtime<cutoff: p.unlink()
elif action!='list': raise RuntimeError('Unknown operation')
retention=0
if policy.is_file() and not policy.is_symlink(): retention=int(json.loads(policy.read_text())['days'])
print(json.dumps(dict(message=message,scheduled=status(),retention=retention,backups=[dict(name=p.name,size=p.stat().st_size) for p in backups()][:500])))
""";
    private bool MaintenanceReady => _lastVerification is not null && !_closing && !_maintenanceBusy && !_transferring && !_serviceAction && !_connecting && !_inspecting && !_verifyingOrganization && _stagedPath is null && _ssh?.IsConnected == true && _installations.TryGetValue(_selectedInstallation, out var item) && item.Id.Length > 0;
    private void StartMaintenanceMonitoring()
    {
        _maintenanceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _maintenanceTimer.Tick += async (_, _) =>
        {
            if (MaintenancePage.Visibility == Visibility.Visible && LogsPanel.Visibility == Visibility.Visible && LogAutoRefresh.IsChecked == true && MaintenanceReady)
                await RunMaintenanceAsync("logs", true);
        };
        _maintenanceTimer.Start();
    }
    private void RenderMaintenance()
    {
        if (MaintenanceTarget is null) return;
        _installations.TryGetValue(_selectedInstallation, out var item);
        string identity = item is null || _ssh?.IsConnected != true ? "" : $"{_ssh.ConnectionInfo.Host}:{_ssh.ConnectionInfo.Port}/{item.Method}/{item.Type}/{item.Id}";
        if (_maintenanceIdentity != identity)
        {
            _maintenanceIdentity = identity;
            _rawLogs = ""; LogOutput.Text = ""; DatabaseOutput.Text = "";
            BackupList.ItemsSource = null; BackupScheduleStatus.Text = "Refresh to check schedule.";
            MaintenanceStatus.Text = ""; LogAutoRefresh.IsChecked = false; LifecyclePackage.Text = "Select a trusted Linux publish folder to update this installation.";
        }
        MaintenanceTarget.Text = item is null || identity.Length == 0 ? "Select a verified installation in Overview." : $"{item.Name} · {(item.Method == 2 ? "Native Linux service" : "Docker Compose")}";
        foreach (var panel in new[] { LogsPanel, DatabasePanel, BackupsPanel, LifecyclePanel })
            foreach (var row in panel.Children.OfType<StackPanel>())
                foreach (var button in row.Children.OfType<Button>()) button.IsEnabled = MaintenanceReady;
        LifecycleVersion.Text = "Installed version: " + (string.IsNullOrEmpty(item?.Version) ? "—" : item.Version);
        foreach (var row in LifecyclePanel.Children.OfType<StackPanel>())
            foreach (var button in row.Children.OfType<Button>()) button.IsEnabled = MaintenanceReady && !string.IsNullOrEmpty(item?.Version);
        LogAutoRefresh.IsEnabled = MaintenanceReady;
        LogLimit.IsEnabled = BackupRetention.IsEnabled = !_maintenanceBusy;
        BackupList.IsEnabled = !_maintenanceBusy;
        MaintenanceProgress.IsActive = _maintenanceBusy;
        MaintenanceProgress.Visibility = _maintenanceBusy ? Visibility.Visible : Visibility.Collapsed;
    }
    private void MaintenanceTab_Click(object sender, RoutedEventArgs e)
    {
        if (_maintenanceBusy || sender is not Button { Tag: string tab }) return;
        LogsPanel.Visibility = tab == "logs" ? Visibility.Visible : Visibility.Collapsed;
        DatabasePanel.Visibility = tab == "database" ? Visibility.Visible : Visibility.Collapsed;
        BackupsPanel.Visibility = tab == "backups" ? Visibility.Visible : Visibility.Collapsed;
        LifecyclePanel.Visibility = tab == "lifecycle" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new Button[] { LogsTabButton, DatabaseTabButton, BackupsTabButton, LifecycleTabButton })
        {
            bool selected = (string)button.Tag == tab;
            button.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Microsoft.UI.ColorHelper.FromArgb(255,24,197,104) : Microsoft.UI.ColorHelper.FromArgb(255,57,72,71));
            button.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Microsoft.UI.ColorHelper.FromArgb(255,24,197,104) : Microsoft.UI.ColorHelper.FromArgb(255,165,165,165));
        }
        MaintenanceStatus.Text = "";
    }
    private void LogFilterChanged(object sender, SelectionChangedEventArgs e) => FilterLogs();
    private void LogSearchChanged(object sender, TextChangedEventArgs e) => FilterLogs();
    private void FilterLogs()
    {
        if (LogOutput is null || LogSeverity is null || LogSearch is null) return;
        string pattern = LogSeverity.SelectedIndex switch { 1 => @"\b(error|err|fail|failed|critical|fatal|exception)\b", 2 => @"\b(warn|warning)\b", 3 => @"\b(info|information)\b", 4 => @"\b(debug|trace|dbug)\b", _ => "" };
        string term = LogSearch.Text.Trim();
        LogOutput.Text = string.Join("\n", _rawLogs.Split('\n').Where(line => (pattern.Length == 0 || Regex.IsMatch(line, pattern, RegexOptions.IgnoreCase)) && (term.Length == 0 || line.Contains(term, StringComparison.OrdinalIgnoreCase))));
    }
    private void CopyLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!MaintenanceReady || LogOutput.Text.Length == 0) return;
        var data = new DataPackage(); data.SetText(LogOutput.Text); Clipboard.SetContent(data);
    }
    private async Task<StorageFile?> PickMaintenanceFileAsync(string name, string ext)
    {
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(ext == ".sqlite" ? "SQLite database" : "Text log", new[] { ext });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        return await picker.PickSaveFileAsync();
    }
    private async void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!MaintenanceReady || LogOutput.Text.Length == 0) return;
        string content = LogOutput.Text;
        try { var file = await PickMaintenanceFileAsync("ACTEVE-logs", ".txt"); if (file is not null) await FileIO.WriteTextAsync(file, content); }
        catch { if (!_closing) MaintenanceStatus.Text = "Could not export logs."; }
    }
    private async void MaintenanceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action }) await RunMaintenanceAsync(action, false);
    }
    private async Task RunMaintenanceAsync(string action, bool automatic)
    {
        if (!MaintenanceReady || _ssh is not { IsConnected: true } ssh || !_installations.TryGetValue(_selectedInstallation, out var item)) return;
        string arg = "0";
        if (action == "logs") arg = new[] { "100", "250", "500", "1000" }[Math.Clamp(LogLimit.SelectedIndex, 0, 3)];
        if (action == "schedule") arg = new[] { "7", "14", "30", "90" }[Math.Clamp(BackupRetention.SelectedIndex, 0, 3)];
        if (action == "unschedule") action = "schedule";
        if (action is "restore" or "delete" or "download")
        {
            if (BackupList.SelectedItem is not BackupEntry backup) { MaintenanceStatus.Text = "Select a backup first."; return; }
            arg = backup.Name;
        }
        bool root = ssh.ConnectionInfo.Username == "root";
        bool destructive = action is "restore" or "delete" or "optimize" or "schedule";
        _maintenanceBusy = _transferring = true;
        RenderStep();
        try
        {
            if (!automatic && destructive)
            {
                var panel = new StackPanel { Spacing = 10 };
                string detail = action switch {
                    "restore" => "Replace the selected network database with " + arg + ". Changes since that backup will be lost. Stop the service first; a safety backup will be created. The service will remain stopped.",
                    "delete" => "Permanently delete " + arg + "?", "optimize" => "Run SQLite optimization. The selected service must be stopped.",
                    "schedule" => arg == "0" ? "Disable automatic backups? Existing backups will remain." : "Enable daily backups and remove scheduled backups older than " + arg + " days. Manual and safety backups are retained.",
                    _ => "Access the selected installation's logs or database." };
                panel.Children.Add(new TextBlock { Text = item.Name + " · " + (item.Method == 2 ? "Native Linux" : "Docker") + "\n\n" + detail, TextWrapping = TextWrapping.Wrap });
                var dialog = new ContentDialog { Title = "ACTEVE maintenance", Content = panel, PrimaryButtonText = destructive ? "Confirm" : "Continue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, XamlRoot = MaintenancePage.XamlRoot };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closing) return;
            }
            string? secret = await GetAdministratorAuthorizationAsync(ssh, !automatic);
            if (secret is null)
            {
                if (automatic) LogAutoRefresh.IsChecked = false;
                MaintenanceStatus.Text = "Administrator access unavailable. Refresh manually to authorise.";
                return;
            }
            string prefix = root ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            string command = prefix + "/usr/bin/python3 -I -c " + ShellQuote(MaintenanceScript) + " " + item.Method + " " + ShellQuote(action) + " " + ShellQuote(item.Id) + " " + ShellQuote(arg);
            if (action == "schedule" && arg != "0") command += " " + ShellQuote(Convert.ToBase64String(Encoding.UTF8.GetBytes(MaintenanceScript)));
            MaintenanceStatus.Text = "Working…";
            var result = await Task.Run(async () =>
            {
                using var cmd = ssh.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromMinutes(5);
                var task = cmd.ExecuteAsync(CancellationToken.None);
                if (!root && secret.Length > 0)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                    try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                await task;
                return (Ok: cmd.ExitStatus == 0, Output: cmd.Result, Error: cmd.Error);
            });
            secret = "";
            if (_closing || !ReferenceEquals(ssh, _ssh) || item.Method != _selectedInstallation) return;
            if (!result.Ok)
            {
                if (automatic) LogAutoRefresh.IsChecked = false;
                string error = result.Error?.Trim().Split('\n').LastOrDefault() ?? "";
                MaintenanceStatus.Text = "Operation failed or was refused. " + (error.Length > 300 ? error[..300] : error);
                return;
            }
            using var document = JsonDocument.Parse(result.Output);
            var json = document.RootElement;
            if (json.TryGetProperty("text", out var output))
            {
                if (action == "logs") { _rawLogs = output.GetString() ?? ""; FilterLogs(); }
                else DatabaseOutput.Text = output.GetString() ?? "";
            }
            if (action == "restore") DatabaseOutput.Text = "Database restored. Refresh database statistics before restarting the service.";
            if (json.TryGetProperty("backups", out var list))
            {
                BackupList.ItemsSource = list.EnumerateArray().Select(b => new BackupEntry(b.GetProperty("name").GetString()!, b.GetProperty("size").GetInt64())).ToList();
                BackupScheduleStatus.Text = json.GetProperty("scheduled").GetBoolean() ? "Daily backups enabled · " + json.GetProperty("retention").GetInt32() + " days retention" : "Automatic backups disabled or inactive";
            }
            if (json.TryGetProperty("data", out var content))
            {
                var file = await PickMaintenanceFileAsync(System.IO.Path.GetFileNameWithoutExtension(arg), ".sqlite");
                if (file is null) { MaintenanceStatus.Text = "Download cancelled."; return; }
                await FileIO.WriteBytesAsync(file, Convert.FromBase64String(content.GetString()!));
            }
            if (!_closing) MaintenanceStatus.Text = (json.TryGetProperty("message", out var msg) && !string.IsNullOrWhiteSpace(msg.GetString())) ? msg.GetString()! : "Updated " + DateTimeOffset.Now.ToString("HH:mm:ss");
        }
        catch { if (!_closing) { if (automatic) LogAutoRefresh.IsChecked = false; MaintenanceStatus.Text = "Operation interrupted or unconfirmed. Refresh before retrying."; } }
        finally
        {
            _maintenanceBusy = _transferring = false;
            if (_closing) CloseConnection(); else RenderStep();
        }
    }
}
