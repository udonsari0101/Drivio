using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Drivio.Core.Capabilities;
using Drivio.Core.Drives;
using Drivio.Core.FileSystem;
using Drivio.Core.Policy;
using Drivio.Core.Settings;
using Drivio.Localization;

namespace Drivio.Desktop;

/// <summary>Advanced drive options. Capability and policy rules determine which values can be changed.</summary>
internal sealed partial class DriveEditorAdvancedOptions
{
    private readonly MainWindow _owner;
    private readonly Action _edited;
    private readonly CheckBox _limitDownload;
    private readonly CheckBox _limitUpload;
    private readonly CheckBox _deferred;
    private readonly TextBox _download;
    private readonly TextBox _upload;
    private readonly TextBox _capacity;
    private readonly StackPanel _capacityRow;
    private readonly CheckBox _preview;
    private readonly CheckBox _properties;
    private readonly CheckBox _modified;
    private readonly CheckBox _metadata;
    private readonly CheckBox _asyncRefresh;
    private readonly ComboBox _refreshTime;
    private readonly StackPanel _refreshRow;
    private readonly CheckBox _quick;
    private readonly StackPanel _conflictRow;
    private readonly Dictionary<QuickOperationConflictPolicy, RadioButton> _conflicts = [];
    private readonly CheckBox _monitor;
    private readonly CheckBox _processAccess;
    private readonly ComboBox _defaultAccess;
    private readonly CheckBox _denyUnidentified;
    private readonly CheckBox _allowExplorer;
    private readonly CheckBox _allowXcopy;
    private readonly CheckBox _allowRobocopy;
    private readonly Button _addGranted;
    private readonly Button _addDenied;
    private readonly StackPanel _processOptions;
    private readonly StackPanel _grantedRows = new() { Spacing = 6 };
    private readonly StackPanel _deniedRows = new() { Spacing = 6 };
    private readonly List<ProgramRule> _granted = [];
    private readonly List<ProgramRule> _denied = [];
    private readonly TextBlock _processError = Ui.Text(string.Empty);
    private bool _applyingRules;
    private bool _canCapacity = true;
    private bool _canRefresh = true;
    private bool _canBandwidth = true;
    private bool _canDeferred = true;
    private bool _canKeepModified = true;
    private bool _canMonitor = true;
    private bool _canPersistMetadata = true;
    private bool _canQuick = true;
    private bool _canRestrict = true;
    private StorageKindPolicy? _policy;
    private int _nextRule;

