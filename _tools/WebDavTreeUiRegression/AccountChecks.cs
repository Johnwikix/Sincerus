#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;

namespace WebDavTreeUiRegression;

public sealed partial class TestApp
{
    private sealed class AccountFixture : ISourceAccount
    {
        public string Origin => "https://login.example.invalid";
        public string IdentityField => "listener";
        public string Approval => "test";
        public string Slot => "@account:test";
        public bool CanAddToPlaylist => false;
        internal readonly TaskCompletionSource Confirm = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SourceAccountGrant> SignInAsync(string expectedIdentity, Action<string?, bool> display, CancellationToken token)
        {
            await Task.Yield();
            display(Origin + "/example", false);
            await Confirm.Task.WaitAsync(token);
            display(null, true);
            return new("listener42", "dummy-credential");
        }
    }

    private static async Task CheckAccountAsync(XamlRoot root)
    {
        var fixture = new AccountFixture();
        var permissions = new MusicSourcePermissions(false, false, ["login.example.invalid"], false, []) { Account = fixture };
        var registry = MusicSourceProviderRegistry.Default;
        registry.TestProvider = new("example.account", false, MusicSourceProviderStatus.Ready, "1.0.0", "", "",
            SourceCatalogMode.OnDemand, new Dictionary<string, string>(), new Dictionary<string, string>(),
            permissions, new(), [new(fixture.IdentityField, SourceConfigFieldType.Text, new Dictionary<string, string>())]);
        using var transport = new WebDavTransport();
        var library = new WebDavLibraryService();
        using var vm = new WebDavConnectionViewModel(transport, library, null, RemoteSourceKind.Plugin, "example.account", null)
            { Name = "Fixture" };
        var dialog = new WebDavConnectionDialog(vm, (_, _) => false) { XamlRoot = root, PrimaryButtonText = "Test" };
        var shown = dialog.ShowAsync().AsTask();
        try
        {
            Button? signIn = null;
            await UntilAsync(() => (signIn = FindControl<Button>((DependencyObject)dialog.Content,
                b => b.Command == vm.SignInCommand)) != null, "sign-in command binding");
            Check(vm.PluginFields.Count == 0 && vm.SupportsAccount && !vm.HasAccount, "guest without manual credentials");
            Invoke(signIn!);
            await UntilAsync(() => vm.SigningIn && !vm.CanSubmit &&
                FindControl<Image>((DependencyObject)dialog.Content, i => i.Source is BitmapImage { PixelWidth: > 0 }) != null,
                "native QR image");
            vm.CancelSignInCommand.Execute(null);
            await UntilAsync(() => !vm.SigningIn && vm.AccountQr.Length == 0, "cancel discards pending QR");
            Invoke(signIn!);
            await UntilAsync(() => vm.AccountQr.Length > 0, "fresh challenge after cancellation");
            fixture.Confirm.SetResult();
            await UntilAsync(() => !vm.SigningIn && vm.HasAccount && vm.AccountQr.Length == 0, "phone confirmation");
            Check(!vm.TryPreparePluginSave(out _, out _), "a new sign-in requires a connection test");
            await vm.ConnectCommand.ExecuteAsync(null);
            Check(vm.TryPreparePluginSave(out var draft, out var secrets) &&
                  SourceConfigJson.ParseStringMap(draft.ProviderConfigJson)[fixture.IdentityField] == "listener42" &&
                  !draft.ProviderConfigJson.Contains("dummy-credential") && secrets?[fixture.Slot] == "dummy-credential",
                  "credential is staged separately from configuration");
            vm.SignOutCommand.Execute(null);
            Check(!vm.HasAccount && !vm.TryPreparePluginSave(out _, out _), "sign-out invalidates probe");
            await vm.ConnectCommand.ExecuteAsync(null);
            Check(vm.TryPreparePluginSave(out _, out var cleared) && cleared?[fixture.Slot] == "", "clear grant on save");
            Invoke(signIn!);
            await UntilAsync(() => vm.SigningIn || vm.HasAccount, "repeat sign-in");
        }
        finally
        {
            registry.TestProvider = null;
            dialog.Hide();
            await shown.WaitAsync(TimeSpan.FromSeconds(4));
        }
    }
}
