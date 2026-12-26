namespace WinUIMusicPlayer.Services.AudioAnalysis;

// 分析任务和只读快照必须按同一规则识别 CUE、远端强 ETag 和源版本。
internal static class AnalysisSourceSql
{
    internal const string CueSourceJoin = "LEFT JOIN CueSource cs ON cs.CueSheetId=m.CueSheetId AND cs.Path=m.Path COLLATE NOCASE ";
    internal const string VisibleLocal = "m.SourceId=0 AND COALESCE(m.IsCueContainer,0)=0 AND COALESCE(m.IsMissing,0)=0 AND COALESCE(m.IsDetached,0)=0 " +
        "AND (COALESCE(m.CueTrackNo,0)=0 OR (m.CueMappingActive=1 AND cs.Path IS NOT NULL AND m.SampleRate=cs.SampleRate " +
        "AND m.StartSample>=0 AND m.EndSample>m.StartSample AND m.EndSample<=cs.TotalSamples))";
    internal const string VisibleRemote = "m.SourceId<>0 AND r.Missing=0 AND r.Length>0 AND r.ETag<>'' AND substr(r.ETag,1,2)<>'W/' " +
        "AND EXISTS(SELECT 1 FROM WebDavSource s WHERE s.Id=m.SourceId AND s.Enabled=1)";
    internal const string SourceKeySql =
        "CASE WHEN m.SourceId<>0 THEN m.SourceId||char(31)||r.Href||char(31)||r.ETag||char(31)||r.Modified||char(31)||r.Length " +
        "WHEN COALESCE(m.CueTrackNo,0)=0 THEN m.Path ELSE m.Path||char(31)||m.CueSheetId||char(31)||m.CueTrackNo||char(31)||m.SampleRate " +
        "||char(31)||m.StartSample||char(31)||m.EndSample||char(31)||cs.Length||char(31)||cs.LastWriteUtcTicks END";
    internal const string SourceJoins = "LEFT JOIN RemoteTrack r ON r.MusicId=m.Id " + CueSourceJoin;
    internal const string VisibleSources = "((" + VisibleLocal + ") OR (" + VisibleRemote + "))";
}