    public DriveEditorAdvancedOptions(MainWindow owner, DriveAdvancedOptions options, Action edited)
    {
        _owner = owner;
        _edited = edited;
        _applyingRules = true;

        _limitDownload = Toggle("Advanced_LimitDownload", T("field.advanced.download.limit", "Limit download speed (MB/s)", "다운로드 속도 제한 (MB/s)"), options.Bandwidth.LimitDownload);
        _download = Number("Advanced_Download", (string)_limitDownload.Content!, options.Bandwidth.DownloadMegabytesPerSecond > 0 ? options.Bandwidth.DownloadMegabytesPerSecond : null);
        _limitUpload = Toggle("Advanced_LimitUpload", T("field.advanced.upload.limit", "Limit upload speed (MB/s)", "업로드 속도 제한 (MB/s)"), options.Bandwidth.LimitUpload);
        _upload = Number("Advanced_Upload", (string)_limitUpload.Content!, options.Bandwidth.UploadMegabytesPerSecond > 0 ? options.Bandwidth.UploadMegabytesPerSecond : null);
        _deferred = Toggle("Advanced_DeferredUpload", T("choice.upload.deferred", "In the background after the file is closed", "파일을 닫은 후 백그라운드에서 처리"), options.UploadMode == UploadMode.Deferred);
        string capacity = T("field.advanced.capacity", "Total capacity (GB)", "전체 용량 (GB)");
        _capacity = Number("Advanced_Capacity", capacity, options.CapacityGigabytes);
        _capacity.PlaceholderText = T("ui.driveform.capacity.placeholder", "Not set", "설정 안 함");
        _capacityRow = Fields(Ui.Text(capacity), _capacity);
        StackPanel transfers = Section(T("ui.driveform.options.transfers", "Transfers", "전송"),
            OnOneRow(_limitDownload, _download), OnOneRow(_limitUpload, _upload),
            Ui.Text(T("field.advanced.upload.mode", "Upload changed files", "변경된 파일 업로드")), _deferred, _capacityRow);

        _preview = Toggle("Advanced_Preview", T("field.advanced.preview", "File preview", "파일 미리보기"), options.AllowPreviews);
        _properties = Toggle("Advanced_InstantProperties", T("field.advanced.instant.properties", "Get file properties instantly", "파일 속성을 바로 가져오기"), options.InstantFileProperties);
        _modified = Toggle("Advanced_KeepModified", T("field.advanced.keep.modified", "Keep the modified date of files and folders", "파일과 폴더의 수정 날짜 유지"), options.KeepModifiedTime);
        _metadata = Toggle("Advanced_PersistMetadata", T("field.advanced.persist.metadata", "Keep folder listings across restarts", "다시 시작해도 폴더 목록 유지"), options.Tuning.PersistMetadata);
        _asyncRefresh = Toggle("Advanced_AsyncRefresh", T("field.advanced.async.refresh", "Update storage changes in the background", "백그라운드에서 저장소 변경 사항 업데이트"), options.AsynchronousRefresh);
        string refresh = T("field.advanced.refresh.interval", "Refresh interval (seconds)", "새로 고침 간격 (초)");
        var intervals = new List<Choice<int?>> { new(null, _owner.T(SettingsStringKeys.Durations.Automatic, _owner.U("Automatic", "자동"))) };
        foreach (int seconds in EngineLimits.ChangePollIntervalChoicesSeconds)
            intervals.Add(new(seconds, seconds.ToString(CultureInfo.InvariantCulture)));
        if (options.RefreshIntervalSeconds is { } stored && !intervals.Any(item => item.Value == stored))
            intervals.Add(new(stored, stored.ToString(CultureInfo.InvariantCulture)));
        _refreshTime = Select("Advanced_RefreshInterval", refresh, intervals, options.RefreshIntervalSeconds);
        _refreshRow = Fields(Ui.Text(refresh), _refreshTime);
        _refreshRow.Margin = new Thickness(24, 0, 0, 0);
        StackPanel files = Section(T("ui.driveform.options.files", "Files", "파일"),
            _preview, _properties, _modified, _metadata, _asyncRefresh, _refreshRow);

        _quick = Toggle("Advanced_QuickOperations", T("field.advanced.quick.ops", "Quick copy, move and delete inside the storage", "저장소 안에서 빠른 복사, 이동 및 삭제"), options.QuickOperations);
        _conflictRow = Fields(Ui.Text(T("settings.quickops.conflict", "If the name is already taken", "이미 같은 이름이 있는 경우")));
        _conflictRow.Margin = new Thickness(24, 0, 0, 0);
        foreach (QuickOperationConflictPolicy policy in Enum.GetValues<QuickOperationConflictPolicy>())
        {
            string caption = _owner.T(SettingsStringKeys.ConflictPolicyLabel(policy), policy.ToString());
            var option = new RadioButton { Content = caption, GroupName = "DriveFormConflict", IsChecked = options.QuickOperationConflict == policy };
            Name(option, "Advanced_Conflict_" + policy, caption);
            option.IsCheckedChanged += (_, _) => { if (option.IsChecked == true) Edited(); };
            _conflicts.Add(policy, option);
            _conflictRow.Children.Add(option);
        }
        StackPanel quick = Section(T("ui.driveform.options.quick", "Quick operations", "빠른 작업"), _quick, _conflictRow);

        _monitor = Toggle("Advanced_MonitorProcesses", T("field.advanced.process.monitor", "Monitor programs that access files", "파일에 접근하는 프로그램 모니터링"), options.MonitorProcessAccess);
        ProcessAccessPolicy process = options.ProcessAccess;
        _processAccess = Toggle("Advanced_ProcessAccess", T("field.advanced.process.access", "Restrict which programs may use the drive", "드라이브를 사용할 수 있는 프로그램 제한"), process.Enabled);
        string defaultAccess = T("ui.driveform.process.default", "When no rule matches", "일치하는 규칙이 없는 경우");
        Choice<ProcessAccessDefault>[] defaults =
        [
            new(ProcessAccessDefault.Allow, T("ui.driveform.process.default.allow", "Allow", "허용")),
            new(ProcessAccessDefault.Deny, T("ui.driveform.process.default.deny", "Deny", "거부")),
            new(ProcessAccessDefault.Ask, T("ui.driveform.process.default.ask", "Ask me", "확인 요청")),
        ];
        _defaultAccess = Select("ProcessDefault", defaultAccess, defaults, process.Default);
        _denyUnidentified = Toggle("ProcessDenyUnidentified", T("ui.driveform.process.no.identity", "Deny programs that cannot be identified", "식별할 수 없는 프로그램 거부"), process.DenyUnidentified);
        _allowExplorer = Toggle("ProcessAllowExplorer", T("ui.driveform.process.allow.explorer", "Allow File Explorer", "파일 탐색기 허용"), process.AllowFileManager);
        _allowXcopy = Toggle("ProcessAllowXcopy", T("ui.driveform.process.allow.xcopy", "Allow xcopy", "xcopy 허용"), process.AllowXcopy);
        _allowRobocopy = Toggle("ProcessAllowRobocopy", T("ui.driveform.process.allow.robocopy", "Allow robocopy", "robocopy 허용"), process.AllowRobocopy);
        _addGranted = AddRuleButton("ProcessAddAllowed", T("ui.driveform.process.add.allowed", "Add allowed program", "허용할 프로그램 추가"), _granted, _grantedRows);
        _addDenied = AddRuleButton("ProcessAddDenied", T("ui.driveform.process.add.denied", "Add denied program", "거부할 프로그램 추가"), _denied, _deniedRows);
        _processOptions = Fields(
            Ui.Text(T("ui.driveform.process.warning", "Deny rules take priority. Changes take effect when the drive next connects.",
                "거부 규칙이 우선합니다. 변경 사항은 드라이브가 다음에 연결될 때 적용됩니다."), "caption"),
            Ui.Text(defaultAccess), _defaultAccess, _denyUnidentified, _allowExplorer, _allowXcopy, _allowRobocopy,
            Ui.Text(T("ui.driveform.process.allowed", "Allowed programs", "허용된 프로그램"), "heading"), _grantedRows, _addGranted,
            Ui.Text(T("ui.driveform.process.denied", "Denied programs", "거부된 프로그램"), "heading"), _deniedRows, _addDenied, _processError);
        _processOptions.Margin = new Thickness(24, 0, 0, 0);
        Ui.SetTone(_processError, StatusTone.Danger);
        _processError.IsVisible = false;
        foreach (ProcessAccessEntry entry in process.Granted.Where(entry => entry.ProcessId is null))
            AddRule(entry, _granted, _grantedRows);
        foreach (ProcessAccessEntry entry in process.Denied.Where(entry => entry.ProcessId is null))
            AddRule(entry, _denied, _deniedRows);
        StackPanel programs = Section(T("ui.driveform.options.programs", "Programs", "프로그램"), _monitor, _processAccess, _processOptions);

        Root = new StackPanel { Spacing = 14, Children = { transfers, BuildIconPicker(options.Icon), files, quick, programs } };
        _applyingRules = false;
        UpdateDependencies();
    }

