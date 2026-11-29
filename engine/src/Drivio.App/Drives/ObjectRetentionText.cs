using System.Globalization;
using System.Text;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>Formats the independently readable object-retention and legal-hold statuses for the item dialog.</summary>
internal static class ObjectRetentionText
{
    public static string Format(ObjectRetentionInfo info, ILocalizer text)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(text);

        var lines = new StringBuilder();
        lines.Append(text[UiStringKeys.Items.ObjectRetentionPeriod]).Append(": ");
        if (info.RetentionStatus != ObjectRetentionReadStatus.Available)
        {
            lines.Append(Status(info.RetentionStatus, text));
        }
        else
        {
            lines.AppendLine();
            lines.Append(text[UiStringKeys.Items.ObjectRetentionMode]).Append(": ")
                .Append(info.Mode switch
                {
                    ObjectRetentionMode.Governance => text[UiStringKeys.Items.ObjectRetentionGovernance],
                    ObjectRetentionMode.Compliance => text[UiStringKeys.Items.ObjectRetentionCompliance],
                    _ => text[UiStringKeys.Items.ObjectRetentionNotConfigured],
                });
            if (info.RetainUntilUtc is { } until)
            {
                lines.AppendLine();
                lines.Append(text[UiStringKeys.Items.ObjectRetentionUntil]).Append(": ")
                    .Append(until.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
            }
            if (info.EventHold is { } eventHold)
            {
                lines.AppendLine();
                lines.Append(text[UiStringKeys.Items.ObjectRetentionEventHold]).Append(": ")
                    .Append(YesNo(eventHold, text));
            }
            if (info.EventHoldDurationDays is { } days)
            {
                lines.AppendLine();
                lines.Append(text[UiStringKeys.Items.ObjectRetentionEventHoldDays]).Append(": ")
                    .Append(days.ToString(CultureInfo.CurrentCulture));
            }
            if (info.EventHoldDurationYears is { } years)
            {
                lines.AppendLine();
                lines.Append(text[UiStringKeys.Items.ObjectRetentionEventHoldYears]).Append(": ")
                    .Append(years.ToString(CultureInfo.CurrentCulture));
            }
        }

        lines.AppendLine().AppendLine();
        lines.Append(text[UiStringKeys.Items.ObjectRetentionLegalHold]).Append(": ")
            .Append(info.LegalHoldStatus == ObjectRetentionReadStatus.Available && info.LegalHold is { } held
                ? YesNo(held, text) : Status(info.LegalHoldStatus, text));
        return lines.ToString();
    }

    private static string YesNo(bool value, ILocalizer text) =>
        text[value ? UiStringKeys.Items.ObjectRetentionYes : UiStringKeys.Items.ObjectRetentionNo];

    private static string Status(ObjectRetentionReadStatus status, ILocalizer text) => status switch
    {
        ObjectRetentionReadStatus.NotConfigured => text[UiStringKeys.Items.ObjectRetentionNotConfigured],
        ObjectRetentionReadStatus.Unsupported => text[UiStringKeys.Items.ObjectRetentionUnsupported],
        ObjectRetentionReadStatus.AccessDenied => text[UiStringKeys.Items.ObjectRetentionAccessDenied],
        _ => text[UiStringKeys.Items.ObjectRetentionUnknown],
    };
}
