using System.Net;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace EAN.Client.Avalonia.Views;

public partial class MainWindow
{
    // Public CCP image service only. No authentication headers, cookies or disk cache.
    private static readonly HttpClient IdentityImageHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = TimeSpan.FromSeconds(15) };
    private (string Network, long Character, long Corporation, long Alliance)? _imageIdentity;
    private CancellationTokenSource? _imageCancellation;
    private Bitmap? _characterBitmap, _corporationBitmap, _allianceBitmap;

    private void RefreshIdentityImages(Session session)
    {
        var identity = (_serverAddress, session.CharacterId, session.CorporationId, session.AllianceId);
        if (_imageIdentity != identity)
        {
            ClearIdentityImages();
            _imageIdentity = identity;
        }
        if (_closing || _imageCancellation != null) return;
        if ((session.CharacterId <= 0 || _characterBitmap != null) &&
            (session.CorporationId <= 0 || _corporationBitmap != null) &&
            (session.AllianceId <= 0 || _allianceBitmap != null)) return;
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _imageCancellation = cancellation;
        _ = LoadIdentityImagesAsync(session, cancellation);
    }

    private async Task LoadIdentityImagesAsync(Session session, CancellationTokenSource cancellation)
    {
        try
        {
            var ct = cancellation.Token;
            await Task.WhenAll(
                LoadAsync(session.CharacterId, "characters", "portrait", 128, _characterBitmap == null, bitmap =>
                {
                    _characterBitmap = bitmap;
                    C<Image>("PublicCharacterPortrait").Source = bitmap;
                    C<Image>("MainCharacterPortrait").Source = bitmap;
                }),
                LoadAsync(session.CorporationId, "corporations", "logo", 64, _corporationBitmap == null, bitmap =>
                {
                    _corporationBitmap = bitmap;
                    C<Image>("PublicCorporationLogo").Source = bitmap;
                }),
                LoadAsync(session.AllianceId, "alliances", "logo", 64, _allianceBitmap == null, bitmap =>
                {
                    _allianceBitmap = bitmap;
                    C<Image>("PublicAllianceLogo").Source = bitmap;
                }));

            async Task LoadAsync(long id, string category, string kind, int size, bool missing, Action<Bitmap> apply)
            {
                if (id <= 0 || !missing) return;
                Bitmap? bitmap = null;
                try
                {
                    var url = $"https://images.evetech.net/{category}/{id}/{kind}?size={size}";
                    bitmap = await DownloadIdentityImageAsync(url, ct);
                    // Continuations run on the Avalonia UI thread. A stale request must
                    // never populate another character's or network's controls.
                    if (ct.IsCancellationRequested || _closing || !ReferenceEquals(_imageCancellation, cancellation)) return;
                    apply(bitmap);
                    bitmap = null; // Ownership transferred to the current identity.
                }
                catch (Exception) { /* Cosmetic failure must not interrupt authentication. */ }
                finally { bitmap?.Dispose(); }
            }
        }
        finally
        {
            if (ReferenceEquals(_imageCancellation, cancellation)) _imageCancellation = null;
            cancellation.Dispose();
        }
    }

    private static async Task<Bitmap> DownloadIdentityImageAsync(string url, CancellationToken ct)
    {
        const int limit = 1024 * 1024;
        using var response = await IdentityImageHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Image too large.");
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not ("image/png" or "image/jpeg" or "image/webp"))
            throw new InvalidDataException("Unexpected image format.");
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(chunk.AsMemory(), ct)) != 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("Image too large.");
            buffer.Write(chunk, 0, read);
        }
        ct.ThrowIfCancellationRequested();
        buffer.Position = 0;
        return new Bitmap(buffer);
    }

    private void ClearIdentityImages()
    {
        var cancellation = _imageCancellation;
        _imageCancellation = null;
        cancellation?.Cancel(); // The load task disposes its own cancellation source.
        _imageIdentity = null;
        C<Image>("PublicCharacterPortrait").Source = null;
        C<Image>("MainCharacterPortrait").Source = null;
        C<Image>("PublicCorporationLogo").Source = null;
        C<Image>("PublicAllianceLogo").Source = null;
        _characterBitmap?.Dispose();
        _corporationBitmap?.Dispose();
        _allianceBitmap?.Dispose();
        _characterBitmap = _corporationBitmap = _allianceBitmap = null;
    }
}