    public Control Root { get; }

    internal void SetDownloadForTest(int value)
    {
        _limitDownload.IsChecked = true;
        _download.Text = value.ToString(CultureInfo.InvariantCulture);
    }

    public void ApplyCapabilities(MachineFacts? facts, string key, AppSettings? settings)
    {
        _applyingRules = true;
        try
        {
            CapabilityProfile? profile = facts is null ? null : new(facts);
            CapabilityAnswer Can(AppFeature feature) => profile?.Can(feature, key) ?? CapabilityAnswer.Available;
            _policy = facts?.Policy?.ForStorage(key);
            _canCapacity = Can(AppFeature.CapacityOverride).IsAvailable;
            _canRefresh = Can(AppFeature.RefreshInterval).IsAvailable;
            CapabilityAnswer bandwidth = Can(AppFeature.BandwidthLimit);
            _canBandwidth = bandwidth.IsAvailable;
            Configure(_limitDownload, bandwidth);
            Configure(_limitUpload, bandwidth);
            _canDeferred = Configure(_deferred, Can(AppFeature.DeferredUpload));
            _canKeepModified = Configure(_modified, Can(AppFeature.KeepModifiedTime), _policy?.ForceKeepModifiedTime);
            _canPersistMetadata = Configure(_metadata, Can(AppFeature.PersistentMetadata));
            _canMonitor = Configure(_monitor, Can(AppFeature.ProcessMonitoring), _policy?.ForceMonitorProcessAccess);
            _canRestrict = Configure(_processAccess, Can(AppFeature.ProcessAccessRestriction));
            CapabilityAnswer quick = Can(AppFeature.QuickOperations);
            if (quick.IsAvailable && settings is { QuickOperations.Enabled: false })
                quick = CapabilityAnswer.Unavailable(CapabilityReason.QuickOperationsDisabled);
            _canQuick = Configure(_quick, quick, _policy?.ForceQuickOperations);
            Configure(_preview, CapabilityAnswer.Available, _policy?.ForceAllowPreviews);
            Configure(_properties, CapabilityAnswer.Available, _policy?.ForceInstantFileProperties);
            Configure(_asyncRefresh, CapabilityAnswer.Available, _policy?.ForceAsynchronousRefresh);
            UpdateDependencies();
        }
        finally { _applyingRules = false; }
    }

