using System;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private bool _serviceAction;
    private const string ServiceActionScript = """
import os, subprocess, sys, time
os.environ['PATH']='/usr/sbin:/usr/bin:/sbin:/bin'
method, action = sys.argv[1:]
if method not in ('1','2') or action not in ('start','stop','restart'): sys.exit(2)
def run(args, timeout=12):
    return subprocess.run(args, capture_output=True, text=True, timeout=timeout)
def check(args):
    p=run(args)
    if p.returncode: raise RuntimeError('Target unavailable')
    return p.stdout.strip()
try:
    if method=='2':
        target='acteve.service'
        if check(['systemctl','show','-p','LoadState','--value',target])!='loaded': sys.exit(3)
        if check(['systemctl','show','-p','FragmentPath','--value',target])!='/etc/systemd/system/acteve.service': sys.exit(3)
        command=['systemctl',action,target]
        def state(): return check(['systemctl','show','-p','ActiveState','--value',target])
        expected='inactive' if action=='stop' else 'active'
    else:
        docker=['docker','--host','unix:///var/run/docker.sock']
        target=check(docker+['inspect','-f','{{.Id}}','acteve-docker-server'])
        if len(target)!=64 or any(c not in '0123456789abcdef' for c in target): sys.exit(3)
        if check(docker+['inspect','-f','{{index .Config.Labels "com.docker.compose.project"}}/{{index .Config.Labels "com.docker.compose.service"}}',target])!='acteve-docker/server': sys.exit(3)
        command=docker+[action,target]
        def state(): return check(docker+['inspect','-f','{{.State.Status}}',target])
        expected='exited' if action=='stop' else 'running'
    if run(command,45).returncode: sys.exit(4)
    for _ in range(10):
        if state()==expected:
            if action!='stop':
                time.sleep(2)
                if state()!=expected: continue
            print('ACTEVE_SERVICE_OK'); sys.exit(0)
        time.sleep(1)
    sys.exit(5)
except (OSError, RuntimeError, subprocess.TimeoutExpired): sys.exit(6)
""";

    private void RenderServiceControls()
    {
        if (ServiceStartButton is null) return;
        _installations.TryGetValue(_selectedInstallation, out var item);
        bool ready = _lastVerification is not null && !_closing && !_serviceAction && !_transferring && !_inspecting && !_connecting && !_verifyingOrganization && _stagedPath is null && _ssh?.IsConnected == true && item is not null && item.Id.Length > 0;
        string state = LiveServiceValue.Text;
        if (state is "—" or "Not verified") state = item?.Service ?? "Unknown";
        ServiceControlTarget.Text = item is null ? "Select an installed network." : (item.Name.Length == 0 ? "Network not verified" : item.Name) + " · " + (item.Method == 2 ? "Native Linux service" : "Docker Compose");
        ServiceStartButton.IsEnabled = ready && state is ("Stopped" or "Failed");
        ServiceStopButton.IsEnabled = ready && state is ("Running" or "Restarting" or "Starting" or "Failed");
        ServiceRestartButton.IsEnabled = ready && state == "Running";
        ServiceActionProgress.IsActive = _serviceAction;
        ServiceActionProgress.Visibility = _serviceAction ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ServiceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } || action is not ("start" or "stop" or "restart") || _lastVerification is null || _closing || _serviceAction || _transferring || _inspecting || _connecting || _verifyingOrganization || _stagedPath is not null || _ssh is not { IsConnected: true } ssh || !_installations.TryGetValue(_selectedInstallation, out var item) || item.Id.Length == 0) return;
        int method = item.Method;
        string verb = char.ToUpperInvariant(action[0]) + action[1..];
        bool root = ssh.ConnectionInfo.Username == "root";
        _serviceAction = _transferring = true;
        RenderStep();
        bool attempted = false;
        string result = "";
        try
        {
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = $"{verb} {item.Name} ({(method == 2 ? "Native Linux service" : "Docker Compose")})?" + (action == "start" ? "" : " Connected members will be disconnected."), TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { Title = verb + " ACTEVE service", Content = panel, PrimaryButtonText = verb, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, XamlRoot = ServiceStartButton.XamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closing || !ReferenceEquals(ssh, _ssh) || !ssh.IsConnected || method != _selectedInstallation) return;
            string? secret = await GetAdministratorAuthorizationAsync(ssh, true);
            if (secret is null) { ServiceActionStatus.Text = "Administrator authorisation cancelled or unavailable."; return; }
            string prefix = root ? "" : secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ";
            async Task<bool> RunAsync(string command, int seconds, string marker)
            {
                return await Task.Run(async () =>
                {
                    using var cmd = ssh.CreateCommand(prefix + command);
                    cmd.CommandTimeout = TimeSpan.FromSeconds(seconds);
                    var task = cmd.ExecuteAsync(CancellationToken.None);
                    if (!root && secret.Length > 0)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                        try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                    await task;
                    return cmd.ExitStatus == 0 && cmd.Result.Trim() == marker;
                });
            }
            ServiceActionStatus.Text = "Checking administrator permissions…";
            if (_closing || !ssh.IsConnected) return;
            attempted = true;
            _verifiedAddresses.Remove(method);
            _installations[method] = item with { Service = "Unknown", Database = "Not verified" };
            ClearOverviewSample("Service operation in progress");
            RenderInstallation();
            ServiceActionStatus.Text = verb + " in progress…";
            bool confirmed = await RunAsync("/usr/bin/python3 -I -c " + ShellQuote(ServiceActionScript) + (method == 2 ? " 2 " : " 1 ") + action, 120, "ACTEVE_SERVICE_OK");
            result = confirmed ? verb + " completed. Service state confirmed." : verb + " could not be confirmed. Check the refreshed service status before retrying.";
            secret = "";
        }
        catch { result = attempted ? "Service operation interrupted or unconfirmed. Check the service status before retrying." : "Administrator check could not be completed."; }
        finally
        {
            _transferring = false;
            if (_closing) { _serviceAction = false; CloseConnection(); }
            else
            {
                try
                {
                    if (attempted && ReferenceEquals(ssh, _ssh) && ssh.IsConnected)
                    {
                        ServiceActionStatus.Text = result + " Refreshing verification…";
                        await RefreshInstallationAsync(true);
                        await SampleOverviewAsync();
                    }
                    if (!_closing && result.Length > 0) ServiceActionStatus.Text = result;
                }
                finally
                {
                    _serviceAction = false;
                    if (!_closing) RenderStep();
                }
            }
        }
    }
}
