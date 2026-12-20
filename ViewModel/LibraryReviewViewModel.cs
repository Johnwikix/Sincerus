using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class LibraryAccessViewModel
{
    private bool _reviewing;
    private bool _refreshingBatches;
    private bool _refreshBatchesAgain;
    private int _refreshVersion;
    private Task _reviewOperation = Task.CompletedTask;
    private Task _refreshOperation = Task.CompletedTask;
    private ReviewableBatchItem? _selectedBatch;

    public bool ShowReview => Access >= 2 && (HasReviewableBatches || HasReviewMessage);
    public bool CanReview => CanChange && Access >= 2 && !_reviewing;
    public bool CanOpenReview => CanReview && SelectedBatch != null;
    public bool HasReviewableBatches => ReviewableBatches.Count > 0;
    public ObservableCollection<ReviewableBatchItem> ReviewableBatches { get; } = [];
    public ReviewableBatchItem? SelectedBatch
    {
        get => _selectedBatch;
        set
        {
            if (SetProperty(ref _selectedBatch, value))
            {
                if (value != null) ReviewId = value.BatchId;
                OnPropertyChanged(nameof(CanOpenReview));
            }
        }
    }
    public string ReviewStatusText
    {
        get;
        private set => SetProperty(ref field, value);
    } = "";
    public string ReviewId { get; set; } = "";
    public bool HasReviewMessage => ReviewMessage.Length > 0;
    public string ReviewMessage
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasReviewMessage));
                OnPropertyChanged(nameof(ShowReview));
            }
        }
    } = "";

    private void UpdateBatchStatusText()
    {
        ReviewStatusText = ReviewableBatches.Count == 0
            ? ToolUtils.GetString("LibraryReviewEmpty")
            : string.Format(CultureInfo.CurrentCulture, ToolUtils.GetString("LibraryReviewCount"), ReviewableBatches.Count);
        OnPropertyChanged(nameof(HasReviewableBatches));
        OnPropertyChanged(nameof(ShowReview));
        OnPropertyChanged(nameof(CanReview));
        OnPropertyChanged(nameof(CanOpenReview));
    }

    internal Task RefreshReviewableBatchesAsync()
    {
        if (_stopping || Access < 2) return Task.CompletedTask;
        _refreshVersion++;
        if (_refreshingBatches)
        {
            _refreshBatchesAgain = true;
            return _refreshOperation;
        }
        _refreshOperation = RefreshReviewableBatchesCoreAsync();
        return _refreshOperation;
    }

    private async Task RefreshReviewableBatchesCoreAsync()
    {
        _refreshingBatches = true;
        try
        {
            do
            {
                _refreshBatchesAgain = false;
                if (_stopping || Access < 2) break;
                int accessAtStart = Access;
                int version = _refreshVersion;
                var items = await LibraryApprovalService.ListReviewableAsync(database.GetDbConnection());
                if (_stopping || Access < 2) break;
                if (Access != accessAtStart || version != _refreshVersion)
                {
                    _refreshBatchesAgain = true;
                    continue;
                }
                var prevId = _selectedBatch?.BatchId;
                var prevUndo = _selectedBatch?.Undo;
                ReviewableBatches.Clear();
                ReviewableBatchItem? restore = null;
                foreach (var item in items)
                {
                    ReviewableBatches.Add(item);
                    if (restore == null && item.BatchId == prevId && item.Undo == prevUndo)
                        restore = item;
                }
                SelectedBatch = restore ?? (ReviewableBatches.Count > 0 ? ReviewableBatches[0] : null);
                UpdateBatchStatusText();
            } while (_refreshBatchesAgain && !_stopping && Access >= 2);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "刷新待审批曲库批次失败");
        }
        finally
        {
            _refreshingBatches = false;
            _refreshBatchesAgain = false;
            _refreshOperation = Task.CompletedTask;
        }
    }

    internal async Task ReviewSelectedAsync(Func<LibraryReviewViewModel, Task<bool?>> prompt)
    {
        if (SelectedBatch is not { } selected) return;
        ReviewId = selected.BatchId;
        await ReviewAsync(selected.Undo, prompt);
    }

    internal async Task ReviewAsync(bool undo, Func<LibraryReviewViewModel, Task<bool?>> prompt)
    {
        if (!CanReview) return;
        _reviewing = true;
        OnPropertyChanged(nameof(CanReview));
        OnPropertyChanged(nameof(CanOpenReview));
        ReviewMessage = "";
        try
        {
            string id = ReviewId.Trim();
            var connection = database.GetDbConnection();
            var read = LibraryApprovalService.ReadAsync(connection, id, undo);
            _reviewOperation = read;
            LibraryReview review = await read;
            _reviewOperation = Task.CompletedTask;
            if (_stopping || Access < 2) return;
            var model = new LibraryReviewViewModel(review);
            var decision = await prompt(model);
            if (_stopping || !CanChange || Access < 2 || decision == null) return;
            if (decision.Value ? !model.CanApprove : !model.CanRevoke) return;
            _reviewOperation = LibraryApprovalService.DecideAsync(connection, review, decision.Value, model.ConfirmFiles);
            await _reviewOperation;
            ReviewMessage = decision.Value ? ToolUtils.GetString("LibraryApprovalSaved") : ToolUtils.GetString("LibraryApprovalRevoked");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "无法核对曲库批次或保存审批");
            ReviewMessage = ToolUtils.GetString("LibraryApprovalError");
        }
        finally
        {
            _reviewOperation = Task.CompletedTask;
            _reviewing = false;
            OnPropertyChanged(nameof(CanReview));
            OnPropertyChanged(nameof(CanOpenReview));
            if (!_stopping && Access >= 2) _ = RefreshReviewableBatchesAsync();
        }
    }
}