    public bool TryApply(DriveAdvancedOptions original, out DriveAdvancedOptions value, out string? problem)
    {
        value = original;
        problem = null;
        if (_canCapacity && !NumberIsValid(_capacity, EngineLimits.MinCapacityOverrideGigabytes, EngineLimits.MaxCapacityOverrideGigabytes, optional: true)
            || _canBandwidth && Checked(_limitDownload) && !NumberIsValid(_download, 1, EngineLimits.MaxBandwidthLimitMegabytesPerSecond, optional: false)
            || _canBandwidth && Checked(_limitUpload) && !NumberIsValid(_upload, 1, EngineLimits.MaxBandwidthLimitMegabytesPerSecond, optional: false))
        {
            problem = _owner.U("Enter a valid capacity or bandwidth limit.", "유효한 용량 또는 대역폭 제한을 입력하십시오.");
            return false;
        }
        string? badRule = ValidateRules();
        if (badRule is not null)
        {
            problem = badRule;
            return false;
        }

        bool IsChecked(QuickOperationConflictPolicy key) => _conflicts[key].IsChecked == true;
        var conflict = _conflicts.Keys.FirstOrDefault(IsChecked, original.QuickOperationConflict);
        ProcessAccessPolicy process = _canRestrict ? original.ProcessAccess with
        {
            Enabled = Checked(_processAccess),
            Default = (_defaultAccess.SelectedItem as Choice<ProcessAccessDefault>)?.Value ?? original.ProcessAccess.Default,
            DenyUnidentified = Checked(_denyUnidentified),
            AllowFileManager = Checked(_allowExplorer),
            AllowXcopy = Checked(_allowXcopy),
            AllowRobocopy = Checked(_allowRobocopy),
            Granted = _granted.Select(rule => rule.Read()).ToArray(),
            Denied = _denied.Select(rule => rule.Read()).ToArray(),
        } : original.ProcessAccess;
        value = original with
        {
            Icon = _icon,
            CapacityGigabytes = _canCapacity ? Parse(_capacity.Text) : original.CapacityGigabytes,
            Bandwidth = _canBandwidth ? original.Bandwidth with
            {
                LimitDownload = Checked(_limitDownload),
                LimitUpload = Checked(_limitUpload),
                DownloadMegabytesPerSecond = Parse(_download.Text) ?? 0,
                UploadMegabytesPerSecond = Parse(_upload.Text) ?? 0,
            } : original.Bandwidth,
            UploadMode = !_canDeferred ? original.UploadMode : Checked(_deferred) ? UploadMode.Deferred : UploadMode.Synchronous,
            AllowPreviews = _policy?.ForceAllowPreviews ?? Checked(_preview),
            InstantFileProperties = _policy?.ForceInstantFileProperties ?? Checked(_properties),
            KeepModifiedTime = _policy?.ForceKeepModifiedTime ?? (_canKeepModified ? Checked(_modified) : original.KeepModifiedTime),
            Tuning = _canPersistMetadata ? original.Tuning with { PersistMetadata = Checked(_metadata) } : original.Tuning,
            AsynchronousRefresh = _policy?.ForceAsynchronousRefresh ?? Checked(_asyncRefresh),
            RefreshIntervalSeconds = _canRefresh ? (_refreshTime.SelectedItem as Choice<int?>)?.Value : original.RefreshIntervalSeconds,
            QuickOperations = _policy?.ForceQuickOperations ?? (_canQuick ? Checked(_quick) : original.QuickOperations),
            QuickOperationConflict = _canQuick ? conflict : original.QuickOperationConflict,
            MonitorProcessAccess = _policy?.ForceMonitorProcessAccess ?? (_canMonitor ? Checked(_monitor) : original.MonitorProcessAccess),
            ProcessAccess = process,
        };
        return true;
    }

