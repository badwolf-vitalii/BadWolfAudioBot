using System.Windows;

namespace BadWolfAudioBot;

internal static class ThemeManager
{
    internal static void Apply(bool dark)
    {
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        var name = dark ? "Dark" : "Light";
        var palette = new ResourceDictionary
        {
            Source = new Uri($"/BadWolfAudioBot;component/Themes/{name}.xaml", UriKind.Relative)
        };
        // Keep shared control templates and replace only their dynamic palette.
        dictionaries[0] = palette;
    }
}
