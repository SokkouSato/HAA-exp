using System.Collections.ObjectModel;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GongSolutions.Wpf.DragDrop;
using Haa.Core.Config;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Primitives;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public enum MiddlePanelMode
{
    Empty,
    Startup,
    TaskOptions,
    PostAction
}

public sealed class TaskItemViewModel : ObservableObject
{
    private readonly Action _onEnabledChanged;
    private bool _isSelected;
    private TaskRunState _runState = TaskRunState.Pending;
    private string _displayName;

    public TaskEntryConfig Model { get; }
    public string InstanceId => Model.InstanceId;
    public string TaskTypeId => Model.EffectiveTaskTypeId;
    public bool IsStartupTask { get; }
    public bool IsTemplateMissing => Model.IsTemplateMissing;

    public string TemplateMissingNotice => IsTemplateMissing
        ? $"任务模板缺失（{TaskTypeId}）：已跳过执行并保留配置与勾选状态，恢复对应资源模板后将自动可用。"
        : "";

    public string ToolTipText => IsTemplateMissing
        ? TemplateMissingNotice
        : "左键：任务设置；右键：单次运行 / 从此处运行 / 上移 / 下移 / 复制 / 重命名 / 删除";

    public TaskItemViewModel(TaskEntryConfig model, string displayName, Action onEnabledChanged, bool isStartupTask = false)
    {
        Model = model;
        Model.EnsureInstanceId();
        IsStartupTask = isStartupTask;
        _displayName = string.IsNullOrWhiteSpace(displayName)
            ? (string.IsNullOrWhiteSpace(model.DisplayName) ? model.EffectiveTaskTypeId : model.DisplayName)
            : displayName;
        _onEnabledChanged = onEnabledChanged;
    }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            var next = value ?? "";
            if (Model.DisplayName == next && _displayName == next) return;
            Model.DisplayName = next;
            _displayName = next;
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Name));
        }
    }

    public string Name
    {
        get => Model.DisplayName;
        set => DisplayName = value;
    }

    public bool IsEnabled
    {
        get => Model.Enabled;
        set
        {
            if (Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged(nameof(IsEnabled));
            _onEnabledChanged();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public TaskRunState RunState
    {
        get => _runState;
        set => SetProperty(ref _runState, value);
    }
}

public sealed class LogItemViewModel : ObservableObject
{
    private string _message;
    private int _repeatCount;
    private string _durationText;
    private BitmapSource? _thumbnail;
    private bool _hadThumbnail;
    private long? _previewId;
    private readonly Func<long, byte[]?>? _previewJpegResolver;
    private string _dateFormat;

    public DateTime Timestamp { get; }
    public LogLevel Level { get; }
    public string Source { get; }
    public bool IsSectionDivider { get; }
    public long? PreviewId
    {
        get => _previewId;
        private set => SetProperty(ref _previewId, value);
    }
    public string TimeText
    {
        get
        {
            try { return Timestamp.ToString(_dateFormat); }
            catch { return Timestamp.ToString("HH:mm:ss"); }
        }
    }

    public string LevelTag => Level switch
    {
        LogLevel.Success => "OK",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERR",
        LogLevel.Debug => "DBG",
        _ => "INFO"
    };

    public string Message
    {
        get => _message;
        private set
        {
            if (SetProperty(ref _message, value))
                OnPropertyChanged(nameof(FormattedLine));
        }
    }

    public int RepeatCount
    {
        get => _repeatCount;
        private set
        {
            if (SetProperty(ref _repeatCount, value))
            {
                OnPropertyChanged(nameof(RepeatText));
                OnPropertyChanged(nameof(HasRepeat));
                OnPropertyChanged(nameof(FormattedLine));
            }
        }
    }

    public string RepeatText => RepeatCount > 1 ? $"(×{RepeatCount})" : "";
    public bool HasRepeat => RepeatCount > 1;

    public string DurationText
    {
        get => _durationText;
        private set
        {
            if (SetProperty(ref _durationText, value))
            {
                OnPropertyChanged(nameof(HasDuration));
                OnPropertyChanged(nameof(FormattedLine));
            }
        }
    }

    public bool HasDuration => !string.IsNullOrWhiteSpace(_durationText);

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (value is not null && !_hadThumbnail)
            {
                _hadThumbnail = true;
                OnPropertyChanged(nameof(HadThumbnail));
            }
            if (SetProperty(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
                OnPropertyChanged(nameof(HasEvictedThumbnail));
            }
        }
    }

    public bool HasThumbnail => _thumbnail is not null;
    public bool HadThumbnail => _hadThumbnail;
    public bool HasEvictedThumbnail => _hadThumbnail && _thumbnail is null;

    public string FormattedLine
    {
        get
        {
            if (IsSectionDivider) return Message;
            var rep = RepeatCount > 1 ? $" (×{RepeatCount})" : "";
            var dur = HasDuration ? $" ({DurationText})" : "";
            return $"[{TimeText}] [{LevelTag}] {Message}{dur}{rep}";
        }
    }

    internal LogItemViewModel(
        DateTime timestamp,
        LogLevel level,
        string source,
        string message,
        int repeatCount,
        bool isSectionDivider,
        string? durationText,
        long? previewId,
        BitmapSource? thumbnail,
        Func<long, byte[]?>? previewJpegResolver,
        string dateFormat = "HH:mm:ss",
        bool hadThumbnail = false)
    {
        Timestamp = timestamp;
        Level = level;
        Source = source;
        IsSectionDivider = isSectionDivider;
        _message = message;
        _repeatCount = repeatCount;
        _durationText = durationText ?? "";
        _dateFormat = string.IsNullOrWhiteSpace(dateFormat) ? "HH:mm:ss" : dateFormat;
        _previewId = thumbnail is not null ? previewId : null;
        _thumbnail = thumbnail;
        _hadThumbnail = hadThumbnail || thumbnail is not null;
        _previewJpegResolver = previewJpegResolver;
    }

    public byte[]? GetCompressedPreviewJpeg()
        => _previewId is long id ? _previewJpegResolver?.Invoke(id) : null;

    public BitmapSource? GetFullPreviewBitmap()
        => BitmapHelper.DecodeFrozenImage(GetCompressedPreviewJpeg()) ?? _thumbnail;

    public void ClearThumbnail()
    {
        PreviewId = null;
        Thumbnail = null;
    }

    public void ClearThumbnails() => ClearThumbnail();

    public void UpdateDateFormat(string dateFormat)
    {
        var fmt = string.IsNullOrWhiteSpace(dateFormat) ? "HH:mm:ss" : dateFormat;
        if (_dateFormat == fmt) return;
        _dateFormat = fmt;
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(FormattedLine));
    }

    internal void AttachPreview(long previewId, BitmapSource thumbnail)
    {
        PreviewId = previewId;
        Thumbnail = thumbnail;
    }

    internal void IncrementRepeat(long? newerPreviewId = null, BitmapSource? newerThumbnail = null, bool hadNewerThumbnail = false)
    {
        RepeatCount++;
        if (newerThumbnail is not null && newerPreviewId is long id)
        {
            PreviewId = id;
            Thumbnail = newerThumbnail;
        }
        else if (hadNewerThumbnail && !_hadThumbnail)
        {
            _hadThumbnail = true;
            OnPropertyChanged(nameof(HadThumbnail));
            OnPropertyChanged(nameof(HasEvictedThumbnail));
        }
    }
}

public enum LogRunCardStatus
{
    Running,
    Succeeded,
    Failed,
    Stopped
}

public sealed class LogRunCard : ObservableObject
{
    private string _headerTitle;
    private LogRunCardStatus _status;
    private string _durationText;

    public string HeaderTitle
    {
        get => _headerTitle;
        internal set => SetProperty(ref _headerTitle, value);
    }

    public LogRunCardStatus Status
    {
        get => _status;
        internal set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public bool IsCompleted => _status != LogRunCardStatus.Running;

    public string StatusText => _status switch
    {
        LogRunCardStatus.Succeeded => "已完成",
        LogRunCardStatus.Failed => "失败",
        LogRunCardStatus.Stopped => "已停止",
        _ => "运行中"
    };

    public string DurationText
    {
        get => _durationText;
        internal set
        {
            if (SetProperty(ref _durationText, value))
                OnPropertyChanged(nameof(HasDuration));
        }
    }

    public bool HasDuration => !string.IsNullOrWhiteSpace(_durationText);

    internal bool HasErrors { get; set; }

    public ObservableCollection<LogItemViewModel> Entries { get; } = [];

    public LogRunCard(string headerTitle, LogRunCardStatus status = LogRunCardStatus.Running, string durationText = "")
    {
        _headerTitle = headerTitle;
        _status = status;
        _durationText = durationText;
    }
}

public enum LogCardRowKind
{
    CardHeader,
    LogEntry
}

public enum LogCardRowPosition
{
    Standalone,
    First,
    Middle,
    Last
}

public abstract class LogCardRowViewModel : ObservableObject
{
    private LogCardRowPosition _position;

    public LogCardRowKind Kind { get; }
    public LogRunCard Card { get; }
    public LogItemViewModel? Entry { get; }
    public bool IsHeader => Kind == LogCardRowKind.CardHeader;
    public bool IsEntry => Kind == LogCardRowKind.LogEntry;

    public LogCardRowPosition Position
    {
        get => _position;
        internal set => SetProperty(ref _position, value);
    }

    protected LogCardRowViewModel(
        LogCardRowKind kind,
        LogRunCard card,
        LogItemViewModel? entry,
        LogCardRowPosition position)
    {
        Kind = kind;
        Card = card;
        Entry = entry;
        _position = position;
    }
}

public sealed class LogCardHeaderRowViewModel : LogCardRowViewModel
{
    public LogCardHeaderRowViewModel(LogRunCard card, LogCardRowPosition position)
        : base(LogCardRowKind.CardHeader, card, entry: null, position)
    {
    }
}

public sealed class LogCardEntryRowViewModel : LogCardRowViewModel
{
    public new LogItemViewModel Entry { get; }

    public LogCardEntryRowViewModel(LogRunCard card, LogItemViewModel entry, LogCardRowPosition position)
        : base(LogCardRowKind.LogEntry, card, entry, position)
    {
        Entry = entry;
    }
}

/// <summary>
/// Tab 1 ("一键长草") three-column ViewModel.
/// Strictly enforces UI-thread mutations, in-place option diffing (never clearing ComboBox parent during callback),
/// O(1) incremental virtualized log updates, and guaranteed running-state reset in try/finally.
/// </summary>
public sealed class TaskQueueViewModel : ObservableObject, IDropTarget, IDisposable
{
    private readonly string _appRoot;
    private readonly ConfigStore _configStore;
    private readonly InterfaceDocument _interfaceDoc;
    private readonly TaskRunner _runner;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;

    private const int ThumbnailMaxWidth = 320;
    private const int PreviewMaxDimension = 1280;

    internal sealed class CachedLogPreview
    {
        public long PreviewId { get; }
        public BitmapSource Thumbnail { get; }
        public byte[] CompressedPreviewJpeg { get; }
        public int PreviewWidth { get; }
        public int PreviewHeight { get; }

        public CachedLogPreview(
            long previewId,
            BitmapSource thumbnail,
            byte[] compressedPreviewJpeg,
            int previewWidth,
            int previewHeight)
        {
            PreviewId = previewId;
            Thumbnail = thumbnail;
            CompressedPreviewJpeg = compressedPreviewJpeg;
            PreviewWidth = previewWidth;
            PreviewHeight = previewHeight;
        }
    }

    private sealed record StoredLogRecord(
        DateTime Timestamp,
        LogLevel Level,
        string Source,
        string Message,
        int RepeatCount,
        bool IsSectionDivider,
        string? DurationText,
        long? PreviewId);

    private sealed record PreviewEncodeWorkItem(
        long PreviewId,
        long ClearGeneration,
        MaaImageFrame Frame);

    internal const int PreviewEncodeChannelCapacity = 512;

    private HaaProfile _profile;
    private TaskItemViewModel? _selectedTask;
    private MiddlePanelMode _middleMode = MiddlePanelMode.Startup;
    private bool _showAdvancedOptions;
    private bool _reconcilePending;
    private bool _isPostActionSelected;
    private string _bannerMessage = "";
    private bool _bannerIsError;
    private RunnerPhase _runnerPhase = RunnerPhase.Idle;
    private readonly List<StoredLogRecord> _rawLogs = [];
    private readonly Dictionary<long, (CachedLogPreview Preview, LinkedListNode<long> OrderNode)> _previewCache = [];
    private readonly LinkedList<long> _previewOrder = new();
    private readonly Dictionary<long, LogItemViewModel> _visibleLogByPreviewId = [];
    private readonly HashSet<long> _pendingPreviewIds = [];
    private readonly Dictionary<long, LogItemViewModel> _pendingVisibleLogByPreviewId = [];
    private long _nextPreviewId;
    private long _logClearGeneration;