    private void Edited()
    {
        if (_applyingRules) return;
        UpdateDependencies();
        _edited();
    }

    private void UpdateDependencies()
    {
        _download.IsEnabled = _canBandwidth && Checked(_limitDownload);
        _upload.IsEnabled = _canBandwidth && Checked(_limitUpload);
        _capacityRow.IsVisible = _canCapacity;
        _refreshRow.IsVisible = _canRefresh;
        _refreshTime.IsEnabled = Checked(_asyncRefresh);
        _conflictRow.IsEnabled = _canQuick && Checked(_quick);
        string? error = ValidateRules();
        _processOptions.IsVisible = Checked(_processAccess) || error is not null;
        _processOptions.IsEnabled = _canRestrict;
        _addGranted.IsEnabled = _granted.Count < DriveLimits.MaxProcessEntries;
        _addDenied.IsEnabled = _denied.Count < DriveLimits.MaxProcessEntries;
        _processError.Text = error;
        _processError.IsVisible = error is not null;
    }

    private string? ValidateRules() => _canRestrict
        && _granted.Concat(_denied).Any(rule => string.IsNullOrWhiteSpace(rule.Program.Text)
            || (!Checked(rule.AllowRead) && !Checked(rule.AllowWrite)))
            ? T(DriveStringKeys.Validation.ProcessEntryInvalid, "Enter a program and select read or write access.",
                "프로그램과 읽기 또는 쓰기 접근 권한을 지정하십시오.") : null;

    private bool Configure(CheckBox input, CapabilityAnswer answer, bool? forced = null)
    {
        if (forced is { } value) input.IsChecked = value;
        input.IsEnabled = answer.IsAvailable && forced is null;
        string? reason = forced is not null
            ? T(CapabilityStringKeys.Reasons.DisabledByPolicy, "Disabled by the system policy.", "시스템 정책으로 비활성화되었습니다.")
            : answer.ReasonKey is { } key ? answer.Argument is { } arg
                ? _owner.TF(key, _owner.U("Currently unavailable.", "현재 사용할 수 없습니다."), arg)
                : T(key, "Currently unavailable.", "현재 사용할 수 없습니다.") : null;
        ToolTip.SetTip(input, reason);
        return answer.IsAvailable;
    }

    private Button AddRuleButton(string id, string title, List<ProgramRule> rules, StackPanel rows)
    {
        var button = Ui.Button("DriveForm_" + id, title, "link");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Click += (_, _) =>
        {
            if (rules.Count >= DriveLimits.MaxProcessEntries) return;
            ProgramRule rule = AddRule(new() { ProcessName = string.Empty }, rules, rows);
            rule.Program.Focus(NavigationMethod.Tab);
            Edited();
        };
        return button;
    }

