using CommunityToolkit.Mvvm.Input;
using System;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class ConvolutionCurveViewModel
{
    private HeadphoneCatalog? _catalog;
    private Task _catalogTask = Task.CompletedTask;
    private string _headphone = "";
    private string _query = "";

    public string[] Suggestions { get => field; private set => SetProperty(ref field, value); } = [];
    public string[] Targets
    {
        get => field;
        private set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(CanSelectTarget)); }
    } = [];
    public bool CanSelectTarget => _open && CanEdit && Targets.Length > 0;
    public string? Target
    {
        get => field;
        set
        {
            if (value != null && !Targets.Contains(value)) return;
            if (SetProperty(ref field, value)) UpdateComparison();
        }
    }
    public string ProfileDescription
    {
        get => field;
        private set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(HasProfileDescription)); }
    } = "";
    public bool HasProfileDescription => ProfileDescription.Length > 0;
    internal HeadphoneCatalog.Comparison? Comparison { get; private set; }
    internal event Action? ComparisonChanged;
    public bool CanApplyHeadphones => _open && CanEdit && !IsPresetBusy && Comparison != null;

    public Task LoadHeadphonesAsync()
    {
        if (!_open || !CanEdit || _catalog != null || !_catalogTask.IsCompleted) return _catalogTask;
        return _catalogTask = LoadCatalogAsync();
    }

    private async Task LoadCatalogAsync()
    {
        HeadphoneCatalog catalog;
        try
        {
            var plugins = await AudioPluginCatalog.GetAsync();
            if (!_open) return;
            catalog = await Task.Run(() => HeadphoneCatalog.Load(plugins));
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Headphone catalog could not be loaded: {0}", error);
            if (_open) ProfileDescription = ToolUtils.GetString("CurveCatalogError");
            return;
        }
        if (!_open) return;
        _catalog = catalog;
        SearchHeadphones(_query);
    }

    public void SearchHeadphones(string text)
    {
        _query = text;
        if (!_open || _catalog == null || !CanEdit) return;
        Suggestions = _catalog.Search(text, 80);
        SelectHeadphone(text);
    }

    public void SelectHeadphone(string text)
    {
        if (!_open || _catalog == null || !CanEdit) return;
        _query = text;
        var targets = _catalog.TargetsFor(text);
        _headphone = targets.Length > 0 ? text : "";
        string? chosen = targets.Contains(Target) ? Target : targets.FirstOrDefault();
        Targets = targets;
        if (Target != chosen) Target = chosen;
        else UpdateComparison();
    }

    private void UpdateComparison()
    {
        Comparison = _catalog?.Compare(_headphone, Target);
        ProfileDescription = Comparison == null
            ? (Suggestions.Length == 0 ? ToolUtils.GetString("CurveNoMatch") : "")
            : string.Format(ToolUtils.GetString("CurveProfileSummary"), Comparison.Measurement.Name + " · " + Comparison.Measurement.Source,
                Comparison.Correction.Min(p => p.GainDb), Comparison.Correction.Max(p => p.GainDb));
        OnPropertyChanged(nameof(CanApplyHeadphones));
        ApplyHeadphonesCommand.NotifyCanExecuteChanged();
        ComparisonChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanApplyHeadphones))]
    private void ApplyHeadphones()
    {
        if (!CanApplyHeadphones || Comparison is not { } comparison) return;

        // Replace only the working curve. Device bindings change on an explicit save.
        _points.Clear();
        _points.AddRange(comparison.Correction);
        string name = $"{comparison.Measurement.Name} · {comparison.Target.Name}";
        PresetName = name.Length <= 80 ? name : comparison.Measurement.Name[..Math.Min(80, comparison.Measurement.Name.Length)];
        SyncNodes();
        Changed();
    }
}
