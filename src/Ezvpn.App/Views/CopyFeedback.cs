using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Ezvpn.App.Views;

/// <summary>
/// Confirms a copy-to-clipboard: the copy button's icon turns into a check mark
/// for a moment, so a click that changed nothing visible still reads as done.
/// </summary>
internal static class CopyFeedback
{
    private const string CheckGlyph = "";
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Copy <paramref name="text"/> and flash <paramref name="button"/>, for
    /// values that are not secret. Returns null, or why the copy failed (another
    /// process can hold the clipboard): nothing flashes then, and a caller whose
    /// value is not selectable on screen should show the reason.
    /// </summary>
    public static string? CopyAndFlash(Button? button, string text)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            return Describe(ex);
        }
        Flash(button);
        return null;
    }

    /// <summary>
    /// Why the clipboard refused. A clipboard failure can carry an empty message;
    /// the HRESULT still names it (0x800401D0 is CLIPBRD_E_CANT_OPEN).
    /// </summary>
    public static string Describe(Exception ex) =>
        string.IsNullOrWhiteSpace(ex.Message) ? $"error 0x{ex.HResult:X8}" : ex.Message;

    /// <summary>
    /// Flash a check mark on a button whose content is a <see cref="FontIcon"/>,
    /// or a panel with one in front of a label.
    /// </summary>
    public static async void Flash(Button? button)
    {
        var icon = button?.Content as FontIcon
            ?? (button?.Content as Panel)?.Children.OfType<FontIcon>().FirstOrDefault();
        if (icon is null || icon.Glyph == CheckGlyph)
        {
            return;
        }
        var original = icon.Glyph;
        icon.Glyph = CheckGlyph;
        // Resumes on the UI thread (WinUI installs a dispatcher sync context).
        await Task.Delay(Duration);
        icon.Glyph = original;
    }
}
