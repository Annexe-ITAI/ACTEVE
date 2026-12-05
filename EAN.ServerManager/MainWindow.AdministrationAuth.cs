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
    // Optional in-memory credential, bound to the verified SSH connection only.
    private SshClient? _administratorConnection;
    private byte[]? _administratorPassword;

    private void ClearAdministratorAuthorization()
    {
        if (_administratorPassword is not null)
            CryptographicOperations.ZeroMemory(_administratorPassword);
        _administratorPassword = null;
        _administratorConnection = null;
    }

    // Null means cancelled or unavailable; empty means root or noninteractive sudo.
    private async Task<string?> GetAdministratorAuthorizationAsync(SshClient ssh, bool interactive)
    {
        if (_closing || !ReferenceEquals(ssh, _ssh) || !ssh.IsConnected) return null;
        if (ssh.ConnectionInfo.Username == "root") return "";
        async Task<bool> CheckAsync(string secret)
        {
            try
            {
                return await Task.Run(async () =>
                {
                    using var cmd = ssh.CreateCommand((secret.Length == 0 ? "sudo -n -- " : "sudo -k -S -p '' -- ") + "/usr/bin/id -u");
                    cmd.CommandTimeout = TimeSpan.FromSeconds(20);
                    var task = cmd.ExecuteAsync(CancellationToken.None);
                    if (secret.Length != 0)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(secret + "\n");
                        try { using var input = cmd.CreateInputStream(); input.Write(bytes); }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                    await task;
                    return cmd.ExitStatus == 0 && cmd.Result.Trim() == "0";
                });
            }
            catch { return false; }
        }
        bool Current() => !_closing && ReferenceEquals(ssh, _ssh) && ssh.IsConnected;
        if (await CheckAsync("")) return Current() ? "" : null;
        if (!Current()) return null;
        if (ReferenceEquals(_administratorConnection, ssh) && _administratorPassword is not null)
        {
            string remembered = Encoding.UTF8.GetString(_administratorPassword);
            if (await CheckAsync(remembered)) return Current() ? remembered : null;
            ClearAdministratorAuthorization();
        }
        if (!interactive || !Current()) return null;
        var password = new PasswordBox { Header = "Administrator password (sudo)" };
        var remember = new CheckBox { Content = "Remember until I disconnect" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Administrator access is required for this server. The password is never saved to disk.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(password);
        panel.Children.Add(remember);
        var dialog = new ContentDialog { Title = "Administrator authorisation", Content = panel, PrimaryButtonText = "Authorise", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, XamlRoot = Root.XamlRoot };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()) return null;
            string secret = password.Password;
            password.Password = "";
            if (secret.Length == 0 || secret.Contains('\r') || secret.Contains('\n') || !await CheckAsync(secret) || !Current()) return null;
            if (remember.IsChecked == true)
            {
                ClearAdministratorAuthorization();
                _administratorPassword = Encoding.UTF8.GetBytes(secret);
                _administratorConnection = ssh;
            }
            return secret;
        }
        finally { password.Password = ""; }
    }
}
