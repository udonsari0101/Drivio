using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Extensions.Logging;

namespace Drivio.App.Shell;

/// <summary>
/// Puts the window's pointer state back in order after an unexpected error, before the error notice appears. An
/// exception that escapes an input or layout pass can leave an element holding the mouse capture, a pop-up
/// (menu, drop-down, tool-tip) open without an owner that still handles input, or a cursor override in place. Over
/// the window the user then clicks into the stale element and sees the wrong cursor or none at all. This undoes
/// exactly those states, logs what it found, and asks WPF to set the cursor again; it never forces a cursor.
/// </summary>
internal static class InputStateRecovery
{
    /// <summary>What was found and undone.</summary>
    /// <param name="ReleasedCapture">The element that held the mouse capture, or <see langword="null"/>.</param>
    /// <param name="ClearedOverride">The cursor override that was in place, or <see langword="null"/>.</param>
    /// <param name="ClosedPopups">How many open pop-ups were closed.</param>
    internal readonly record struct Result(string? ReleasedCapture, string? ClearedOverride, int ClosedPopups)
    {
        /// <summary>True when nothing needed undoing.</summary>
        public bool IsClean => ReleasedCapture is null && ClearedOverride is null && ClosedPopups == 0;
    }

    /// <summary>Releases a stale mouse capture, closes open pop-ups, drops a cursor override and refreshes the cursor.</summary>
    /// <param name="logger">Where to record what was found; <see langword="null"/> for none.</param>
    /// <returns>What was undone.</returns>
    public static Result Recover(ILogger? logger)
    {
        string? capture = null;
        if (Mouse.Captured is { } captured)
        {
            capture = captured.GetType().Name + (captured is FrameworkElement { Name.Length: > 0 } named ? " " + named.Name : string.Empty);
            Mouse.Capture(null);
        }

        int closed = 0;
        foreach (Popup popup in OpenPopups())
        {
            popup.SetCurrentValue(Popup.IsOpenProperty, false);
            closed++;
        }

        string? cursor = null;
        if (Mouse.OverrideCursor is { } overrideCursor)
        {
            cursor = overrideCursor.ToString();
            Mouse.OverrideCursor = null;
        }

        // Let WPF answer WM_SETCURSOR again from the element under the pointer.
        Mouse.UpdateCursor();
        var result = new Result(capture, cursor, closed);
        if (!result.IsClean)
        {
            logger?.LogWarning(
                "After an unexpected error the window's input state was repaired: capture {Capture}, cursor override {Cursor}, pop-ups closed {Popups}.",
                capture ?? "none", cursor ?? "none", closed);
        }

        return result;
    }

    /// <summary>Called when the error notice has closed: the pointer may have moved meanwhile, so the cursor is asked for again.</summary>
    public static void Refresh() => Mouse.UpdateCursor();

    private static IEnumerable<Popup> OpenPopups()
    {
        foreach (PresentationSource source in PresentationSource.CurrentSources.OfType<HwndSource>().ToList())
        {
            if (source.RootVisual is FrameworkElement root
                && root.GetType().Name == "PopupRoot"
                && LogicalTreeHelper.GetParent(root) is Popup { IsOpen: true } popup)
            {
                yield return popup;
            }
            else if (source.RootVisual is FrameworkElement other && VisualTreeHelper.GetParent(other) is null
                && other.Parent is Popup { IsOpen: true } parented)
            {
                yield return parented;
            }
        }
    }
}
