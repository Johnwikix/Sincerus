using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;

internal sealed class LocalVault : ILastFmCredentialVault
{
    private string? value;

    public Task<string?> ReadAsync(CancellationToken token) => Task.FromResult(value);
    public Task WriteAsync(string? secret, CancellationToken token)
    {
        value = secret;
        return Task.CompletedTask;
    }
}

internal sealed class OfflineServer : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline fixture"));
}

internal sealed class OfflinePublisher : IMusicActionPublisher
{
    internal int Notifications;
    internal int Publications;
    internal int Preferences;
    internal int Stations;
    internal bool FailOnce;

    public void NotifyCommitted(MusicActionKind kind, MusicActionResult change)
    {
        if (!change.Items.Any(x => x.Status == MusicActionStatus.Applied)) return;
        if (kind == MusicActionKind.Pin) Interlocked.Increment(ref Stations);
        else Interlocked.Increment(ref Notifications);
        if (kind == MusicActionKind.Favorite) Interlocked.Increment(ref Preferences);
    }

    public Task PublishAsync(MusicActionKind kind, MusicActionResult change)
    {
        if (FailOnce)
        {
            FailOnce = false;
            return Task.FromException(new IOException("test publication"));
        }
        Interlocked.Increment(ref Publications);
        return Task.CompletedTask;
    }
}
