using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using MahApps.Metro.Controls;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>User interaction for link options, selecting a listed link and explicitly copying it.</summary>
internal interface IItemShareLinkInteraction
{
    ShareLinkRequest? ChooseOptions(ShareLinkSupport support);

    int? ChooseLinkToRevoke(IReadOnlyList<ShareLink> links);

    bool Copy(Uri link);
}

internal sealed class ItemShareLinkInteraction(Window? owner, ILocalizer text) : IItemShareLinkInteraction
{
    public ShareLinkRequest? ChooseOptions(ShareLinkSupport support)
    {
        var content = new StackPanel { Margin = new Thickness(18) };
        MetroWindow window = CreateWindow(UiStringKeys.Items.LinkOptions, "ItemShareLink_Options", content);
        var audience = AddChoices(content, UiStringKeys.Items.LinkAudience, "ItemShareLink_Audience",
            support.Audiences.Prepend(ShareLinkAudience.Default).Distinct(), AudienceKey);
        var role = AddChoices(content, UiStringKeys.Items.LinkRole, "ItemShareLink_Role",
            support.Roles.Prepend(ShareLinkRole.Default).Distinct(), RoleKey);
        if (audience is not null && role is not null)
        {
            audience.SelectionChanged += (_, _) =>
            {
                bool existing = Selection(audience, ShareLinkAudience.Default) == ShareLinkAudience.ExistingAccess;
                if (existing)
                    role.SelectedIndex = 0;
                role.IsEnabled = !existing;
            };
        }

        var hours = new TextBox { MaxLength = 8, FlowDirection = FlowDirection.LeftToRight };
        if (support.Expiration)
            AddField(content, UiStringKeys.Items.LinkValidHours, "ItemShareLink_Hours", hours);
        var password = new PasswordBox();
        if (support.Password)
            AddField(content, ProviderStringKeys.Prompts.FieldPassword, "ItemShareLink_Password", password);

        content.Children.Add(new TextBlock
        {
            Text = text[UiStringKeys.Items.LinkOptionsNote],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        });
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap };
        content.Children.Add(problem);

