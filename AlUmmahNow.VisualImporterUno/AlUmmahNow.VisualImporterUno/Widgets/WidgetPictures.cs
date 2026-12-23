using System.Collections.Concurrent;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// The pictures of public videos, as the site shows them to anyone: fetched once without the sign-in, kept small and in memory
/// only. Asking for one that is not there yet starts its fetch and gives null.
/// </summary>
internal sealed class WidgetPictures : IDisposable
{
    private const int Most = 60, MostBytes = 2_000_000;
    private static readonly TimeSpan Again = TimeSpan.FromMinutes(10);
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, SKImage> _have = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _asked = new();
    private readonly CancellationTokenSource _closed = new();

    public WidgetPictures(HttpMessageHandler? handler = null) =>
        _http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = MostBytes };

    /// <summary>One more has come. Any thread.</summary>
    public event Action? Came;

    public SKImage? Get(Uri? site, string id)
    {
        if (site is null) return null;
        var from = new Uri(site, $"/thumb/{Uri.EscapeDataString(id)}.jpg?w=320");
        if (_have.TryGetValue(from.AbsoluteUri, out var image)) return image;
        var now = DateTimeOffset.UtcNow;
        if (_asked.TryGetValue(from.AbsoluteUri, out var before) && now - before < Again) return null;
        _asked[from.AbsoluteUri] = now;
        _ = FetchAsync(from);
        return null;
    }

    private async Task FetchAsync(Uri from)
    {
        try
        {
            var bytes = await _http.GetByteArrayAsync(from, _closed.Token).ConfigureAwait(false);
            using var whole = SKBitmap.Decode(bytes);
            if (whole is null) return;
            // As large as a line of a widget needs at 200%
            const int width = 160;
            using var small = whole.Resize(new SKImageInfo(width, Math.Clamp(whole.Height * width / Math.Max(1, whole.Width), 1, 320)), new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (small is null) return;
            // The widgets' thread may be drawing the old ones, so they are let go and not disposed
            if (_have.Count >= Most)
            {
                _have.Clear();
                _asked.Clear();
            }
            _have[from.AbsoluteUri] = SKImage.FromBitmap(small);
            Came?.Invoke();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // The line shows without its picture, and it is asked for again later
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        _http.Dispose();
    }
}
