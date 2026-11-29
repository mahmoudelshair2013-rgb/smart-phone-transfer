using System.ComponentModel;
using FamilySafeTransfer.Application;
using Microsoft.UI.Xaml;

namespace FamilySafeTransfer.Desktop;

public sealed class AndroidBrowserItem : INotifyPropertyChanged
{
    public AndroidBrowserItem(AndroidDirectoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
        int separator = entry.Path.Canonical.LastIndexOf('/');
        Name = separator >= 0 ? entry.Path.Canonical[(separator + 1)..] : entry.Path.Canonical;
    }

    public AndroidDirectoryEntry Entry { get; }

    public string Name { get; }

    public string Glyph => Entry.Kind switch
    {
        AndroidDirectoryEntryKind.Directory => "\uE8B7",
        AndroidDirectoryEntryKind.File => "\uE8A5",
        _ => "\uE783",
    };

    public string TypeLabel => Entry.Kind switch
    {
        AndroidDirectoryEntryKind.Directory => L("مجلد", "Folder"),
        AndroidDirectoryEntryKind.File => L("ملف", "File"),
        _ => L("غير مدعوم", "Unsupported"),
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public TextAlignment NameAlignment => NameTextAlignment;

    internal void RefreshLanguage()
    {
        PropertyChanged?.Invoke(this, new(nameof(TypeLabel)));
        PropertyChanged?.Invoke(this, new(nameof(NameAlignment)));
    }
}
