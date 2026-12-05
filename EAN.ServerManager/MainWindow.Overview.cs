using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private DispatcherTimer? _overviewTimer;
    private DateTimeOffset? _lastVerification;
    private sealed record HostSample(double Cpu, double Memory, double Disk, double Uptime, string Service);
    private const string OverviewProbe = """
import json, os, subprocess, time, sys, shutil
os.environ['PATH']='/usr/sbin:/usr/bin:/sbin:/bin'
def cpu():
    with open('/proc/stat') as f: v=list(map(int,f.readline().split()[1:9]))
    return sum(v),v[3]+v[4]
a,b=cpu(); time.sleep(.3); c,d=cpu()
with open('/proc/meminfo') as f:
    mem={k.rstrip(':'):int(v) for k,v,*_ in map(str.split,f) if k in ('MemTotal:','MemAvailable:')}
with open('/proc/uptime') as f: uptime=float(f.read().split()[0])
disk=shutil.disk_usage('/')
service='Not verified'
try:
    args=['systemctl','show','-p','ActiveState','--value','acteve.service'] if sys.argv[1]=='2' else ['docker','--host','unix:///var/run/docker.sock','inspect','-f','{{.State.Status}}','acteve-docker-server']
    if sys.argv[1] not in ('1','2'): args=[]
    if not args: raise OSError("No selected installation")
    p=subprocess.run(args,capture_output=True,text=True,timeout=4)
    if p.returncode==0:
        service={'active':'Running','running':'Running','inactive':'Stopped','exited':'Stopped','created':'Stopped','failed':'Failed','dead':'Failed','restarting':'Restarting','activating':'Starting','deactivating':'Stopping'}.get(p.stdout.strip(),'Not verified')
except (OSError,subprocess.TimeoutExpired): pass
print(json.dumps(dict(cpu=100*(1-(d-b)/max(1,c-a)),memory=100*(1-mem['MemAvailable']/mem['MemTotal']),disk=100*disk.used/max(1,disk.total),uptime=uptime,service=service)))
""";
    private void StartOverviewMonitoring()
    {
        _overviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _overviewTimer.Tick += async (_, _) => await SampleOverviewAsync();
        _overviewTimer.Start();
    }
    private void ClearOverviewSample(string message = "Waiting for host connection")
    {
        if (OverviewSampleStatus is null) return;
        OverviewSampleStatus.Text = message;
        CpuValue.Text = MemoryValue.Text = DiskValue.Text = UptimeValue.Text = LiveServiceValue.Text = "—";
        CpuBar.Value = MemoryBar.Value = DiskBar.Value = 0;
    }
    private async Task SampleOverviewAsync()
    {
        if (_closing || OverviewPage.Visibility != Visibility.Visible || _transferring || _inspecting || _connecting || _stagedPath is not null || _ssh is not { IsConnected: true } ssh || _maintenanceBusy || _serviceAction || _membersBusy) return;
        int method = _selectedInstallation;
        int probeMethod = method != 0 ? method : _existingNative ? 2 : _existingDocker ? 1 : 0;
        _transferring = true;
        RenderStep();
        try
        {
            var sample = await Task.Run(() =>
            {
                using var cmd = ssh.CreateCommand("/usr/bin/python3 -I -c " + ShellQuote(OverviewProbe.ReplaceLineEndings("\n")) + " " + probeMethod.ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.CommandTimeout = TimeSpan.FromSeconds(10);
                string output = cmd.Execute();
                if (cmd.ExitStatus != 0 || output.Length > 4096) return null;
                return JsonSerializer.Deserialize<HostSample>(output, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            });
            if (_closing || !ReferenceEquals(ssh,_ssh) || method != _selectedInstallation) return;
            if (sample is null || !double.IsFinite(sample.Cpu) || !double.IsFinite(sample.Memory) || !double.IsFinite(sample.Disk) || !double.IsFinite(sample.Uptime) || sample.Uptime < 0 || sample.Uptime > TimeSpan.MaxValue.TotalSeconds - 1)
            { ClearOverviewSample("Host monitoring unavailable"); return; }
            CpuBar.Value = Math.Clamp(sample.Cpu,0,100); CpuValue.Text = $"{CpuBar.Value:F0}%";
            MemoryBar.Value = Math.Clamp(sample.Memory,0,100); MemoryValue.Text = $"{MemoryBar.Value:F0}%";
            DiskBar.Value = Math.Clamp(sample.Disk,0,100); DiskValue.Text = $"{DiskBar.Value:F0}%";
            var uptime = TimeSpan.FromSeconds(sample.Uptime);
            UptimeValue.Text = $"{uptime.Days}d {uptime.Hours}h {uptime.Minutes}m";
            LiveServiceValue.Text = sample.Service ?? "Not verified";
            OverviewSampleStatus.Text = "Updated " + DateTimeOffset.Now.ToString("HH:mm:ss") + " · Every 15 seconds";
        }
        catch (Exception ex) { if (!_closing) ClearOverviewSample("Host monitoring unavailable · " + ex.GetType().Name + " · will retry"); }
        finally { _transferring = false; if (_closing) CloseConnection(); else RenderStep(); }
    }
}
