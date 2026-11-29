using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Drivio.Core.FileSystem;
using Drivio.Localization;

namespace Drivio.App.Drives;

/// <summary>One choice for a program that has no explicit access rule.</summary>
internal sealed record ProcessAccessDefaultOption(ProcessAccessDefault Value, string TextKey)
{
    public override string ToString() => Drivio.App.Localization.LocalizationSource.Current.Localizer[TextKey];
}

/// <summary>An editable, persistent allow or deny rule for one program.</summary>
internal sealed partial class ProcessAccessEntryViewModel : ObservableObject
{
    private static long _nextAutomationId;
    private readonly Action _edited;

    public string AutomationPrefix { get; } = "DriveForm_ProcessRule_"
        + Interlocked.Increment(ref _nextAutomationId).ToString(CultureInfo.InvariantCulture);

    public ProcessAccessEntryViewModel(ProcessAccessEntry entry, Action edited, Action<ProcessAccessEntryViewModel> remove)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _edited = edited ?? throw new ArgumentNullException(nameof(edited));
        ArgumentNullException.ThrowIfNull(remove);
        ProcessName = entry.ProcessName;
        Read = entry.Read;
        Write = entry.Write;
        IncludeChildren = entry.IncludeChildren;
        IsFullPath = entry.IsFullPath;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    [ObservableProperty]
    public partial string ProcessName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool Read { get; set; } = true;

    [ObservableProperty]
    public partial bool Write { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeChildren { get; set; }

    [ObservableProperty]
    public partial bool IsFullPath { get; set; }

    public IRelayCommand RemoveCommand { get; }

    public ProcessAccessEntry ToEntry() => new()
    {
        ProcessName = (ProcessName ?? string.Empty).Trim(),
        Read = Read,
        Write = Write,
        IncludeChildren = IncludeChildren,
        IsFullPath = IsFullPath,
    };

    partial void OnProcessNameChanged(string value) => _edited();
    partial void OnReadChanged(bool value) => _edited();
    partial void OnWriteChanged(bool value) => _edited();
    partial void OnIncludeChildrenChanged(bool value) => _edited();
    partial void OnIsFullPathChanged(bool value) => _edited();
}

/// <summary>The drive form's editor for the access policy enforced by the volume.</summary>
internal sealed partial class ProcessAccessPolicyViewModel : ObservableObject
{
    private readonly Action _edited;
    private bool _loading = true;

    public ProcessAccessPolicyViewModel(Action edited)
    {
        _edited = edited ?? throw new ArgumentNullException(nameof(edited));
        DefaultOptions =
        [
            new(ProcessAccessDefault.Allow, UiStringKeys.DriveForm.ProcessAccess.DefaultAllow),
            new(ProcessAccessDefault.Deny, UiStringKeys.DriveForm.ProcessAccess.DefaultDeny),
            new(ProcessAccessDefault.Ask, UiStringKeys.DriveForm.ProcessAccess.DefaultAsk),
        ];
        SelectedDefault = DefaultOptions[2];
        AddGrantedCommand = new RelayCommand(() => Add(Granted));
        AddDeniedCommand = new RelayCommand(() => Add(Denied));
        _loading = false;
    }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial ProcessAccessDefaultOption SelectedDefault { get; set; }

    [ObservableProperty]
    public partial bool DenyUnidentified { get; set; }

    [ObservableProperty]
    public partial bool AllowFileManager { get; set; } = true;

    [ObservableProperty]
    public partial bool AllowXcopy { get; set; }

    [ObservableProperty]
    public partial bool AllowRobocopy { get; set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    public IReadOnlyList<ProcessAccessDefaultOption> DefaultOptions { get; }

    public ObservableCollection<ProcessAccessEntryViewModel> Granted { get; } = [];

    public ObservableCollection<ProcessAccessEntryViewModel> Denied { get; } = [];

    public IRelayCommand AddGrantedCommand { get; }

    public IRelayCommand AddDeniedCommand { get; }

    public void Load(ProcessAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _loading = true;
        try
        {
            Enabled = policy.Enabled;
            SelectedDefault = DefaultOptions.FirstOrDefault(option => option.Value == policy.Default) ?? DefaultOptions[2];
            DenyUnidentified = policy.DenyUnidentified;
            AllowFileManager = policy.AllowFileManager;
            AllowXcopy = policy.AllowXcopy;
            AllowRobocopy = policy.AllowRobocopy;
            Granted.Clear();
            Denied.Clear();
            foreach (ProcessAccessEntry entry in policy.Granted)
            {
                Granted.Add(Row(entry, Granted));
            }

            foreach (ProcessAccessEntry entry in policy.Denied)
            {
                Denied.Add(Row(entry, Denied));
            }

            Error = null;
        }
        finally
        {
            _loading = false;
        }
    }

    public ProcessAccessPolicy Apply() => new()
    {
        Enabled = Enabled,
        Default = SelectedDefault.Value,
        DenyUnidentified = DenyUnidentified,
        AllowFileManager = AllowFileManager,
        AllowXcopy = AllowXcopy,
        AllowRobocopy = AllowRobocopy,
        Granted = [.. Granted.Select(row => row.ToEntry())],
        Denied = [.. Denied.Select(row => row.ToEntry())],
    };

    public void ApplyValidation(string? error) => Error = error;

    private void Add(ObservableCollection<ProcessAccessEntryViewModel> entries)
    {
        entries.Add(Row(new ProcessAccessEntry { ProcessName = string.Empty }, entries));
        Edited();
    }

    private ProcessAccessEntryViewModel Row(ProcessAccessEntry entry, ObservableCollection<ProcessAccessEntryViewModel> entries) =>
        new(entry, Edited, row =>
        {
            if (entries.Remove(row))
            {
                Edited();
            }
        });

    private void Edited()
    {
        if (!_loading)
        {
            _edited();
        }
    }

    partial void OnEnabledChanged(bool value) => Edited();
    partial void OnSelectedDefaultChanged(ProcessAccessDefaultOption value) => Edited();
    partial void OnDenyUnidentifiedChanged(bool value) => Edited();
    partial void OnAllowFileManagerChanged(bool value) => Edited();
    partial void OnAllowXcopyChanged(bool value) => Edited();
    partial void OnAllowRobocopyChanged(bool value) => Edited();
}
