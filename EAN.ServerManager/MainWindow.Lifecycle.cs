using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet;
using Windows.Storage.Pickers;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private const string LifecycleScript = """
import os, sys, pathlib, subprocess, json, shutil, tempfile, zipfile, hashlib, stat, re, time, sqlite3, fcntl, pwd, grp
os.environ['PATH']='/usr/sbin:/usr/bin:/sbin:/bin'
os.umask(0o077)
method,action,org,stage,digest,version=sys.argv[1:]
if os.geteuid()!=0 or method not in ('1','2') or action not in ('update','archive','purge'): raise RuntimeError('Invalid lifecycle request')
base=pathlib.Path('/opt/acteve' if method=='2' else '/opt/acteve-docker')
system=pathlib.Path('/etc/systemd/system')
def run(args,timeout=60,allow=False):
    p=subprocess.run(args,capture_output=True,text=True,timeout=timeout)
    if p.returncode and not allow: raise RuntimeError('Command failed: '+args[0]+' '+args[1])
    return p.stdout.strip() if not allow else p.returncode
def safe(p, directory=False):
    if p.is_symlink() or p.resolve()!=p or not (p.is_dir() if directory else p.is_file()): raise RuntimeError('Unexpected path: '+str(p))
    return p
def trusted(p):
    safe(p); s=p.stat()
    if s.st_uid!=0 or s.st_mode&0o022: raise RuntimeError('Untrusted configuration: '+str(p))
    return p
def tree(p, allow_live_admin_socket=False):
    safe(p,True)
    for q in p.rglob('*'):
        if allow_live_admin_socket and method=='2' and q==base/'data/member-admin.sock':
            mode=q.lstat().st_mode
            if stat.S_ISSOCK(mode) and q.lstat().st_uid==pwd.getpwnam('acteve').pw_uid and not q.is_mount(): continue
        if q.is_symlink() or not (q.is_file() or q.is_dir()) or q.is_mount(): raise RuntimeError('Unexpected link, special file or mount: '+str(q))
def exists(p): return os.path.lexists(p)
def unitprop(unit,key): return run(['systemctl','show','-p',key,'--value',unit])
def installed_version(p):
    libs=json.loads(safe(p/'EAN.Server.deps.json').read_text())['libraries']
    return next(k.split('/',1)[1] for k in libs if k.startswith('EAN.Server/'))
safe(base,True)
if base.stat().st_uid!=0 or base.stat().st_mode&0o022: raise RuntimeError('Unexpected installation ownership')
config=trusted(base/'config/production-config.json')
if str(json.loads(config.read_text())['Network']['OrganizationId'])!=org: raise RuntimeError('Network changed; refresh first')
if installed_version(base/'app')!=version: raise RuntimeError('Installed version changed; refresh first')
for p in (base/'app',base/'data',base/'config'): tree(p, allow_live_admin_socket=(p==base/'data'))
lock=open('/run/lock/acteve-lifecycle-'+method+'.lock','a'); fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
unit='acteve.service'; backup='acteve-backup-'+('native' if method=='2' else 'docker')
timer=backup+'.timer'; job=backup+'.service'
for name in (timer,job):
    p=system/name
    if exists(p):
        trusted(p)
        content=p.read_text()
        if name==timer and ('Unit='+job) not in content: raise RuntimeError('Unexpected backup timer')
        if name==job and ('ACTEVE SQLite scheduled backup' not in content or str(base/'backups') not in content): raise RuntimeError('Unexpected backup service')
timer_on=run(['systemctl','is-active','--quiet',timer],allow=True)==0
if method=='2':
    if unitprop(unit,'FragmentPath')!=str(system/unit): raise RuntimeError('Unexpected service unit')
    trusted(system/unit)
    if unitprop(unit,'User')!='acteve' or unitprop(unit,'WorkingDirectory')!=str(base/'app'): raise RuntimeError('Unexpected native service')
    was_running=unitprop(unit,'ActiveState')=='active'
    if unitprop(unit,'ActiveState') not in ('active','inactive','failed'): raise RuntimeError('Service is transitioning')
    def stop(): run(['systemctl','stop',unit])
    def start(): run(['systemctl','start',unit])
    def running(): return unitprop(unit,'ActiveState')=='active'
else:
    docker=['docker','--host','unix:///var/run/docker.sock']
    os.environ.pop('DOCKER_CONTEXT',None); os.environ.pop('DOCKER_HOST',None); os.environ.pop('DOCKER_CONFIG',None)
    os.environ.pop('DOCKER_TLS_VERIFY',None); os.environ.pop('DOCKER_CERT_PATH',None)
    def inspect(): return json.loads(run(docker+['inspect','acteve-docker-server']))[0]
    info=inspect(); labels=info['Config']['Labels']; target=info['Id']
    if labels.get('com.docker.compose.project')!='acteve-docker' or labels.get('com.docker.compose.service')!='server': raise RuntimeError('Unexpected container')
    if not any(m['Source']==str(base/'data') and m['Destination']=='/data' and m['RW'] for m in info['Mounts']): raise RuntimeError('Unexpected data mount')
    if not any(m['Source']==str(config) and m['Destination']=='/config/production-config.json' and not m['RW'] for m in info['Mounts']): raise RuntimeError('Unexpected config mount')
    if info['State']['Status'] not in ('running','exited','created','dead'): raise RuntimeError('Container is transitioning')
    was_running=info['State']['Running']
    compose=docker+['compose','--project-name','acteve-docker','--project-directory',str(base)]
    for f in labels.get('com.docker.compose.project.config_files','').split(','):
        p=pathlib.Path(f)
        if p.parent!=base or not re.fullmatch(r'[\w.-]+\.ya?ml',p.name): raise RuntimeError('Unexpected Compose configuration')
        trusted(p); compose+=['-f',str(p)]
    services=json.loads(run(compose+['config','--format','json']))['services']
    if set(services)!= {'server'}: raise RuntimeError('Unexpected Compose services')
    image=services['server']['image']
    if image!='acteve-local/server:0.1.0-alpha': raise RuntimeError('Unexpected image tag')
    trusted(base/'Dockerfile'); trusted(base/'.dockerignore')
    old_image=info['Image']
    if run(docker+['image','inspect','-f','{{.Id}}',image])!=old_image: raise RuntimeError('Image tag differs from running installation')
    def stop(): run(docker+['stop','acteve-docker-server'])
    def start(): run(compose+['up','-d','--no-build','--force-recreate','server'],120)
    def running(): return inspect()['State']['Running']
def health():
    port='5080' if method=='2' else '5081'
    # Local test TLS uses a development certificate trusted by Windows, not necessarily Linux.
    # This is a loopback liveness check only; Windows separately verifies certificate trust.
    if method=='1' and '127.0.0.1:5444' in run(docker+['port','acteve-docker-server','5080/tcp']).splitlines():
        url='https://localhost:5444/activity/negotiate?negotiateVersion=1'; tls=['--insecure']; expected='401'
    elif method=='2' and '90-local-https.conf' in unitprop(unit,'DropInPaths'):
        url='https://localhost:5443/activity/negotiate?negotiateVersion=1'; tls=['--insecure']; expected='401'
    else:
        # Production rejects plaintext before authentication. Verify the real TLS proxy
        # on loopback with the configured SNI/Host and normal certificate validation.
        expected='401'
        hosts=json.loads(config.read_text()).get('AllowedHosts','')
        host=next((h.strip() for h in hosts.split(';') if re.fullmatch(r'[A-Za-z0-9.-]+',h.strip())),None) if isinstance(hosts,str) else None
        if not host: raise RuntimeError('No usable configured hostname for health check')
        if method!='2': raise RuntimeError('Docker upgrade requires verified local HTTPS')
        url='https://'+host+'/activity/negotiate?negotiateVersion=1'
        tls=['--resolve',host+':443:127.0.0.1']
    for _ in range(30):
        if running():
            p=subprocess.run(['curl','--noproxy','*','-s','-o','/dev/null','-w','%{http_code}','--max-time','2',*tls,'-X','POST',url],capture_output=True,text=True)
            if p.returncode==0 and p.stdout.strip()==expected:
                time.sleep(2)
                if running(): return
        time.sleep(1)
    raise RuntimeError('Service health check failed')
def pause_timer():
    if timer_on: run(['systemctl','stop',timer])
    if exists(system/job):
        for _ in range(30):
            if unitprop(job,'ActiveState') not in ('active','activating','deactivating'): break
            time.sleep(1)
        else:
            resume_timer(); raise RuntimeError('Scheduled backup still running; retry later')
def resume_timer():
    if timer_on: run(['systemctl','start',timer])
def dbcheck(data):
    candidates=[]
    for p in data.iterdir():
        if p.is_file() and not p.is_symlink():
            with p.open('rb') as f:
                if f.read(16)==b'SQLite format 3\x00': candidates.append(p)
    if len(candidates)!=1: raise RuntimeError('Expected exactly one SQLite database')
    with sqlite3.connect(candidates[0].as_uri()+'?mode=ro',uri=True,timeout=5) as c:
        if c.execute('PRAGMA quick_check').fetchall()!=[('ok',)]: raise RuntimeError('Database check failed')
if action=='update':
    if not re.fullmatch(r'/tmp/acteve-stage\.[A-Za-z0-9]{12}/release.zip',stage) or not re.fullmatch(r'[0-9a-f]{64}',digest): raise RuntimeError('Invalid package')
    work=pathlib.Path(tempfile.mkdtemp(prefix='.acteve-update-',dir=base))
    new=work/'new'; new.mkdir()
    old=work/'previous-app'; snapshot=work/'data'; stopped=False; swapped=False; data_saved=False; image_changed=False
    try:
        with os.fdopen(os.open(stage,os.O_RDONLY|os.O_NOFOLLOW),'rb') as src, (work/'release.zip').open('xb') as dst: shutil.copyfileobj(src,dst)
        package=work/'release.zip'
        with package.open('rb') as f:
            sha=hashlib.sha256()
            for chunk in iter(lambda:f.read(1024*1024),b''): sha.update(chunk)
            if sha.hexdigest()!=digest: raise RuntimeError('Package hash mismatch')
        with zipfile.ZipFile(package) as z:
            entries=z.infolist(); size=sum(i.file_size for i in entries)
            data_size=sum(p.stat().st_size for p in (base/'data').rglob('*') if p.is_file())
            if shutil.disk_usage(base).free < size*3+data_size*2+100*1024*1024: raise RuntimeError('Insufficient available disk space')
            seen=set()
            for i in entries:
                parts=i.filename.split('/')
                if i.is_dir() or any(not re.fullmatch(r'[A-Za-z0-9_+.-]+',p) or p.startswith('.') for p in parts) or i.filename in seen: raise RuntimeError('Invalid package entry')
                seen.add(i.filename); dest=new.joinpath(*parts); dest.parent.mkdir(parents=True,exist_ok=True)
                with z.open(i) as src,dest.open('xb') as dst: shutil.copyfileobj(src,dst)
        for name in ('EAN.Server','EAN.Server.dll','EAN.Server.runtimeconfig.json'): safe(new/name)
        new_version=installed_version(new)
        with (new/'EAN.Server').open('rb') as f: h=f.read(20)
        machine={'x86_64':62,'aarch64':183}.get(os.uname().machine)
        if h[:6]!=b'\x7fELF\x02\x01' or int.from_bytes(h[18:20],'little')!=machine: raise RuntimeError('Package architecture mismatch')
        gid=(base/'app').stat().st_gid if method=='2' else 0
        for p in [new,*new.rglob('*')]:
            os.chown(p,0,gid); p.chmod((0o750 if method=='2' else 0o755) if p.is_dir() or p.name in ('EAN.Server','createdump') else (0o640 if method=='2' else 0o644))
        pause_timer(); stopped=True; stop()
        if running(): raise RuntimeError('Service did not stop')
        tree(base/'data') # The service must have removed its runtime socket before copying.
        dbcheck(base/'data'); shutil.copytree(base/'data',snapshot,copy_function=shutil.copy2)
        for p in [snapshot,*snapshot.rglob('*')]:
            src=base/'data'/p.relative_to(snapshot); st=src.stat(); os.chown(p,st.st_uid,st.st_gid); p.chmod(stat.S_IMODE(st.st_mode))
        dbcheck(snapshot); data_saved=True
        shutil.copytree(base/'config',work/'config')
        (base/'app').rename(old); swapped=True; new.rename(base/'app')
        if method=='1':
            # Build from the existing Compose definition; keep old immutable image ID for rollback.
            image_changed=True; run(compose+['build','server'],600)
        start(); health(); dbcheck(base/'data')
        if not was_running: stop()
        resume_timer()
        package.unlink(); print('Updated '+version+' → '+new_version+'. Recovery snapshot: '+str(work))
    except Exception as e:
        if swapped:
            try:
                stop()
                if running(): raise RuntimeError('Service still running')
                if exists(base/'app'): (base/'app').rename(work/'failed-app')
                old.rename(base/'app')
                if data_saved:
                    (base/'data').rename(work/'failed-data'); snapshot.rename(base/'data')
                if method=='1' and image_changed: run(docker+['tag',old_image,image])
                if was_running or method=='1':
                    start(); health()
                    if not was_running: stop()
                resume_timer(); print('Update failed; previous version and database restored. '+str(work))
            except Exception as rollback:
                raise RuntimeError('Rollback incomplete; do not retry. Recovery directory: '+str(work)) from rollback
        else:
            if stopped and was_running: start()
            resume_timer()
            raise RuntimeError('Update refused before replacement: '+str(e)) from e
else:
    # Archive even for purge, then delete only once removal succeeds.
    tree(base, allow_live_admin_socket=True)
    archive=pathlib.Path(tempfile.mkdtemp(prefix=base.name+'-retired-',dir='/opt'))
    try:
        files=[]
        for name in (timer,job):
            if exists(system/name): files.append(system/name)
        if method=='2':
            files.append(system/unit)
            drop=system/(unit+'.d')
            if exists(drop):
                tree(drop)
                if any(p.name not in ('90-local-https.conf','91-acteve-proxy.conf') for p in drop.iterdir()): raise RuntimeError('Custom service overrides require manual removal')
                files.append(drop)
            proxy=system/'acteve-https.service'
            if exists(proxy):
                if '/etc/acteve-https.Caddyfile' not in trusted(proxy).read_text(): raise RuntimeError('Unexpected HTTPS service')
                files.append(proxy); files.append(trusted(pathlib.Path('/etc/acteve-https.Caddyfile')))
        pause_timer()
        try:
            stop()
            if running(): raise RuntimeError('Service did not stop')
            tree(base)
        except Exception:
            if was_running and not running(): start()
            resume_timer(); raise
        if method=='2':
            if exists(system/'acteve-https.service'): run(['systemctl','disable','--now','acteve-https.service'])
            run(['systemctl','disable',unit])
        else:
            run(docker+['rm','acteve-docker-server'])
        if exists(system/timer): run(['systemctl','disable',timer])
        for p in files: shutil.move(str(p),str(archive/p.name))
        base.rename(archive/'installation')
        run(['systemctl','daemon-reload'])
        notes=[]
        if method=='2':
            try:
                account=pwd.getpwnam('acteve'); group=grp.getgrnam('acteve')
                if account.pw_dir==str(base/'data') and account.pw_shell=='/usr/sbin/nologin' and account.pw_gid==group.gr_gid and not group.gr_mem and not any(u.pw_name!='acteve' and u.pw_gid==group.gr_gid for u in pwd.getpwall()):
                    if run(['userdel','acteve'],allow=True)!=0: notes.append('Dedicated service account retained; manual cleanup required before reinstalling.')
                    else:
                        try: grp.getgrnam('acteve')
                        except KeyError: pass
                        else:
                            if run(['groupdel','acteve'],allow=True)!=0: notes.append('Dedicated group retained; manual cleanup required before reinstalling.')
                else: notes.append('Existing account was not recognised as dedicated; retained.')
            except KeyError: notes.append('Service account or group absent; check before reinstalling.')
            except Exception: notes.append('Service account cleanup unconfirmed; check before reinstalling.')
            if exists(pathlib.Path('/var/lib/acteve-https')): notes.append('HTTPS certificate state retained separately.')
        else:
            try:
                if run(docker+['ps','-aq','--filter','ancestor='+old_image]): notes.append('Image retained because another container references it.')
                elif run(docker+['image','rm',image],allow=True)!=0: notes.append('Image retained; manual cleanup may be needed before reinstalling.')
            except Exception: notes.append('Image cleanup unconfirmed; check before reinstalling.')
        if action=='purge':
            shutil.rmtree(archive); print('Installation removed and its archived data permanently deleted. '+ ' '.join(notes))
        else: print('Installation removed. Data, configuration and backups retained at '+str(archive)+'. '+ ' '.join(notes))
    except Exception as e:
        raise RuntimeError("Removal incomplete or refused; inspect archive "+str(archive)+" and installation before retrying: "+str(e)) from e
""";
    private async void LifecycleAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } || action is not ("update" or "archive" or "purge") || !MaintenanceReady || _ssh is not { IsConnected: true } ssh || !_installations.TryGetValue(_selectedInstallation, out var item) || item.Version.Length == 0) return;
        if (_trustedFingerprint is not { } fingerprint) return;
        string? stage = null, local = null;
        string message = "Operation cancelled.";
        bool attempted = false, removed = false, outcomeUnconfirmed = false;
        _maintenanceBusy = _transferring = true;
        RenderStep();
        try
        {
            string? path = null;
            string nextVersion = "";
            if (action == "update")
            {
                var picker = new FolderPicker(); picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null || _closing) return;
                path = folder.Path;
                var files = await Task.Run(() => PackageFiles(path, _hostArchitecture ?? ""));
                using (var deps = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(path,"EAN.Server.deps.json"))))
                    nextVersion = deps.RootElement.GetProperty("libraries").EnumerateObject().First(p => p.Name.StartsWith("EAN.Server/", StringComparison.Ordinal)).Name[11..];
                LifecyclePackage.Text = $"Selected release: {nextVersion}";
                message = "Update cancelled.";
            }
            var panel = new StackPanel { Spacing = 10 };
            string target = item.Name + " · " + (item.Method == 2 ? "Native Linux" : "Docker");
            panel.Children.Add(new TextBlock { Text = target, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = action switch {
                "update" => $"Replace {item.Version} with {nextVersion} from the selected trusted package. Members will disconnect. The stopped database and configuration will be saved before replacement. If startup or the local health check fails, the previous application and data will be restored. Recovery snapshots are retained separately from automatic backup retention; review and securely remove obsolete snapshots after verification. Keep Server Manager connected until completion.",
                "archive" => "Stop and remove this installation and its scheduled backup service. The installation, configuration, database and backups will be retained in a private archive on the server.",
                _ => "Permanently delete this installation, its database, configuration, and backups. This cannot be undone. Download a backup before continuing. Shared host components and external archives are not removed." }, TextWrapping = TextWrapping.Wrap });
            var typed = new TextBox { Header = "Type DELETE to confirm" };
            if (action == "purge") panel.Children.Add(typed);
            var dialog = new ContentDialog { Title = action == "update" ? "Update ACTEVE server" : "Uninstall ACTEVE server", Content = panel, PrimaryButtonText = action == "update" ? "Update" : action == "archive" ? "Uninstall" : "Permanently delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot };
            if (action == "purge") { dialog.IsPrimaryButtonEnabled = false; typed.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = typed.Text == "DELETE"; }
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closing) return;
            if (action == "purge" && typed.Text != "DELETE") return;
            string? secret = await GetAdministratorAuthorizationAsync(ssh, true);
            if (secret is null || _closing) { message = "Administrator authorisation unavailable."; return; }
            string digest = "";
            if (action == "update")
            {
                MaintenanceStatus.Text = "Preparing and verifying release package…";
                local = Path.Combine(Path.GetTempPath(), "acteve-release-"+Guid.NewGuid().ToString("N")+".zip");
                string root = path!; string zipPath = local;
                digest = await Task.Run(() => {
                    var files = PackageFiles(root, _hostArchitecture ?? "");
                    using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                        foreach (var file in files) zip.CreateEntryFromFile(file, Path.GetRelativePath(root,file).Replace('\\','/'), CompressionLevel.Fastest);
                    using var input = File.OpenRead(zipPath);
                    return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
                });
                if (_closing) return;
                stage = await Task.Run(() => {
                    using var cmd = ssh.CreateCommand("umask 077; mktemp -d /tmp/acteve-stage.XXXXXXXXXXXX");
                    cmd.CommandTimeout = TimeSpan.FromSeconds(20);
                    string output = cmd.Execute().Trim();
                    if (cmd.ExitStatus != 0 || !StagePathValid(output)) throw new IOException("Could not create staging directory.");
                    return output;
                });
                string remote = stage + "/release.zip";
                MaintenanceStatus.Text = "Uploading release package…";
                await Task.Run(() => {
                    using var sftp = new SftpClient(ssh.ConnectionInfo) { OperationTimeout = TimeSpan.FromMinutes(5) };
                    sftp.HostKeyReceived += (_, ev) => ev.CanTrust = string.Equals(ev.FingerPrintSHA256.TrimEnd('='), fingerprint, StringComparison.Ordinal);
                    sftp.Connect();
                    using var input = File.OpenRead(zipPath);
                    ulong total = (ulong)input.Length, last = 0;
                    sftp.UploadFile(input, remote, false, sent =>
                    {
                        if (sent != total && sent - last < 1048576) return;
                        last = sent;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!_closing && _maintenanceBusy)
                                MaintenanceStatus.Text = $"Uploading release archive: {sent / 1048576.0:F1} / {total / 1048576.0:F1} MiB";
                        });
                    });
                });
                if (_closing) return;
                MaintenanceStatus.Text = "Verifying archive SHA-256 on host…";
                await Task.Run(() =>
                {
                    // Verify without downloading the archive again. The privileged script
                    // separately hashes its private copy before replacing any files.
                    string body = "set -eu; cd " + ShellQuote(stage!) + "; printf '%s  release.zip\\n' " + ShellQuote(digest) + " | sha256sum -c --status; echo ACTEVE_RELEASE_OK";
                    using var cmd = ssh.CreateCommand("/bin/bash -c " + ShellQuote(body));
                    cmd.CommandTimeout = TimeSpan.FromMinutes(3);
                    string output = cmd.Execute().Trim();
                    if (cmd.ExitStatus != 0 || output != "ACTEVE_RELEASE_OK")
                        throw new IOException("Remote release archive SHA-256 verification failed.");
                });
            }
            if (_closing) return;
            bool rootUser = ssh.ConnectionInfo.Username == "root";
            string prefix = rootUser ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            string command = prefix + "/usr/bin/python3 -I -c " + ShellQuote(LifecycleScript) + " " + item.Method + " " + ShellQuote(action) + " " + ShellQuote(item.Id) + " " + ShellQuote(stage is null ? "" : stage+"/release.zip") + " " + ShellQuote(digest) + " " + ShellQuote(item.Version);
            MaintenanceStatus.Text = action == "update" ? "Updating server… Keep this window open." : "Removing selected installation…";
            attempted = true;
            var result = await Task.Run(async () => {
                using var cmd = ssh.CreateCommand(command); cmd.CommandTimeout = TimeSpan.FromMinutes(30);
                var task = cmd.ExecuteAsync(CancellationToken.None);
                if (!rootUser && secret.Length > 0)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                    try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                await task;
                return (Ok: cmd.ExitStatus == 0, Output: cmd.Result, Error: cmd.Error);
            });
            secret = "";
            if (result.Ok)
            {
                message = result.Output.Trim();
                removed = action != "update" && message.StartsWith("Installation removed", StringComparison.Ordinal);
            }
            else
            {
                string error = result.Error?.Trim().Split('\n').LastOrDefault() ?? "";
                message = "Operation failed or was refused. " + error;
            }
        }
        catch (Exception ex) { outcomeUnconfirmed = attempted; message = attempted ? "Operation interrupted or unconfirmed. Inspect the host before retrying." : "Preparation failed: " + ex.Message; }
        finally
        {
            if (local is not null) { try { File.Delete(local); } catch { } }
            if (stage is not null)
            {
                if (outcomeUnconfirmed || !ssh.IsConnected) message += " Staged archive retained: " + stage;
                else if (!await TryRemoveStageAsync(ssh,stage)) message += " Temporary upload cleanup failed: " + stage;
            }
            if (removed)
            {
                if (item.Method == 2) { _existingNative = false; _httpsLocal = _httpsPublicReady = false; }
                else { _existingDocker = false; _httpsDockerLocal = false; }
                _installations.Remove(item.Method); _verifiedAddresses.Remove(item.Method);
                _selectedInstallation = _installations.ContainsKey(2) ? 2 : _installations.Keys.FirstOrDefault();
            }
            _transferring = false;
            try
            {
                if (!_closing && attempted && ReferenceEquals(ssh,_ssh) && ssh.IsConnected)
                {
                    ClearOverviewSample("Refreshing installation…");
                    await RefreshInstallationAsync(true);
                }
            }
            finally
            {
                _maintenanceBusy = false;
                if (_closing) CloseConnection();
                else { RenderStep(); MaintenanceStatus.Text = message; }
            }
        }
    }
}