    private readonly Channel<PreviewEncodeWorkItem> _previewEncodeChannel;
    private readonly CancellationTokenSource _previewEncodeCts = new();
    private readonly Task _previewEncodeWorker;
    private readonly object _previewEncodeSync = new();
    private int _inFlightPreviewEncodes;
    private TaskCompletionSource<bool> _previewEncodeIdleTcs = CreateCompletedPreviewIdleTcs();
    private bool _disposed;

    internal Action<int>? PreviewEncodeThreadObserver { get; set; }
    internal int PreviewCacheCount => _previewCache.Count;
    internal int IndexedVisiblePreviewCount => _visibleLogByPreviewId.Count;

    private static TaskCompletionSource<bool> CreateCompletedPreviewIdleTcs()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult(true);
        return tcs;
    }

    public ConnectionViewModel Connection { get; }
    public PostActionViewModel PostAction { get; }

    public ObservableCollection<TaskItemViewModel> Tasks { get; } = [];
    public ObservableCollection<OptionFieldViewModel> ActiveOptionFields { get; } = [];
    public ObservableCollection<NamedOption> FormationPresetChoices { get; } = [];
    public ObservableCollection<NamedOption> SupportPresetChoices { get; } = [];
    public ObservableCollection<NamedOption> CombatPresetChoices { get; } = [];
    public ObservableCollection<NamedOption> CombatScriptChoices { get; } = [];
    public ObservableCollection<LogItemViewModel> VisibleLogs { get; } = [];
    public ObservableCollection<LogRunCard> LogCards { get; } = [];
    public ObservableCollection<LogCardRowViewModel> FlatLogCardRows { get; } = [];
    public bool HasLogs => VisibleLogs.Count > 0;
    public IReadOnlyList<TaskTemplatePreset> TaskTemplates { get; }
    private List<string> _presetFileNames = [];
    private bool _isCustomFormationEnabled;
    private bool _isCustomSupportEnabled;
    private bool _isCustomCombatScriptEnabled;
    private string _selectedFormationPresetFile = "";
    private string _selectedSupportPresetFile = "";
    private string _selectedCombatPresetFile = "";
    private string _selectedCombatScript = "";
    private bool _syncingCombatPreset;
    private bool _hasAdvancedOptions;

    public TaskQueueViewModel(
        string appRoot,
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        ConnectionViewModel connection,
        TaskRunner runner,
        IUiDispatcher dispatcher,
        IDialogService dialogs)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _configStore = configStore;
        _interfaceDoc = interfaceDoc;
        Connection = connection;
        _runner = runner;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _profile = configStore.Current.GetActiveProfile();
        PostAction = new PostActionViewModel(configStore, dialogs);
        TaskTemplates = TaskPresetCatalog.GetTemplates(interfaceDoc);

        SelectTaskCommand = new RelayCommand<TaskItemViewModel>(SelectTask);
        SelectPostActionCommand = new RelayCommand(SelectPostAction);
        AddTaskCommand = new RelayCommand<object>(AddTaskFromTemplate, _ => !IsRunning);
        DuplicateTaskCommand = new RelayCommand<TaskItemViewModel>(DuplicateTask, _ => !IsRunning);
        RenameTaskCommand = new RelayCommand<TaskItemViewModel>(RenameTask, _ => !IsRunning);
        DeleteTaskCommand = new RelayCommand<TaskItemViewModel>(DeleteTask, _ => !IsRunning);
        MoveTaskUpCommand = new RelayCommand<TaskItemViewModel>(t => MoveTask(t, -1), _ => !IsRunning);
        MoveTaskDownCommand = new RelayCommand<TaskItemViewModel>(t => MoveTask(t, +1), _ => !IsRunning);
        RunSingleTaskCommand = new RelayCommand<TaskItemViewModel>(t => _ = RunSubsetAsync(t, fromHere: false), _ => !IsRunning);
        RunFromHereCommand = new RelayCommand<TaskItemViewModel>(t => _ = RunSubsetAsync(t, fromHere: true), _ => !IsRunning);
        SelectAllCommand = new RelayCommand(() => SetAllEnabled(true), () => !IsRunning);
        ClearSelectionCommand = new RelayCommand(ClearOrInverseSelection, () => !IsRunning);
        LinkStartOrStopCommand = new RelayCommand(() => _ = LinkStartOrStopAsync());
        CopyLogsCommand = new RelayCommand(CopyLogs);
        ClearLogsCommand = new RelayCommand(ClearLogs);
        PreviewLogScreenshotCommand = new RelayCommand<LogItemViewModel>(PreviewLogScreenshot);
        DismissBannerCommand = new RelayCommand(() => BannerMessage = "");

        _previewEncodeChannel = Channel.CreateBounded<PreviewEncodeWorkItem>(
            new BoundedChannelOptions(PreviewEncodeChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            itemDropped: OnPreviewEncodeItemDropped);
        var encodeToken = _previewEncodeCts.Token;
        _previewEncodeWorker = Task.Run(() => RunPreviewEncodeLoopAsync(encodeToken));

        _runner.PhaseChanged += OnRunnerPhaseChanged;
        _runner.LogEmitted += OnRunnerLogEmitted;
        _runner.TaskStateChanged += OnRunnerTaskStateChanged;

        RefreshCombatPresetChoices();
        LoadProfile(_profile);
    }

    public void Dispose()
    {
        TaskCompletionSource<bool>? toComplete = null;
        lock (_previewEncodeSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _inFlightPreviewEncodes = 0;
            toComplete = _previewEncodeIdleTcs;
        }

        _runner.PhaseChanged -= OnRunnerPhaseChanged;
        _runner.LogEmitted -= OnRunnerLogEmitted;
        _runner.TaskStateChanged -= OnRunnerTaskStateChanged;

        _previewEncodeChannel.Writer.TryComplete();
        try { _previewEncodeCts.Cancel(); } catch { }
        try { _previewEncodeCts.Dispose(); } catch { }
        toComplete?.TrySetResult(true);
    }

    public RelayCommand<TaskItemViewModel> SelectTaskCommand { get; }
    public RelayCommand SelectPostActionCommand { get; }
    public RelayCommand<object> AddTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> DuplicateTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> RenameTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> DeleteTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> MoveTaskUpCommand { get; }
    public RelayCommand<TaskItemViewModel> MoveTaskDownCommand { get; }
    public RelayCommand<TaskItemViewModel> RunSingleTaskCommand { get; }
    public RelayCommand<TaskItemViewModel> RunFromHereCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public RelayCommand LinkStartOrStopCommand { get; }
    public RelayCommand CopyLogsCommand { get; }
    public RelayCommand ClearLogsCommand { get; }
    public RelayCommand<LogItemViewModel> PreviewLogScreenshotCommand { get; }
    public RelayCommand DismissBannerCommand { get; }

    public void LoadProfile(HaaProfile profile)
    {
        _profile = profile;
        PostAction.BindProfile(profile);

        Tasks.Clear();
        foreach (var entry in profile.Tasks)
        {
            var spec = LegacyConfigMigrator.FindTaskSpec(_interfaceDoc, entry.TaskTypeId, entry.Entry, entry.DisplayName);
            entry.IsTemplateMissing = spec is null;
            var label = string.Equals(entry.DisplayName, spec?.Name, StringComparison.Ordinal)
                ? (spec?.Label ?? entry.DisplayName)
                : entry.DisplayName;
            Tasks.Add(new TaskItemViewModel(
                entry,
                label,
                OnTaskEnabledChanged,
                isStartupTask: !entry.IsTemplateMissing && _interfaceDoc.GetTaskCapabilities(entry.EffectiveTaskTypeId).IsStartupPanel));
        }

        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(Tasks.FirstOrDefault());
    }

    public MiddlePanelMode MiddleMode
    {
        get => _middleMode;
        private set
        {
            if (SetProperty(ref _middleMode, value))
            {
                OnPropertyChanged(nameof(IsStartupPanelVisible));
                OnPropertyChanged(nameof(IsTaskOptionsPanelVisible));
                OnPropertyChanged(nameof(SelectedTaskCapabilities));
                OnPropertyChanged(nameof(SupportsFormationSelected));
                OnPropertyChanged(nameof(SupportsCombatScriptSelected));
                OnPropertyChanged(nameof(IsCombatTaskSelected));
                OnPropertyChanged(nameof(IsPostActionPanelVisible));
                OnPropertyChanged(nameof(MiddlePanelTitle));
            }
        }
    }

    private TaskCapabilitySpec GetTaskCapabilities(TaskItemViewModel? task)
        => _interfaceDoc.GetTaskCapabilities(task?.TaskTypeId);

    public TaskCapabilitySpec SelectedTaskCapabilities => GetTaskCapabilities(SelectedTask);
    public bool IsStartupPanelVisible => MiddleMode == MiddlePanelMode.Startup;
    public bool IsTaskOptionsPanelVisible => MiddleMode == MiddlePanelMode.TaskOptions;
    public bool SupportsFormationSelected => IsTaskOptionsPanelVisible && SelectedTaskCapabilities.SupportsFormation;
    public bool SupportsCombatScriptSelected => IsTaskOptionsPanelVisible && SelectedTaskCapabilities.SupportsCombatScript;
    public bool IsCombatTaskSelected => IsTaskOptionsPanelVisible &&
                                        (SelectedTaskCapabilities.SupportsFormation || SelectedTaskCapabilities.SupportsCombatScript);
    public bool IsPostActionPanelVisible => MiddleMode == MiddlePanelMode.PostAction;

    private OptionFieldViewModel? _combatTeamField;
    public OptionFieldViewModel? CombatTeamField
    {
        get => _combatTeamField;
        private set => SetProperty(ref _combatTeamField, value);
    }

    public bool HasAdvancedOptions
    {
        get => _hasAdvancedOptions;
        private set => SetProperty(ref _hasAdvancedOptions, value);
    }

    public bool IsCustomFormationEnabled
    {
        get => _isCustomFormationEnabled;
        set
        {
            if (!SetProperty(ref _isCustomFormationEnabled, value) || _syncingCombatPreset)
                return;
            ApplyCustomFormationEnabledToTask(value);
        }
    }

    public bool IsCustomSupportEnabled
    {
        get => _isCustomSupportEnabled;
        set
        {
            if (!SetProperty(ref _isCustomSupportEnabled, value) || _syncingCombatPreset)
                return;
            ApplyCustomSupportEnabledToTask(value);
        }
    }

    public bool IsCustomCombatScriptEnabled
    {
        get => _isCustomCombatScriptEnabled;
        set
        {
            if (!SetProperty(ref _isCustomCombatScriptEnabled, value) || _syncingCombatPreset)
                return;
            ApplyCustomCombatScriptEnabledToTask(value);
        }
    }

