#nullable enable
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View;

// AutoSuggestBox 的 TextChanged 不标明输入法组字状态；只在获得焦点时跟踪它的文本编辑器。
internal sealed class SearchTextComposition
{
    private TextBox? _editor;
    private Action<string>? _onInput;
    public bool IsComposing { get; private set; }

    public void Attach(AutoSuggestBox box, Action<string> onInput)
    {
        if (_editor is not null) return;
        _editor = ToolUtils.FindVisualChild<TextBox>(box);
        if (_editor is null) return;
        _onInput = onInput;
        _editor.TextCompositionStarted += OnStarted;
        _editor.TextCompositionEnded += OnEnded;
    }

    public void Detach()
    {
        if (_editor is null) return;
        _editor.TextCompositionStarted -= OnStarted;
        _editor.TextCompositionEnded -= OnEnded;
        _editor = null;
        _onInput = null;
        IsComposing = false;
    }

    private void OnStarted(object sender, TextCompositionStartedEventArgs args)
    {
        IsComposing = true;
        _onInput?.Invoke(string.Empty);
    }

    private void OnEnded(object sender, TextCompositionEndedEventArgs args)
    {
        IsComposing = false;
        if (args.Length > 0 && _editor is not null)
            _onInput?.Invoke(_editor.Text);
    }
}
