namespace WinUIMusicPlayer.Services.Automation;

// 一次关系操作的私有上下文。仅在宿主事务回调期间借用其 SQLiteConnection。
internal sealed class CollectionOperation
{
    internal bool Online { get; init; }
    internal bool Preview { get; init; }
    internal bool Committed { get; set; }
    internal string? Input { get; set; }
    internal string? InputPath { get; set; }
    internal string? InputStamp { get; set; }
    internal string? InputHash { get; set; }
    internal string? OutputPath { get; set; }
    internal System.Action? Release { get; set; }
    internal object? Context { get; set; }
    internal object? State { get; set; }
    internal object? Connection { get; set; }
}
