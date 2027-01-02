using HVLab.ViewModels;
using Microsoft.UI.Xaml;

namespace HVLab.Helpers;

/// <summary>
/// x:Bind functions of the import page: icon of an item's status, and which of the tinted icons shows (each has its theme
/// brush in XAML, so it follows the theme set on the window).
/// </summary>
public static class RelinkUi
{
    public static string Glyph(RelinkItemStatus status) => status switch
    {
        RelinkItemStatus.Ready      => "",   // CheckMark
        RelinkItemStatus.Done       => "",   // Completed
        RelinkItemStatus.Blocked    => "",   // Warning
        RelinkItemStatus.Running    => "",   // Play
        RelinkItemStatus.Failed     => "",   // ErrorBadge
        _                           => "",   // Info (already registered)
    };

    public static Visibility Success(RelinkItemStatus s) => Show(s is RelinkItemStatus.Ready or RelinkItemStatus.Done);
    public static Visibility Caution(RelinkItemStatus s) => Show(s is RelinkItemStatus.Blocked or RelinkItemStatus.Running);
    public static Visibility Critical(RelinkItemStatus s) => Show(s is RelinkItemStatus.Failed);
    public static Visibility Neutral(RelinkItemStatus s) => Show(s is RelinkItemStatus.Registered);

    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}
