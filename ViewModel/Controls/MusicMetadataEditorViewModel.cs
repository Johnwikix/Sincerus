using CommunityToolkit.Mvvm.ComponentModel;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.ViewModel;

/// <summary>拥有音乐属性的编辑草稿；取消和失败不向共享曲目发布标签。</summary>
public sealed partial class MusicMetadataEditorViewModel : ObservableObject
{
    partial void TrackEdits();
    partial void ResetEdits();
    partial void CheckManualEdits(ref bool touched);
    partial void IncludeEdits(Music snapshot);
    private readonly Music _source;
    // 播放器可原地刷新 _source。草稿的基线必须独立，才能区分外部提交和用户输入。
    private readonly record struct Tags(string Title, string Artist, string Album, int Year, int Track, int Disc,
        AdditionalMusicMetadata Additional)
    {
        public static Tags From(Music music) => new(music.Title, music.Author, music.Album, music.Year,
            music.TrackNumber, music.DiskNumber, AdditionalMusicMetadata.From(music));
    }
    private Tags _initial;
    private bool _loadingTags;

    /// <summary>获取仅供窗口编辑的曲目标签草稿。</summary>
    public Music Draft { get; }
    /// <summary>获取当前版本是否有未保存的标签输入。</summary>
    public bool HasChanges
    {
        get
        {
            // 改走再改回后按下保存，仍是用户对这个字段的确认，需要提交归属变化。
            bool touched = false;
            CheckManualEdits(ref touched);
            return touched || Tags.From(Draft) != _initial;
        }
    }

    /// <summary>初始化曲目属性草稿。</summary>
    public MusicMetadataEditorViewModel(Music source)
    {
        _source = source;
        Draft = Copy(source);
        TrackEdits();
        _initial = Tags.From(source);
    }

    /// <summary>在窗口尚未开放编辑时应用从文件补读且已入库的标签。</summary>
    /// <returns>标签值发生变化时为 <see langword="true" />；仅补齐已知空状态时为 <see langword="false" />。</returns>
    public bool ApplyLoaded(AdditionalMusicMetadata tags)
    {
        if (_source.MetadataRevision > Draft.MetadataRevision) return false;
        bool changed = AdditionalMusicMetadata.From(_source) != tags;
        tags.ApplyTo(_source);
        if (AdditionalMusicMetadata.From(Draft) == _initial.Additional)
        {
            _loadingTags = true;
            try { tags.ApplyTo(Draft); }
            finally { _loadingTags = false; }
            _initial = _initial with { Additional = tags };
        }
        return changed;
    }

    /// <summary>生成与后续输入隔离的保存快照，未采集的空标签不会被当作清除指令。</summary>
    public Music Capture()
    {
        var snapshot = Copy(Draft);
        snapshot.AdditionalMetadataRead = Draft.AdditionalMetadataRead ||
            AdditionalMusicMetadata.From(Draft) != _initial.Additional;
        IncludeEdits(snapshot);
        return snapshot;
    }

    /// <summary>仅在没有输入草稿时接受扫描后的标签和修订，避免覆盖用户输入。</summary>
    public void ApplyReloaded(Music latest)
    {
        if (HasChanges || latest.MetadataRevision <= Draft.MetadataRevision) return;
        Draft.SongId = latest.SongId;
        Draft.Title = latest.Title;
        Draft.Author = latest.Author;
        Draft.Album = latest.Album;
        Draft.Year = latest.Year;
        Draft.TrackNumber = latest.TrackNumber;
        Draft.DiskNumber = latest.DiskNumber;
        Draft.CoverOverridePath = latest.CoverOverridePath;
        Draft.ImageHash = latest.ImageHash;
        AdditionalMusicMetadata.From(latest).ApplyTo(Draft);
        Draft.AdditionalMetadataRead = latest.AdditionalMetadataRead;
        AcceptSaved(latest);
    }

    /// <summary>提交成功后发布快照，并返回当前草稿是否仍与保存内容一致。</summary>
    public bool AcceptSaved(Music snapshot)
    {
        // 等待译文回调期间另一窗口可能已经提交。发布对象与本窗口草稿分别比对，不能回拨任一版本。
        if (_source.MetadataRevision <= snapshot.MetadataRevision)
        {
            _source.TitleFromFileName = snapshot.TitleFromFileName;
            _source.Title = snapshot.Title;
            _source.Author = snapshot.Author;
            _source.Album = snapshot.Album;
            _source.Year = snapshot.Year;
            _source.TrackNumber = snapshot.TrackNumber;
            _source.DiskNumber = snapshot.DiskNumber;
            _source.UpdateTime = snapshot.UpdateTime;
            _source.ImageHash = snapshot.ImageHash;
            _source.CoverOverridePath = snapshot.CoverOverridePath;
            if (snapshot.AdditionalMetadataRead) AdditionalMusicMetadata.From(snapshot).ApplyTo(_source);
            _source.MetadataRevision = snapshot.MetadataRevision;
        }
        if (Draft.MetadataRevision > snapshot.MetadataRevision) return false;
        _initial = Tags.From(snapshot);
        bool unchanged = Tags.From(Draft) == _initial;
        Draft.TitleFromFileName = snapshot.TitleFromFileName;
        Draft.CoverOverridePath = snapshot.CoverOverridePath;
        Draft.ImageHash = snapshot.ImageHash;
        Draft.MetadataRevision = snapshot.MetadataRevision;
        Draft.UpdateTime = snapshot.UpdateTime;
        if (snapshot.AdditionalMetadataRead) Draft.AdditionalMetadataRead = true;
        if (unchanged) ResetEdits();
        return unchanged;
    }

    private static Music Copy(Music source)
    {
        var copy = new Music
        {
            Id = source.Id, SongId = source.SongId, MetadataRevision = source.MetadataRevision,
            SourceId = source.SourceId, Path = source.Path, UpdateTime = source.UpdateTime,
            CuePath = source.CuePath, CueTrackNo = source.CueTrackNo, IsCueContainer = source.IsCueContainer,
            StartSample = source.StartSample, EndSample = source.EndSample, SampleRate = source.SampleRate, Duration = source.Duration,
            CoverOverridePath = source.CoverOverridePath, ImageHash = source.ImageHash,
            CoverAudioWriteTicks = source.CoverAudioWriteTicks, CoverSourceStamp = source.CoverSourceStamp,
            TitleFromFileName = source.TitleFromFileName,
            Title = source.Title,
            Author = source.Author,
            Album = source.Album,
            Year = source.Year,
            TrackNumber = source.TrackNumber,
            DiskNumber = source.DiskNumber
        };
        if (source.AdditionalMetadataRead || !AdditionalMusicMetadata.From(source).IsEmpty)
            AdditionalMusicMetadata.From(source).ApplyTo(copy);
        return copy;
    }
}