public sealed class LibraryReviewViewModel : ObservableObject
{
    private readonly LibraryReview _review;
    private int _page;
    public RelayCommand Next { get; }
    public RelayCommand Previous { get; }

    internal LibraryReviewViewModel(LibraryReview review)
    {
        _review = review;
        Next = new RelayCommand(() => Move(1), () => _page + 1 < _review.Items.Count);
        Previous = new RelayCommand(() => Move(-1), () => _page != 0);
        if (review.Grant.Policy.WriteUntil >= 4000000000)
        {
            string direction = review.Undo
                ? ToolUtils.GetString("LibraryUndoScopePersistent")
                : ToolUtils.GetString("LibraryApplyScopePersistent");
            Summary = string.Format(CultureInfo.CurrentCulture, direction, review.Batch.BatchId,
                review.Batch.Bytes, review.BackupBytes);
        }
        else
        {
            string direction = review.Undo
                ? ToolUtils.GetString("LibraryUndoScope")
                : ToolUtils.GetString("LibraryApplyScope");
            var expires = DateTimeOffset.FromUnixTimeSeconds(review.Grant.Policy.WriteUntil).ToLocalTime();
            Summary = string.Format(CultureInfo.CurrentCulture, direction, review.Batch.BatchId, expires,
                review.Batch.Bytes, review.BackupBytes);
        }
        PlanHash = review.Batch.PlanHash;
    }

    public string Summary { get; }
    public string PlanHash { get; }
    public bool HasFiles => _review.BackupBytes > 0;
    public bool CanRevoke => _review.Approved;
    public bool ConfirmFiles
    {
        get;
        set
        {
            if (SetProperty(ref field, value)) OnPropertyChanged(nameof(CanApprove));
        }
    }
    public bool CanApprove => (!HasFiles || ConfirmFiles) &&
        _review.Items.Exists(item => item.Path != null);
    public string Position => $"{_page + 1} / {_review.Items.Count}";
    public string Details => Describe(_review.Items[_page]);

