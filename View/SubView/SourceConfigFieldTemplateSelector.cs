#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView;

public sealed class SourceConfigFieldTemplateSelector : DataTemplateSelector
{
    public DataTemplate? UrlTemplate { get; set; }
    public DataTemplate? TextTemplate { get; set; }
    public DataTemplate? SecretTemplate { get; set; }
    public DataTemplate? ToggleTemplate { get; set; }
    public DataTemplate? ChoiceTemplate { get; set; }
    public DataTemplate? NumberTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
    {
        if (item is not SourceConfigFieldItemViewModel field)
            return TextTemplate;

        return field.FieldType switch
        {
            SourceConfigFieldType.Url => UrlTemplate ?? TextTemplate,
            SourceConfigFieldType.Secret => SecretTemplate ?? TextTemplate,
            SourceConfigFieldType.Toggle => ToggleTemplate ?? TextTemplate,
            SourceConfigFieldType.Choice => ChoiceTemplate ?? TextTemplate,
            SourceConfigFieldType.Number => NumberTemplate ?? TextTemplate,
            _ => TextTemplate
        };
    }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
