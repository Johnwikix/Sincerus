using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

internal sealed partial class TestApp
{
    private async Task CheckSearchInputAsync()
    {
        var box = Visible(Page).OfType<AutoSuggestBox>().Single();
        var input = Visible(box).OfType<TextBox>().Single();
        int choices = 0;
        int submits = 0;
        void Chosen(AutoSuggestBox _, AutoSuggestBoxSuggestionChosenEventArgs args) => choices++;
        void Submitted(AutoSuggestBox _, AutoSuggestBoxQuerySubmittedEventArgs args) => submits++;
        box.SuggestionChosen += Chosen;
        box.QuerySubmitted += Submitted;
        try
        {
            Check(input.Focus(FocusState.Keyboard), "D05 focus native editor");
            await Task.Delay(120);
            // Simulate a composition-start callback on the real control, not a switch of the
            // system IME. Exercise actual TextChanged/QuerySubmitted and loss of focus.
            var composition = Page.GetType().GetField("_searchComposition", InstanceMembers)!.GetValue(Page)!;
            int initial = Calls.Total;
            Invoke(composition, "OnStarted", input, null);
            input.SelectAll();
            await SendPickerKeyAsync(input, 0x39);
            await SendPickerKeyAsync(input, 0x0D);
            await Task.Delay(450);
            Check(input.Text == "9" && initial == Calls.Total && Model.SearchSuggestions.Count == 0,
                "D05 synthetic IME composition suppresses provider requests on edit and Enter");
            var source = (ComboBox)Page.FindName("DiscoverSourceBox");
            Check(source.Focus(FocusState.Keyboard), "D05 blur during composition");
            await Task.Delay(100);
            Check(input.Focus(FocusState.Keyboard), "D05 resume editor after IME cancellation");
            choices = submits = 0;
            input.SelectAll();
            await SendPickerKeyAsync(input, 0x31);
            await SendPickerKeyAsync(input, 0x32);
            await UntilAsync(() => Model.SearchSuggestions.Count == 2, "D05 keyboard suggestions");
            await SendPickerKeyAsync(input, 0x28);
            await SendPickerKeyAsync(input, 0x0D);
            await ResultsAsync(1);
            Check(choices == 1 && submits == 1 && Model.SearchQuery == "12 雨声" &&
                Calls.Snapshot().Count(c => c.StartsWith("search|12 雨声|")) == 1,
                "D05 suggestion keyboard selection submits exactly once after composition cancellation");

            input.SelectAll();
            await SendPickerKeyAsync(input, 0x35);
            await SendPickerKeyAsync(input, 0x36);
            await UntilAsync(() => Model.SearchSuggestions.Count == 2 && Model.SearchSuggestions[0].QueryText == "56 雨声",
                "D05 second suggestion list");
            var query = Visible(box).OfType<Button>().Single(b => b.Name == "QueryButton");
            int clicks = 0;
            query.Click += (_, _) => clicks++;
            await PressTargetAsync(query);
            if (clicks == 0)
            {
                // WinUI pointer promotion can ignore off-screen window messages. Invoke the
                // native button through UIA as a separate, explicitly labelled control test.
                Log("D05 pointer messages not promoted; native button UIA invocation");
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(query) ?? new ButtonAutomationPeer(query);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
            }
            else Log("D05 pointer message delivered to the host query button");
            await UntilAsync(() => !Model.IsLoading && Model.SearchQuery == "56", "D05 button query");
            await DrainAsync();
            Check(clicks == 1 && submits == 2 && Calls.Snapshot().Count(c => c.StartsWith("search|56|")) == 1,
                "D05 native query button submits exactly once");

            input.SelectAll();
            await SendPickerKeyAsync(input, 0x37);
            await SendPickerKeyAsync(input, 0x38);
            await UntilAsync(() => Model.SearchSuggestions.Count == 2 && Model.SearchSuggestions[1].QueryText == "78 海岸",
                "D05 pointer suggestion list");
            // A realized list item can still be offscreen during the native popup transition.
            // Wait for this exact suggestion, not a fixed animation duration.
            var expected = Model.SearchSuggestions[1];
            ListViewItem? target = null;
            await UntilAsync(() =>
            {
                target = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                    .SelectMany(p => Visible(p.Child)).OfType<ListViewItem>()
                    .SingleOrDefault(i => ReferenceEquals(i.Content, expected));
                return target is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } &&
                    HitCenter(target, out _);
            }, "D05 native suggestion center hit-test");
            var suggestion = target!;
            await PressTargetAsync(suggestion);
            if (submits == 2)
            {
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(suggestion) ?? new ListViewItemAutomationPeer(suggestion);
                if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                    throw new InvalidOperationException("D05 missing suggestion invoke peer");
                Log("D05 pointer messages not promoted; invoke second suggestion via its native UIA peer");
                invoke.Invoke();
            }
            else Log("D05 pointer message delivered to second suggestion");
            await UntilAsync(() => !Model.IsLoading && Model.SearchQuery == "78 海岸", "D05 pointer suggestion selection");
            await DrainAsync();
            Check(submits == 3 && Calls.Snapshot().Count(c => c.StartsWith("search|78 海岸|")) == 1,
                "D05 second suggestion submitted exactly once");
        }
        finally
        {
            box.SuggestionChosen -= Chosen;
            box.QuerySubmitted -= Submitted;
        }
    }

    private static bool HitCenter(Control button, out Point point)
    {
        point = button.TransformToVisual(null).TransformPoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
        return Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(point, button).Any();
    }

    // Off-screen window only. Do not place the system cursor or activate another application.
    private async Task PressTargetAsync(Control button)
    {
        nint hwnd = GetFocus();
        if (hwnd == 0) hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window!);
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid != Environment.ProcessId)
            throw new InvalidOperationException("D05 unexpected target window");
        bool hit = HitCenter(button, out var pt);
        Check(hit, $"D05 {button.GetType().Name} center hit-test within native XAML bounds");
        double scale = button.XamlRoot.RasterizationScale;
        nint location = ((int)Math.Round(pt.Y * scale) << 16) | (ushort)Math.Round(pt.X * scale);
        if (!PostMessageW(hwnd, 0x200, 0, location) || !PostMessageW(hwnd, 0x201, 1, location) ||
            !PostMessageW(hwnd, 0x202, 0, location))
            throw new InvalidOperationException("D05 mouse message dispatch failed");
        await Task.Delay(260);
    }
}
