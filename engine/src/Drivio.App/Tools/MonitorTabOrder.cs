using System.Globalization;
using System.Windows.Data;
using Drivio.App.Shell.Navigation;

namespace Drivio.App.Tools;

/// <summary>
/// The order of the Activity tab's second-level tabs (docs/UI.md, "Activity"): Transfers, Pending uploads,
/// Notices, Programs. The view model keeps its tab as a <see cref="MonitorView"/> number (0 programs, 1 transfers,
/// 2 pending uploads, 3 notices); this converter turns it into the position of the tab in the strip and back.
/// </summary>
internal sealed class MonitorTabOrderConverter : IValueConverter
{
    /// <summary>The views in the order of the strip.</summary>
    public static readonly IReadOnlyList<MonitorView> Order = [MonitorView.Transfers, MonitorView.PendingUploads, MonitorView.Notices, MonitorView.Activity];

    /// <summary>The shared instance.</summary>
    public static MonitorTabOrderConverter Instance { get; } = new();

    /// <summary>The position in the strip of a view.</summary>
    /// <param name="view">The view as a number.</param>
    /// <returns>The position; 0 for an unknown view.</returns>
    public static int ToPosition(int view)
    {
        for (int position = 0; position < Order.Count; position++)
        {
            if ((int)Order[position] == view)
            {
                return position;
            }
        }

        return 0;
    }

    /// <summary>The view at a position of the strip.</summary>
    /// <param name="position">The position.</param>
    /// <returns>The view as a number; transfers for a position outside the strip.</returns>
    public static int ToView(int position) => position >= 0 && position < Order.Count ? (int)Order[position] : (int)MonitorView.Transfers;

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int view ? ToPosition(view) : 0;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int position && position >= 0 ? ToView(position) : Binding.DoNothing;
}
