using Avalonia.Controls;
using EAN.Client.Avalonia.Authentication;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    private readonly SavedNetworkSettings _savedNetwork = SavedNetworkSettings.Load();
    private bool _rememberCurrent;
    private bool _storageWarning;

    private void InitializeSavedSignIn()
    {
        foreach (var key in _savedNetwork.Acknowledgements ?? [])
            if (key != null) _acknowledged.Add(key);
        if (!TryValidateServerAddress(_savedNetwork.ServerAddress, out var address)) return;
        C<TextBox>("NetworkAddressBox").Text = address;
        C<CheckBox>("RememberSignInCheck").IsChecked = _savedNetwork.RememberSignIn;
        if (_savedNetwork.RememberSignIn && _acknowledged.Contains(PrivacyVersion + ":" + address))
            Opened += RestoreSavedSignInOnce;
    }

    private async void RestoreSavedSignInOnce(object? sender, EventArgs e)
    {
        Opened -= RestoreSavedSignInOnce;
        if (!_closing && !_busy && _session == null) await SignInAsync(true);
    }

    private bool SaveNetworkPreferences(string address, bool remember)
    {
        _savedNetwork.ServerAddress = address;
        _savedNetwork.RememberSignIn = remember;
        _savedNetwork.Acknowledgements = _acknowledged.ToArray();
        return _savedNetwork.Save();
    }

    private async Task PersistRefreshAsync()
    {
        if (!_rememberCurrent) return;
        if (string.IsNullOrWhiteSpace(_refreshToken))
        {
            _rememberCurrent = false;
            _storageWarning = true;
            C<CheckBox>("RememberSignInCheck").IsChecked = false;
            SaveNetworkPreferences(_serverAddress, false);
            return;
        }
        try
        {
            await SecureRefreshStore.SaveAsync(_serverAddress, EveSsoClientId, _refreshToken);
            if (!SaveNetworkPreferences(_serverAddress, true)) throw new InvalidOperationException();
        }
        catch
        {
            _rememberCurrent = false;
            _storageWarning = true;
            SaveNetworkPreferences(_serverAddress, false);
            try { await SecureRefreshStore.DeleteAsync(_serverAddress, EveSsoClientId); } catch { }
            C<CheckBox>("RememberSignInCheck").IsChecked = false;
        }
    }

    private async Task<bool> ForgetSavedSignInAsync(string address)
    {
        bool mayHaveCredential = _savedNetwork.RememberSignIn || _rememberCurrent || _storageWarning;
        _rememberCurrent = false;
        C<CheckBox>("RememberSignInCheck").IsChecked = false;
        bool saved = SaveNetworkPreferences(address, false);
        if (!mayHaveCredential) return saved;
        try { await SecureRefreshStore.DeleteAsync(address, EveSsoClientId); }
        catch { return false; }
        return saved;
    }
}