    private ProgramRule AddRule(ProcessAccessEntry entry, List<ProgramRule> rules, StackPanel rows)
    {
        string prefix = "ProcessRule_" + (++_nextRule).ToString(CultureInfo.InvariantCulture);
        string caption = T("ui.driveform.process.program", "Program name or full path", "프로그램 이름 또는 전체 경로");
        var program = new TextBox { Text = entry.ProcessName, PlaceholderText = caption };
        Name(program, prefix + "_Name", caption);
        DriveEditorPage.TrackTextInput(program, Edited);
        CheckBox read = Toggle(prefix + "_Read", T("ui.driveform.process.read", "Read", "읽기"), entry.Read);
        CheckBox write = Toggle(prefix + "_Write", T("ui.driveform.process.write", "Write", "쓰기"), entry.Write);
        CheckBox children = Toggle(prefix + "_Children", T("ui.driveform.process.children", "Include child programs", "하위 프로그램 포함"), entry.IncludeChildren);
        CheckBox fullPath = Toggle(prefix + "_FullPath", T("ui.driveform.process.full.path", "Match full path", "전체 경로 일치"), entry.IsFullPath);
        var rule = new ProgramRule(program, read, write, children, fullPath);
        var remove = Ui.Button("DriveForm_" + prefix + "_Remove", T("ui.driveform.process.remove", "Remove", "제거"), "link");
        var choices = new WrapPanel { ItemSpacing = 8, Children = { read, write, children, fullPath, remove } };
        var row = Fields(program, choices, Ui.HLine());
        remove.Click += (_, _) =>
        {
            rules.Remove(rule);
            rows.Children.Remove(row);
            Edited();
        };
        rules.Add(rule);
        rows.Children.Add(row);
        return rule;
    }

    private CheckBox Toggle(string id, string title, bool isChecked)
    {
        var input = new CheckBox { Content = title, IsChecked = isChecked };
        Name(input, id, title);
        input.IsCheckedChanged += (_, _) => Edited();
        return input;
    }

    private TextBox Number(string id, string title, int? number)
    {
        var input = new TextBox
        {
            Text = number?.ToString(CultureInfo.InvariantCulture), Width = 100,
            HorizontalAlignment = HorizontalAlignment.Left, FlowDirection = FlowDirection.LeftToRight,
        };
        Name(input, id, title);
        DriveEditorPage.TrackTextInput(input, Edited);
        return input;
    }

    private ComboBox Select<T>(string id, string title, IReadOnlyList<Choice<T>> choices, T current)
    {
        var input = new ComboBox
        {
            Width = 160, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = choices,
            SelectedItem = choices.FirstOrDefault(choice => EqualityComparer<T>.Default.Equals(choice.Value, current)) ?? choices[0],
        };
        Name(input, id, title);
        input.SelectionChanged += (_, _) => Edited();
        return input;
    }

    private static StackPanel Section(string title, params Control[] items) => Fields([Ui.Text(title, "heading"), Ui.HLine(), .. items]);

    private static StackPanel Fields(params Control[] items)
    {
        var result = new StackPanel { Spacing = 5 };
        result.Children.AddRange(items);
        return result;
    }

    private static Grid OnOneRow(Control label, Control entry)
    {
        var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), ColumnSpacing = 10, Children = { label, entry } };
        Grid.SetColumn(entry, 1);
        return row;
    }

    private static void Name(Control control, string id, string title)
    {
        AutomationProperties.SetAutomationId(control, "DriveForm_" + id);
        AutomationProperties.SetName(control, title);
    }

    private static bool Checked(CheckBox box) => box.IsChecked == true;

    private static int? Parse(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;

    private static bool NumberIsValid(TextBox input, int min, int max, bool optional)
    {
        int? number = Parse(input.Text);
        return number is { } parsed ? parsed >= min && parsed <= max : optional && string.IsNullOrWhiteSpace(input.Text);
    }

    private string T(string key, string english, string korean) => _owner.T(key, _owner.U(english, korean));

    private sealed record ProgramRule(TextBox Program, CheckBox AllowRead, CheckBox AllowWrite, CheckBox Children, CheckBox FullPath)
    {
        public ProcessAccessEntry Read() => new()
        {
            ProcessName = Program.Text?.Trim() ?? string.Empty,
            Read = Checked(AllowRead), Write = Checked(AllowWrite), IncludeChildren = Checked(Children), IsFullPath = Checked(FullPath),
        };
    }
}
