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
        foreach (string result in new[] { "cancel", "added", "failed", "unknown" })
        {
            var fixture = (PickerFixture)DispatchProxy.Create(ctor.GetParameters()[0].ParameterType, typeof(PickerFixture));
            var dialog = (NativePlaylistDialog)ctor.Invoke([fixture, "Gallery", "Original title"]);
            var operation = (Task)pick.Invoke(dialog, [Root.XamlRoot, CancellationToken.None])!;
            var body = (Grid)dialog.FindName("DialogBody");
            var list = (ListView)dialog.FindName("PlaylistList");
            var add = (Button)dialog.FindName("ConfirmButton");
            var retry = (Button)dialog.FindName("RetryButton");
            var cancel = (Button)dialog.FindName("CancelButton");
            var status = (TextBlock)dialog.FindName("PickerStatus");
            await UntilAsync(() => body.IsLoaded && body.ActualWidth > 0 && body.ActualHeight > 0, "native playlist dialog");
            var size = body.ActualSize;
            if (result == "cancel")
            {
                InvokeNativeButton(cancel);
                await operation.WaitAsync(TimeSpan.FromSeconds(5));
                Check(fixture.Writes == 0 && fixture.Offsets.SequenceEqual([0]), "M08 closing cancels pagination without writing");
                continue;
            }

            fixture.Load.SetResult();
            await UntilAsync(() => list.Items.Count == 2 && list.IsEnabled, "native automatic pagination");
            await DrainAsync();
            Check(fixture.Offsets.SequenceEqual([0, 1, 2]) && dialog.FindName("LoadMoreButton") is null &&
                list.SelectedIndex == -1 && !add.IsEnabled && fixture.Writes == 0 && size == body.ActualSize &&
                ((TextBlock)dialog.FindName("TrackTitle")).Text == PickerFixture.Title,
                "M08 native picker reads through empty pages, deduplicates IDs and keeps its size for a long title");
            list.SelectedIndex = 1;
            await UntilAsync(() => add.IsEnabled, "selected playlist");
            Check(fixture.Writes == 0, "M08 selection alone does not submit");
            var submit = ClickAsync(add);
            await UntilAsync(() => !add.IsEnabled && !cancel.IsEnabled, "pending confirmation");
            await DrainAsync();
            Check(size == body.ActualSize && fixture.Writes == 1 && fixture.Destination == "101",
                "M08 submission keeps size and uses the selected ID even when two names match");
            fixture.Write.SetResult(result);
            await submit;
            if (result != "added")
            {
                await UntilAsync(() => cancel.IsEnabled, "failed confirmation");
                await DrainAsync();
                Check(!operation.IsCompleted && size == body.ActualSize && status.Text == ToolUtils.GetString(
                    result == "failed" ? "NativePlaylistFailed" : "NativePlaylistUnknown"), "M08 write error remains visible");
                if (result == "failed")
                {
                    await ClickAsync(retry);
                    Check(fixture.Offsets.SequenceEqual([0, 1, 2, 0, 1, 2]) && list.SelectedIndex == -1 && !add.IsEnabled,
                        "M08 retry reloads choices and requires a new selection");
                }
                else Check(retry.Visibility == Visibility.Collapsed, "M08 uncertain outcome cannot replay the confirmation");
                InvokeNativeButton(cancel);
            }
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Check(fixture.Writes == 1, "M08 success closes automatically and no result repeats a write");
        }
    }
}

// The fixture assembly is separate from the published product. Keep the private
// picker contract internal to the product and imitate it only inside this harness.
public class PickerFixture : DispatchProxy
{
    internal int Writes;
    internal string? Destination;

    internal static readonly string Title = new('T', 512);
    internal readonly List<int> Offsets = [];
    internal readonly TaskCompletionSource Load = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<string> Write = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "Dispose") return null;
        if (method.Name == "AddAsync")
        {
            ++Writes;
            Destination = (string)args![0]!;
            return Write.Task;
        }
        if (method.Name != "LoadAsync") throw new NotSupportedException(method.Name);
        var pageType = method.ReturnType.GenericTypeArguments[0];
        return typeof(PickerFixture).GetMethod(nameof(LoadPageAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(pageType).Invoke(this, args);
    }

    private async Task<T> LoadPageAsync<T>(int offset, CancellationToken token)
    {
        Offsets.Add(offset);
        await Load.Task.WaitAsync(token);
        if (offset is < 0 or > 2) throw new InvalidOperationException("Unexpected offset");
        var pageCtor = typeof(T).GetConstructors().Single();
        var itemType = pageCtor.GetParameters()[3].ParameterType.GenericTypeArguments[0];
        var choices = Array.CreateInstance(itemType, offset switch { 0 => 1, 1 => 0, _ => 2 });
        for (int i = 0; i < choices.Length; i++)
            choices.SetValue(Activator.CreateInstance(itemType, [(100 + i).ToString(), "My playlist"]), i);
        return (T)pageCtor.Invoke(["ready", Title, "Test artist", choices, offset < 2 ? offset + 1 : null]);
    }
}
