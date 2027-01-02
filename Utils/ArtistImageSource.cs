using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Utils;

// Immutable file identity. Only the shared cover queue holds decoded pixels.
internal sealed record ArtistImage(string? Path, string? Hash, DateTime RetryUtc);

internal interface IArtistImageSource
{
    // Null name invalidates the whole source. A hash signals a completed automatic fetch.
    event Action<string?, string?>? Changed;
    bool CanLoad(string name);
    bool AutoEnabled => true;
    ValueTask<ArtistImage?> LookupAsync(string name, CancellationToken token);
    Task<ArtistImage?> RefreshAsync(string name, string title, string album, ArtistImage? previous, CancellationToken token);
}