    private void Move(int delta)
    {
        if (_page + delta < 0 || _page + delta >= _review.Items.Count) return;
        _page += delta;
        OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(Position));
        OnPropertyChanged(nameof(CanApprove));
        Next.NotifyCanExecuteChanged();
        Previous.NotifyCanExecuteChanged();
    }

    // 来自媒体或 Agent 的值永远作为单行引用呈现，转义控制字符和双向文本控制符。
    private static string Quote(string? text)
    {
        if (text == null) return "∅";
        var result = new StringBuilder("\"");
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                result.Append("\\u").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture));
            else
            {
                if (rune.Value is '"' or '\\') result.Append('\\');
                result.Append(rune.ToString());
            }
        }
        return result.Append('"').ToString();
    }

    private static string Label(string key) => key switch
    {
        "title" => ToolUtils.GetString("LibraryFieldTitle"),
        "artist" => ToolUtils.GetString("LibraryFieldArtist"),
        "album" => ToolUtils.GetString("LibraryFieldAlbum"),
        "albumArtist" => ToolUtils.GetString("LibraryFieldAlbumArtist"),
        "year" => ToolUtils.GetString("LibraryFieldYear"),
        "trackNumber" => ToolUtils.GetString("LibraryFieldTrackNumber"),
        "diskNumber" => ToolUtils.GetString("LibraryFieldDiskNumber"),
        "genre" => ToolUtils.GetString("LibraryFieldGenre"),
        "composer" => ToolUtils.GetString("LibraryFieldComposer"),
        "lyricist" => ToolUtils.GetString("LibraryFieldLyricist"),
        "conductor" => ToolUtils.GetString("LibraryFieldConductor"),
        "catalogNumber" => ToolUtils.GetString("LibraryFieldCatalogNumber"),
        "rename" => ToolUtils.GetString("LibraryGroupRename"),
        "move" => ToolUtils.GetString("LibraryGroupMove"),
        "split" => ToolUtils.GetString("LibraryGroupSplit"),
        "merge" => ToolUtils.GetString("LibraryGroupMerge"),
        _ => key
    };

    private static string YesNo(bool value) => value ? ToolUtils.GetString("LibraryReviewYes") : ToolUtils.GetString("LibraryReviewNo");

    private string Describe(ReviewItem row)
    {
        var plan = row.Plan;
        var proposal = plan.Proposal;
        var details = new StringBuilder().Append('#').Append(proposal.MusicId).Append(' ');
        if (row.Path == null) return details.Append(ToolUtils.GetString("LibraryReviewExcluded")).ToString();
        details.AppendLine(Quote(row.Path));
        void Difference(string key, string? old, string? value)
        {
            if (_review.Undo) (old, value) = (value, old);
            details.Append(Label(key)).Append("  ").Append(Quote(old)).Append(" → ").AppendLine(Quote(value));
        }
        if (plan.Edit is { } edit)
        {
            details.Append(Quote(edit.Title)).Append(" / ").Append(Quote(edit.Artist)).Append(" / ").AppendLine(Quote(edit.Album));
            foreach (var (key, value) in proposal.Fields!)
                if (row.Remaining == null || row.Remaining.Contains(key)) Difference(key, plan.Before![key], value);
            if (edit.Baseline != null && (row.Remaining == null || row.Remaining.Contains("additionalBaseline")))
            {
                details.AppendLine(ToolUtils.GetString("LibraryReviewBaseline"));
                foreach (var (key, tag) in edit.Baseline.Tags) Difference(key, edit.Baseline.Unread[key], tag);
            }
            if (edit.Group?.Impact is { } group)
            {
                if (row.RestoreGroup is { } restore)
                    details.AppendFormat(CultureInfo.CurrentCulture, ToolUtils.GetString("LibraryUndoGroupImpact"),
                        Label(group.Action), restore.FromSongId, restore.ToSongId, group.MusicIds, group.MovingEntries,
                        group.PlaylistEntries, YesNo(restore.RemoveCreatedSong), YesNo(restore.RemoveCreatedOverride)).AppendLine();
                else
                    details.AppendFormat(CultureInfo.CurrentCulture, ToolUtils.GetString("LibraryGroupImpact"),
                        Label(group.Action), group.SourceSongId, group.TargetSongId, group.MusicIds, group.MovingEntries,
                        group.PlaylistEntries, YesNo(group.PreserveLyrics), YesNo(group.ExcludeAutomatic), YesNo(group.CombinesFavorites)).AppendLine();
            }
            if (edit.File is { } file)
            {
                details.AppendLine(ToolUtils.GetString("LibraryReviewFile"));
                foreach (var (key, value) in proposal.Fields!) Difference(key, file.Tags[key], value);
            }
        }
        if (proposal.Lines is { } lines)
            foreach (var line in lines) Difference("#" + line.Id, null, line.Text);
        details.Append(ToolUtils.GetString("LibraryReviewEvidence")).Append(' ').Append(Quote(proposal.Evidence));
        return details.ToString();
    }
}
