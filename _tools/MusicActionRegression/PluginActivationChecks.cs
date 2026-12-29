using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed partial class Fixture
{
    private async Task VerifyPluginActivationAsync()
    {
        var registry = MusicSourceProviderRegistry.Default;
        var descriptor = registry.TryGetDescriptor("fixture")! with
        {
            SchemaVersion = 3, ContentHash = "same-package", ExecutionHash = "v3:same", ActivationGeneration = 1
        };
        var source = new WebDavSource
        {
            Kind = RemoteSourceKind.Plugin, Name = "Activation", ProviderId = descriptor.Id,
            Enabled = true, ApprovedPermissionsHash = descriptor.PermissionsHash
        };
        await db.InsertAsync(source);
        int destination = await PlaylistAsync("Activation");
        var resolver = new MusicIdentityResolver(library);
        int revision = await RevisionAsync();
        int before = await db.Table<RemoteTrack>().CountAsync();
        int events = publication.Publications;

        void Install(MusicSourceProviderDescriptor current) =>
            registry.ReplacePlugins([current], new Dictionary<string, IMusicSourceProvider>(),
                new HashSet<string> { descriptor.Id });

        async Task RejectedAsync(MusicActionTarget target, MusicActionStatus status, string label)
        {
            var favorite = await actions.SetFavoriteAsync(target, true);
            var playlist = await actions.AddToPlaylistAsync([target], new(destination));
            Check(favorite.Items.Single().Status == status && playlist.Items.Single().Status == status &&
                await db.Table<RemoteTrack>().CountAsync() == before && (await MembersAsync(destination)).Count == 0 &&
                await RevisionAsync() == revision && publication.Publications == events, label);
        }

        try
        {
            Install(descriptor);
            var old = IdentityTarget(source, "activation", "Activation");
            var resolved = (await resolver.ResolveManyAsync([old])).Single();
            Check(resolved.Status == MusicActionStatus.Unchanged && resolved.MusicId == 0,
                "D03 approved v3 card resolves before selection without materializing");

            var restored = descriptor with { ActivationGeneration = 2 };
            Install(restored);
            await RejectedAsync(old, MusicActionStatus.Stale,
                "D03 identical package reactivation rejects both stale favorite and playlist intents without writes");
            var fresh = IdentityTarget(source, "activation", "Activation");
            Install(restored with { Permissions = restored.Permissions with { AllowPrivateNetwork = true } });
            await RejectedAsync(fresh, MusicActionStatus.Denied,
                "D03 changed permissions reject both intents before materialization");
            Install(restored);
            var favorite = await actions.SetFavoriteAsync(fresh, true);
            var playlist = await actions.AddToPlaylistAsync([fresh], new(destination));
            Check(favorite.Items.Single().Status == MusicActionStatus.Applied &&
                playlist.Items.Single().Status == MusicActionStatus.Applied &&
                await db.Table<RemoteTrack>().CountAsync() == before + 1 && (await MembersAsync(destination)).Count == 1,
                "D03 accepted activation creates one mapping shared by favorite and playlist");
        }
        finally { RegisterIdentityFixture(); }
    }
}
