using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace EAN.ServerManager;

public sealed partial class MainWindow : Window
{
    private int _step;
    public MainWindow()
    {
        InitializeComponent();
        Title = "ACTEVE Server Manager";
        AppWindow.Resize(new SizeInt32(850, 950));
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var bar = AppWindow.TitleBar;
            bar.BackgroundColor = ColorHelper.FromArgb(255,25,25,25);
            bar.ForegroundColor = Colors.White;
            bar.ButtonBackgroundColor = ColorHelper.FromArgb(255,25,25,25);
            bar.ButtonForegroundColor = Colors.White;
        }
        var icon = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (System.IO.File.Exists(icon)) AppWindow.SetIcon(icon);
        ShowPage("setup");
        StartOverviewMonitoring();
        StartMaintenanceMonitoring();
        Closed += (_, _) => { _closing = true; ClearAdministratorAuthorization(); _overviewTimer?.Stop(); _maintenanceTimer?.Stop(); _transferCancellation?.Cancel(); if (!_transferring) CloseConnection(); };
    }
    private void Navigate(object sender, RoutedEventArgs e) { if (!_maintenanceBusy) ShowPage((string)((Button)sender).Tag); }
    private void ShowPage(string page, bool refreshOverview = true)
    {
        // Preserve the completion screen until the administrator leaves it.
        if (page == "setup" && SetupPage.Visibility != Visibility.Visible && _step == 4 && _stagedPath is null)
        {
            _step = 1;
            _inspectionReady = false;
        }
        SetupPage.Visibility = page == "setup" ? Visibility.Visible : Visibility.Collapsed;
        OverviewPage.Visibility = page == "overview" ? Visibility.Visible : Visibility.Collapsed;
        MembersPage.Visibility = page == "members" ? Visibility.Visible : Visibility.Collapsed;
        ConnectivityPage.Visibility = page == "connectivity" ? Visibility.Visible : Visibility.Collapsed;
        MaintenancePage.Visibility = page == "maintenance" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = page == "about" ? Visibility.Visible : Visibility.Collapsed;
        WizardFooter.Visibility = SetupPage.Visibility;
        PageTitle.Text = page switch { "setup" => "SERVER SETUP", "overview" => "OVERVIEW", "members" => "MEMBERS", "connectivity" => "CONNECTIVITY", "maintenance" => "MAINTENANCE", _ => "ABOUT" };
        PageSubtitle.Text = page switch { "setup" => "Connect to your host and configure an independent ACTEVE network.", "overview" => "View and manage your installed network.", "members" => "View and remove registered network members.", "connectivity" => "Configure and verify secure network connections.", "maintenance" => "Manage logs, database and backups.", _ => "Independent activity networks for the EVE Online community." };
        foreach (var button in new Button[] { SetupNav, OverviewNav, MembersNav, ConnectivityNav, MaintenanceNav, AboutNav })
            button.BorderBrush = new SolidColorBrush((string)button.Tag == page ? ColorHelper.FromArgb(255,24,197,104) : ColorHelper.FromArgb(255,57,72,71));
        if (page == "setup") RenderStep(); else RefreshHttpsControls();
        RenderInstallation();
        if (page == "overview" && refreshOverview) _ = RefreshOverviewOnOpenAsync();
    }
    private async Task RefreshOverviewOnOpenAsync()
    {
        if (_closing || _connecting || _inspecting || _transferring || _maintenanceBusy || _serviceAction || _membersBusy || _stagedPath is not null || _ssh?.IsConnected != true) return;
        if (_lastVerification is null || !_installations.ContainsKey(_selectedInstallation)) await RefreshInstallationAsync(false);
        await SampleOverviewAsync();
    }
    private void NetworkTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OrganizationBox is null || NetworkType is null) return;
        InvalidateOrganization();
        OrganizationBox.Header = NetworkType.SelectedIndex switch { 0 => "Alliance ID", 1 => "Corporation ID", _ => "Organisation ID" };
    }
    private async void Back_Click(object sender, RoutedEventArgs e) { if (_transferring || (_installationUncertain && !_installationFinished)) return; if (_stagedPath is not null) { if (_step != 3 || _ssh is not { IsConnected: true } ssh) return; var confirm = new ContentDialog { Title = "Return to configuration?", Content = "This removes only the staged upload, not installed files. A new transfer will be required.", PrimaryButtonText = "Remove stage and go back", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot }; if (await confirm.ShowAsync() != ContentDialogResult.Primary) return; _transferring = true; RenderStep(); bool removed = await TryRemoveStageAsync(ssh, _stagedPath!); _transferring = false; if (_closing) { CloseConnection(); return; } if (!removed) { TransferStatus.Text = "Could not remove staged files."; RenderStep(); return; } _stagedPath = null; _stageVerified = _installationUncertain = false; TransferProgress.Value = 0; } if (_step == 3) { _step = 2; RenderStep(); } else if (_step == 2) { _step = 1; RenderStep(); } else { CloseConnection(); _step = 0; RenderStep(); } }
    private async void Next_Click(object sender, RoutedEventArgs e) { if (_step == 0) { await ConnectHostAsync(); if (_step == 1) await InspectHostAsync(); } else if (_step == 1 && _inspectionReady) { _step = 2; DeploymentBox.SelectedIndex = _recommendedDeployment; RenderStep(); } else if (_step == 2) ReviewConfiguration(); else if (_step == 3) { if (_stagedPath is null) await StagePackageAsync(); else await InstallNativeAsync(); } }
    private void RenderStep()
    {
        bool existingSetup = _step == 1 && _ssh?.IsConnected == true &&
            (_existingNative || _existingDocker) && _stagedPath is null;
        bool canManageHost = !_transferring && !_inspecting && !_connecting && !_maintenanceBusy && !_serviceAction && !_membersBusy;
        ExistingSetupPanel.Visibility = existingSetup ? Visibility.Visible : Visibility.Collapsed;
        StepStrip.Visibility = existingSetup ? Visibility.Collapsed : Visibility.Visible;
        WizardFooter.Visibility = SetupPage.Visibility == Visibility.Visible && !existingSetup ? Visibility.Visible : Visibility.Collapsed;
        if (SetupPage.Visibility == Visibility.Visible)
            PageSubtitle.Text = existingSetup ? "Manage your connected host and existing ACTEVE installation." : "Connect to your host and configure an independent ACTEVE network.";
        if (existingSetup)
        {
            ExistingSetupHost.Text = $"{_ssh!.ConnectionInfo.Username}@{_ssh.ConnectionInfo.Host}:{_ssh.ConnectionInfo.Port}";
            ExistingSetupMethod.Text = _existingNative && _existingDocker ? "Native Linux service and Docker installation detected" : _existingNative ? "Native Linux installation detected" : "Docker installation detected";
        }
        ExistingOpenOverviewButton.IsEnabled = canManageHost;
        ExistingDisconnectButton.IsEnabled = canManageHost;
        ExistingWslOptions.Visibility = existingSetup && _isWsl && _existingNative && !_existingDocker ? Visibility.Visible : Visibility.Collapsed;
        ExistingInspectButton.IsEnabled = canManageHost;
        ExistingDockerButton.Visibility = _inspectionReady && _dockerSupported && _isWsl && _existingNative && !_existingDocker ? Visibility.Visible : Visibility.Collapsed;
        ExistingDockerButton.IsEnabled = canManageHost;
        var panels = new UIElement[] { ConnectStep, InspectStep, ConfigureStep, InstallStep, CompleteStep };
        var labels = new TextBlock[] { Step1, Step2, Step3, Step4, Step5 };
        var frames = new Border[] { StepFrame1, StepFrame2, StepFrame3, StepFrame4, StepFrame5 };
        for (int i = 0; i < panels.Length; i++)
        {
            panels[i].Visibility = !existingSetup && i == _step ? Visibility.Visible : Visibility.Collapsed;
            labels[i].Foreground = new SolidColorBrush(i == _step ? ColorHelper.FromArgb(255,24,197,104) : ColorHelper.FromArgb(255,165,165,165));
            labels[i].FontWeight = i == _step ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            frames[i].Background = new SolidColorBrush(i == _step ? ColorHelper.FromArgb(255,37,74,53) : Colors.Transparent);
            frames[i].BorderBrush = new SolidColorBrush(i == _step ? ColorHelper.FromArgb(255,24,197,104) : Colors.Transparent);
        }
        BackButton.IsEnabled = !_transferring && !(_installationUncertain && !_installationFinished) && !_connecting && !_inspecting && !_verifyingOrganization && _step > 0 && _step != 4;
        BackButton.Content = _step >= 2 ? "Back" : "Disconnect";
        InspectAgainButton.IsEnabled = !_transferring && !_inspecting && _ssh is not null;
        NextButton.IsEnabled = !_transferring && !_connecting && !_inspecting && !_verifyingOrganization && (_step == 0 || (_step == 1 && _inspectionReady) || (_step == 2 && _verifiedOrganization is not null) || (_step == 3 && (CanStage || CanInstallNative)));
        NextButton.Content = _connecting ? "Connecting…" : _inspecting ? "Inspecting…" : _step == 0 ? "Connect" : _step == 2 ? "Review" : _step == 3 ? (_transferring ? "Working…" : _stagedPath is not null ? "Install ACTEVE" : "Transfer package") : "Next";
        WizardHint.Text = _step == 0 ? "Credentials are not saved." : _step == 1 ? "" : _step == 4 ? "" : "";
        RefreshHttpsControls();
        RefreshConfigurationControls();
        RenderInstallation();
        PrepareHostButton.IsEnabled = !_transferring && !_inspecting && _step == 1 && _canPrepareUbuntu && _ssh?.IsConnected == true;
        RetrySafetyButton.Visibility = _installationUncertain && _installationFinished && _deploymentPlan?.Method == 2 && _stageVerified ? Visibility.Visible : Visibility.Collapsed;
        RetrySafetyButton.IsEnabled = !_transferring && _ssh?.IsConnected == true;
        PackageButton.IsEnabled = !_transferring && _stagedPath is null && _step == 3;
        CleanupButton.IsEnabled = !_transferring && !(_installationUncertain && !_installationFinished) && _stagedPath is not null && _ssh?.IsConnected == true;
    }
}