        ShareLinkRequest? request = null;
        Button submit = Button(EngineStringKeys.Items.CreateShareLink, "ItemShareLink_Create");
        submit.IsDefault = true;
        submit.Click += (_, _) =>
        {
            DateTimeOffset? expiry = null;
            if (!string.IsNullOrWhiteSpace(hours.Text))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                int maxHours = (int)(DateTimeOffset.MaxValue - now).TotalHours - 24;
                string digits = string.Concat(hours.Text.Trim().Select(character =>
                {
                    int digit = CharUnicodeInfo.GetDecimalDigitValue(character);
                    return digit < 0 ? character : (char)('0' + digit);
                }));
                if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int duration) || duration <= 0 || duration > maxHours)
                {
                    problem.Text = text.Format(ProviderStringKeys.Validation.OutOfRange, 1, maxHours);
                    hours.Focus();
                    return;
                }

                expiry = now.AddHours(duration);
            }

            string secret = support.Password ? password.Password : string.Empty;
            request = new ShareLinkRequest
            {
                Audience = Selection(audience, ShareLinkAudience.Default),
                Role = Selection(role, ShareLinkRole.Default),
                ExpiresUtc = expiry,
                Password = secret.Length == 0 ? null : secret,
                ReuseExisting = expiry is null && secret.Length == 0,
            };
            window.DialogResult = true;
        };
        content.Children.Add(Buttons(submit, Cancel()));
        window.Closed += (_, _) => password.Clear();
        return window.ShowDialog() == true ? request : null;
    }

    public int? ChooseLinkToRevoke(IReadOnlyList<ShareLink> links)
    {
        var content = new StackPanel { Margin = new Thickness(18) };
        MetroWindow window = CreateWindow(UiStringKeys.Items.LinkTitle, "ItemShareLink_List", content);
        var list = new ListBox
        {
            MinHeight = 75,
            MaxHeight = 260,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetAutomationId(list, "ItemShareLink_Links");
        AutomationProperties.SetName(list, text[UiStringKeys.Items.LinkTitle]);
        for (int index = 0; index < links.Count; index++)
            list.Items.Add(new TextBlock { Text = Describe(links[index], index), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(list);

        Button copy = Button(EngineStringKeys.Items.CopyLink, "ItemShareLink_Copy");
        Button revoke = Button(UiStringKeys.Items.LinkRevoke, "ItemShareLink_Revoke");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        content.Children.Add(status);
        copy.Click += (_, _) =>
        {
            if (list.SelectedIndex >= 0)
                status.Text = text[Copy(links[list.SelectedIndex].Url) ? UiStringKeys.Items.LinkCopied : UiStringKeys.Items.LinkCopyFailed];
        };
        revoke.Click += (_, _) => window.DialogResult = true;
        list.SelectionChanged += (_, _) =>
        {
            status.Text = string.Empty;
            copy.IsEnabled = list.SelectedIndex >= 0;
            revoke.IsEnabled = list.SelectedIndex >= 0 && links[list.SelectedIndex].RevocationMarker is { Length: > 0 };
        };
        list.SelectedIndex = 0;
        content.Children.Add(Buttons(copy, revoke, Cancel()));
        window.Loaded += (_, _) => list.Focus();
        return window.ShowDialog() == true ? list.SelectedIndex : null;
    }

    public bool Copy(Uri link)
    {
        try
        {
            Clipboard.SetText(link.AbsoluteUri);
            return true;
        }
        catch (ExternalException)
        {
            // Another process can hold the clipboard.
            return false;
        }
    }

    private string Describe(ShareLink link, int index)
    {
        // The URL can contain a bearer token. Only the copy action exposes it.
        var parts = new List<string> { (index + 1).ToString(text.Culture) + "." };
        if (link.Audience != ShareLinkAudience.Default)
            parts.Add(text[AudienceKey(link.Audience)]);
        if (link.Role != ShareLinkRole.Default)
            parts.Add(text[RoleKey(link.Role)]);
        if (link.ExpiresUtc is { } expiry)
            parts.Add(expiry.ToLocalTime().ToString("g", text.Culture));
        if (link.HasPassword)
            parts.Add(text[ProviderStringKeys.Prompts.FieldPassword]);
        return string.Join(" · ", parts);
    }

    private MetroWindow CreateWindow(string titleKey, string id, FrameworkElement content)
    {
        var window = new MetroWindow
        {
            Title = text[titleKey].TrimEnd('…'),
            Owner = owner,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            FlowDirection = text.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            Language = XmlLanguage.GetLanguage(text.Culture.IetfLanguageTag),
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        AutomationProperties.SetAutomationId(window, id);
        return window;
    }

    private ComboBox? AddChoices<T>(Panel content, string caption, string id, IEnumerable<T> values, Func<T, string> key)
        where T : struct, Enum
    {
        var selector = new ComboBox();
        foreach (T value in values)
            selector.Items.Add(new ComboBoxItem { Content = text[key(value)], Tag = value });
        if (selector.Items.Count <= 1)
            return null;

        selector.SelectedIndex = 0;
        AddField(content, caption, id, selector);
        return selector;
    }

    private void AddField(Panel content, string caption, string id, Control field)
    {
        AutomationProperties.SetAutomationId(field, id);
        AutomationProperties.SetName(field, text[caption]);
        content.Children.Add(new Label { Content = text[caption], Target = field, Padding = new Thickness(0, 8, 0, 2) });
        content.Children.Add(field);
    }

    private Button Button(string key, string id)
    {
        var button = new Button { Content = text[key], MinWidth = 84, Margin = new Thickness(6, 4, 0, 0) };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private Button Cancel()
    {
        Button button = Button(UiStringKeys.Common.Cancel, "ItemShareLink_Cancel");
        button.IsCancel = true;
        return button;
    }

    private static Panel Buttons(params Button[] buttons)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        foreach (Button button in buttons)
            panel.Children.Add(button);
        return panel;
    }

    private static T Selection<T>(ComboBox? box, T fallback) where T : struct, Enum =>
        box?.SelectedItem is ComboBoxItem { Tag: T value } ? value : fallback;

    private static string AudienceKey(ShareLinkAudience audience) => audience switch
    {
        ShareLinkAudience.Anyone => UiStringKeys.Items.LinkAudienceAnyone,
        ShareLinkAudience.Organization => UiStringKeys.Items.LinkAudienceOrganization,
        ShareLinkAudience.ExistingAccess => UiStringKeys.Items.LinkAudienceExisting,
        _ => SettingsStringKeys.Sections.RestoreDefault,
    };

    private static string RoleKey(ShareLinkRole role) => role switch
    {
        ShareLinkRole.View => UiStringKeys.Items.LinkRoleView,
        ShareLinkRole.Edit => UiStringKeys.Items.LinkRoleEdit,
        _ => SettingsStringKeys.Sections.RestoreDefault,
    };
}
