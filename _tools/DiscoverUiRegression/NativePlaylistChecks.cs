using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView;

internal sealed partial class TestApp
{
    // Exercise the actual trimmed dialog without contacting the installed helper,
    // opening the user's browser or introducing a credential into the UI test.
    private async Task CheckNativePlaylistDialogAsync()
    {
        var type = typeof(NativePlaylistDialog);
        var ctor = type.GetConstructors(InstanceMembers).Single(c => c.GetParameters().Length == 3);
        var pick = type.GetMethod("PickAsync", InstanceMembers)!;
        foreach (bool confirm in new[] { false, true })
        {
            var fixture = (PickerFixture)DispatchProxy.Create(ctor.GetParameters()[0].ParameterType, typeof(PickerFixture));
            var dialog = (NativePlaylistDialog)ctor.Invoke([fixture, "Gallery", "Original title"]);
            var operation = (Task)pick.Invoke(dialog, [Root.XamlRoot, CancellationToken.None])!;
            await UntilAsync(() => dialog.IsLoaded && dialog.ActualWidth > 0, "native playlist dialog");
            var list = (ListView)dialog.FindName("PlaylistList");
            var add = (Button)dialog.FindName("ConfirmButton");
            var more = (Button)dialog.FindName("LoadMoreButton");
            var cancel = (Button)dialog.FindName("CancelButton");
            await UntilAsync(() => list.Items.Count == 1 && more.IsEnabled, "native first page");
            Check(list.SelectedIndex == -1 && !add.IsEnabled && fixture.Writes == 0 &&
                ((TextBlock)dialog.FindName("TrackTitle")).Text == "Confirmed title",
                "M08 native picker requires explicit selection");
            if (confirm)
            {
                await ClickAsync(more);
                await UntilAsync(() => list.Items.Count == 2 && more.Visibility == Visibility.Collapsed,
                    "native playlist pagination");
                list.SelectedIndex = 1;
                await UntilAsync(() => add.IsEnabled, "selected playlist");
                Check(fixture.Writes == 0, "M08 selection alone does not submit");
                await ClickAsync(add);
                await UntilAsync(() => !add.IsEnabled && cancel.IsEnabled, "finished confirmation");
                Check(fixture.Writes == 1 && fixture.Destination == "101" &&
                    ((TextBlock)dialog.FindName("PickerStatus")).Text == ToolUtils.GetString("NativePlaylistAdded"),
                    "M08 native picker uses the selected ID even when two names match");
            }
            InvokeNativeButton(cancel);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Check(fixture.Writes == (confirm ? 1 : 0), "M08 closing cannot submit or repeat the action");
        }
    }
}

// The fixture assembly is separate from the published product. Keep the private
// picker contract internal to the product and imitate it only inside this harness.
public class PickerFixture : DispatchProxy
{
    internal int Writes;
    internal string? Destination;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "Dispose") return null;
        if (method.Name == "AddAsync")
        {
            ++Writes;
            Destination = (string)args![0]!;
            return Task.FromResult("added");
        }
        if (method.Name != "LoadAsync") throw new NotSupportedException(method.Name);
        int offset = (int)args![0]!;
        if (offset is not (0 or 1)) throw new InvalidOperationException("Unexpected offset");
        var pageType = method.ReturnType.GenericTypeArguments[0];
        var pageCtor = pageType.GetConstructors().Single();
        var itemType = pageCtor.GetParameters()[3].ParameterType.GenericTypeArguments[0];
        var choices = Array.CreateInstance(itemType, 1);
        choices.SetValue(Activator.CreateInstance(itemType, [(100 + offset).ToString(), "My playlist"]), 0);
        var page = pageCtor.Invoke(["ready", "Confirmed title", "Test artist", choices, offset == 0 ? 1 : null]);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(pageType).Invoke(null, [page]);
    }
}
