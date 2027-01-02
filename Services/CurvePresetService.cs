using BassPlayerIpc.Shared;
using Microsoft.Windows.Storage.Pickers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public sealed class CurvePresetService
{
    private static string PathName
    {
        get
        {
            try
            {
                string userProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string appFolderPath = Path.Combine(userProfilePath, "OriginalSoundPlayer", "Settings");
                if (!Directory.Exists(appFolderPath))
                {
                    Directory.CreateDirectory(appFolderPath);
                }
                return Path.Combine(appFolderPath, "ConvolutionCurves.json");
            }
            catch
            {
                return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "ConvolutionCurves.json");
            }
        }
    }

    internal async Task<string?> PickImportAsync(CancellationToken token)
    {
        var picker = new FileOpenPicker(App.MainWindow.AppWindow.Id);
        picker.FileTypeFilter.Add(".json");
        return (await picker.PickSingleFileAsync().AsTask(token))?.Path;
    }

    internal async Task<string?> PickExportAsync(string name, CancellationToken token)
    {
        var picker = new FileSavePicker(App.MainWindow.AppWindow.Id)
        {
            SuggestedFileName = ToolUtils.SanitizeFileName(name, Path.GetInvalidFileNameChars())
        };
        picker.FileTypeChoices.Add("JSON", new[] { ".json" });
        var file = await picker.PickSaveFileAsync().AsTask(token);
        if (file is null) return null;
        // A single exported preset must never replace the local collection.
        if (string.Equals(file.Path, PathName, StringComparison.OrdinalIgnoreCase)) throw new IOException();
        return file.Path;
    }

    public async Task<List<CurvePreset>> LoadAsync()
    {
        if (!File.Exists(PathName)) return [];
        if (new FileInfo(PathName).Length > 256 * 1024) throw new InvalidDataException();
        var presets = JsonSerializer.Deserialize(await File.ReadAllTextAsync(PathName), CurvePresetJsonContext.Default.ListCurvePreset) ?? [];
        if (presets.Count > 100) throw new InvalidDataException();
        foreach (var preset in presets)
        {
            if (preset == null || string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Length > 80) throw new InvalidDataException();
            CorrectionCurve.Parse(preset.Points);
        }
        return presets.Select(p => p with { Points = CorrectionCurve.Encode(CorrectionCurve.Parse(p.Points)) }).ToList();
    }
    public async Task SaveAsync(List<CurvePreset> presets)
    {
        await File.WriteAllTextAsync(PathName + ".tmp", JsonSerializer.Serialize(presets, CurvePresetJsonContext.Default.ListCurvePreset));
        File.Move(PathName + ".tmp", PathName, true);
    }
}