    public string SelectedFormationPresetFile
    {
        get => _selectedFormationPresetFile;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedFormationPresetFile, next) || _syncingCombatPreset)
                return;
            ApplySelectedFormationPresetToTask(next);
        }
    }

    public string SelectedSupportPresetFile
    {
        get => _selectedSupportPresetFile;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedSupportPresetFile, next) || _syncingCombatPreset)
                return;
            ApplySelectedSupportPresetToTask(next);
        }
    }

    public string SelectedCombatPresetFile
    {
        get => _selectedCombatPresetFile;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedCombatPresetFile, next) || _syncingCombatPreset)
                return;
            ApplySelectedCombatPresetToTask(next);
        }
    }

    public string SelectedCombatScript
    {
        get => _selectedCombatScript;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _selectedCombatScript, next) || _syncingCombatPreset)
                return;
            ApplySelectedCombatScriptToTask(next);
        }
    }

    public void RefreshCombatPresetChoices()
    {
        var allList = PresetRepository.ListPresets(_appRoot);
        var formationList = PresetRepository.ListPresetsByDomain(_appRoot, PresetDomainKind.Formation);
        var supportList = PresetRepository.ListPresetsByDomain(_appRoot, PresetDomainKind.Support);
        var combatList = PresetRepository.ListPresetsByDomain(_appRoot, PresetDomainKind.Combat);
        _presetFileNames = allList.Select(p => p.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _syncingCombatPreset = true;
        try
        {
            PopulatePresetChoices(FormationPresetChoices, "请选择编队预设", formationList);
            PopulatePresetChoices(SupportPresetChoices, "请选择助战策略", supportList);
            PopulatePresetChoices(CombatPresetChoices, "不使用", allList);
            PopulatePresetChoices(CombatScriptChoices, "请选择自动战斗", combatList);

            foreach (var field in ActiveOptionFields)
                field.RefreshPresetChoices(_presetFileNames);
        }
        finally
        {
            _syncingCombatPreset = false;
        }

        SyncSelectedCombatPresetFromTask();
    }

    public void OnPresetRenamed(PresetDomainKind domain, string oldRelativePath, string newRelativePath)
    {
        if (string.IsNullOrWhiteSpace(oldRelativePath) ||
            string.IsNullOrWhiteSpace(newRelativePath) ||
            string.Equals(oldRelativePath, newRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var domainKeys = domain switch
        {
            PresetDomainKind.Formation => new[] { OptionCompiler.CombatFormationPresetOptionKey, OptionCompiler.CombatPresetOptionKey },
            PresetDomainKind.Support => new[] { OptionCompiler.CombatSupportPresetOptionKey, OptionCompiler.CombatPresetOptionKey },
            PresetDomainKind.Combat => new[] { OptionCompiler.CombatScriptOptionKey, OptionCompiler.CombatPresetOptionKey },
            _ => Array.Empty<string>()
        };

        var updated = false;
        foreach (var profile in _configStore.Current.Profiles)
        {
            foreach (var task in profile.Tasks)
            {
                foreach (var key in domainKeys)
                {
                    if (task.Options.TryGetValue(key, out var opt) &&
                        !string.IsNullOrWhiteSpace(opt.Value) &&
                        string.Equals(opt.Value.Trim(), oldRelativePath.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        opt.Value = newRelativePath;
                        updated = true;
                    }
                }
            }
        }

        if (updated)
        {
            _configStore.ScheduleSave();
            SyncSelectedCombatPresetFromTask();
        }
    }

    private static void PopulatePresetChoices(
        ObservableCollection<NamedOption> target,
        string emptyLabel,
        IReadOnlyList<PresetSummary> presets)
    {
        target.Clear();
        target.Add(new NamedOption("", emptyLabel));

        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in presets)
        {
            var effectiveName = preset.EffectiveName;
            nameCounts[effectiveName] = nameCounts.TryGetValue(effectiveName, out var count) ? count + 1 : 1;
        }

        foreach (var preset in presets)
        {
            var stem = Path.GetFileNameWithoutExtension(preset.FileName);
            var effectiveName = preset.EffectiveName;
            var hasConflict = nameCounts.TryGetValue(effectiveName, out var count) && count > 1;
            var namePart = hasConflict
                ? (string.Equals(effectiveName, stem, StringComparison.OrdinalIgnoreCase)
                    ? StripJsonExtension(preset.RelativePath)
                    : $"{effectiveName} ({StripJsonExtension(preset.RelativePath)})")
                : effectiveName;
            var desc = (preset.Description ?? "").Trim();
            var label = !string.IsNullOrWhiteSpace(desc) &&
                        !string.Equals(desc, stem, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(desc, effectiveName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(desc, namePart, StringComparison.OrdinalIgnoreCase)
                ? $"{namePart} - {desc}"
                : namePart;
            target.Add(new NamedOption(preset.RelativePath, label));
        }

        static string StripJsonExtension(string relativePath)
            => relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? relativePath[..^5]
                : relativePath;
    }

    private void SyncSelectedCombatPresetFromTask()
    {
        var formationEnabled = false;
        var supportEnabled = false;
        var scriptEnabled = false;
        var formationFile = "";
        var supportFile = "";
        var legacyFile = "";
        var script = "";
        var capabilities = GetTaskCapabilities(SelectedTask);
        if (SelectedTask is not null)
        {
            var opts = SelectedTask.Model.Options;
            if (capabilities.SupportsFormation)
            {
                if (opts.TryGetValue(OptionCompiler.CombatPresetOptionKey, out var legacyOpt) &&
                    !string.IsNullOrWhiteSpace(legacyOpt.Value))
                {
                    legacyFile = legacyOpt.Value.Trim();
                }

                if (opts.TryGetValue(OptionCompiler.CombatFormationPresetOptionKey, out var formOpt) &&
                    !string.IsNullOrWhiteSpace(formOpt.Value))
                {
                    formationFile = formOpt.Value.Trim();
                }
                else if (!string.IsNullOrEmpty(legacyFile))
                {
                    formationFile = legacyFile;
                }

                if (opts.TryGetValue(OptionCompiler.CombatFormationEnabledOptionKey, out var enOpt) &&
                    !string.IsNullOrWhiteSpace(enOpt.Value))
                {
                    formationEnabled = string.Equals(enOpt.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    formationEnabled = !string.IsNullOrEmpty(formationFile);
                }

                if (opts.TryGetValue(OptionCompiler.CombatSupportPresetOptionKey, out var supOpt) &&
                    !string.IsNullOrWhiteSpace(supOpt.Value))
                {
                    supportFile = supOpt.Value.Trim();
                }
                else if (!opts.ContainsKey(OptionCompiler.CombatSupportPresetOptionKey) && !string.IsNullOrEmpty(legacyFile))
                {
                    supportFile = legacyFile;
                }

                if (opts.TryGetValue(OptionCompiler.CombatSupportEnabledOptionKey, out var supEnOpt) &&
                    !string.IsNullOrWhiteSpace(supEnOpt.Value))
                {
                    supportEnabled = string.Equals(supEnOpt.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    supportEnabled = !string.IsNullOrEmpty(supportFile);
                }
            }

            if (capabilities.SupportsCombatScript)
            {
                if (opts.TryGetValue(OptionCompiler.CombatScriptOptionKey, out var sc) &&
                    !string.IsNullOrWhiteSpace(sc.Value))
                {
                    var val = sc.Value.Trim();
                    script = string.Equals(val, "__official__", StringComparison.Ordinal) ? "" : val;
                }

                if (opts.TryGetValue(OptionCompiler.CombatScriptEnabledOptionKey, out var scEnOpt) &&
                    !string.IsNullOrWhiteSpace(scEnOpt.Value))
                {
                    scriptEnabled = string.Equals(scEnOpt.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    scriptEnabled = !string.IsNullOrEmpty(script);
                }
            }
        }

        _syncingCombatPreset = true;
        try
        {
            _isCustomFormationEnabled = formationEnabled;
            OnPropertyChanged(nameof(IsCustomFormationEnabled));

            _isCustomSupportEnabled = supportEnabled;
            OnPropertyChanged(nameof(IsCustomSupportEnabled));

            _isCustomCombatScriptEnabled = scriptEnabled;
            OnPropertyChanged(nameof(IsCustomCombatScriptEnabled));

            if (!string.IsNullOrEmpty(formationFile) && !FormationPresetChoices.Any(c => string.Equals(c.Key, formationFile, StringComparison.OrdinalIgnoreCase)))
                FormationPresetChoices.Add(new NamedOption(formationFile, formationFile));
            _selectedFormationPresetFile = formationFile;
            OnPropertyChanged(nameof(SelectedFormationPresetFile));

            if (!string.IsNullOrEmpty(supportFile) && !SupportPresetChoices.Any(c => string.Equals(c.Key, supportFile, StringComparison.OrdinalIgnoreCase)))
                SupportPresetChoices.Add(new NamedOption(supportFile, supportFile));
            _selectedSupportPresetFile = supportFile;
            OnPropertyChanged(nameof(SelectedSupportPresetFile));

            if (!string.IsNullOrEmpty(legacyFile) && !CombatPresetChoices.Any(c => string.Equals(c.Key, legacyFile, StringComparison.OrdinalIgnoreCase)))
                CombatPresetChoices.Add(new NamedOption(legacyFile, legacyFile));
            _selectedCombatPresetFile = !string.IsNullOrEmpty(legacyFile) ? legacyFile : formationFile;
            OnPropertyChanged(nameof(SelectedCombatPresetFile));

            if (!string.IsNullOrEmpty(script) && !CombatScriptChoices.Any(c => string.Equals(c.Key, script, StringComparison.OrdinalIgnoreCase)))
                CombatScriptChoices.Add(new NamedOption(script, script));
            _selectedCombatScript = script;
            OnPropertyChanged(nameof(SelectedCombatScript));
        }
        finally
        {
            _syncingCombatPreset = false;
        }
    }

    private void ApplyCustomFormationEnabledToTask(bool enabled)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsFormation)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);
        SelectedTask.Model.Options.Remove(OptionCompiler.CombatPresetOptionKey);

        SelectedTask.Model.Options[OptionCompiler.CombatFormationEnabledOptionKey] = new OptionValue
        {
            Value = enabled ? "true" : "false"
        };

        if (enabled && !string.IsNullOrWhiteSpace(_selectedFormationPresetFile))
        {
            SelectedTask.Model.Options[OptionCompiler.CombatFormationPresetOptionKey] = new OptionValue
            {
                Value = _selectedFormationPresetFile.Trim()
            };
        }

        _configStore.ScheduleSave();
    }

    private void ApplySelectedFormationPresetToTask(string presetPath)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsFormation)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);
        SelectedTask.Model.Options.Remove(OptionCompiler.CombatPresetOptionKey);

        if (string.IsNullOrWhiteSpace(presetPath))
        {
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatFormationPresetOptionKey);
        }
        else
        {
            SelectedTask.Model.Options[OptionCompiler.CombatFormationPresetOptionKey] = new OptionValue { Value = presetPath.Trim() };
            if (!SelectedTask.Model.Options.ContainsKey(OptionCompiler.CombatFormationEnabledOptionKey))
            {
                SelectedTask.Model.Options[OptionCompiler.CombatFormationEnabledOptionKey] = new OptionValue { Value = "true" };
                _syncingCombatPreset = true;
                try
                {
                    _isCustomFormationEnabled = true;
                    OnPropertyChanged(nameof(IsCustomFormationEnabled));
                }
                finally
                {
                    _syncingCombatPreset = false;
                }
            }
        }

        _configStore.ScheduleSave();
    }

    private void ApplyCustomSupportEnabledToTask(bool enabled)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsFormation)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);
        SelectedTask.Model.Options.Remove(OptionCompiler.CombatPresetOptionKey);

        SelectedTask.Model.Options[OptionCompiler.CombatSupportEnabledOptionKey] = new OptionValue
        {
            Value = enabled ? "true" : "false"
        };

        if (enabled && !string.IsNullOrWhiteSpace(_selectedSupportPresetFile))
        {
            SelectedTask.Model.Options[OptionCompiler.CombatSupportPresetOptionKey] = new OptionValue
            {
                Value = _selectedSupportPresetFile.Trim()
            };
        }

        _configStore.ScheduleSave();
    }

    private void ApplySelectedSupportPresetToTask(string presetPath)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsFormation)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);
        SelectedTask.Model.Options.Remove(OptionCompiler.CombatPresetOptionKey);

        if (string.IsNullOrWhiteSpace(presetPath))
        {
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatSupportPresetOptionKey);
        }
        else
        {
            SelectedTask.Model.Options[OptionCompiler.CombatSupportPresetOptionKey] = new OptionValue { Value = presetPath.Trim() };
            if (!SelectedTask.Model.Options.ContainsKey(OptionCompiler.CombatSupportEnabledOptionKey))
            {
                SelectedTask.Model.Options[OptionCompiler.CombatSupportEnabledOptionKey] = new OptionValue { Value = "true" };
                _syncingCombatPreset = true;
                try
                {
                    _isCustomSupportEnabled = true;
                    OnPropertyChanged(nameof(IsCustomSupportEnabled));
                }
                finally
                {
                    _syncingCombatPreset = false;
                }
            }
        }

        _configStore.ScheduleSave();
    }

    private void ApplySelectedCombatPresetToTask(string presetPath)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsFormation)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);

        if (string.IsNullOrWhiteSpace(presetPath))
        {
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatPresetOptionKey);
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatFormationEnabledOptionKey);
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatFormationPresetOptionKey);
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatSupportEnabledOptionKey);
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatSupportPresetOptionKey);
        }
        else
        {
            var trimmed = presetPath.Trim();
            SelectedTask.Model.Options[OptionCompiler.CombatPresetOptionKey] = new OptionValue { Value = trimmed };
            SelectedTask.Model.Options[OptionCompiler.CombatFormationEnabledOptionKey] = new OptionValue { Value = "true" };
            SelectedTask.Model.Options[OptionCompiler.CombatFormationPresetOptionKey] = new OptionValue { Value = trimmed };
            SelectedTask.Model.Options[OptionCompiler.CombatSupportEnabledOptionKey] = new OptionValue { Value = "true" };
            SelectedTask.Model.Options[OptionCompiler.CombatSupportPresetOptionKey] = new OptionValue { Value = trimmed };
        }

        SyncSelectedCombatPresetFromTask();
        _configStore.ScheduleSave();
    }

    private void ApplyCustomCombatScriptEnabledToTask(bool enabled)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsCombatScript)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);

        SelectedTask.Model.Options[OptionCompiler.CombatScriptEnabledOptionKey] = new OptionValue
        {
            Value = enabled ? "true" : "false"
        };

        if (enabled && !string.IsNullOrWhiteSpace(_selectedCombatScript))
        {
            SelectedTask.Model.Options[OptionCompiler.CombatScriptOptionKey] = new OptionValue
            {
                Value = _selectedCombatScript.Trim()
            };
        }

        _configStore.ScheduleSave();
    }

    private void ApplySelectedCombatScriptToTask(string scriptKey)
    {
        if (SelectedTask is null)
            return;

        var capabilities = GetTaskCapabilities(SelectedTask);
        if (!capabilities.SupportsCombatScript)
            return;

        foreach (var hiddenKey in capabilities.EffectiveReplacedHiddenOptions)
            SelectedTask.Model.Options.Remove(hiddenKey);

        if (string.IsNullOrWhiteSpace(scriptKey))
        {
            SelectedTask.Model.Options.Remove(OptionCompiler.CombatScriptOptionKey);
        }
        else
        {
            SelectedTask.Model.Options[OptionCompiler.CombatScriptOptionKey] = new OptionValue { Value = scriptKey.Trim() };
            if (!SelectedTask.Model.Options.ContainsKey(OptionCompiler.CombatScriptEnabledOptionKey))
            {
                SelectedTask.Model.Options[OptionCompiler.CombatScriptEnabledOptionKey] = new OptionValue { Value = "true" };
                _syncingCombatPreset = true;
                try
                {
                    _isCustomCombatScriptEnabled = true;
                    OnPropertyChanged(nameof(IsCustomCombatScriptEnabled));
                }
                finally
                {
                    _syncingCombatPreset = false;
                }
            }
        }

        _configStore.ScheduleSave();
    }

    public string MiddlePanelTitle => MiddleMode switch
    {
        MiddlePanelMode.Startup => "启动与连接设置",
        MiddlePanelMode.PostAction => "完成后动作",
        MiddlePanelMode.TaskOptions => SelectedTask?.DisplayName ?? "任务设置",
        _ => "任务设置"
    };

    public TaskItemViewModel? SelectedTask
    {
        get => _selectedTask;
        private set => SetProperty(ref _selectedTask, value);
    }

    public bool IsSelectedTaskTemplateMissing => SelectedTask?.IsTemplateMissing == true;
    public string SelectedTaskTemplateMissingNotice => SelectedTask?.TemplateMissingNotice ?? "";

    public bool IsPostActionSelected
    {
        get => _isPostActionSelected;
        private set => SetProperty(ref _isPostActionSelected, value);
    }

    public bool ShowAdvancedOptions
    {
        get => _showAdvancedOptions;
        set
        {
            if (!SetProperty(ref _showAdvancedOptions, value)) return;
            OnPropertyChanged(nameof(IsNormalOptionsMode));
            ScheduleOptionReconcile();
        }
    }

    public bool IsNormalOptionsMode
    {
        get => !_showAdvancedOptions;
        set
        {
            if (value) ShowAdvancedOptions = false;
        }
    }

    public bool? SelectAllState
    {
        get
        {
            if (Tasks.Count == 0) return false;
            var enabledCount = Tasks.Count(t => t.IsEnabled);
            if (enabledCount == 0) return false;
            if (enabledCount == Tasks.Count) return true;
            return null;
        }
        set => SetAllEnabled(value == true);
    }

    public bool IsRunning => _runnerPhase != RunnerPhase.Idle;
    public bool ShowTaskHoverActions => !IsRunning && !_configStore.Current.Ui.HideTaskHoverActions;
    public bool InvertTaskRightClick => _configStore.Current.Ui.InvertTaskRightClick;
    public string ClearOrInverseButtonText => _configStore.Current.Ui.InverseInsteadOfClear ? "反选" : "清空";

    public string StartButtonText => _runnerPhase switch
    {
        RunnerPhase.Idle => "Link Start!",
        RunnerPhase.Stopping => "强制停止",
        _ => "停止"
    };

    public bool CompactLogs
    {
        get => _configStore.Current.Ui.CompactLogs;
        set
        {
            if (_configStore.Current.Ui.CompactLogs == value) return;
            _configStore.Current.Ui.CompactLogs = value;
            OnPropertyChanged(nameof(CompactLogs));
            _configStore.ScheduleSave();
            RebuildVisibleLogs();
        }
    }

    public bool ShowDetailedLogs
    {
        get => _configStore.Current.Ui.ShowDetailedLogs;
        set
        {
            if (_configStore.Current.Ui.ShowDetailedLogs == value) return;
            _configStore.Current.Ui.ShowDetailedLogs = value;
            OnPropertyChanged(nameof(ShowDetailedLogs));
            _configStore.ScheduleSave();
            RebuildVisibleLogs();
        }
    }

    public bool UseCardLogStyle
    {
        get => _configStore.Current.Ui.UseCardLogStyle;
        set
        {
            if (_configStore.Current.Ui.UseCardLogStyle == value) return;
            _configStore.Current.Ui.UseCardLogStyle = value;
            OnPropertyChanged(nameof(UseCardLogStyle));
            _configStore.ScheduleSave();
        }
    }

    private long _visibleLogRebuildCount;

    internal long VisibleLogRebuildCount => _visibleLogRebuildCount;

    public void RefreshUiPreferences(UiPreferenceChangeScope scope = UiPreferenceChangeScope.All)
    {
        if ((scope & UiPreferenceChangeScope.TaskQueueUi) != 0)
        {
            OnPropertyChanged(nameof(UseCardLogStyle));
            OnPropertyChanged(nameof(ShowTaskHoverActions));
            OnPropertyChanged(nameof(InvertTaskRightClick));
            OnPropertyChanged(nameof(ClearOrInverseButtonText));
        }

        if ((scope & UiPreferenceChangeScope.LogDisplay) != 0)
        {
            OnPropertyChanged(nameof(CompactLogs));
            OnPropertyChanged(nameof(ShowDetailedLogs));
            RebuildVisibleLogs();
        }
    }

    public string BannerMessage
    {
        get => _bannerMessage;
        set
        {
            if (SetProperty(ref _bannerMessage, value))
                OnPropertyChanged(nameof(HasBanner));
        }
    }

    public bool BannerIsError
    {
        get => _bannerIsError;
        set => SetProperty(ref _bannerIsError, value);
    }

    public bool HasBanner => !string.IsNullOrWhiteSpace(_bannerMessage);

    private int FindTaskIndexByInstanceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return -1;
        for (int i = 0; i < Tasks.Count; i++)
        {
            if (string.Equals(Tasks[i].InstanceId, instanceId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    public void SelectTask(TaskItemViewModel? item)
    {
        IsPostActionSelected = false;
        var targetId = item?.InstanceId;
        foreach (var t in Tasks)
            t.IsSelected = targetId is not null && string.Equals(t.InstanceId, targetId, StringComparison.Ordinal);

        SelectedTask = item;
        if (item is null)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            MiddleMode = MiddlePanelMode.Empty;
            OnPropertyChanged(nameof(SelectedTaskCapabilities));
            OnPropertyChanged(nameof(IsSelectedTaskTemplateMissing));
            OnPropertyChanged(nameof(SelectedTaskTemplateMissingNotice));
            OnPropertyChanged(nameof(SupportsFormationSelected));
            OnPropertyChanged(nameof(SupportsCombatScriptSelected));
            OnPropertyChanged(nameof(IsCombatTaskSelected));
            SyncSelectedCombatPresetFromTask();
            OnPropertyChanged(nameof(MiddlePanelTitle));
            return;
        }

        if (item.IsStartupTask)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            MiddleMode = MiddlePanelMode.Startup;
        }
        else
        {
            MiddleMode = MiddlePanelMode.TaskOptions;
            ReconcileOptionsInPlace(fullReset: true);
        }
        OnPropertyChanged(nameof(SelectedTaskCapabilities));
        OnPropertyChanged(nameof(IsSelectedTaskTemplateMissing));
        OnPropertyChanged(nameof(SelectedTaskTemplateMissingNotice));
        OnPropertyChanged(nameof(SupportsFormationSelected));
        OnPropertyChanged(nameof(SupportsCombatScriptSelected));
        OnPropertyChanged(nameof(IsCombatTaskSelected));
        SyncSelectedCombatPresetFromTask();
        OnPropertyChanged(nameof(MiddlePanelTitle));
    }

    public void SelectPostAction()
    {
        foreach (var t in Tasks)
            t.IsSelected = false;
        SelectedTask = null;
        IsPostActionSelected = true;
        ActiveOptionFields.Clear();
        CombatTeamField = null;
        PostAction.RefreshProfiles();
        MiddleMode = MiddlePanelMode.PostAction;
        OnPropertyChanged(nameof(IsSelectedTaskTemplateMissing));
        OnPropertyChanged(nameof(SelectedTaskTemplateMissingNotice));
    }

    /// <summary>
    /// Schedules an in-place option diff on UI thread (DispatcherPriority.Normal) so ComboBox selection
    /// callbacks NEVER tear down their own visual tree!
    /// </summary>
    private void ScheduleOptionReconcile()
    {
        if (_reconcilePending) return;
        _reconcilePending = true;
        _dispatcher.BeginInvoke(() =>
        {
            _reconcilePending = false;
            ReconcileOptionsInPlace(fullReset: false);
        }, DispatcherPriority.Normal);
    }

    /// <summary>
    /// Computes the exact active option tree for SelectedTask and updates ActiveOptionFields IN PLACE
    /// (preserving unchanged parent OptionFieldViewModel instances and only inserting/removing child rows).
    /// </summary>
    private void ReconcileOptionsInPlace(bool fullReset)
    {
        if (SelectedTask is null || SelectedTask.IsStartupTask)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            return;
        }

        var specTask = LegacyConfigMigrator.FindTaskSpec(_interfaceDoc, SelectedTask.TaskTypeId, SelectedTask.Model.Entry, SelectedTask.Model.DisplayName);
        if (specTask is null)
        {
            ActiveOptionFields.Clear();
            CombatTeamField = null;
            HasAdvancedOptions = false;
            return;
        }

        var capabilities = GetTaskCapabilities(SelectedTask);
        var teamOptionName = capabilities.TeamOption;
        if (!string.IsNullOrWhiteSpace(teamOptionName) &&
            _interfaceDoc.Options.TryGetValue(teamOptionName, out var teamSpec))
        {
            if (fullReset || CombatTeamField is null || !string.Equals(CombatTeamField.OptionName, teamOptionName, StringComparison.Ordinal))
            {
                if (!SelectedTask.Model.Options.TryGetValue(teamOptionName, out var teamVal))
                {
                    teamVal = new OptionValue();
                    SelectedTask.Model.Options[teamOptionName] = teamVal;
                }
                CombatTeamField = new OptionFieldViewModel(
                    teamSpec,
                    teamVal,
                    indentLevel: 0,
                    isAdvanced: false,
                    Path.Combine(_appRoot, "data", "state.json"),
                    onValueChanged: () => _configStore.ScheduleSave(),
                    onStructureChanged: ScheduleOptionReconcile,
                    presetChoices: _presetFileNames);
            }
        }
        else
        {
            CombatTeamField = null;
        }

        var replacedHidden = capabilities.EffectiveReplacedHiddenOptions;
        var advancedOptions = capabilities.EffectiveAdvancedOptions;
        var desired = new List<(string OptName, int Indent, bool IsAdvanced)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var statePath = Path.Combine(_appRoot, "data", "state.json");
        var foundAdvanced = false;

        void Walk(string optName, int indent, bool parentAdvanced)
        {
            if (!visited.Add(optName) || !_interfaceDoc.Options.TryGetValue(optName, out var opt))
                return;

            if (replacedHidden.Contains(optName))
                return;
            if (!string.IsNullOrWhiteSpace(teamOptionName) &&
                string.Equals(optName, teamOptionName, StringComparison.Ordinal))
                return;

            var isAdv = parentAdvanced || advancedOptions.Contains(optName);
            if (isAdv)
                foundAdvanced = true;
            if (isAdv && !ShowAdvancedOptions)
                return;

            desired.Add((optName, indent, isAdv));
            SelectedTask.Model.Options.TryGetValue(optName, out var saved);

            if (opt.Type is "select" or "switch")
            {
                var selectedName = OptionCompiler.ResolveSelectedCaseName(opt, saved);
                var selectedCase = opt.Cases.FirstOrDefault(c => string.Equals(c.Name, selectedName, StringComparison.Ordinal));
                if (selectedCase is not null)
                {
                    foreach (var child in selectedCase.ChildOptions)
                        Walk(child, indent + 1, isAdv);
                }
            }
            else if (opt.Type == "checkbox")
            {
                var selected = OptionCompiler.ResolveSelectedCheckboxCases(opt, saved);
                foreach (var c in opt.Cases)
                {
                    if (selected.Contains(c.Name))
                    {
                        foreach (var child in c.ChildOptions)
                            Walk(child, indent + 1, isAdv);
                    }
                }
            }
        }

        foreach (var optName in specTask.Options)
            Walk(optName, 0, false);

        HasAdvancedOptions = foundAdvanced;

        if (fullReset)
        {
            ActiveOptionFields.Clear();
        }

        // In-place diff: preserve existing instances at matching names so active ComboBox stays intact!
        var existingByName = ActiveOptionFields.ToDictionary(f => f.OptionName, StringComparer.Ordinal);
        var desiredSet = desired.Select(d => d.OptName).ToHashSet(StringComparer.Ordinal);

        // 1. Remove fields that are no longer active
        for (int i = ActiveOptionFields.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(ActiveOptionFields[i].OptionName))
                ActiveOptionFields.RemoveAt(i);
        }

        // 2. Insert or reorder desired fields in place
        for (int targetIdx = 0; targetIdx < desired.Count; targetIdx++)
        {
            var (optName, indent, isAdv) = desired[targetIdx];
            if (existingByName.TryGetValue(optName, out var existing))
            {
                existing.UpdateIndent(indent);
                var curIdx = ActiveOptionFields.IndexOf(existing);
                if (curIdx >= 0 && curIdx != targetIdx)
                    ActiveOptionFields.Move(curIdx, targetIdx);
            }
            else
            {
                if (!SelectedTask.Model.Options.TryGetValue(optName, out var optVal))
                {
                    optVal = new OptionValue();
                    SelectedTask.Model.Options[optName] = optVal;
                }

                var vm = new OptionFieldViewModel(
                    _interfaceDoc.Options[optName],
                    optVal,
                    indent,
                    isAdv,
                    statePath,
                    onValueChanged: () => _configStore.ScheduleSave(),
                    onStructureChanged: ScheduleOptionReconcile,
                    presetChoices: _presetFileNames);
                ActiveOptionFields.Insert(targetIdx, vm);
            }
        }

        // Link challenge_goal to its active child numeric input, and play_times to use_DP_potion switch
        var goalField = ActiveOptionFields.FirstOrDefault(f => string.Equals(f.OptionName, "challenge_goal", StringComparison.Ordinal));
        OptionFieldViewModel? goalChild = null;
        if (goalField is not null)
        {
            var childName = string.Equals(goalField.SelectedCase, "challenge_count", StringComparison.Ordinal)
                ? "challenge_goal_count_value"
                : "challenge_goal_ap_value";
            goalChild = ActiveOptionFields.FirstOrDefault(f => string.Equals(f.OptionName, childName, StringComparison.Ordinal));
        }

        var playTimesField = ActiveOptionFields.FirstOrDefault(f => string.Equals(f.OptionName, "play_times", StringComparison.Ordinal));
        var dpPotionField = ActiveOptionFields.FirstOrDefault(f => string.Equals(f.OptionName, "use_DP_potion", StringComparison.Ordinal));
        var hasInlineDpSwitch = playTimesField is not null && dpPotionField is not null && dpPotionField.IsSwitch;

        foreach (var field in ActiveOptionFields)
        {
            if (ReferenceEquals(field, goalField))
            {
                field.SetInlineChild(goalChild);
                field.SetInlineSwitch(null);
                field.SetHiddenInlineChild(false);
            }
            else if (ReferenceEquals(field, goalChild))
            {
                field.SetInlineChild(null);
                field.SetInlineSwitch(null);
                field.SetHiddenInlineChild(true);
            }
            else if (hasInlineDpSwitch && ReferenceEquals(field, playTimesField))
            {
                field.SetInlineChild(null);
                field.SetInlineSwitch(dpPotionField);
                field.SetHiddenInlineChild(false);
            }
            else if (hasInlineDpSwitch && ReferenceEquals(field, dpPotionField))
            {
                field.SetInlineChild(null);
                field.SetInlineSwitch(null);
                field.SetHiddenInlineChild(true);
            }
            else
            {
                field.SetInlineChild(null);
                field.SetInlineSwitch(null);
                field.SetHiddenInlineChild(false);
            }
        }
    }

    private void AddTaskFromTemplate(object? template)
    {
        if (IsRunning || template is null) return;

        TaskEntryConfig entry;
        string displayLabel;
        if (template is TaskTemplatePreset preset)
        {
            entry = preset.CreateTaskEntry(enabledOverride: true);
            displayLabel = preset.Label;
        }
        else if (template is InterfaceTaskConfig spec)
        {
            entry = new TaskEntryConfig
            {
                InstanceId = TaskEntryConfig.CreateInstanceId(),
                TaskTypeId = spec.Entry,
                DisplayName = spec.Name,
                Entry = spec.Entry,
                Enabled = true
            };
            displayLabel = spec.Label;
        }
        else
        {
            return;
        }

        _profile.Tasks.Add(entry);
        var vm = new TaskItemViewModel(
            entry,
            displayLabel,
            OnTaskEnabledChanged,
            isStartupTask: _interfaceDoc.GetTaskCapabilities(entry.EffectiveTaskTypeId).IsStartupPanel);
        Tasks.Add(vm);
        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(vm);
        _configStore.ScheduleSave();
    }

    private void DuplicateTask(TaskItemViewModel? item)
    {
        if (IsRunning || item is null) return;
        var baseName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
        var clone = new TaskEntryConfig
        {
            InstanceId = TaskEntryConfig.CreateInstanceId(),
            TaskTypeId = item.TaskTypeId,
            DisplayName = baseName + " (副本)",
            Entry = item.Model.Entry,
            Enabled = item.Model.Enabled,
            Options = CloneOptions(item.Model.Options),
            IsTemplateMissing = item.Model.IsTemplateMissing
        };
        var idx = FindTaskIndexByInstanceId(item.InstanceId);
        var insertIdx = idx >= 0 ? idx + 1 : Tasks.Count;
        _profile.Tasks.Insert(insertIdx, clone);
        var vm = new TaskItemViewModel(
            clone,
            clone.DisplayName,
            OnTaskEnabledChanged,
            isStartupTask: !clone.IsTemplateMissing && _interfaceDoc.GetTaskCapabilities(clone.EffectiveTaskTypeId).IsStartupPanel);
        Tasks.Insert(insertIdx, vm);
        OnPropertyChanged(nameof(SelectAllState));
        SelectTask(vm);
        _configStore.ScheduleSave();
    }

    private void RenameTask(TaskItemViewModel? item)
    {
        if (IsRunning || item is null) return;
        var newName = _dialogs.PromptText("重命名任务", "请输入新的任务名称：", item.DisplayName);
        if (string.IsNullOrWhiteSpace(newName)) return;
        item.DisplayName = newName.Trim();
        OnPropertyChanged(nameof(MiddlePanelTitle));
        _configStore.ScheduleSave();
    }

    private void DeleteTask(TaskItemViewModel? item)
    {
        if (IsRunning || item is null) return;
        var idx = FindTaskIndexByInstanceId(item.InstanceId);
        if (idx < 0) return;

        var removedId = item.InstanceId;
        Tasks.RemoveAt(idx);
        _profile.Tasks.RemoveAll(t => string.Equals(t.InstanceId, removedId, StringComparison.Ordinal));
        if (SelectedTask is not null && string.Equals(SelectedTask.InstanceId, removedId, StringComparison.Ordinal))
        {
            SelectTask(Tasks.Count > 0 ? Tasks[Math.Min(idx, Tasks.Count - 1)] : null);
        }
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    private void MoveTask(TaskItemViewModel? item, int delta)
    {
        if (IsRunning || item is null) return;
        var oldIdx = FindTaskIndexByInstanceId(item.InstanceId);
        var newIdx = oldIdx + delta;
        if (oldIdx < 0 || newIdx < 0 || newIdx >= Tasks.Count) return;

        Tasks.Move(oldIdx, newIdx);
        SyncProfileTasksOrder();
    }

    private void ClearOrInverseSelection()
    {
        if (IsRunning) return;
        if (_configStore.Current.Ui.InverseInsteadOfClear)
        {
            foreach (var t in Tasks)
                t.IsEnabled = !t.IsEnabled;
            OnPropertyChanged(nameof(SelectAllState));
            _configStore.ScheduleSave();
        }
        else
        {
            SetAllEnabled(false);
        }
    }

    private void SetAllEnabled(bool enabled)
    {
        if (IsRunning) return;
        foreach (var t in Tasks)
            t.IsEnabled = enabled;
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    private void OnTaskEnabledChanged()
    {
        OnPropertyChanged(nameof(SelectAllState));
        _configStore.ScheduleSave();
    }

    public async Task LinkStartOrStopAsync()
    {
        if (IsRunning)
        {
            _runner.Stop();
            return;
        }

        BannerMessage = "";
        foreach (var t in Tasks)
            t.RunState = (t.IsEnabled && !t.IsTemplateMissing) ? TaskRunState.Pending : TaskRunState.Skipped;

        var outcome = await _runner.RunAsync(_profile, _interfaceDoc);
        _dispatcher.Invoke(() =>
        {
            if (outcome.PreflightFailed)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务未启动", outcome.Summary, isError: true, systemNotify: false, durationSeconds: 4.5);
            }
            else if (!outcome.Succeeded)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务失败", outcome.Summary, isError: true, systemNotify: true, durationSeconds: 0);
            }
            else
            {
                BannerIsError = false;
                BannerMessage = "";
                var summary = string.IsNullOrWhiteSpace(outcome.Summary) ? "全部任务执行完成。" : outcome.Summary;
                _dialogs.ShowToast("HAA 任务完成", summary, isError: false, systemNotify: true, durationSeconds: 0);
            }
        });
    }

    private bool IsTaskTemplateMissing(TaskItemViewModel task)
        => task.IsTemplateMissing ||
           LegacyConfigMigrator.FindTaskSpec(_interfaceDoc, task.TaskTypeId, task.Model.Entry, task.Model.DisplayName) is null;

    public async Task RunSubsetAsync(TaskItemViewModel? target, bool fromHere)
    {
        if (target is null || IsRunning) return;
        var idx = FindTaskIndexByInstanceId(target.InstanceId);
        if (idx < 0) return;

        if (!fromHere && IsTaskTemplateMissing(target))
        {
            var notice = $"任务「{target.DisplayName}」（{target.TaskTypeId}）任务模板缺失，无法单次运行，已保留原配置与勾选状态。";
            _dispatcher.Invoke(() =>
            {
                target.RunState = TaskRunState.Skipped;
                AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", notice));
                BannerIsError = true;
                BannerMessage = notice;
                _dialogs.ShowToast("任务模板缺失", notice, isError: true, systemNotify: false, durationSeconds: 4.5);
            });
            return;
        }

        var targetId = target.InstanceId;
        var subsetList = fromHere
            ? Tasks.Skip(idx).Where(t => t.IsEnabled || string.Equals(t.InstanceId, targetId, StringComparison.Ordinal)).ToList()
            : [target];

        if (subsetList.All(IsTaskTemplateMissing))
        {
            var notice = $"任务「{target.DisplayName}」（{target.TaskTypeId}）及后续选中任务的模板均缺失，已跳过执行并保留配置。";
            _dispatcher.Invoke(() =>
            {
                foreach (var t in subsetList)
                    t.RunState = TaskRunState.Skipped;
                AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", notice));
                BannerIsError = true;
                BannerMessage = notice;
                _dialogs.ShowToast("任务模板缺失", notice, isError: true, systemNotify: false, durationSeconds: 4.5);
            });
            return;
        }

        var subsetIds = subsetList.Select(t => t.InstanceId).ToHashSet(StringComparer.Ordinal);

        foreach (var t in Tasks)
            t.RunState = (subsetIds.Contains(t.InstanceId) && !IsTaskTemplateMissing(t)) ? TaskRunState.Pending : TaskRunState.Skipped;

        var subsetProfile = new HaaProfile
        {
            Id = _profile.Id,
            Name = _profile.Name,
            Connection = _profile.Connection,
            Resource = _profile.Resource,
            PostAction = fromHere ? _profile.PostAction : new PostActionConfig(),
            Runtime = _profile.Runtime,
            Tasks = subsetList.Select(t => new TaskEntryConfig
            {
                InstanceId = t.InstanceId,
                TaskTypeId = t.TaskTypeId,
                DisplayName = t.Model.DisplayName,
                Entry = t.Model.Entry,
                Enabled = true,
                Options = t.Model.Options,
                IsTemplateMissing = IsTaskTemplateMissing(t)
            }).ToList()
        };

        BannerMessage = "";
        var outcome = await _runner.RunAsync(subsetProfile, _interfaceDoc);
        _dispatcher.Invoke(() =>
        {
            if (outcome.PreflightFailed)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务未启动", outcome.Summary, isError: true, systemNotify: false, durationSeconds: 4.5);
            }
            else if (!outcome.Succeeded)
            {
                BannerIsError = true;
                BannerMessage = outcome.Summary;
                _dialogs.ShowToast("HAA 任务失败", outcome.Summary, isError: true, systemNotify: true, durationSeconds: 0);
            }
            else
            {
                BannerIsError = false;
                BannerMessage = "";
                var summary = string.IsNullOrWhiteSpace(outcome.Summary) ? "全部任务执行完成。" : outcome.Summary;
                _dialogs.ShowToast("HAA 任务完成", summary, isError: false, systemNotify: true, durationSeconds: 0);
            }
        });
    }

    private void OnRunnerPhaseChanged(RunnerPhase phase)
    {
        _dispatcher.Invoke(() =>
        {
            _runnerPhase = phase;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(ShowTaskHoverActions));
            OnPropertyChanged(nameof(StartButtonText));
            AddTaskCommand.RaiseCanExecuteChanged();
            DuplicateTaskCommand.RaiseCanExecuteChanged();
            RenameTaskCommand.RaiseCanExecuteChanged();
            DeleteTaskCommand.RaiseCanExecuteChanged();
            MoveTaskUpCommand.RaiseCanExecuteChanged();
            MoveTaskDownCommand.RaiseCanExecuteChanged();
            RunSingleTaskCommand.RaiseCanExecuteChanged();
            RunFromHereCommand.RaiseCanExecuteChanged();
            SelectAllCommand.RaiseCanExecuteChanged();
            ClearSelectionCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnRunnerTaskStateChanged(string taskInstanceId, TaskRunState state)
    {
        _dispatcher.Invoke(() =>
        {
            var hit = Tasks.FirstOrDefault(t => string.Equals(t.InstanceId, taskInstanceId, StringComparison.Ordinal));
            if (hit is not null)
                hit.RunState = state;
        });
    }

    private readonly object _pendingLogLock = new();
    private List<HaaLogEntry> _pendingLogs = [];
    private readonly Queue<int> _pendingImageIndices = new();
    private bool _logFlushScheduled;
    private long _droppedPendingImageCount;

    internal const int MaxPendingImageFrames = 8;
    internal const int PendingLogCongestionThreshold = 64;
    internal const int CongestedPendingImageFrames = 2;

    internal int PendingLogCount
    {
        get { lock (_pendingLogLock) return _pendingLogs.Count; }
    }

    internal int PendingImageFrameCount
    {
        get { lock (_pendingLogLock) return _pendingImageIndices.Count; }
    }

    internal long DroppedPendingImageCount => Volatile.Read(ref _droppedPendingImageCount);

    private int GetPendingImageFrameBudget(int pendingCount)
    {
        var maxCache = GetMaxPreviewCacheCount();
        if (maxCache <= 0)
            return 0;
        var budget = Math.Min(maxCache, MaxPendingImageFrames);
        if (pendingCount >= PendingLogCongestionThreshold)
            budget = Math.Min(budget, CongestedPendingImageFrames);
        return budget;
    }

    private void StripOldestPendingImageLocked()
    {
        var dropIdx = _pendingImageIndices.Dequeue();
        if (dropIdx >= 0 && dropIdx < _pendingLogs.Count && _pendingLogs[dropIdx].Thumbnail is not null)
        {
            _pendingLogs[dropIdx] = _pendingLogs[dropIdx] with { Thumbnail = null };
            Interlocked.Increment(ref _droppedPendingImageCount);
        }
    }

    /// <summary>
    /// Runner threads only enqueue; the UI thread drains the queue in one batch at Background priority.
    /// When the pending queue backs up, excess raw image frames are stripped first while preserving 100% of text logs.
    /// </summary>
    internal void OnRunnerLogEmitted(HaaLogEntry entry)
    {
        if (entry.Level == LogLevel.Debug && !entry.IsSectionDivider)
            return;

        if (entry.Level == LogLevel.Info && !entry.IsSectionDivider && entry.Thumbnail is not null && !ShowDetailedLogs)
            entry = entry with { Thumbnail = null };

        bool schedule;
        lock (_pendingLogLock)
        {
            var projectedCount = _pendingLogs.Count + 1;
            var imageBudget = GetPendingImageFrameBudget(projectedCount);

            while (_pendingImageIndices.Count > imageBudget)
                StripOldestPendingImageLocked();

            if (entry.Thumbnail is not null)
            {
                if (imageBudget <= 0)
                {
                    entry = entry with { Thumbnail = null };
                    Interlocked.Increment(ref _droppedPendingImageCount);
                    _pendingLogs.Add(entry);
                }
                else
                {
                    while (_pendingImageIndices.Count >= imageBudget)
                        StripOldestPendingImageLocked();

                    var entryIndex = _pendingLogs.Count;
                    _pendingLogs.Add(entry);
                    _pendingImageIndices.Enqueue(entryIndex);
                }
            }
            else
            {
                _pendingLogs.Add(entry);
            }

            schedule = !_logFlushScheduled;
            _logFlushScheduled = true;
        }

        if (schedule)
            _dispatcher.BeginInvoke(FlushPendingLogs, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void FlushPendingLogs()
    {
        List<HaaLogEntry> batch;
        lock (_pendingLogLock)
        {
            batch = _pendingLogs;
            _pendingLogs = [];
            _pendingImageIndices.Clear();
            _logFlushScheduled = false;
        }

        if (batch.Count == 0)
            return;

        // If MaxLogThumbnails shrank while this batch was waiting, strip excess older frames before UI encoding.
        var maxCache = GetMaxPreviewCacheCount();
        if (maxCache <= 0)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch[i].Thumbnail is not null)
                {
                    batch[i] = batch[i] with { Thumbnail = null };
                    Interlocked.Increment(ref _droppedPendingImageCount);
                }
            }
        }
        else
        {
            int remainingBudget = maxCache;
            for (int i = batch.Count - 1; i >= 0; i--)
            {
                if (batch[i].Thumbnail is null)
                    continue;
                if (remainingBudget > 0)
                {
                    remainingBudget--;
                }
                else
                {
                    batch[i] = batch[i] with { Thumbnail = null };
                    Interlocked.Increment(ref _droppedPendingImageCount);
                }
            }
        }

        foreach (var entry in batch)
            AppendLogOnUiThreadCore(entry, encodePreviewAsync: true);
    }

    private const int DefaultVisibleLogCap = 2000;
    private const int UnpinnedVisibleLogCeiling = 15000;
    private bool _isLogViewPinnedToBottom = true;

    /// <summary>
    /// Synchronized by TaskQueueView's ScrollViewer. While false (user scrolled up reading logs),
    /// top-trimming (RemoveAt(0)) is deferred so the viewport never shifts, while preview cache eviction
    /// still clears evicted rows' BitmapSource immediately (keeping a fixed-height placeholder in XAML).
    /// </summary>
    public bool IsLogViewPinnedToBottom
    {
        get => _isLogViewPinnedToBottom;
        set
        {
            if (_isLogViewPinnedToBottom == value)
                return;
            _isLogViewPinnedToBottom = value;
            OnPropertyChanged(nameof(IsLogViewPinnedToBottom));
            if (value)
            {
                while (VisibleLogs.Count > DefaultVisibleLogCap)
                    RemoveOldestVisibleLog();
                TrimOldThumbnails();
            }
        }
    }

    private bool ShouldDisplayLog(StoredLogRecord record)
    {
        if (record.IsSectionDivider) return true;
        if (record.Level is LogLevel.Success or LogLevel.Warning or LogLevel.Error) return true;
        return ShowDetailedLogs && record.Level == LogLevel.Info;
    }

    private int GetMaxPreviewCacheCount()
        => Math.Clamp(_configStore.Current.Ui.MaxLogThumbnails, 0, 500);

    private static MaaImageFrame CapPreviewFrame(MaaImageFrame frame)
    {
        if (frame.Width <= PreviewMaxDimension && frame.Height <= PreviewMaxDimension)
            return frame;

        var targetWidth = frame.Width >= frame.Height
            ? PreviewMaxDimension
            : Math.Max(1, (int)Math.Floor(frame.Width * (PreviewMaxDimension / (double)frame.Height)));

        var scaled = frame.Downscale(targetWidth);
        if (scaled.Height > PreviewMaxDimension && targetWidth > 1)
            scaled = frame.Downscale(targetWidth - 1);
        return scaled;
    }

    internal bool TryGetCachedPreview(long previewId, out CachedLogPreview? preview, bool touchLru = false)
    {
        if (_previewCache.TryGetValue(previewId, out var slot))
        {
            if (touchLru && slot.OrderNode.List is not null && !ReferenceEquals(_previewOrder.Last, slot.OrderNode))
            {
                _previewOrder.Remove(slot.OrderNode);
                _previewOrder.AddLast(slot.OrderNode);
            }
            preview = slot.Preview;
            return true;
        }
        preview = null;
        return false;
    }

    private byte[]? ResolveCachedPreviewJpeg(long previewId)
        => TryGetCachedPreview(previewId, out var cached, touchLru: true) ? cached!.CompressedPreviewJpeg : null;

    private CachedLogPreview? EncodePreview(long previewId, MaaImageFrame frame)
    {
        PreviewEncodeThreadObserver?.Invoke(Environment.CurrentManagedThreadId);

        var thumbnail = BitmapHelper.ToFrozenBitmapSource(frame.Downscale(ThumbnailMaxWidth));
        if (thumbnail is null)
            return null;

        var previewFrame = CapPreviewFrame(frame);
        var jpegBytes = BitmapHelper.EncodeHighResJpeg(previewFrame);
        if (jpegBytes is null || jpegBytes.Length == 0)
            return null;

        return new CachedLogPreview(previewId, thumbnail, jpegBytes, previewFrame.Width, previewFrame.Height);
    }

    private CachedLogPreview? StorePreviewInCache(MaaImageFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.RawBgrData.Length == 0)
            return null;

        var maxThumbs = GetMaxPreviewCacheCount();
        if (maxThumbs <= 0)
        {
            TrimPreviewCacheToCap(0);
            return null;
        }

        var previewId = ++_nextPreviewId;
        var cached = EncodePreview(previewId, frame);
        if (cached is null)
            return null;

        var node = _previewOrder.AddLast(previewId);
        _previewCache[previewId] = (cached, node);

        TrimPreviewCacheToCap(maxThumbs);
        return cached;
    }

    private bool TryEnqueuePreviewEncode(long previewId, long clearGeneration, MaaImageFrame frame)
    {
        lock (_previewEncodeSync)
        {
            if (_disposed)
                return false;
            if (_inFlightPreviewEncodes == 0)
                _previewEncodeIdleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightPreviewEncodes++;
        }

        if (!_previewEncodeChannel.Writer.TryWrite(new PreviewEncodeWorkItem(previewId, clearGeneration, frame)))
        {
            DecrementInFlightPreviewEncode();
            return false;
        }

        return true;
    }

    private void OnPreviewEncodeItemDropped(PreviewEncodeWorkItem dropped)
    {
        DecrementInFlightPreviewEncode();
        if (_dispatcher.CheckAccess())
            CleanupDroppedPendingPreviewOnUiThread(dropped.PreviewId);
        else
            _dispatcher.BeginInvoke(() => CleanupDroppedPendingPreviewOnUiThread(dropped.PreviewId), DispatcherPriority.Background);
    }

    private void CleanupDroppedPendingPreviewOnUiThread(long previewId)
    {
        _pendingPreviewIds.Remove(previewId);
        _pendingVisibleLogByPreviewId.Remove(previewId);
        for (int i = _rawLogs.Count - 1; i >= 0; i--)
        {
            if (_rawLogs[i].PreviewId == previewId)
            {
                _rawLogs[i] = _rawLogs[i] with { PreviewId = null };
                break;
            }
        }
    }

    private void DecrementInFlightPreviewEncode()
    {
        TaskCompletionSource<bool>? toComplete = null;
        lock (_previewEncodeSync)
        {
            if (_inFlightPreviewEncodes > 0)
                _inFlightPreviewEncodes--;
            if (_inFlightPreviewEncodes == 0)
                toComplete = _previewEncodeIdleTcs;
        }
        toComplete?.TrySetResult(true);
    }

    internal Task WaitForPendingPreviewEncodesAsync(CancellationToken ct = default)
    {
        Task waitTask;
        lock (_previewEncodeSync)
        {
            waitTask = _previewEncodeIdleTcs.Task;
        }
        return ct.CanBeCanceled ? waitTask.WaitAsync(ct) : waitTask;
    }

    private async Task RunPreviewEncodeLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _previewEncodeChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_previewEncodeChannel.Reader.TryRead(out var workItem))
                {
                    try
                    {
                        if (ct.IsCancellationRequested ||
                            workItem.ClearGeneration != Volatile.Read(ref _logClearGeneration))
                        {
                            continue;
                        }

                        var cached = EncodePreview(workItem.PreviewId, workItem.Frame);
                        if (cached is null ||
                            ct.IsCancellationRequested ||
                            workItem.ClearGeneration != Volatile.Read(ref _logClearGeneration))
                        {
                            continue;
                        }

                        var clearGen = workItem.ClearGeneration;
                        _dispatcher.BeginInvoke(
                            () => ApplyEncodedPreviewOnUiThread(cached, clearGen),
                            DispatcherPriority.Background);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        // Ignore corrupted or unencodable frames so the background worker remains alive.
                    }
                    finally
                    {
                        DecrementInFlightPreviewEncode();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            TaskCompletionSource<bool>? toComplete = null;
            lock (_previewEncodeSync)
            {
                _inFlightPreviewEncodes = 0;
                toComplete = _previewEncodeIdleTcs;
            }
            toComplete?.TrySetResult(true);
        }
    }

    private void ApplyEncodedPreviewOnUiThread(CachedLogPreview cached, long clearGeneration)
    {
        var wasPending = _pendingPreviewIds.Remove(cached.PreviewId);
        _pendingVisibleLogByPreviewId.Remove(cached.PreviewId, out var targetItem);

        if (_disposed || clearGeneration != Volatile.Read(ref _logClearGeneration) || !wasPending)
            return;

        var maxThumbs = GetMaxPreviewCacheCount();
        if (maxThumbs <= 0)
        {
            TrimPreviewCacheToCap(0);
            return;
        }

        var node = _previewOrder.AddLast(cached.PreviewId);
        _previewCache[cached.PreviewId] = (cached, node);

        if (targetItem is not null && (targetItem.PreviewId is null || cached.PreviewId > targetItem.PreviewId))
        {
            var prevPreviewId = targetItem.PreviewId;
            targetItem.AttachPreview(cached.PreviewId, cached.Thumbnail);
            if (prevPreviewId != cached.PreviewId)
                UnregisterVisiblePreview(prevPreviewId, targetItem);
            RegisterVisiblePreview(targetItem);
        }

        TrimPreviewCacheToCap(maxThumbs);
        if (_isLogViewPinnedToBottom)
            TrimOldThumbnails();
    }

    private void RegisterVisiblePreview(LogItemViewModel item)
    {
        if (item.PreviewId is long pid)
            _visibleLogByPreviewId[pid] = item;
    }

    private void UnregisterVisiblePreview(long? previewId, LogItemViewModel item)
    {
        if (previewId is long pid &&
            _visibleLogByPreviewId.TryGetValue(pid, out var existing) &&
            ReferenceEquals(existing, item))
        {
            _visibleLogByPreviewId.Remove(pid);
        }
    }

    private void EvictVisibleThumbnailForPreview(long previewId)
    {
        if (_visibleLogByPreviewId.Remove(previewId, out var item) && item.PreviewId == previewId)
            item.ClearThumbnail();
    }

    private void RemoveOldestVisibleLog()
    {
        if (VisibleLogs.Count == 0)
            return;
        var removed = VisibleLogs[0];
        UnregisterVisiblePreview(removed.PreviewId, removed);
        if (_pendingVisibleLogByPreviewId.Count > 0)
        {
            List<long>? stalePendingKeys = null;
            foreach (var kv in _pendingVisibleLogByPreviewId)
            {
                if (ReferenceEquals(kv.Value, removed))
                {
                    stalePendingKeys ??= [];
                    stalePendingKeys.Add(kv.Key);
                }
            }
            if (stalePendingKeys is not null)
            {
                foreach (var key in stalePendingKeys)
                    _pendingVisibleLogByPreviewId.Remove(key);
            }
        }
        VisibleLogs.RemoveAt(0);
        RemoveItemFromOldestCard(removed);
        if (VisibleLogs.Count == 0)
            OnPropertyChanged(nameof(HasLogs));
    }

    private void RemoveItemFromOldestCard(LogItemViewModel removed)
    {
        if (LogCards.Count == 0)
            return;

        if (removed.IsSectionDivider)
        {
            while (LogCards.Count > 1 && LogCards[0].Entries.Count == 0)
            {
                var emptyCard = LogCards[0];
                LogCards.RemoveAt(0);
                RemoveFlatCardHeader(emptyCard);
            }
            if (VisibleLogs.Count == 0)
            {
                LogCards.Clear();
                FlatLogCardRows.Clear();
            }
            return;
        }

        for (int i = 0; i < LogCards.Count; i++)
        {
            var card = LogCards[i];
            if (card.Entries.Count > 0 && ReferenceEquals(card.Entries[0], removed))
            {
                card.Entries.RemoveAt(0);
                var removeCard = card.Entries.Count == 0 && (LogCards.Count > 1 || VisibleLogs.Count == 0);
                if (removeCard)
                    LogCards.RemoveAt(i);
                RemoveFlatEntryRow(card, removed, removeCard);
                return;
            }
            if (card.Entries.Remove(removed))
            {
                var removeCard = card.Entries.Count == 0 && (LogCards.Count > 1 || VisibleLogs.Count == 0);
                if (removeCard)
                    LogCards.RemoveAt(i);
                RemoveFlatEntryRow(card, removed, removeCard);
                return;
            }
        }
    }

    private void AppendFlatNewCard(LogRunCard card, LogItemViewModel? initialEntry)
    {
        if (initialEntry is null)
        {
            FlatLogCardRows.Add(new LogCardHeaderRowViewModel(card, LogCardRowPosition.Standalone));
            return;
        }

        FlatLogCardRows.Add(new LogCardHeaderRowViewModel(card, LogCardRowPosition.First));
        FlatLogCardRows.Add(new LogCardEntryRowViewModel(card, initialEntry, LogCardRowPosition.Last));
    }

    private void AppendFlatEntryToLastCard(LogRunCard card, LogItemViewModel entry)
    {
        if (FlatLogCardRows.Count > 0 && ReferenceEquals(FlatLogCardRows[^1].Card, card))
        {
            var previousLast = FlatLogCardRows[^1];
            previousLast.Position = previousLast.IsHeader
                ? LogCardRowPosition.First
                : LogCardRowPosition.Middle;
        }

        FlatLogCardRows.Add(new LogCardEntryRowViewModel(card, entry, LogCardRowPosition.Last));
    }

    private void RemoveFlatCardHeader(LogRunCard card)
    {
        if (FlatLogCardRows.Count > 0 &&
            FlatLogCardRows[0].IsHeader &&
            ReferenceEquals(FlatLogCardRows[0].Card, card))
        {
            FlatLogCardRows.RemoveAt(0);
            return;
        }

        for (int i = 0; i < FlatLogCardRows.Count; i++)
        {
            if (FlatLogCardRows[i].IsHeader && ReferenceEquals(FlatLogCardRows[i].Card, card))
            {
                FlatLogCardRows.RemoveAt(i);
                return;
            }
        }
    }

    private void RemoveFlatEntryRow(LogRunCard card, LogItemViewModel removed, bool removeCardHeader)
    {
        int headerIndex = -1;
        int entryIndex = -1;

        for (int i = 0; i < FlatLogCardRows.Count; i++)
        {
            var row = FlatLogCardRows[i];
            if (!ReferenceEquals(row.Card, card))
            {
                if (headerIndex >= 0)
                    break;
                continue;
            }

            if (row.IsHeader)
            {
                headerIndex = i;
            }
            else if (ReferenceEquals(row.Entry, removed))
            {
                entryIndex = i;
                break;
            }
        }

        if (entryIndex >= 0)
            FlatLogCardRows.RemoveAt(entryIndex);

        if (removeCardHeader)
        {
            if (headerIndex >= 0 && headerIndex < FlatLogCardRows.Count &&
                FlatLogCardRows[headerIndex].IsHeader &&
                ReferenceEquals(FlatLogCardRows[headerIndex].Card, card))
            {
                FlatLogCardRows.RemoveAt(headerIndex);
            }
            else
            {
                RemoveFlatCardHeader(card);
            }
            return;
        }

        if (headerIndex >= 0 && headerIndex < FlatLogCardRows.Count &&
            FlatLogCardRows[headerIndex].IsHeader &&
            ReferenceEquals(FlatLogCardRows[headerIndex].Card, card))
        {
            if (card.Entries.Count == 0)
            {
                FlatLogCardRows[headerIndex].Position = LogCardRowPosition.Standalone;
            }
            else
            {
                FlatLogCardRows[headerIndex].Position = LogCardRowPosition.First;
                var lastEntryIndex = headerIndex + card.Entries.Count;
                if (lastEntryIndex < FlatLogCardRows.Count &&
                    ReferenceEquals(FlatLogCardRows[lastEntryIndex].Card, card))
                {
                    FlatLogCardRows[lastEntryIndex].Position = LogCardRowPosition.Last;
                }
            }
        }
    }

    private static bool IsTaskStartRecord(StoredLogRecord record)
        => record.IsSectionDivider ||
           record.Message.StartsWith("开始任务：", StringComparison.Ordinal);

    private static string ExtractTaskCardTitle(string message)
    {
        var trimmed = (message ?? "").Trim();
        const string prefix = "开始任务：";
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            var title = trimmed[prefix.Length..].Trim();
            if (!string.IsNullOrEmpty(title))
                return title;
        }
        return string.IsNullOrEmpty(trimmed) ? "任务日志" : trimmed;
    }

    private static bool TryGetTaskTerminalStatus(StoredLogRecord record, out LogRunCardStatus status)
    {
        var msg = record.Message ?? "";
        if (msg.StartsWith("完成任务：", StringComparison.Ordinal))
        {
            status = LogRunCardStatus.Succeeded;
            return true;
        }
        if (msg.StartsWith("任务失败：", StringComparison.Ordinal))
        {
            status = LogRunCardStatus.Failed;
            return true;
        }
        if (msg.StartsWith("任务已停止：", StringComparison.Ordinal))
        {
            status = LogRunCardStatus.Stopped;
            return true;
        }
        status = LogRunCardStatus.Running;
        return false;
    }

    private static bool TryGetRunSummaryStatus(StoredLogRecord record, out LogRunCardStatus status)
    {
        var msg = (record.Message ?? "").Trim();
        if (msg == "全部任务执行完成。")
        {
            status = LogRunCardStatus.Succeeded;
            return true;
        }
        if (msg == "部分任务执行失败。")
        {
            status = LogRunCardStatus.Failed;
            return true;
        }
        if (msg is "任务已由用户手动停止。" or "任务已停止。")
        {
            status = LogRunCardStatus.Stopped;
            return true;
        }
        status = LogRunCardStatus.Running;
        return false;
    }

    private static bool IsPreflightOrFatalTerminalRecord(StoredLogRecord record)
    {
        if (record.Level != LogLevel.Error && record.Level != LogLevel.Warning)
            return false;
        var msg = record.Message ?? "";
        return msg.StartsWith("未勾选任何任务", StringComparison.Ordinal) ||
               msg.Contains("参数校验失败：", StringComparison.Ordinal) ||
               msg.StartsWith("已勾选任务的模板均缺失", StringComparison.Ordinal) ||
               msg.StartsWith("未找到可执行的任务", StringComparison.Ordinal) ||
               msg.StartsWith("未找到可用的 ADB", StringComparison.Ordinal) ||
               msg.StartsWith("interface.json 未定义", StringComparison.Ordinal) ||
               msg.StartsWith("缺少资源目录：", StringComparison.Ordinal) ||
               msg.StartsWith("MaaResource 加载失败", StringComparison.Ordinal) ||
               msg.StartsWith("未找到 Python 运行时", StringComparison.Ordinal) ||
               msg.StartsWith("Python Agent 握手超时", StringComparison.Ordinal) ||
               msg.StartsWith("设备连接失败：", StringComparison.Ordinal) ||
               msg.StartsWith("执行异常：", StringComparison.Ordinal);
    }

    private static bool IsPreambleMessage(string msg)
        => msg.StartsWith("加载资源包：", StringComparison.Ordinal) ||
           msg.StartsWith("启动 Python Agent", StringComparison.Ordinal) ||
           msg.StartsWith("Python Agent 已连接", StringComparison.Ordinal) ||
           msg.StartsWith("连接 ADB：", StringComparison.Ordinal) ||
           msg.StartsWith("连接设备：", StringComparison.Ordinal) ||
           msg.StartsWith("设备已连接：", StringComparison.Ordinal) ||
           msg.StartsWith("启用雷电", StringComparison.Ordinal) ||
           msg.StartsWith("启用 MuMu", StringComparison.Ordinal) ||
           msg.StartsWith("已开启雷电", StringComparison.Ordinal) ||
           msg.StartsWith("已开启 MuMu", StringComparison.Ordinal) ||
           msg.StartsWith("首次连接失败", StringComparison.Ordinal) ||
           msg.StartsWith("ADB 连接失败", StringComparison.Ordinal) ||
           msg.StartsWith("等待模拟器启动", StringComparison.Ordinal) ||
           msg.StartsWith("执行开始前脚本：", StringComparison.Ordinal);

    private static string InferFallbackCardTitle(StoredLogRecord record)
    {
        if (IsPreambleMessage(record.Message ?? ""))
            return "运行准备";
        return record.Source switch
        {
            "Update" => "更新通知",
            "Schedule" => "定时任务",
            "Config" => "配置状态",
            "Integrity" => "完整性检查",
            _ => "运行日志"
        };
    }

    private bool CanCompactWithLastVisible(StoredLogRecord record)
    {
        if (!CompactLogs || record.IsSectionDivider || VisibleLogs.Count == 0)
            return false;
        if (LogCards.Count > 0 && LogCards[^1].IsCompleted)
            return false;
        var last = VisibleLogs[^1];
        return !last.IsSectionDivider &&
               last.Level == record.Level &&
               string.Equals(last.Message, record.Message, StringComparison.Ordinal);
    }

    private void AppendItemToLogCards(StoredLogRecord record, LogItemViewModel item)
    {
        if (IsTaskStartRecord(record))
        {
            if (LogCards.Count > 0)
            {
                var prev = LogCards[^1];
                if (!prev.IsCompleted)
                    prev.Status = prev.HasErrors ? LogRunCardStatus.Failed : LogRunCardStatus.Succeeded;
            }

            var newCard = new LogRunCard(ExtractTaskCardTitle(record.Message), LogRunCardStatus.Running);
            if (!record.IsSectionDivider)
                newCard.Entries.Add(item);
            LogCards.Add(newCard);
            AppendFlatNewCard(newCard, record.IsSectionDivider ? null : item);
            return;
        }

        if (TryGetRunSummaryStatus(record, out var summaryStatus))
        {
            LogRunCard card;
            var createdNewCard = false;
            if (LogCards.Count > 0)
            {
                card = LogCards[^1];
            }
            else
            {
                card = new LogRunCard(InferFallbackCardTitle(record), summaryStatus);
                LogCards.Add(card);
                createdNewCard = true;
            }

            card.Entries.Add(item);
            if (createdNewCard)
                AppendFlatNewCard(card, item);
            else
                AppendFlatEntryToLastCard(card, item);
            if (!card.IsCompleted)
                card.Status = summaryStatus;
            return;
        }

        LogRunCard target;
        var createdTargetCard = false;
        if (LogCards.Count == 0 || LogCards[^1].IsCompleted)
        {
            target = new LogRunCard(InferFallbackCardTitle(record), LogRunCardStatus.Running);
            LogCards.Add(target);
            createdTargetCard = true;
        }
        else
        {
            target = LogCards[^1];
        }

        target.Entries.Add(item);
        if (createdTargetCard)
            AppendFlatNewCard(target, item);
        else
            AppendFlatEntryToLastCard(target, item);
        if (record.Level == LogLevel.Error)
            target.HasErrors = true;

        if (TryGetTaskTerminalStatus(record, out var taskTermStatus))
        {
            if (!string.IsNullOrWhiteSpace(record.DurationText))
                target.DurationText = record.DurationText;
            target.Status = taskTermStatus;
        }
        else if (IsPreflightOrFatalTerminalRecord(record))
        {
            target.Status = LogRunCardStatus.Failed;
        }
    }

    private void RemoveCachedPreview(long previewId)
    {
        if (_previewCache.Remove(previewId, out var slot) && slot.OrderNode.List is not null)
            _previewOrder.Remove(slot.OrderNode);
        EvictVisibleThumbnailForPreview(previewId);
    }

    private void TrimPreviewCacheToCap(int maxThumbs)
    {
        if (maxThumbs <= 0)
        {
            if (_previewCache.Count > 0)
            {
                foreach (var previewId in _previewCache.Keys)
                    EvictVisibleThumbnailForPreview(previewId);
                _previewCache.Clear();
                _previewOrder.Clear();
            }
            if (_visibleLogByPreviewId.Count > 0)
            {
                foreach (var item in _visibleLogByPreviewId.Values.ToArray())
                    item.ClearThumbnail();
                _visibleLogByPreviewId.Clear();
            }
            return;
        }

        while (_previewCache.Count > maxThumbs && _previewOrder.First is { } oldest)
        {
            var evictedId = oldest.Value;
            _previewOrder.RemoveFirst();
            _previewCache.Remove(evictedId);
            EvictVisibleThumbnailForPreview(evictedId);
        }
    }

    private LogItemViewModel CreateLogItemViewModel(StoredLogRecord record, CachedLogPreview? cachedPreview, string dateFormat)
        => new(
            record.Timestamp,
            record.Level,
            record.Source,
            record.Message,
            record.RepeatCount,
            record.IsSectionDivider,
            record.DurationText,
            cachedPreview?.PreviewId,
            cachedPreview?.Thumbnail,
            ResolveCachedPreviewJpeg,
            dateFormat,
            hadThumbnail: cachedPreview is not null || (record.PreviewId is long pid && !_pendingPreviewIds.Contains(pid)));

    public void AppendLogOnUiThread(HaaLogEntry entry)
        => AppendLogOnUiThreadCore(entry, encodePreviewAsync: false);

    private void AppendLogOnUiThreadCore(HaaLogEntry entry, bool encodePreviewAsync)
    {
        if (entry.Level == LogLevel.Debug && !entry.IsSectionDivider)
            return;

        CachedLogPreview? cachedPreview = null;
        long? previewId = null;

        var frame = entry.Thumbnail;
        var hasValidFrame = frame is not null && frame.Width > 0 && frame.Height > 0 && frame.RawBgrData.Length > 0;
        var maxThumbs = GetMaxPreviewCacheCount();
        if (maxThumbs <= 0)
        {
            TrimPreviewCacheToCap(0);
            hasValidFrame = false;
        }

        if (hasValidFrame)
        {
            if (encodePreviewAsync)
            {
                var nextPreviewId = ++_nextPreviewId;
                var clearGeneration = Volatile.Read(ref _logClearGeneration);
                _pendingPreviewIds.Add(nextPreviewId);
                if (TryEnqueuePreviewEncode(nextPreviewId, clearGeneration, frame!))
                {
                    previewId = nextPreviewId;
                }
                else
                {
                    _pendingPreviewIds.Remove(nextPreviewId);
                }
            }
            else
            {
                cachedPreview = StorePreviewInCache(frame);
                previewId = cachedPreview?.PreviewId;
            }
        }

        if (_previewCache.Count > maxThumbs || (maxThumbs == 0 && _visibleLogByPreviewId.Count > 0))
            TrimPreviewCacheToCap(maxThumbs);

        var record = new StoredLogRecord(
            Timestamp: entry.Timestamp,
            Level: entry.Level,
            Source: entry.Source,
            Message: entry.Message,
            RepeatCount: entry.RepeatCount,
            IsSectionDivider: entry.IsSectionDivider,
            DurationText: entry.DurationText,
            PreviewId: previewId);

        _rawLogs.Add(record);
        const int maxRawLogs = 4000;
        if (_rawLogs.Count > maxRawLogs)
        {
            var removeCount = _rawLogs.Count - maxRawLogs;
            for (int i = 0; i < removeCount; i++)
            {
                if (_rawLogs[i].PreviewId is long expiredPreviewId)
                {
                    _pendingPreviewIds.Remove(expiredPreviewId);
                    _pendingVisibleLogByPreviewId.Remove(expiredPreviewId);
                    RemoveCachedPreview(expiredPreviewId);
                }
            }
            _rawLogs.RemoveRange(0, removeCount);
        }

        if (!ShouldDisplayLog(record))
            return;

        var fmt = _configStore.Current.Ui.LogDateFormat;
        if (CanCompactWithLastVisible(record))
        {
            var last = VisibleLogs[^1];
            var prevPreviewId = last.PreviewId;
            var isPendingPreview = encodePreviewAsync && previewId.HasValue;
            last.IncrementRepeat(cachedPreview?.PreviewId, cachedPreview?.Thumbnail, hadNewerThumbnail: !isPendingPreview && record.PreviewId.HasValue);
            if (last.PreviewId != prevPreviewId)
            {
                UnregisterVisiblePreview(prevPreviewId, last);
                RegisterVisiblePreview(last);
            }
            if (isPendingPreview && previewId is long pendingCompactId)
                _pendingVisibleLogByPreviewId[pendingCompactId] = last;
            return;
        }

        var wasEmpty = VisibleLogs.Count == 0;
        var item = CreateLogItemViewModel(record, cachedPreview, fmt);
        VisibleLogs.Add(item);
        AppendItemToLogCards(record, item);
        RegisterVisiblePreview(item);
        if (encodePreviewAsync && previewId is long pendingId)
            _pendingVisibleLogByPreviewId[pendingId] = item;
        if (wasEmpty)
            OnPropertyChanged(nameof(HasLogs));
        var activeCap = _isLogViewPinnedToBottom ? DefaultVisibleLogCap : UnpinnedVisibleLogCeiling;
        while (VisibleLogs.Count > activeCap)
            RemoveOldestVisibleLog();
    }

    private void RebuildVisibleLogs()
    {
        _visibleLogRebuildCount++;
        var maxThumbs = GetMaxPreviewCacheCount();
        TrimPreviewCacheToCap(maxThumbs);

        _visibleLogByPreviewId.Clear();
        _pendingVisibleLogByPreviewId.Clear();
        VisibleLogs.Clear();
        LogCards.Clear();
        FlatLogCardRows.Clear();
        var fmt = _configStore.Current.Ui.LogDateFormat;
        foreach (var record in _rawLogs)
        {
            if (!ShouldDisplayLog(record))
                continue;

            CachedLogPreview? cachedPreview = null;
            var isPendingPreview = false;
            if (record.PreviewId is long pid)
            {
                if (!TryGetCachedPreview(pid, out cachedPreview, touchLru: false))
                    isPendingPreview = _pendingPreviewIds.Contains(pid);
            }

            if (CanCompactWithLastVisible(record))
            {
                var last = VisibleLogs[^1];
                var prevPreviewId = last.PreviewId;
                last.IncrementRepeat(cachedPreview?.PreviewId, cachedPreview?.Thumbnail, hadNewerThumbnail: !isPendingPreview && record.PreviewId.HasValue);
                if (last.PreviewId != prevPreviewId)
                {
                    UnregisterVisiblePreview(prevPreviewId, last);
                    RegisterVisiblePreview(last);
                }
                if (isPendingPreview && record.PreviewId is long pendingCompactPid)
                    _pendingVisibleLogByPreviewId[pendingCompactPid] = last;
                continue;
            }
            var item = CreateLogItemViewModel(record, cachedPreview, fmt);
            VisibleLogs.Add(item);
            AppendItemToLogCards(record, item);
            RegisterVisiblePreview(item);
            if (isPendingPreview && record.PreviewId is long pendingPid)
                _pendingVisibleLogByPreviewId[pendingPid] = item;
        }
        OnPropertyChanged(nameof(HasLogs));
        TrimOldThumbnails();
    }

    private void TrimOldThumbnails()
    {
        var maxThumbs = GetMaxPreviewCacheCount();
        TrimPreviewCacheToCap(maxThumbs);

        var thumbIndices = new List<int>();
        for (int i = 0; i < VisibleLogs.Count; i++)
        {
            var item = VisibleLogs[i];
            if (item.PreviewId is long pid)
            {
                if (!_previewCache.ContainsKey(pid))
                {
                    UnregisterVisiblePreview(pid, item);
                    item.ClearThumbnail();
                }
                else if (item.HasThumbnail)
                {
                    thumbIndices.Add(i);
                }
            }
            else if (item.HasThumbnail)
            {
                item.ClearThumbnail();
            }
        }

        var excess = thumbIndices.Count - maxThumbs;
        for (int i = 0; i < excess; i++)
        {
            var item = VisibleLogs[thumbIndices[i]];
            UnregisterVisiblePreview(item.PreviewId, item);
            item.ClearThumbnail();
        }
    }

    private void PreviewLogScreenshot(LogItemViewModel? item)
    {
        if (item is null) return;
        BitmapSource? full = null;
        if (item.PreviewId is long previewId && TryGetCachedPreview(previewId, out var cached, touchLru: true))
            full = BitmapHelper.DecodeFrozenImage(cached!.CompressedPreviewJpeg) ?? cached.Thumbnail;
        full ??= item.GetFullPreviewBitmap();
        if (full is null) return;
        _dialogs.ShowImagePreview(full, $"{item.TimeText} {item.Message}");
    }

    private void CopyLogs()
    {
        var sb = new StringBuilder();
        foreach (var item in VisibleLogs)
            sb.AppendLine(item.FormattedLine);
        _dialogs.CopyToClipboard(sb.ToString());
        _dialogs.ShowToast("HAA", "已复制运行日志", systemNotify: false);
    }

    private void ClearLogs()
    {
        lock (_pendingLogLock)
        {
            _pendingLogs.Clear();
            _pendingImageIndices.Clear();
        }
        Interlocked.Increment(ref _logClearGeneration);
        _pendingPreviewIds.Clear();
        _pendingVisibleLogByPreviewId.Clear();
        _rawLogs.Clear();
        TrimPreviewCacheToCap(0);
        VisibleLogs.Clear();
        LogCards.Clear();
        FlatLogCardRows.Clear();
        OnPropertyChanged(nameof(HasLogs));
        _dialogs.ShowToast("HAA", "已清空运行日志", systemNotify: false);
    }

    private void SyncProfileTasksOrder()
    {
        _profile.Tasks.Clear();
        foreach (var t in Tasks)
            _profile.Tasks.Add(t.Model);
        _configStore.ScheduleSave();
    }

    private static Dictionary<string, OptionValue> CloneOptions(Dictionary<string, OptionValue> src)
    {
        var copy = new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        foreach (var (k, v) in src)
        {
            copy[k] = new OptionValue
            {
                Value = v.Value,
                SelectedCases = v.SelectedCases is null ? null : [.. v.SelectedCases],
                Inputs = v.Inputs is null ? null : new Dictionary<string, string>(v.Inputs, StringComparer.Ordinal),
                Children = v.Children is null ? null : CloneOptions(v.Children)
            };
        }
        return copy;
    }

    // ---- GongSolutions DragDrop ----

    public void DragOver(IDropInfo dropInfo)
    {
        if (dropInfo.Data is TaskItemViewModel)
        {
            dropInfo.DropTargetAdorner = DropTargetAdorners.Insert;
            dropInfo.Effects = DragDropEffects.Move;
        }
    }

    public void Drop(IDropInfo dropInfo)
    {
        if (dropInfo.Data is not TaskItemViewModel source) return;
        var oldIndex = FindTaskIndexByInstanceId(source.InstanceId);
        if (oldIndex < 0) return;

        var insertIndex = dropInfo.InsertIndex;
        if (oldIndex < insertIndex) insertIndex--;
        insertIndex = Math.Clamp(insertIndex, 0, Tasks.Count - 1);
        if (oldIndex == insertIndex) return;

        Tasks.Move(oldIndex, insertIndex);
        SyncProfileTasksOrder();
    }
}
