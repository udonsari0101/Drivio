#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Drivio.App.Hosting;

/// <summary>
/// Development switch for the recoverable-error path (Debug builds only; Release has no such code).
/// DRIVIO_DEBUG_FAULT=layout:N:S inserts, S seconds after start, an element whose measure throws N times, like the
/// XamlParseException a client logged while laying out the sign-in wait. DRIVIO_DEBUG_FAULT=timer:N:S throws N
/// times from a timer instead. Used to check that one error notice appears and the pointer state is repaired.
/// </summary>
internal static class DebugFaultInjector
{
    public static void Arm(Window window)
    {
        string? spec = Environment.GetEnvironmentVariable("DRIVIO_DEBUG_FAULT");
        if (string.IsNullOrEmpty(spec))
        {
            return;
        }

        string[] parts = spec.Split(':');
        string kind = parts[0];
        int count = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
        int delay = parts.Length > 2 ? int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture) : 8;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
        int thrown = 0;
        timer.Tick += (_, _) =>
        {
            if (kind == "layout")
            {
                timer.Stop();
                if (window.FindName("ContentRoot") is Panel root)
                {
                    root.Children.Add(new ThrowingElement(count));
                }

                return;
            }

            timer.Interval = TimeSpan.FromMilliseconds(600);
            if (++thrown >= count)
            {
                timer.Stop();
            }

            throw new InvalidOperationException("Debug fault from a timer.");
        };
        timer.Start();
    }

    private sealed class ThrowingElement(int count) : FrameworkElement
    {
        private int _left = count;

        protected override Size MeasureOverride(Size availableSize)
        {
            if (_left-- > 0)
            {
                throw new InvalidOperationException("Debug fault during measure.");
            }

            return default;
        }
    }
}
#endif
