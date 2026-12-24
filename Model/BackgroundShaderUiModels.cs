#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using AnimatedWin2dControls.Background;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Model;

public sealed class BackgroundShaderOptionItem
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public bool IsPlugin { get; init; }
    public BackgroundShaderStatus Status { get; init; }
    public string? BadgeText { get; init; }
    public string? PluginDirectory { get; init; }
    public string? ErrorMessage { get; init; }
    public bool HasIssue => Status != BackgroundShaderStatus.Ready;
    public Visibility BadgeVisibility => string.IsNullOrWhiteSpace(BadgeText) ? Visibility.Collapsed : Visibility.Visible;

    public override string ToString() => DisplayName;
}

public sealed partial class ShaderParameterItemViewModel : ObservableObject
{
    private readonly Action<string, double> _onChanged;
    private double _value;

    public string Key { get; }
    public string Label { get; }
    public ShaderParameterType Type { get; }
    public double DefaultValue { get; }
    public double Min { get; }
    public double Max { get; }
    public double Step { get; }
    public IReadOnlyList<string> Choices { get; }

    public ShaderParameterItemViewModel(
        ShaderParameterDefinition definition,
        double currentValue,
        string cultureName,
        Action<string, double> onChanged)
    {
        Key = definition.Key;
        Label = definition.ResolveLabel(cultureName);
        Type = definition.Type;
        DefaultValue = definition.DefaultValue;
        Min = definition.Min;
        Max = definition.Max;
        Step = definition.Step;
        _onChanged = onChanged;

        if (definition.Type == ShaderParameterType.Choice && definition.Choices is { Count: > 0 } rawChoices)
        {
            var list = new List<string>(rawChoices.Count);
            for (int i = 0; i < rawChoices.Count; i++)
                list.Add(definition.ResolveChoiceLabel(i, cultureName));
            Choices = list;
        }
        else
        {
            Choices = [];
        }

        _value = Normalize(currentValue);
    }

    public double DoubleValue
    {
        get => _value;
        set
        {
            double normalized = Normalize(value);
            if (Math.Abs(normalized - _value) < 1e-9)
                return;
            _value = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FormattedValue));
            OnPropertyChanged(nameof(BoolValue));
            OnPropertyChanged(nameof(ChoiceIndex));
            _onChanged(Key, normalized);
        }
    }

    public void SyncValue(double value)
    {
        double normalized = Normalize(value);
        if (Math.Abs(normalized - _value) < 1e-9)
            return;
        _value = normalized;
        OnPropertyChanged(nameof(DoubleValue));
        OnPropertyChanged(nameof(FormattedValue));
        OnPropertyChanged(nameof(BoolValue));
        OnPropertyChanged(nameof(ChoiceIndex));
    }

    public bool BoolValue
    {
        get => _value >= 0.5;
        set => DoubleValue = value ? 1.0 : 0.0;
    }

    public int ChoiceIndex
    {
        get => Choices.Count == 0 ? 0 : Math.Clamp((int)Math.Round(_value), 0, Choices.Count - 1);
        set
        {
            if (value >= 0 && value < Choices.Count)
                DoubleValue = value;
        }
    }

    public string FormattedValue
        => Step >= 1.0
            ? Math.Round(_value).ToString("F0", CultureInfo.InvariantCulture)
            : Step >= 0.1
                ? _value.ToString("F1", CultureInfo.InvariantCulture)
                : _value.ToString("F2", CultureInfo.InvariantCulture);

    private double Normalize(double value)
    {
        if (!double.IsFinite(value))
            return Min;
        return Type switch
        {
            ShaderParameterType.Toggle => value >= 0.5 ? 1.0 : 0.0,
            ShaderParameterType.Choice => Choices.Count > 0 ? Math.Clamp(Math.Round(value), 0, Choices.Count - 1) : 0.0,
            _ => Math.Clamp(value, Min, Max)
        };
    }
}

public sealed partial class ShaderParameterTemplateSelector : DataTemplateSelector
{
    public DataTemplate? SliderTemplate { get; set; }
    public DataTemplate? ToggleTemplate { get; set; }
    public DataTemplate? ChoiceTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
    {
        if (item is ShaderParameterItemViewModel param)
        {
            return param.Type switch
            {
                ShaderParameterType.Toggle => ToggleTemplate ?? base.SelectTemplateCore(item, container),
                ShaderParameterType.Choice => ChoiceTemplate ?? base.SelectTemplateCore(item, container),
                _ => SliderTemplate ?? base.SelectTemplateCore(item, container),
            };
        }
        return base.SelectTemplateCore(item, container);
    }
}

public static class BackgroundShaderOptionFactory
{
    public static BackgroundShaderOptionItem CreateOptionItem(BackgroundShaderDescriptor desc, string cultureName)
    {
        string name = desc.IsBuiltIn
            ? ResolveBuiltInDisplayName(desc.Id)
            : desc.ResolveLocalizedName(cultureName);

        string? badge = desc.Status switch
        {
            BackgroundShaderStatus.Quarantined => ToolUtils.GetString("ShaderPluginStatusQuarantined"),
            BackgroundShaderStatus.DuplicateId => ToolUtils.GetString("ShaderPluginStatusDuplicate"),
            BackgroundShaderStatus.UnsupportedHostVersion => ToolUtils.GetString("ShaderPluginStatusUnsupported"),
            BackgroundShaderStatus.ManifestInvalid or BackgroundShaderStatus.CompileFailed => ToolUtils.GetString("ShaderPluginStatusError"),
            _ => null
        };

        return new BackgroundShaderOptionItem
        {
            Id = desc.Id,
            DisplayName = name,
            IsPlugin = !desc.IsBuiltIn,
            Status = desc.Status,
            BadgeText = badge,
            PluginDirectory = desc.PluginDirectory,
            ErrorMessage = desc.ErrorMessage
        };
    }

    private static string ResolveBuiltInDisplayName(string id) => id.ToLowerInvariant() switch
    {
        BackgroundShaderId.Fluid => ToolUtils.GetString("BackgroundShaderName_Fluid"),
        BackgroundShaderId.PS3XMB => ToolUtils.GetString("BackgroundShaderName_PS3XMB"),
        BackgroundShaderId.RotatingMesh => ToolUtils.GetString("BackgroundShaderName_RotatingMesh"),
        BackgroundShaderId.LiquidFlow => ToolUtils.GetString("BackgroundShaderName_LiquidFlow"),
        BackgroundShaderId.WavyBackground => ToolUtils.GetString("BackgroundShaderName_WavyBackground"),
        _ => id
    };
}
