using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace FamilySafeTransfer.Desktop;

public enum WindowsBrowserItemKind
{
    File = 1,
    Directory = 2,
    Unsupported = 3,
}

public sealed record WindowsBrowserItem(
    string Name,
    string FullPath,
    WindowsBrowserItemKind Kind,
    long? Length,
    DateTimeOffset LastWriteTime) : INotifyPropertyChanged
{
    public string Glyph => Kind switch
    {
        WindowsBrowserItemKind.Directory => "\uE8B7",
        WindowsBrowserItemKind.File => "\uE8A5",
        _ => "\uE783",
    };

    public string TypeLabel => Kind switch
    {
        WindowsBrowserItemKind.Directory => L("مجلد", "Folder"),
        WindowsBrowserItemKind.File => FormatLength(Length ?? 0),
        _ => L("رابط/غير مدعوم", "Link or unsupported"),
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public TextAlignment NameAlignment => NameTextAlignment;

    internal void RefreshLanguage()
    {
        PropertyChanged?.Invoke(this, new(nameof(TypeLabel)));
        PropertyChanged?.Invoke(this, new(nameof(NameAlignment)));
    }

    private static string FormatLength(long length)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = length;
        int unit = 0;
        while (value >= 1024d && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }

        return unit == 0
            ? $"{length:N0} {units[unit]}"
            : $"{value:N1} {units[unit]}";
    }
}
