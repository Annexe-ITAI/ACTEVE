using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    private const string EveSsoClientId = "9cf28df4ec754810be9218b35dd755a3";
    private static readonly HttpClient OrganizationHttp = CreateOrganizationHttp();
    private sealed record VerifiedOrganization(string Type, long Id, string Name);
    private sealed record DeploymentPlan(VerifiedOrganization Organization, string Hostname, int Method, string ProductionJson);
    private VerifiedOrganization? _verifiedOrganization;
    private DeploymentPlan? _deploymentPlan;
    private bool _verifyingOrganization;
    private int _organizationRevision;

    private static HttpClient CreateOrganizationHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ACTEVE-ServerManager/0.1.0");
        http.DefaultRequestHeaders.Add("X-Compatibility-Date", "2025-12-16");
        return http;
    }

    private void OrganizationInputChanged(object sender, TextChangedEventArgs e) => InvalidateOrganization();
    private void ConfigurationInputChanged(object sender, TextChangedEventArgs e) => InvalidatePlan();
    private void DeploymentChanged(object sender, SelectionChangedEventArgs e) => InvalidatePlan();
    private void InvalidatePlan()
    {
        _deploymentPlan = null;
        if (ConfigurationError is not null) ConfigurationError.Text = "";
    }
    private void InvalidateOrganization()
    {
        _organizationRevision++;
        _verifiedOrganization = null;
        InvalidatePlan();
        if (OrganizationStatus is null || OrganizationLogo is null) return;
        OrganizationStatus.Text = "Organisation not verified";
        OrganizationLogo.Source = null;
        OrganizationLogo.Visibility = Visibility.Collapsed;
        if (NextButton is not null && _step == 2) NextButton.IsEnabled = false;
    }
    private void RefreshConfigurationControls()
    {
        if (VerifyOrganizationButton is null) return;
        VerifyOrganizationButton.IsEnabled = !_verifyingOrganization && _inspectionReady && _ssh?.IsConnected == true;
        NetworkType.IsEnabled = OrganizationBox.IsEnabled = !_verifyingOrganization;
    }
    private async void VerifyOrganization_Click(object sender, RoutedEventArgs e)
    {
        if (_verifyingOrganization || !_inspectionReady || _ssh?.IsConnected != true) return;
        InvalidateOrganization();
        string? type = NetworkType.SelectedIndex switch { 0 => "alliance", 1 => "corporation", _ => null };
        if (type is null || !long.TryParse(OrganizationBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
        { OrganizationStatus.Text = "Select a network type and enter a positive numeric organisation ID."; return; }
        int revision = _organizationRevision;
        var ssh = _ssh;
        string resource = type == "alliance" ? "alliances" : "corporations";
        string numericId = id.ToString(CultureInfo.InvariantCulture);
        _verifyingOrganization = true;
        OrganizationStatus.Text = "Verifying organisation through ESI…";
        RenderStep();
        bool Current() => !_closing && revision == _organizationRevision && ReferenceEquals(ssh, _ssh) && ssh?.IsConnected == true;
        try
        {
            using var response = await OrganizationHttp.GetAsync($"https://esi.evetech.net/{resource}/{numericId}");
            if (!Current()) return;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            { OrganizationStatus.Text = "Organisation not found. Check the network type and ID."; return; }
            if (!response.IsSuccessStatusCode)
            { OrganizationStatus.Text = $"ESI unavailable (HTTP {(int)response.StatusCode}). Try again later."; return; }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!Current()) return;
            if (!json.RootElement.TryGetProperty("name", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            { OrganizationStatus.Text = "ESI did not return a valid organisation name."; return; }
            string name = value.GetString()!.Trim();
            _verifiedOrganization = new VerifiedOrganization(type, id, name);
            OrganizationStatus.Text = $"Verified: {name}";
            OrganizationLogo.Source = new BitmapImage(new Uri($"https://images.evetech.net/{resource}/{numericId}/logo?size=64"));
            OrganizationLogo.Visibility = Visibility.Visible;
        }
        catch { if (Current()) OrganizationStatus.Text = "Unable to verify organisation. Check internet access and retry."; }
        finally { _verifyingOrganization = false; if (!_closing) RenderStep(); }
    }
    private void ReviewConfiguration()
    {
        if (_verifyingOrganization || !_inspectionReady || _ssh?.IsConnected != true || _verifiedOrganization is not { } org) return;
        string hostname = DomainBox.Text.Trim().ToLowerInvariant();
        // Public DNS name only; no scheme, port, path, IP or local-only name.
        if (hostname.Length > 253 || !hostname.Contains('.') || hostname.EndsWith('.') || hostname.EndsWith(".localhost") || hostname.EndsWith(".local") || Uri.CheckHostName(hostname) != UriHostNameType.Dns || Array.Exists(hostname.Split('.'), label => label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-') || !System.Text.RegularExpressions.Regex.IsMatch(label, "^[a-z0-9-]+$")))
        { ConfigurationError.Text = "Enter a DNS hostname such as acteve.example.com (no https://, port or path)."; return; }
        int method = DeploymentBox.SelectedIndex == 0 ? _recommendedDeployment : DeploymentBox.SelectedIndex;
        if (!(method == 1 && _dockerSupported || method == 2 && _nativeSupported && !_existingNative))
        { ConfigurationError.Text = "Selected deployment method is not supported by this host."; return; }
        // Draft only. Proxy IPs are intentionally empty until HTTPS configuration is verified.
        string json = JsonSerializer.Serialize(new
        {
            EveSso = new { ClientId = EveSsoClientId },
            Storage = new { DataDirectory = method == 1 ? "/data" : "/opt/acteve/data", AdoptLegacyDatabase = false },
            AllowedHosts = hostname,
            Security = new { TrustedProxies = Array.Empty<string>() },
            Maintenance = new { Backups = new { Enabled = true, IntervalMinutes = 1440, RetentionDays = 7 }, FileLogging = new { Enabled = true, RetentionDays = 7, MaxFileSizeMB = 10 } },
            Network = new { Type = org.Type, OrganizationId = org.Id, Name = org.Name }
        }, new JsonSerializerOptions { WriteIndented = true });
        _deploymentPlan = new DeploymentPlan(org, hostname, method, json);
        ReviewText.Text = $"Host: {HostBox.Text.Trim()}\nNetwork: {org.Name}\nType: {org.Type}\nOrganisation ID: {org.Id}\nMember address: https://{hostname}\nDeployment: {(method == 1 ? "Docker Compose" : "Native Linux service")}\nData directory: {(method == 1 ? "/opt/acteve-docker/data" : "/opt/acteve/data")}\nBackups: every 24 hours, retained 7 days\nLogs: retained 7 days\nEVE SSO: ACTEVE application ID configured automatically\n\nOrganisation verified. Public HTTPS requires configuration before member access.";
        _step = 3; RenderStep();
    }
}
