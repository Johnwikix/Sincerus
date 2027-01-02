using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class VersionsAutomationService(MusicDatabaseService database)
{
    internal Task PublishAsync(Query query, Reply result, CollectionOperation op)
        => database.PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true);
}
