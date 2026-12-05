using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Renci.SshNet;
using Windows.Storage.Pickers;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private string? _trustedFingerprint, _hostArchitecture, _packagePath, _stagedPath;
    private bool _transferring, _stageVerified;
    private CancellationTokenSource? _transferCancellation;
    private bool CanStage => (_deploymentPlan?.Method is 1 or 2) && _ssh?.IsConnected == true && _packagePath is not null && _stagedPath is null;
    private static bool StagePathValid(string path) => Regex.IsMatch(path, @"\A/tmp/acteve-stage\.[A-Za-z0-9]{12}\z");

    private async void PickPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring || _stagedPath is not null) return;
        try
        {
            var picker = new FolderPicker(); picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || _closing || _step != 3) return;
            _packagePath = folder.Path; PackageLabel.Text = folder.Path;
            TransferStatus.Text = "Select only a trusted ACTEVE publish output. File hashes verify transfer integrity, not publisher authenticity.";
            TransferProgress.Value = 0; RenderStep();
        }
        catch { if (!_closing) TransferStatus.Text = "Could not select the package folder."; }
    }

    private static List<string> PackageFiles(string root, string architecture)
    {
        if (!File.Exists(Path.Combine(root, "EAN.Server")) || !File.Exists(Path.Combine(root, "EAN.Server.dll")) || !File.Exists(Path.Combine(root,"EAN.Server.runtimeconfig.json")))
            throw new InvalidDataException("Select the published server folder, not the source project.");
        using (var elf = File.OpenRead(Path.Combine(root, "EAN.Server")))
        {
            byte[] h = new byte[20]; elf.ReadExactly(h);
            int machine = h[18] | (h[19] << 8);
            if (h[0]!=127 || h[1]!=69 || h[2]!=76 || h[3]!=70 || h[4]!=2 || h[5]!=1 || (architecture == "x86_64" ? machine != 62 : architecture == "aarch64" ? machine != 183 : true))
                throw new InvalidDataException("The package executable does not match the host architecture.");
        }
        var files = new List<string>();
        void Walk(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Package contains a linked directory.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var attr = File.GetAttributes(entry);
                string name = Path.GetFileName(entry);
                if ((attr & FileAttributes.ReparsePoint) != 0 || !Regex.IsMatch(name, @"\A[A-Za-z0-9_.+\-]+\z") || name.StartsWith('.') || new[]{"private-backups","CorporationTest","backups","logs","data","wwwroot","bin","obj","Properties"}.Contains(name,StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("Package contains a restricted path or link.");
                if ((attr & FileAttributes.Directory) != 0) { Walk(entry); continue; }
                string ext = Path.GetExtension(name).ToLowerInvariant();
                bool allowed = name == "EAN.Server" || name == "createdump" || name == "EAN.Server.staticwebassets.endpoints.json" || name == "appsettings.json" || name == "EAN.Server.deps.json" || name == "EAN.Server.runtimeconfig.json" || ext is ".dll" or ".so" or ".pdb" || Regex.IsMatch(name,@"\.so\.[0-9.]+\z");
                if (!allowed) throw new InvalidDataException("Unexpected package file: " + name);
                files.Add(entry);
            }
        }
        Walk(root);
        return files;
    }

    private async Task StagePackageAsync()
    {
        if (_transferring || !CanStage || _ssh is not { } ssh || _deploymentPlan is not { } plan || _trustedFingerprint is not { } fingerprint || _packagePath is not { } root) return;
        string arch = _hostArchitecture ?? "";
        _stageVerified = false;
        _transferring = true; TransferProgress.Value = 0; TransferStatus.Text = "Validating package…"; RenderStep();
        var cts = new CancellationTokenSource(); _transferCancellation = cts;
        string? remote = null;
        var progress = new Progress<(int Percent,string Message)>(p => { if (!_closing) { TransferProgress.Value = p.Percent; TransferStatus.Text = p.Message; } });
        try
        {
            await Task.Run(() =>
            {
                var files = PackageFiles(root,arch);
                cts.Token.ThrowIfCancellationRequested();
                using var sftp = new SftpClient(ssh.ConnectionInfo) { OperationTimeout = TimeSpan.FromSeconds(60) };
                sftp.HostKeyReceived += (_, e) => e.CanTrust = string.Equals(e.FingerPrintSHA256.TrimEnd('='),fingerprint,StringComparison.Ordinal);
                sftp.Connect();
                using (var cmd = ssh.CreateCommand("umask 077; mktemp -d /tmp/acteve-stage.XXXXXXXXXXXX"))
                {
                    cmd.CommandTimeout = TimeSpan.FromSeconds(15);
                    string output = cmd.Execute().Trim();
                    if (cmd.ExitStatus != 0 || !StagePathValid(output)) throw new IOException("Could not create a private staging directory.");
                    remote = output;
                }
                string archive = Path.Combine(Path.GetTempPath(), "acteve-" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
                    {
                        int count = 0;
                        foreach (string file in files)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            string name = "app/" + Path.GetRelativePath(root, file).Replace('\\', '/');
                            var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Fastest);
                            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                            using var output = entry.Open(); input.CopyTo(output);
                            ((IProgress<(int,string)>)progress).Report((++count * 25 / files.Count, $"Packing {count} of {files.Count} files"));
                        }
                        using var config = zip.CreateEntry("production-config.json").Open();
                        config.Write(Encoding.UTF8.GetBytes(plan.ProductionJson));
                    }
                    using var payload = File.OpenRead(archive);
                    string hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(); payload.Position = 0;
                    ulong total = (ulong)payload.Length;
                    sftp.UploadFile(payload, remote + "/package.zip", false, sent =>
                    {
                        ((IProgress<(int,string)>)progress).Report((25 + (int)(sent * 65 / total), $"Uploading archive: {sent / 1048576.0:F1} / {total / 1048576.0:F1} MiB"));
                    });
                    cts.Token.ThrowIfCancellationRequested();
                    ((IProgress<(int,string)>)progress).Report((92, "Checking SHA-256 and extracting on host…"));
                    string body = "set -eu; umask 077; cd " + ShellQuote(remote) + "; printf '%s  package.zip\\n' " + ShellQuote(hash) + " | sha256sum -c -; python3 -m zipfile -e package.zip .; test -f app/EAN.Server; test -f production-config.json; rm package.zip; echo ACTEVE_STAGE_OK";
                    using var verify = ssh.CreateCommand("/bin/bash -c " + ShellQuote(body));
                    verify.CommandTimeout = TimeSpan.FromMinutes(3);
                    string result = verify.Execute();
                    if (verify.ExitStatus != 0 || !result.Trim().EndsWith("ACTEVE_STAGE_OK", StringComparison.Ordinal)) throw new IOException("Remote archive verification or extraction failed.");
                }
                finally { try { File.Delete(archive); } catch { } }
            },cts.Token);
            _stagedPath = remote;
            _stageVerified = true;
            if (!_closing) { TransferProgress.Value = 100; TransferStatus.Text = "Package verified. Ready to install."; }
        }
        catch (Exception ex)
        {
            bool cleaned = remote is null || await TryRemoveStageAsync(ssh,remote);
            if (!cleaned) _stagedPath = remote;
            if (!_closing) TransferStatus.Text = (ex is InvalidDataException or IOException ? ex.Message : "Transfer failed or was cancelled. Check SSH/SFTP access and available storage.") + (cleaned ? " No staged files retained." : " Cleanup failed; staging directory: " + remote);
        }
        finally
        {
            _transferCancellation = null; cts.Dispose(); _transferring = false;
            if (_closing) CloseConnection(); else RenderStep();
        }
    }

    private static async Task<bool> TryRemoveStageAsync(SshClient ssh,string path)
    {
        if (!StagePathValid(path)) return false;
        try { return await Task.Run(() => { using var cmd = ssh.CreateCommand("rm -rf -- '"+path+"'"); cmd.CommandTimeout=TimeSpan.FromSeconds(30); cmd.Execute(); return cmd.ExitStatus == 0; }); }
        catch { return false; }
    }
    private async void CleanupStage_Click(object sender,RoutedEventArgs e)
    {
        if (_transferring || (_installationUncertain && !_installationFinished) || _stagedPath is not { } path || _ssh is not { } ssh) return;
        _transferring = true; RenderStep();
        bool ok = await TryRemoveStageAsync(ssh,path);
        _transferring = false;
        if (ok) { _stagedPath = null; _stageVerified = false; _installationUncertain = false; }
        if (_closing) { CloseConnection(); return; }
        TransferStatus.Text = ok ? "Temporary package files removed." : "Cleanup failed. Staged directory: "+path;
        if (ok) TransferProgress.Value = 0;
        RenderStep();
    }
}
