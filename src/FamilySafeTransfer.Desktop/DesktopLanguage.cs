global using static FamilySafeTransfer.Desktop.DesktopLanguage;

using System.Security;
using Microsoft.Win32;
using Microsoft.UI.Xaml;

namespace FamilySafeTransfer.Desktop;

internal enum InterfaceLanguage { Arabic, English }

internal readonly record struct UiPhrase(string Arabic, string English)
{
    internal string Value => L(Arabic, English);
    public static implicit operator UiPhrase(string neutral) => new(neutral, neutral);
    public static UiPhrase operator +(UiPhrase first, UiPhrase second) =>
        new(first.Arabic + second.Arabic, first.English + second.English);
}

/// <summary>UI only: neither file names nor transfer state or Windows UI language are changed.</summary>
internal static class DesktopLanguage
{
    private const string PreferenceKey = @"Software\SmartPhoneTransfer";
    private const string PreferenceName = "InterfaceLanguage";

    internal static InterfaceLanguage ActiveLanguage { get; private set; }
    internal static bool IsEnglish => ActiveLanguage == InterfaceLanguage.English;
    internal static string LanguageTag => IsEnglish ? "en" : "ar";
    internal static FlowDirection ReadingDirection => IsEnglish ? FlowDirection.LeftToRight : FlowDirection.RightToLeft;
    internal static TextAlignment NameTextAlignment => IsEnglish ? TextAlignment.Left : TextAlignment.Right;

    internal static string L(string arabic, string english) => IsEnglish ? english : arabic;
    internal static UiPhrase P(string arabic, string english) => new(arabic, english);

    internal static InterfaceLanguage FromPreference(object? value) => value is "en"
        ? InterfaceLanguage.English : InterfaceLanguage.Arabic;

    internal static void SetLanguage(InterfaceLanguage value) => ActiveLanguage = value;

    internal static void ReadLocalPreference()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PreferenceKey);
            SetLanguage(FromPreference(key?.GetValue(PreferenceName)));
        }
        catch (Exception error) when (IsPreferenceFailure(error)) { /* Keep the default. */ }
    }

    internal static bool SaveLocalPreference()
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(PreferenceKey);
            key.SetValue(PreferenceName, LanguageTag, RegistryValueKind.String);
            return true;
        }
        catch (Exception error) when (IsPreferenceFailure(error)) { return false; }
    }

    private static bool IsPreferenceFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException;
}
