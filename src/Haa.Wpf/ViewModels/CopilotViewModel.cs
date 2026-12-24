using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

public sealed record NamedOption(string Key, string Label);

public sealed class CommunityOptionViewModel
{
    public string Id { get; }
    public string Label { get; }
    public ImageSource? Icon { get; }

    public CommunityOptionViewModel(string id, string label, string iconPath)
    {
        Id = id;
        Label = label;
        Icon = BitmapHelper.LoadFrozenBlackIcon(iconPath, 32);
    }
}

public sealed class TeamSlotViewModel : ObservableObject
{
    private readonly Func<FormationCatalog> _catalogProvider;
    private readonly Action<TeamSlotViewModel> _onPickCharacter;
    private readonly Action<TeamSlotViewModel> _onPickAr;
    private readonly Action<TeamSlotViewModel> _onClearCharacter;
    private readonly Action<TeamSlotViewModel> _onClearAr;
    private readonly Action<TeamSlotViewModel> _onSetSupport;

    private bool _isSupport;
    private string _characterKey = "";
    private int _variantId;
    private string _lowStarElement = "";
    private string _arId = "";
    private string _supportPreviewCharKey = "";
    private int _supportPreviewVariantId;
    private string _supportPreviewName = "";

    public int Position { get; private set; }
    public bool IsLeader => Position == 1;
    public bool IsFrontLine => Position <= 4;
    public bool CanSetSupport => Position >= 2 && !IsSupport;

    public bool IsSupport
    {
        get => _isSupport;
        set
        {
            if (!SetProperty(ref _isSupport, value)) return;
            NotifyDisplayChanged();
        }
    }

    public string CharacterKey
    {
        get => _characterKey;
        set
        {
            if (!SetProperty(ref _characterKey, value ?? "")) return;
            NotifyDisplayChanged();
        }
    }

    public int VariantId
    {
        get => _variantId;
        set
        {
            if (!SetProperty(ref _variantId, value)) return;
            NotifyDisplayChanged();
        }
    }

    public string LowStarElement
    {
        get => _lowStarElement;
        set
        {
            if (!SetProperty(ref _lowStarElement, value ?? "")) return;
            NotifyDisplayChanged();
        }
    }

    public string ArId
    {
        get => _arId;
        set
        {
            if (!SetProperty(ref _arId, value ?? "")) return;
            NotifyArChanged();
        }
    }

    public bool HasCharacter => !IsSupport && !string.IsNullOrWhiteSpace(CharacterKey);
    public bool HasAr => !IsSupport && !string.IsNullOrWhiteSpace(ArId);
    public bool HasDisplayIcon => CharacterIcon is not null;

    public ImageSource? CharacterIcon
    {
        get
        {
            if (IsSupport)
            {
                if (string.IsNullOrWhiteSpace(_supportPreviewCharKey)) return null;
                var sc = _catalogProvider().FindCharacter(_supportPreviewCharKey, _supportPreviewVariantId);
                return BitmapHelper.LoadFrozenIcon(sc?.IconPath, 112);
            }
            if (!HasCharacter) return null;
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return BitmapHelper.LoadFrozenIcon(entry?.IconPath, 112);
        }
    }

    public string CharacterTitle
    {
        get
        {
            if (IsSupport) return _supportPreviewName;
            if (!HasCharacter) return "";
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return entry?.DisplayTitle ?? $"{CharacterKey} #{VariantId:D2}";
        }
    }

    public string CharacterTooltip
    {
        get
        {
            if (IsSupport) return string.IsNullOrWhiteSpace(_supportPreviewName) ? "助战位" : $"助战：{_supportPreviewName}";
            if (!HasCharacter) return "选择角色";
            var entry = _catalogProvider().FindCharacter(CharacterKey, VariantId, LowStarElement);
            return entry is not null ? $"{entry.DisplayTitle}\n{entry.Subtitle}" : CharacterTitle;
        }
    }

    public ImageSource? ArIcon
    {
        get
        {
            if (!HasAr) return null;
            var ar = _catalogProvider().FindAr(ArId);
            return BitmapHelper.LoadFrozenIcon(ar?.IconPath, 112);
        }
    }

    public string ArTitle
    {
        get
        {
            if (!HasAr) return "";
            var ar = _catalogProvider().FindAr(ArId);
            return ar?.DisplayName ?? ArId;
        }
    }

    public string ArTooltip
    {
        get
        {
            if (IsSupport) return "助战 AR 由下方规则筛选";
            if (!HasAr) return "选择 AR";
            var ar = _catalogProvider().FindAr(ArId);
            return ar is not null && ar.HasDropBoost ? $"{ar.DisplayName}\n{ar.EffectSummary}" : ArTitle;
        }
    }

    public RelayCommand PickCharacterCommand { get; }
    public RelayCommand PickArCommand { get; }
    public RelayCommand ClearCharacterCommand { get; }
    public RelayCommand ClearArCommand { get; }
    public RelayCommand SetAsSupportCommand { get; }

    public TeamSlotViewModel(
        int position,
        Func<FormationCatalog> catalogProvider,
        Action<TeamSlotViewModel> onPickCharacter,
        Action<TeamSlotViewModel> onPickAr,
        Action<TeamSlotViewModel> onClearCharacter,
        Action<TeamSlotViewModel> onClearAr,
        Action<TeamSlotViewModel> onSetSupport)
    {
        Position = position;
        _catalogProvider = catalogProvider;
        _onPickCharacter = onPickCharacter;
        _onPickAr = onPickAr;
        _onClearCharacter = onClearCharacter;
        _onClearAr = onClearAr;
        _onSetSupport = onSetSupport;

        PickCharacterCommand = new RelayCommand(() => _onPickCharacter(this), () => !IsSupport);
        PickArCommand = new RelayCommand(() => _onPickAr(this), () => !IsSupport);
        ClearCharacterCommand = new RelayCommand(() => _onClearCharacter(this), () => HasCharacter);
        ClearArCommand = new RelayCommand(() => _onClearAr(this), () => HasAr);
        SetAsSupportCommand = new RelayCommand(() => _onSetSupport(this), () => CanSetSupport);
    }

    public void UpdateSupportPreview(string charKey, int variantId, string name)
    {
        _supportPreviewCharKey = charKey ?? "";
        _supportPreviewVariantId = variantId;
        _supportPreviewName = name ?? "";
        if (IsSupport)
            NotifyDisplayChanged();
    }

    public void ApplyFromModel(TeamSlotConfig model)
    {
        Position = model.Position;
        _isSupport = model.IsSupport;
        _characterKey = model.CharacterKey;
        _variantId = model.VariantId;
        _lowStarElement = model.LowStarElement;
        _arId = model.ArId;
        OnPropertyChanged(nameof(Position));
        OnPropertyChanged(nameof(IsLeader));
        OnPropertyChanged(nameof(IsFrontLine));
        NotifyDisplayChanged();
        NotifyArChanged();
    }

    public TeamSlotConfig ToModel() => new()
    {
        Position = Position,
        IsSupport = IsSupport,
        CharacterKey = IsSupport ? "" : CharacterKey,
        VariantId = IsSupport ? 0 : VariantId,
        LowStarElement = IsSupport ? "" : LowStarElement,
        ArId = IsSupport ? "" : ArId,
    };

    internal void NotifyCatalogReady()
    {
        NotifyDisplayChanged();
        NotifyArChanged();
    }

    private void NotifyDisplayChanged()
    {
        OnPropertyChanged(nameof(IsSupport));
        OnPropertyChanged(nameof(CanSetSupport));
        OnPropertyChanged(nameof(HasCharacter));
        OnPropertyChanged(nameof(HasAr));
        OnPropertyChanged(nameof(HasDisplayIcon));
        OnPropertyChanged(nameof(CharacterIcon));
        OnPropertyChanged(nameof(CharacterTitle));
        OnPropertyChanged(nameof(CharacterTooltip));
        OnPropertyChanged(nameof(ArIcon));
        OnPropertyChanged(nameof(ArTitle));
        OnPropertyChanged(nameof(ArTooltip));
        PickCharacterCommand.RaiseCanExecuteChanged();
        PickArCommand.RaiseCanExecuteChanged();
        ClearCharacterCommand.RaiseCanExecuteChanged();
        ClearArCommand.RaiseCanExecuteChanged();
        SetAsSupportCommand.RaiseCanExecuteChanged();
    }

    private void NotifyArChanged()
    {
        OnPropertyChanged(nameof(HasAr));
        OnPropertyChanged(nameof(ArIcon));
        OnPropertyChanged(nameof(ArTitle));
        OnPropertyChanged(nameof(ArTooltip));
        ClearArCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>
/// One simple support filter row (plain AND condition: Field [Op] [Value]).
/// Complex boolean/regex conditions belong in the dedicated Custom Filter Expression mode.
/// </summary>
public sealed class SupportRuleRowViewModel : ObservableObject
{
    public static readonly IReadOnlyList<NamedOption> FieldOptions =
    [
        new("character", "角色"),
        new("ar", "AR"),
        new("ar_effect", "AR效果"),
        new("element", "属性"),
        new("ATK", "ATK"),
        new("HP", "HP"),
        new("Level", "等级"),
        new("Skill", "技能"),
        new("S.A.Lv", "神器"),
        new("AR_Lv", "AR等级"),
        new("SATK", "种子ATK"),
        new("SHP", "种子HP"),
        new("SLevel", "种子等级"),
        new("SSkill", "种子技能"),
        new("is_friend", "战友"),
    ];

    public static readonly IReadOnlyList<NamedOption> OperatorOptions =
    [
        new("gte", "≥"),
        new("gt", ">"),
        new("lte", "≤"),
        new("lt", "<"),
        new("eq", "="),
    ];

    public static readonly IReadOnlyList<NamedOption> ArEffectOptions =
    [
        new("any_drop", "任意掉落"),
        new("coin", "金币"),
        new("flower", "花朵"),
        new("seed", "种子"),
        new("ar", "AR币"),
        new("point", "战友点"),
        new("character_exp", "角色经验"),
        new("user_exp", "玩家经验"),
        new("community_change", "工会装饰"),
        new("community_update", "工会强化"),
    ];

    public static readonly IReadOnlyList<NamedOption> ElementOptions =
    [
        new("fire", "火"), new("water", "水"), new("wood", "木"),
        new("light", "天"), new("dark", "冥"), new("evil", "魔"),
        new("hero", "英雄"), new("world", "世界"), new("all", "全"),
        new("zero", "零"), new("infinity", "无限"), new("default", "FREE"),
    ];

    private static readonly HashSet<string> NumericFields = new(StringComparer.Ordinal)
    {
        "ATK", "HP", "Level", "Skill", "S.A.Lv", "AR_Lv", "SATK", "SHP", "SLevel", "SSkill",
    };

    private readonly Func<FormationCatalog> _catalogProvider;
    private readonly Action _onChanged;
    private readonly Action<SupportRuleRowViewModel> _onRemoveRow;
    private readonly Action<SupportRuleRowViewModel> _onPickCharacter;
    private readonly Action<SupportRuleRowViewModel> _onPickAr;

    private string _field = "ATK";
    private string _op = "gte";
    private string _value = "7000";
    private int _variantId;
    private string _element = "";
    private bool _suppressPickOnFieldChange;

    public string Field
    {
        get => _field;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _field, next)) return;

            if (!_suppressPickOnFieldChange)
            {
                if (next == "character")
                {
                    _op = "eq";
                    _onPickCharacter(this);
                }
                else if (next == "ar")
                {
                    _op = "eq";
                    _onPickAr(this);
                }
                else if (next == "ar_effect")
                {
                    _op = "eq";
                    if (!ArEffectOptions.Any(o => o.Key == _value)) _value = "any_drop";
                }
                else if (next == "element")
                {
                    _op = "eq";
                    if (!ElementOptions.Any(o => o.Key == _value)) _value = "fire";
                }
                else if (next == "is_friend")
                {
                    _op = "eq";
                    _value = "true";
                }
                else if (NumericFields.Contains(next))
                {
                    if (!OperatorOptions.Any(o => o.Key == _op)) _op = "gte";
                    if (!int.TryParse(_value, out _)) _value = "7000";
                }
            }

            NotifyFieldState();
            _onChanged();
        }
    }

    public string Op
    {
        get => _op;
        set
        {
            if (!SetProperty(ref _op, value ?? "gte")) return;
            _onChanged();
        }
    }

    public string Value
    {
        get => _value;
        set
        {
            if (!SetProperty(ref _value, value ?? "")) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public int VariantId
    {
        get => _variantId;
        set
        {
            if (!SetProperty(ref _variantId, value)) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public string Element
    {
        get => _element;
        set
        {
            if (!SetProperty(ref _element, value ?? "")) return;
            NotifyCardPreview();
            _onChanged();
        }
    }

    public bool IsCharacterField => Field == "character";
    public bool IsArField => Field == "ar";
    public bool IsArEffectField => Field == "ar_effect";
    public bool IsElementField => Field == "element";
    public bool IsNumericField => NumericFields.Contains(Field);
    public bool IsFriendField => Field == "is_friend";
    public bool HasInlineCard => (IsCharacterField || IsArField) && CardIcon is not null;

    public string InlineCardPrefix => IsCharacterField ? "角色" : "AR";

    public ImageSource? CardIcon
    {
        get
        {
            if (IsCharacterField && !string.IsNullOrWhiteSpace(Value))
            {
                var c = _catalogProvider().FindCharacter(Value, VariantId, Element);
                return BitmapHelper.LoadFrozenIcon(c?.IconPath, 48);
            }
            if (IsArField && !string.IsNullOrWhiteSpace(Value))
            {
                var ar = _catalogProvider().FindAr(Value);
                return BitmapHelper.LoadFrozenIcon(ar?.IconPath, 48);
            }
            return null;
        }
    }

    public string CardTooltip
    {
        get
        {
            if (IsCharacterField && !string.IsNullOrWhiteSpace(Value))
            {
                var c = _catalogProvider().FindCharacter(Value, VariantId, Element);
                return c is not null
                    ? (VariantId > 0 ? c.DisplayTitle : c.DisplayNameZh)
                    : Value;
            }
            if (IsArField && !string.IsNullOrWhiteSpace(Value))
            {
                var ar = _catalogProvider().FindAr(Value);
                return ar?.DisplayName ?? Value;
            }
            return "";
        }
    }

    public RelayCommand RemoveRowCommand { get; }
    public RelayCommand PickCardCommand { get; }

    public SupportRuleRowViewModel(
        Func<FormationCatalog> catalogProvider,
        Action onChanged,
        Action<SupportRuleRowViewModel> onRemoveRow,
        Action<SupportRuleRowViewModel> onPickCharacter,
        Action<SupportRuleRowViewModel> onPickAr)
    {
        _catalogProvider = catalogProvider;
        _onChanged = onChanged;
        _onRemoveRow = onRemoveRow;
        _onPickCharacter = onPickCharacter;
        _onPickAr = onPickAr;

        RemoveRowCommand = new RelayCommand(() => _onRemoveRow(this));
        PickCardCommand = new RelayCommand(() =>
        {
            if (IsCharacterField) _onPickCharacter(this);
            else if (IsArField) _onPickAr(this);
        });
    }

    public void ApplyFromModel(SupportFilterBlock block)
    {
        _suppressPickOnFieldChange = true;
        try
        {
            _field = string.IsNullOrWhiteSpace(block.Field) ? "ATK" : block.Field;
            _op = string.IsNullOrWhiteSpace(block.Op) ? "gte" : block.Op;
            _value = block.Value ?? "";
            _variantId = block.VariantId;
            _element = block.Element ?? "";
            NotifyFieldState();
        }
        finally
        {
            _suppressPickOnFieldChange = false;
        }
    }

    public SupportFilterBlock? ToModel()
    {
        if (string.IsNullOrWhiteSpace(Field))
            return null;

        if ((IsCharacterField || IsArField || IsArEffectField || IsElementField) && string.IsNullOrWhiteSpace(Value))
            return null;

        return new SupportFilterBlock
        {
            Indent = 0,
            IsOr = false,
            IsNot = false,
            Field = Field,
            Op = IsNumericField ? (OperatorOptions.Any(o => o.Key == Op) ? Op : "gte") : "eq",
            Value = IsFriendField ? "true" : (Value ?? "").Trim(),
            VariantId = IsCharacterField ? VariantId : 0,
            Element = IsCharacterField ? Element : "",
        };
    }

    private void NotifyFieldState()
    {
        OnPropertyChanged(nameof(Field));
        OnPropertyChanged(nameof(Op));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(IsCharacterField));
        OnPropertyChanged(nameof(IsArField));
        OnPropertyChanged(nameof(IsArEffectField));
        OnPropertyChanged(nameof(IsElementField));
        OnPropertyChanged(nameof(IsNumericField));
        OnPropertyChanged(nameof(IsFriendField));
        NotifyCardPreview();
    }

    internal void NotifyCatalogReady() => NotifyCardPreview();

    private void NotifyCardPreview()
    {
        OnPropertyChanged(nameof(CardIcon));
        OnPropertyChanged(nameof(HasInlineCard));
        OnPropertyChanged(nameof(InlineCardPrefix));
        OnPropertyChanged(nameof(CardTooltip));
    }
}

/// <summary>
/// Clean MAA-style visual "编队与策略" decoupled into 3 independent JSON configuration domains:
/// 1. 自定义编队 (formations/*.json)
/// 2. 助战策略 (supports/*.json)
/// 3. 自动战斗 (combats/*.json)
/// </summary>
public sealed class CopilotViewModel : ValidatableObservableObject
{
    public static readonly IReadOnlyList<NamedOption> TieBreakerOptions =
    [
        new("atk", "最高 ATK"),
        new("hp", "最高 HP"),
        new("level", "最高等级"),
        new("skill", "最高技能"),
        new("sa_lv", "最高神器"),
        new("ar_lv", "最高 AR 等级"),
        new("hp_plus_atk", "最高 HP + ATK"),
        new("weighted", "加权评分"),
        new("expression", "自定义"),
    ];

    public static readonly IReadOnlyList<NamedOption> NoMatchFallbackOptions =
    [
        new("best_score", "按上方排序选最优"),
        new("highest_atk", "选最高 ATK"),
        new("best_partial", "选最接近条件"),
        new("first", "选首位助战"),
        new("fail", "停止并报错"),
    ];

    public static readonly IReadOnlyList<NamedOption> CombatModeOptions =
    [
        new("official", "官方自动作战"),
        new("script", "自定义战斗脚本"),
    ];

    private readonly string _appRoot;
    private readonly IDialogService _dialogs;
    private readonly ICharacterCatalogService _catalogService;
    private FormationCatalog? _catalog;
    private readonly Action? _onPresetsChanged;
    private readonly Action<PresetDomainKind, string, string>? _onPresetRenamed;
    private readonly ObservableCollection<CommunityOptionViewModel> _communityOptions = [];

    private PresetDomainKind _activeDomain = PresetDomainKind.Formation;

    // Independent per-domain working documents & selections
    private FormationPresetDocument _formationDoc = FormationPresetDocument.CreateDefault();
    private SupportStrategyDocument _supportDoc = SupportStrategyDocument.CreateDefault();
    private CombatStrategyDocument _combatDoc = CombatStrategyDocument.CreateDefault();

    private PresetSummary? _selectedFormationPreset;
    private PresetSummary? _selectedSupportPreset;
    private PresetSummary? _selectedCombatPreset;

    private string _formationFileName = "my_formation.json";
    private string _supportFileName = "my_support.json";
    private string _combatFileName = "my_combat.json";
    private int _supportPosition = 4;

    private string _statusMessage = "";
    private bool _isTeamSectionExpanded = true;
    private bool _isSupportRuleExpanded;
    private bool _isAdvancedSectionExpanded;
    private bool _isLoadingDoc;
    private string _selectedCommunityId = "";
    private string _searchLevel = "preferred";
    private bool _isNumericSearchLevel;
    private int _searchLevelCount = 2;
    private List<string> _searchElements = [];
    private int _maxPagesPerTab = 5;
    private string _friendMode = "prefer_friend";
    private bool _useCustomFilterExpression;
    private string _filterExpression = "";
    private string _tieBreakerMode = "atk";
    private string _sortExpression = "0.4 * HP + 0.6 * ATK";
    private bool _sortDescending = true;
    private Dictionary<string, double> _sortWeights = new(StringComparer.OrdinalIgnoreCase);
    private string _noMatchFallbackMode = "highest_atk";
    private string _combatMode = "official";
    private bool _combatAutoSkill = true;
    private bool _combatSpeed4x = true;
    private string _fightScriptText = "";
    private string _fightScriptError = "";

    public ObservableCollection<PresetSummary> FormationPresets { get; } = [];
    public ObservableCollection<PresetSummary> SupportPresets { get; } = [];
    public ObservableCollection<PresetSummary> CombatPresets { get; } = [];

    /// <summary>Active domain's preset collection (bound by toolbar ComboBox and kept compatible with legacy callers).</summary>
    public ObservableCollection<PresetSummary> Presets => _activeDomain switch
    {
        PresetDomainKind.Support => SupportPresets,
        PresetDomainKind.Combat => CombatPresets,
        _ => FormationPresets
    };

    public ObservableCollection<TeamSlotViewModel> FrontSlots { get; } = [];
    public ObservableCollection<TeamSlotViewModel> SubSlots { get; } = [];
    public ObservableCollection<CommunityOptionViewModel> CommunityOptions
    {
        get
        {
            EnsureCatalogLoaded();
            return _communityOptions;
        }
    }
    public ObservableCollection<SupportRuleRowViewModel> RuleRows { get; } = [];

    public bool IsCatalogLoaded => _catalog is not null;
    public FormationCatalog Catalog => EnsureCatalogLoaded();

    public CopilotViewModel(
        string appRoot,
        IDialogService dialogs,
        Action? onPresetsChanged = null,
        ICharacterCatalogService? catalogService = null,
        Action<PresetDomainKind, string, string>? onPresetRenamed = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _dialogs = dialogs;
        _onPresetsChanged = onPresetsChanged;
        _onPresetRenamed = onPresetRenamed;
        _catalogService = catalogService ?? new CharacterCatalogService(_appRoot);

        int[] defaultOwnPositions = [1, 2, 3, 5, 6];
        for (int i = 0; i < defaultOwnPositions.Length; i++)
        {
            var slotVm = new TeamSlotViewModel(
                defaultOwnPositions[i],
                EnsureCatalogLoaded,
                OnPickSlotCharacter,
                OnPickSlotAr,
                OnClearSlotCharacter,
                OnClearSlotAr,
                OnSetSlotAsSupport);
            if (i < 3) FrontSlots.Add(slotVm);
            else SubSlots.Add(slotVm);
        }

        RefreshCommand = new RelayCommand(Refresh);
        CopyDiagnosticsCommand = new RelayCommand(CopyDiagnostics);
        NewPresetCommand = new RelayCommand(CreateNewPreset);
        SavePresetCommand = new RelayCommand(SaveCurrentPreset);
        SaveAsPresetCommand = new RelayCommand(SaveAsNewPreset);
        DeletePresetCommand = new RelayCommand(DeleteSelectedPreset, () => SelectedPreset is { IsUserCustom: true });
        SharePresetCommand = new RelayCommand(OpenShareDialog);
        ImportPresetCommand = new RelayCommand(OpenImportDialog);
        AddRuleRowCommand = new RelayCommand(AddRuleRow);
        FillFightTemplateCommand = new RelayCommand(FillFightTemplate);
        FormatFightScriptCommand = new RelayCommand(FormatFightScript);
        ClearFightScriptCommand = new RelayCommand(() => FightScriptText = "");

        Refresh();
    }

    public FormationCatalog EnsureCatalogLoaded()
    {
        var loaded = _catalogService.GetCatalog();
        if (ReferenceEquals(_catalog, loaded))
            return loaded;

        _catalog = loaded;
        _communityOptions.Clear();
        _communityOptions.Add(new CommunityOptionViewModel("", "不指定", ""));
        foreach (var c in loaded.Communities)
            _communityOptions.Add(new CommunityOptionViewModel(c.Id, c.DisplayNameZh, c.IconPath));

        RefreshDerivedPreviews();
        foreach (var slot in AllSlots)
            slot.NotifyCatalogReady();
        foreach (var row in RuleRows)
            row.NotifyCatalogReady();

        OnPropertyChanged(nameof(IsCatalogLoaded));
        OnPropertyChanged(nameof(Catalog));
        return loaded;
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyDiagnosticsCommand { get; }
    public RelayCommand NewPresetCommand { get; }
    public RelayCommand SavePresetCommand { get; }
    public RelayCommand SaveAsPresetCommand { get; }
    public RelayCommand DeletePresetCommand { get; }
    public RelayCommand SharePresetCommand { get; }
    public RelayCommand ImportPresetCommand { get; }
    public RelayCommand AddRuleRowCommand { get; }
    public RelayCommand FillFightTemplateCommand { get; }
    public RelayCommand FormatFightScriptCommand { get; }
    public RelayCommand ClearFightScriptCommand { get; }

    public PresetDomainKind ActiveDomain
    {
        get => _activeDomain;
        set
        {
            if (!SetProperty(ref _activeDomain, value)) return;
            OnPropertyChanged(nameof(IsFormationDomain));
            OnPropertyChanged(nameof(IsSupportDomain));
            OnPropertyChanged(nameof(IsCombatDomain));
            OnPropertyChanged(nameof(ActiveDomainLabel));
            OnPropertyChanged(nameof(Presets));
            OnPropertyChanged(nameof(SelectedPreset));
            OnPropertyChanged(nameof(PresetName));
            OnPropertyChanged(nameof(PresetDescription));
            DeletePresetCommand.RaiseCanExecuteChanged();
            RefreshDerivedPreviews();
        }
    }

    public bool IsFormationDomain
    {
        get => _activeDomain == PresetDomainKind.Formation;
        set { if (value) ActiveDomain = PresetDomainKind.Formation; }
    }

    public bool IsSupportDomain
    {
        get => _activeDomain == PresetDomainKind.Support;
        set { if (value) ActiveDomain = PresetDomainKind.Support; }
    }

    public bool IsCombatDomain
    {
        get => _activeDomain == PresetDomainKind.Combat;
        set { if (value) ActiveDomain = PresetDomainKind.Combat; }
    }

    public string ActiveDomainLabel => _activeDomain switch
    {
        PresetDomainKind.Formation => "编队方案",
        PresetDomainKind.Support => "助战方案",
        PresetDomainKind.Combat => "战斗方案",
        _ => "方案"
    };

    public PresetSummary? SelectedFormationPreset
    {
        get => _selectedFormationPreset;
        set
        {
            if (!SetProperty(ref _selectedFormationPreset, value)) return;
            if (_activeDomain == PresetDomainKind.Formation)
            {
                OnPropertyChanged(nameof(SelectedPreset));
                DeletePresetCommand.RaiseCanExecuteChanged();
            }
            if (value is not null)
                LoadFormationPresetSummary(value);
        }
    }

    public PresetSummary? SelectedSupportPreset
    {
        get => _selectedSupportPreset;
        set
        {
            if (!SetProperty(ref _selectedSupportPreset, value)) return;
            if (_activeDomain == PresetDomainKind.Support)
            {
                OnPropertyChanged(nameof(SelectedPreset));
                DeletePresetCommand.RaiseCanExecuteChanged();
            }
            if (value is not null)
                LoadSupportPresetSummary(value);
        }
    }

    public PresetSummary? SelectedCombatPreset
    {
        get => _selectedCombatPreset;
        set
        {
            if (!SetProperty(ref _selectedCombatPreset, value)) return;
            if (_activeDomain == PresetDomainKind.Combat)
            {
                OnPropertyChanged(nameof(SelectedPreset));
                DeletePresetCommand.RaiseCanExecuteChanged();
            }
            if (value is not null)
                LoadCombatPresetSummary(value);
        }
    }

    public PresetSummary? SelectedPreset
    {
        get => _activeDomain switch
        {
            PresetDomainKind.Support => _selectedSupportPreset,
            PresetDomainKind.Combat => _selectedCombatPreset,
            _ => _selectedFormationPreset
        };
        set
        {
            switch (_activeDomain)
            {
                case PresetDomainKind.Support:
                    SelectedSupportPreset = value;
                    break;
                case PresetDomainKind.Combat:
                    SelectedCombatPreset = value;
                    break;
                default:
                    SelectedFormationPreset = value;
                    break;
            }
            CopyDiagnosticsCommand.RaiseCanExecuteChanged();
            DeletePresetCommand.RaiseCanExecuteChanged();
        }
    }

    public string FormationName
    {
        get => _formationDoc.Name;
        set
        {
            var v = value ?? "";
            if (_formationDoc.Name == v) return;
            _formationDoc.Name = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Formation) OnPropertyChanged(nameof(PresetName));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string FormationDescription
    {
        get => _formationDoc.Description;
        set
        {
            var v = value ?? "";
            if (_formationDoc.Description == v) return;
            _formationDoc.Description = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Formation) OnPropertyChanged(nameof(PresetDescription));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string SupportName
    {
        get => _supportDoc.Name;
        set
        {
            var v = value ?? "";
            if (_supportDoc.Name == v) return;
            _supportDoc.Name = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Support) OnPropertyChanged(nameof(PresetName));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string SupportDescription
    {
        get => _supportDoc.Description;
        set
        {
            var v = value ?? "";
            if (_supportDoc.Description == v) return;
            _supportDoc.Description = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Support) OnPropertyChanged(nameof(PresetDescription));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string CombatName
    {
        get => _combatDoc.Name;
        set
        {
            var v = value ?? "";
            if (_combatDoc.Name == v) return;
            _combatDoc.Name = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Combat) OnPropertyChanged(nameof(PresetName));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string CombatDescription
    {
        get => _combatDoc.Description;
        set
        {
            var v = value ?? "";
            if (_combatDoc.Description == v) return;
            _combatDoc.Description = v;
            OnPropertyChanged();
            if (_activeDomain == PresetDomainKind.Combat) OnPropertyChanged(nameof(PresetDescription));
            MarkDirtyAndRefreshPreview();
        }
    }

    public string PresetName
    {
        get => _activeDomain switch
        {
            PresetDomainKind.Support => SupportName,
            PresetDomainKind.Combat => CombatName,
            _ => FormationName
        };
        set
        {
            switch (_activeDomain)
            {
                case PresetDomainKind.Support:
                    SupportName = value;
                    break;
                case PresetDomainKind.Combat:
                    CombatName = value;
                    break;
                default:
                    FormationName = value;
                    break;
            }
        }
    }

    public string PresetDescription
    {
        get => _activeDomain switch
        {
            PresetDomainKind.Support => SupportDescription,
            PresetDomainKind.Combat => CombatDescription,
            _ => FormationDescription
        };
        set
        {
            switch (_activeDomain)
            {
                case PresetDomainKind.Support:
                    SupportDescription = value;
                    break;
                case PresetDomainKind.Combat:
                    CombatDescription = value;
                    break;
                default:
                    FormationDescription = value;
                    break;
            }
        }
    }

    public string SelectedCommunityId
    {
        get => _selectedCommunityId;
        set
        {
            if (!SetProperty(ref _selectedCommunityId, value ?? "")) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    /// <summary>Lossless search_level mode (free | preferred | major | all | custom | "1".."12").</summary>
    public string SearchLevel
    {
        get => _isNumericSearchLevel ? _searchLevelCount.ToString(CultureInfo.InvariantCulture) : _searchLevel;
        set
        {
            var norm = SupportRuleConfig.NormalizeSearchLevel(value, out var numeric);
            var nextCount = numeric ?? SupportRuleConfig.ParseSearchLevel(norm);
            if (_searchLevel == norm && _isNumericSearchLevel == numeric.HasValue && _searchLevelCount == nextCount)
                return;
            _searchLevel = norm;
            _isNumericSearchLevel = numeric.HasValue;
            _searchLevelCount = nextCount;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SearchLevelCount));
            MarkDirtyAndRefreshPreview();
        }
    }

    /// <summary>检索页数 1..12 (1 = 仅 FREE，N = 前 N 个属性页签，12 = 全部 12 个属性页签)。</summary>
    public int SearchLevelCount
    {
        get => _searchLevelCount;
        set
        {
            var clamped = Math.Clamp(value, 1, 12);
            if (_isNumericSearchLevel && _searchLevelCount == clamped) return;
            _searchLevelCount = clamped;
            _isNumericSearchLevel = true;
            _searchLevel = clamped.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SearchLevel));
            MarkDirtyAndRefreshPreview();
        }
    }

    public int MaxPagesPerTab
    {
        get => _maxPagesPerTab;
        set
        {
            var clamped = Math.Clamp(value, 1, 11);
            if (!SetProperty(ref _maxPagesPerTab, clamped)) return;
            OnPropertyChanged(nameof(SwipesPerTab));
            MarkDirtyAndRefreshPreview();
        }
    }

    /// <summary>Number of downward swipes per attribute tab (0 = top screen only, N = N+1 screens).</summary>
    public int SwipesPerTab
    {
        get => Math.Max(0, _maxPagesPerTab - 1);
        set => MaxPagesPerTab = Math.Clamp(value, 0, 10) + 1;
    }

    public bool UseCustomFilterExpression
    {
        get => _useCustomFilterExpression;
        set
        {
            if (!SetProperty(ref _useCustomFilterExpression, value)) return;
            OnPropertyChanged(nameof(IsSimpleFilterMode));
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            SyncFilterExpressionValidation();
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsSimpleFilterMode => !UseCustomFilterExpression;

    public string FilterExpression
    {
        get => _filterExpression;
        set
        {
            if (!SetProperty(ref _filterExpression, value ?? "")) return;
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            SyncFilterExpressionValidation();
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsFilterExpressionValid => !UseCustomFilterExpression || SupportFilterExpressionEvaluator.Evaluate(FilterExpression).IsValid;

    public string FilterExpressionError
    {
        get
        {
            if (!UseCustomFilterExpression) return "";
            var res = SupportFilterExpressionEvaluator.Evaluate(FilterExpression);
            return res.IsValid ? "" : res.Error;
        }
    }

    public bool HasFilterExpressionError => !string.IsNullOrEmpty(FilterExpressionError);

    public string TieBreakerMode
    {
        get => _tieBreakerMode;
        set
        {
            var next = NormalizeTieBreakerMode(value);
            if (!SetProperty(ref _tieBreakerMode, next)) return;
            OnPropertyChanged(nameof(IsCustomTieBreaker));
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
            SyncSortExpressionValidation();
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsCustomTieBreaker => string.Equals(TieBreakerMode, "expression", StringComparison.OrdinalIgnoreCase);

    public string SortExpression
    {
        get => _sortExpression;
        set
        {
            if (!SetProperty(ref _sortExpression, value ?? "")) return;
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
            SyncSortExpressionValidation();
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsFormulaValid => !IsCustomTieBreaker || SupportFormulaEvaluator.Evaluate(SortExpression).IsValid;

    public string FormulaErrorMessage
    {
        get
        {
            if (!IsCustomTieBreaker) return "";
            var res = SupportFormulaEvaluator.Evaluate(SortExpression);
            return res.IsValid ? "" : res.Error;
        }
    }

    public bool HasFormulaError => !string.IsNullOrEmpty(FormulaErrorMessage);

    public string NoMatchFallbackMode
    {
        get => _noMatchFallbackMode;
        set
        {
            var next = TeamPresetDocument.NormalizeFallbackMode(value);
            if (!SetProperty(ref _noMatchFallbackMode, next)) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    public string CombatMode
    {
        get => _combatMode;
        set
        {
            var next = string.Equals(value, "script", StringComparison.OrdinalIgnoreCase) ? "script" : "official";
            if (!SetProperty(ref _combatMode, next)) return;
            OnPropertyChanged(nameof(IsOfficialCombatMode));
            OnPropertyChanged(nameof(IsScriptCombatMode));
            ValidateFightScript(_fightScriptText);
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool IsOfficialCombatMode
    {
        get => string.Equals(_combatMode, "official", StringComparison.OrdinalIgnoreCase);
        set { if (value) CombatMode = "official"; }
    }

    public bool IsScriptCombatMode
    {
        get => string.Equals(_combatMode, "script", StringComparison.OrdinalIgnoreCase);
        set { if (value) CombatMode = "script"; }
    }

    public bool CombatAutoSkill
    {
        get => _combatAutoSkill;
        set
        {
            if (!SetProperty(ref _combatAutoSkill, value)) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    public bool CombatSpeed4x
    {
        get => _combatSpeed4x;
        set
        {
            if (!SetProperty(ref _combatSpeed4x, value)) return;
            MarkDirtyAndRefreshPreview();
        }
    }

    public string FightScriptText
    {
        get => _fightScriptText;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _fightScriptText, next)) return;
            if (!string.IsNullOrWhiteSpace(next) && !IsScriptCombatMode)
            {
                _combatMode = "script";
                OnPropertyChanged(nameof(CombatMode));
                OnPropertyChanged(nameof(IsOfficialCombatMode));
                OnPropertyChanged(nameof(IsScriptCombatMode));
            }
            ValidateFightScript(next);
            MarkDirtyAndRefreshPreview();
        }
    }

    public string FightScriptError
    {
        get => _fightScriptError;
        private set
        {
            if (SetProperty(ref _fightScriptError, value))
                OnPropertyChanged(nameof(HasFightScriptError));
            SetError(nameof(FightScriptText), value);
        }
    }

    public bool HasFightScriptError => !string.IsNullOrEmpty(FightScriptError);
    public bool IsFightScriptValid => !HasFightScriptError;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsTeamSectionExpanded
    {
        get => _isTeamSectionExpanded;
        set => SetProperty(ref _isTeamSectionExpanded, value);
    }

    public bool IsSupportRuleExpanded
    {
        get => _isSupportRuleExpanded;
        set => SetProperty(ref _isSupportRuleExpanded, value);
    }

    public bool IsAdvancedSectionExpanded
    {
        get => _isAdvancedSectionExpanded;
        set
        {
            if (!SetProperty(ref _isAdvancedSectionExpanded, value)) return;
            OnPropertyChanged(nameof(ShowFightEditor));
            OnPropertyChanged(nameof(ShowRawJson));
        }
    }

    private bool _isAdvancedJsonTab;
    public bool IsAdvancedJsonTab
    {
        get => _isAdvancedJsonTab;
        set
        {
            if (!SetProperty(ref _isAdvancedJsonTab, value)) return;
            OnPropertyChanged(nameof(IsAdvancedFightTab));
        }
    }

    public bool IsAdvancedFightTab
    {
        get => !_isAdvancedJsonTab;
        set => IsAdvancedJsonTab = !value;
    }

    public bool ShowFightEditor
    {
        get => _isAdvancedSectionExpanded;
        set => IsAdvancedSectionExpanded = value;
    }

    public bool ShowRawJson
    {
        get => _isAdvancedSectionExpanded;
        set => IsAdvancedSectionExpanded = value;
    }

    public string InfoViewHint
    {
        get
        {
            var rule = BuildRuleFromUi();
            var (info1, info2) = rule.GetRequiredInfoViews();
            if (info1 && info2) return "信息1 / 信息2";
            if (info1) return "信息1";
            return "信息2";
        }
    }

    public void Refresh()
    {
        PresetRepository.MigrateLegacyPresets(_appRoot);

        RefreshDomainList(
            PresetDomainKind.Formation,
            FormationPresets,
            ref _selectedFormationPreset,
            nameof(SelectedFormationPreset),
            LoadFormationPresetSummary,
            () => LoadFormationDocument(FormationPresetDocument.CreateDefault("我的编队"), "my_formation.json"));

        RefreshDomainList(
            PresetDomainKind.Support,
            SupportPresets,
            ref _selectedSupportPreset,
            nameof(SelectedSupportPreset),
            LoadSupportPresetSummary,
            () => LoadSupportDocument(SupportStrategyDocument.CreateDefault("我的助战策略"), "my_support.json"));

        RefreshDomainList(
            PresetDomainKind.Combat,
            CombatPresets,
            ref _selectedCombatPreset,
            nameof(SelectedCombatPreset),
            LoadCombatPresetSummary,
            () => LoadCombatDocument(CombatStrategyDocument.CreateDefault("我的自动战斗"), "my_combat.json"));

        OnPropertyChanged(nameof(Presets));
        OnPropertyChanged(nameof(SelectedPreset));
        DeletePresetCommand.RaiseCanExecuteChanged();
        RefreshDerivedPreviews();
    }

    private void RefreshDomainList(
        PresetDomainKind domain,
        ObservableCollection<PresetSummary> targetCollection,
        ref PresetSummary? selectedBacking,
        string selectedPropName,
        Action<PresetSummary> loader,
        Action fallbackLoader)
    {
        var previousId = selectedBacking?.Id;
        var list = PresetRepository.ListPresetsByDomain(_appRoot, domain);

        targetCollection.Clear();
        foreach (var p in list)
            targetCollection.Add(p);

        var next = targetCollection.FirstOrDefault(p => string.Equals(p.Id, previousId, StringComparison.OrdinalIgnoreCase))
                   ?? targetCollection.FirstOrDefault();

        selectedBacking = next;
        OnPropertyChanged(selectedPropName);

        if (next is not null)
            loader(next);
        else
            fallbackLoader();
    }

    private IEnumerable<TeamSlotViewModel> AllSlots => FrontSlots.Concat(SubSlots);

    private void LoadFormationPresetSummary(PresetSummary summary)
    {
        try
        {
            var raw = File.ReadAllText(summary.FullPath);
            var doc = FormationPresetDocument.FromJsonLenient(raw, Path.GetFileNameWithoutExtension(summary.FileName));
            LoadFormationDocument(doc, summary.FileName);
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"载入编队失败：{ex.Message}";
        }
    }

    private void LoadSupportPresetSummary(PresetSummary summary)
    {
        try
        {
            var raw = File.ReadAllText(summary.FullPath);
            var doc = SupportStrategyDocument.FromJsonLenient(raw, Path.GetFileNameWithoutExtension(summary.FileName));
            LoadSupportDocument(doc, summary.FileName);
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"载入助战策略失败：{ex.Message}";
        }
    }

    private void LoadCombatPresetSummary(PresetSummary summary)
    {
        try
        {
            var raw = File.ReadAllText(summary.FullPath);
            var doc = CombatStrategyDocument.FromJsonLenient(raw, Path.GetFileNameWithoutExtension(summary.FileName));
            LoadCombatDocument(doc, summary.FileName);
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"载入自动战斗失败：{ex.Message}";
        }
    }

    public void LoadFormationDocument(FormationPresetDocument doc, string fileName)
    {
        _isLoadingDoc = true;
        try
        {
            _formationDoc = doc;
            _formationFileName = string.IsNullOrWhiteSpace(fileName) ? "my_formation.json" : fileName;
            var supportPos = doc.Slots.FirstOrDefault(s => s.IsSupport)?.Position ?? 4;
            _supportPosition = Math.Clamp(supportPos, 2, 6);

            var ownPositions = Enumerable.Range(1, 6).Where(p => p != _supportPosition).ToList();
            var slotVms = AllSlots.ToList();
            for (int i = 0; i < slotVms.Count && i < ownPositions.Count; i++)
            {
                var pos = ownPositions[i];
                var modelSlot = doc.Slots.FirstOrDefault(s => s.Position == pos && !s.IsSupport)
                                ?? new TeamSlotConfig { Position = pos };
                slotVms[i].ApplyFromModel(modelSlot);
            }

            _selectedCommunityId = doc.Community ?? "";
            OnPropertyChanged(nameof(FormationName));
            OnPropertyChanged(nameof(FormationDescription));
            OnPropertyChanged(nameof(SelectedCommunityId));
            if (_activeDomain == PresetDomainKind.Formation)
            {
                OnPropertyChanged(nameof(PresetName));
                OnPropertyChanged(nameof(PresetDescription));
            }
        }
        finally
        {
            _isLoadingDoc = false;
        }

        RefreshDerivedPreviews();
    }

    public void LoadSupportDocument(SupportStrategyDocument doc, string fileName)
    {
        _isLoadingDoc = true;
        try
        {
            _supportDoc = doc;
            _supportFileName = string.IsNullOrWhiteSpace(fileName) ? "my_support.json" : fileName;

            var rule = doc.SupportRule ?? new SupportRuleConfig();
            _searchLevel = rule.SearchLevel;
            _isNumericSearchLevel = rule.IsNumericSearchLevel;
            _searchLevelCount = Math.Clamp(rule.SearchLevelCount, 1, 12);
            _searchElements = [.. rule.SearchElements];
            _maxPagesPerTab = Math.Clamp(rule.MaxPagesPerTab, 1, 11);
            _friendMode = NormalizeFriendMode(rule.FriendMode);
            _useCustomFilterExpression = rule.UseCustomFilterExpression;
            _filterExpression = rule.FilterExpression ?? "";
            _tieBreakerMode = NormalizeTieBreakerMode(rule.SortMode);
            _sortExpression = string.IsNullOrWhiteSpace(rule.SortExpression) ? "0.4 * HP + 0.6 * ATK" : rule.SortExpression;
            _sortDescending = rule.SortDescending;
            _sortWeights = new Dictionary<string, double>(rule.SortWeights, StringComparer.OrdinalIgnoreCase);
            _noMatchFallbackMode = TeamPresetDocument.NormalizeFallbackMode(rule.FallbackMode);

            SyncFilterExpressionValidation();
            SyncSortExpressionValidation();

            RuleRows.Clear();
            foreach (var f in rule.Filters)
            {
                if (string.IsNullOrWhiteSpace(f.Field)) continue;
                var row = new SupportRuleRowViewModel(
                    EnsureCatalogLoaded, MarkDirtyAndRefreshPreview, RemoveRuleRow, PickRowCharacter, PickRowAr);
                row.ApplyFromModel(f);
                RuleRows.Add(row);
            }

            OnPropertyChanged(nameof(SupportName));
            OnPropertyChanged(nameof(SupportDescription));
            if (_activeDomain == PresetDomainKind.Support)
            {
                OnPropertyChanged(nameof(PresetName));
                OnPropertyChanged(nameof(PresetDescription));
            }
            OnPropertyChanged(nameof(SearchLevel));
            OnPropertyChanged(nameof(SearchLevelCount));
            OnPropertyChanged(nameof(MaxPagesPerTab));
            OnPropertyChanged(nameof(SwipesPerTab));
            OnPropertyChanged(nameof(UseCustomFilterExpression));
            OnPropertyChanged(nameof(IsSimpleFilterMode));
            OnPropertyChanged(nameof(FilterExpression));
            OnPropertyChanged(nameof(IsFilterExpressionValid));
            OnPropertyChanged(nameof(FilterExpressionError));
            OnPropertyChanged(nameof(HasFilterExpressionError));
            OnPropertyChanged(nameof(TieBreakerMode));
            OnPropertyChanged(nameof(IsCustomTieBreaker));
            OnPropertyChanged(nameof(SortExpression));
            OnPropertyChanged(nameof(NoMatchFallbackMode));
            OnPropertyChanged(nameof(IsFormulaValid));
            OnPropertyChanged(nameof(FormulaErrorMessage));
            OnPropertyChanged(nameof(HasFormulaError));
        }
        finally
        {
            _isLoadingDoc = false;
        }

        RefreshDerivedPreviews();
    }

    public void LoadCombatDocument(CombatStrategyDocument doc, string fileName)
    {
        _isLoadingDoc = true;
        try
        {
            _combatDoc = doc;
            _combatFileName = string.IsNullOrWhiteSpace(fileName) ? "my_combat.json" : fileName;

            _combatMode = string.Equals(doc.Mode, "script", StringComparison.OrdinalIgnoreCase) && doc.FightNode is not null
                ? "script"
                : "official";
            _combatAutoSkill = doc.AutoSkill;
            _combatSpeed4x = doc.Speed4x;
            _fightScriptText = FightActionValidator.FormatNode(doc.FightNode);
            ValidateFightScript(_fightScriptText);

            OnPropertyChanged(nameof(CombatName));
            OnPropertyChanged(nameof(CombatDescription));
            if (_activeDomain == PresetDomainKind.Combat)
            {
                OnPropertyChanged(nameof(PresetName));
                OnPropertyChanged(nameof(PresetDescription));
            }
            OnPropertyChanged(nameof(CombatMode));
            OnPropertyChanged(nameof(IsOfficialCombatMode));
            OnPropertyChanged(nameof(IsScriptCombatMode));
            OnPropertyChanged(nameof(CombatAutoSkill));
            OnPropertyChanged(nameof(CombatSpeed4x));
            OnPropertyChanged(nameof(FightScriptText));
        }
        finally
        {
            _isLoadingDoc = false;
        }

        RefreshDerivedPreviews();
    }

    /// <summary>Legacy compatibility helper: loads all 3 parts of a combined TeamPresetDocument.</summary>
    public void LoadDocument(TeamPresetDocument doc, string fileName)
    {
        LoadFormationDocument(FormationPresetDocument.FromTeamPreset(doc), fileName);
        LoadSupportDocument(SupportStrategyDocument.FromTeamPreset(doc), fileName);
        LoadCombatDocument(CombatStrategyDocument.FromTeamPreset(doc), fileName);
    }

    private static string NormalizeTieBreakerMode(string? mode)
    {
        var m = (mode ?? "atk").Trim().ToLowerInvariant();
        if (m is "weighted" or "composite") return m;
        return TieBreakerOptions.Any(o => o.Key == m) ? m : "atk";
    }

    private static string NormalizeFriendMode(string? mode)
    {
        var m = (mode ?? "prefer_friend").Trim().ToLowerInvariant();
        return m is "prefer_friend" or "only_friend" or "any" ? m : "prefer_friend";
    }

    public FormationPresetDocument BuildFormationDocumentFromUi()
    {
        var slots = AllSlots.Select(s => s.ToModel()).ToList();
        slots.Add(new TeamSlotConfig { Position = _supportPosition, IsSupport = true });
        slots.Sort((a, b) => a.Position.CompareTo(b.Position));
        _formationDoc.Slots = slots;
        _formationDoc.Community = SelectedCommunityId;
        return _formationDoc;
    }

    public SupportStrategyDocument BuildSupportDocumentFromUi()
    {
        _supportDoc.SupportRule = BuildRuleFromUi();
        return _supportDoc;
    }

    public CombatStrategyDocument BuildCombatDocumentFromUi()
    {
        _combatDoc.Mode = _combatMode;
        _combatDoc.AutoSkill = _combatAutoSkill;
        _combatDoc.Speed4x = _combatSpeed4x;
        var fightRes = FightActionValidator.Validate(_fightScriptText);
        if (fightRes.IsValid)
            _combatDoc.FightNode = IsScriptCombatMode ? fightRes.ParsedNode?.DeepClone() : null;
        return _combatDoc;
    }

    /// <summary>Legacy combined view built from the 3 independent domain editors.</summary>
    public TeamPresetDocument BuildDocumentFromUi()
    {
        var form = BuildFormationDocumentFromUi();
        var sup = BuildSupportDocumentFromUi();
        var cmb = BuildCombatDocumentFromUi();
        return new TeamPresetDocument
        {
            Name = PresetName,
            Description = PresetDescription,
            Slots = form.Slots,
            Community = form.Community,
            SupportRule = sup.SupportRule,
            FightNode = cmb.FightNode?.DeepClone(),
        };
    }

    public SupportRuleConfig BuildRuleFromUi()
    {
        var filters = RuleRows
            .Select(r => r.ToModel())
            .Where(f => f is not null)
            .Cast<SupportFilterBlock>()
            .ToList();

        var rule = new SupportRuleConfig
        {
            SearchElements = [.. _searchElements],
            MaxPagesPerTab = Math.Clamp(MaxPagesPerTab, 1, 11),
            FriendMode = _friendMode,
            MatchLogic = UseCustomFilterExpression ? "OR" : "AND",
            UseCustomFilterExpression = UseCustomFilterExpression,
            FilterExpression = (FilterExpression ?? "").Trim(),
            Filters = filters,
            SortMode = TieBreakerMode,
            SortExpression = SortExpression,
            SortWeights = new Dictionary<string, double>(_sortWeights, StringComparer.OrdinalIgnoreCase),
            SortDescending = _sortDescending,
            FallbackMode = TeamPresetDocument.NormalizeFallbackMode(NoMatchFallbackMode),
        };
        if (_isNumericSearchLevel)
            rule.SearchLevelCount = Math.Clamp(_searchLevelCount, 1, 12);
        else
            rule.SearchLevel = _searchLevel;
        return rule;
    }

    /// <summary>Adds a plain AND condition row (defaults to ATK >= 7000).</summary>
    public void AddRuleRow()
    {
        var row = new SupportRuleRowViewModel(
            EnsureCatalogLoaded, MarkDirtyAndRefreshPreview, RemoveRuleRow, PickRowCharacter, PickRowAr);
        row.ApplyFromModel(new SupportFilterBlock
        {
            Field = "ATK",
            Op = "gte",
            Value = "7000",
        });
        RuleRows.Add(row);
        MarkDirtyAndRefreshPreview();
    }

    private void RemoveRuleRow(SupportRuleRowViewModel row)
    {
        if (RuleRows.Remove(row))
            MarkDirtyAndRefreshPreview();
    }

    private void PickRowCharacter(SupportRuleRowViewModel row)
    {
        var res = _dialogs.PickCharacterCard(EnsureCatalogLoaded(), "选择角色", allowClear: !string.IsNullOrWhiteSpace(row.Value));
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            row.Value = "";
            row.VariantId = 0;
            row.Element = "";
            return;
        }
        if (res.Selected is null) return;
        row.Value = res.Selected.Key;
        row.VariantId = res.Selected.IsLowStar ? 0 : res.Selected.VariantId;
        row.Element = res.Selected.IsLowStar ? res.Selected.LowStarElement : "";
    }

    private void PickRowAr(SupportRuleRowViewModel row)
    {
        var res = _dialogs.PickArCard(EnsureCatalogLoaded(), "选择 AR", allowClear: !string.IsNullOrWhiteSpace(row.Value));
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            row.Value = "";
            return;
        }
        if (res.Selected is null) return;
        row.Value = res.Selected.Id;
    }

    private void SyncFilterExpressionValidation()
        => SetError(nameof(FilterExpression), FilterExpressionError);

    private void SyncSortExpressionValidation()
        => SetError(nameof(SortExpression), FormulaErrorMessage);

    private void ValidateFightScript(string raw)
    {
        var res = FightActionValidator.Validate(raw);
        FightScriptError = res.IsValid ? "" : res.Error;
    }

    private void FillFightTemplate()
    {
        CombatMode = "script";
        FightScriptText = FightActionValidator.DefaultTemplate;
    }

    private void FormatFightScript()
    {
        var res = FightActionValidator.Validate(_fightScriptText);
        if (!res.IsValid)
        {
            FightScriptError = res.Error;
            _dialogs.ShowToast("格式错误", res.Error, isError: true, systemNotify: false);
            return;
        }
        FightScriptText = FightActionValidator.FormatNode(res.ParsedNode);
        _dialogs.ShowToast("HAA", "作战动作已格式化", systemNotify: false);
    }

    private void MarkDirtyAndRefreshPreview()
    {
        if (_isLoadingDoc) return;
        RefreshDerivedPreviews();
    }

    private void RefreshDerivedPreviews()
    {
        OnPropertyChanged(nameof(InfoViewHint));
    }

    private void OnPickSlotCharacter(TeamSlotViewModel slot)
    {
        if (slot.IsSupport) return;
        var res = _dialogs.PickCharacterCard(EnsureCatalogLoaded(), "选择角色", allowClear: slot.HasCharacter);
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            OnClearSlotCharacter(slot);
            return;
        }
        if (res.Selected is null) return;
        slot.CharacterKey = res.Selected.Key;
        slot.VariantId = res.Selected.IsLowStar ? 0 : res.Selected.VariantId;
        slot.LowStarElement = res.Selected.IsLowStar ? res.Selected.LowStarElement : "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnPickSlotAr(TeamSlotViewModel slot)
    {
        if (slot.IsSupport) return;
        var res = _dialogs.PickArCard(EnsureCatalogLoaded(), "选择 AR", allowClear: slot.HasAr);
        if (!res.Confirmed) return;
        if (res.Cleared)
        {
            OnClearSlotAr(slot);
            return;
        }
        if (res.Selected is null) return;
        slot.ArId = res.Selected.Id;
        MarkDirtyAndRefreshPreview();
    }

    private void OnClearSlotCharacter(TeamSlotViewModel slot)
    {
        slot.CharacterKey = "";
        slot.VariantId = 0;
        slot.LowStarElement = "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnClearSlotAr(TeamSlotViewModel slot)
    {
        slot.ArId = "";
        MarkDirtyAndRefreshPreview();
    }

    private void OnSetSlotAsSupport(TeamSlotViewModel target)
    {
        if (target.IsLeader || target.IsSupport) return;
        var doc = BuildFormationDocumentFromUi();
        doc.SetSupportPosition(target.Position);
        LoadFormationDocument(doc, _formationFileName);
    }

    private void ClearSelectedPresetForDomain(PresetDomainKind domain)
    {
        switch (domain)
        {
            case PresetDomainKind.Support:
                _selectedSupportPreset = null;
                OnPropertyChanged(nameof(SelectedSupportPreset));
                break;
            case PresetDomainKind.Combat:
                _selectedCombatPreset = null;
                OnPropertyChanged(nameof(SelectedCombatPreset));
                break;
            default:
                _selectedFormationPreset = null;
                OnPropertyChanged(nameof(SelectedFormationPreset));
                break;
        }
        if (_activeDomain == domain)
        {
            OnPropertyChanged(nameof(SelectedPreset));
            DeletePresetCommand.RaiseCanExecuteChanged();
        }
    }

    private void CreateNewPreset()
    {
        var label = PresetSchemaValidator.GetDomainLabelZh(_activeDomain);
        var defaultName = _activeDomain switch
        {
            PresetDomainKind.Support => "新助战策略",
            PresetDomainKind.Combat => "新自动战斗",
            _ => "新编队"
        };
        var name = _dialogs.PromptText($"新建{label}", "名称", defaultName);
        if (string.IsNullOrWhiteSpace(name)) return;
        var fileName = TeamPresetDocument.SanitizePresetFileName(name);
        ClearSelectedPresetForDomain(_activeDomain);
        switch (_activeDomain)
        {
            case PresetDomainKind.Support:
                LoadSupportDocument(SupportStrategyDocument.CreateDefault(name.Trim()), fileName);
                break;
            case PresetDomainKind.Combat:
                LoadCombatDocument(CombatStrategyDocument.CreateDefault(name.Trim()), fileName);
                break;
            default:
                LoadFormationDocument(FormationPresetDocument.CreateDefault(name.Trim()), fileName);
                break;
        }
        StatusMessage = "";
    }

    private bool ValidateActiveDomainBeforeSaveOrExport()
    {
        switch (_activeDomain)
        {
            case PresetDomainKind.Support:
                if (!IsFilterExpressionValid)
                {
                    _dialogs.Alert("自定义规则错误", FilterExpressionError, isError: true);
                    return false;
                }
                if (!IsFormulaValid)
                {
                    _dialogs.Alert("公式错误", FormulaErrorMessage, isError: true);
                    return false;
                }
                return true;

            case PresetDomainKind.Combat:
                ValidateFightScript(_fightScriptText);
                if (!IsFightScriptValid)
                {
                    _dialogs.Alert("自动战斗脚本错误", FightScriptError, isError: true);
                    return false;
                }
                if (IsScriptCombatMode && string.IsNullOrWhiteSpace(_fightScriptText))
                {
                    _dialogs.Alert("自动战斗脚本错误", "自定义战斗脚本模式下脚本内容不能为空，请填写脚本或切换为官方自动作战", isError: true);
                    return false;
                }
                return true;

            default:
                return true;
        }
    }

    private string GetCurrentDomainFileName() => _activeDomain switch
    {
        PresetDomainKind.Support => _supportFileName,
        PresetDomainKind.Combat => _combatFileName,
        _ => _formationFileName
    };

    private void SaveCurrentPreset()
    {
        if (!ValidateActiveDomainBeforeSaveOrExport()) return;

        var targetFile = GetCurrentDomainFileName();
        var domainLabel = PresetSchemaValidator.GetDomainLabelZh(_activeDomain);
        string? renameFromFullPath = null;
        string? renameFromRelPath = null;

        if (SelectedPreset is { IsUserCustom: false })
        {
            var suggested = string.IsNullOrWhiteSpace(PresetName) ? "custom_preset" : PresetName;
            var prompted = _dialogs.PromptText($"保存{domainLabel}", "文件名", suggested);
            if (string.IsNullOrWhiteSpace(prompted)) return;
            targetFile = prompted;
        }
        else if (SelectedPreset is { IsUserCustom: true } currentPreset)
        {
            var domainDir = Path.GetFullPath(Path.Combine(_appRoot, "data", "auto_combat", PresetSchemaValidator.GetDomainSubdirectory(_activeDomain)));
            var currentFullPath = Path.GetFullPath(currentPreset.FullPath);
            if (currentFullPath.StartsWith(domainDir, StringComparison.OrdinalIgnoreCase))
            {
                var relUnderDomain = Path.GetRelativePath(domainDir, currentFullPath).Replace('\\', '/');
                targetFile = relUnderDomain;

                if (!string.IsNullOrWhiteSpace(PresetName))
                {
                    var desiredFileName = TeamPresetDocument.SanitizePresetFileName(PresetName);
                    if (!string.Equals(desiredFileName, Path.GetFileName(currentFullPath), StringComparison.OrdinalIgnoreCase))
                    {
                        var parentDir = Path.GetDirectoryName(currentFullPath)!;
                        var candidateFullPath = Path.Combine(parentDir, desiredFileName);
                        if (!File.Exists(candidateFullPath))
                        {
                            var relDir = Path.GetDirectoryName(relUnderDomain)?.Replace('\\', '/') ?? "";
                            targetFile = string.IsNullOrWhiteSpace(relDir)
                                ? desiredFileName
                                : $"{relDir}/{desiredFileName}";
                            renameFromFullPath = currentFullPath;
                            renameFromRelPath = currentPreset.RelativePath;
                        }
                    }
                }
            }
        }
        else if (string.IsNullOrWhiteSpace(targetFile))
        {
            var suggested = string.IsNullOrWhiteSpace(PresetName) ? "custom_preset" : PresetName;
            var prompted = _dialogs.PromptText($"保存{domainLabel}", "文件名", suggested);
            if (string.IsNullOrWhiteSpace(prompted)) return;
            targetFile = prompted;
        }
        else if (!string.IsNullOrWhiteSpace(PresetName))
        {
            var desiredFileName = TeamPresetDocument.SanitizePresetFileName(PresetName);
            var domainDir = Path.Combine(_appRoot, "data", "auto_combat", PresetSchemaValidator.GetDomainSubdirectory(_activeDomain));
            if (!File.Exists(Path.Combine(domainDir, desiredFileName)))
                targetFile = desiredFileName;
        }

        PersistActiveDomainPreset(targetFile, renameFromFullPath, renameFromRelPath);
    }

    private void SaveAsNewPreset()
    {
        if (!ValidateActiveDomainBeforeSaveOrExport()) return;

        var suggested = Path.GetFileNameWithoutExtension(GetCurrentDomainFileName());
        var prompted = _dialogs.PromptText("另存为", "文件名", string.IsNullOrWhiteSpace(suggested) ? PresetName : suggested);
        if (string.IsNullOrWhiteSpace(prompted)) return;
        PersistActiveDomainPreset(prompted);
    }

    private void PersistActiveDomainPreset(string rawFileName, string? renameFromFullPath = null, string? renameFromRelPath = null)
    {
        try
        {
            string savedPath;
            switch (_activeDomain)
            {
                case PresetDomainKind.Support:
                    savedPath = SupportStrategyDocument.SaveUserPreset(_appRoot, rawFileName, BuildSupportDocumentFromUi());
                    break;
                case PresetDomainKind.Combat:
                    savedPath = CombatStrategyDocument.SaveUserPreset(_appRoot, rawFileName, BuildCombatDocumentFromUi());
                    break;
                default:
                    savedPath = FormationPresetDocument.SaveUserPreset(_appRoot, rawFileName, BuildFormationDocumentFromUi());
                    break;
            }

            if (!string.IsNullOrWhiteSpace(renameFromFullPath) &&
                !string.Equals(Path.GetFullPath(savedPath), Path.GetFullPath(renameFromFullPath), StringComparison.OrdinalIgnoreCase))
            {
                TeamPresetDocument.DeleteUserPreset(_appRoot, renameFromFullPath);
            }

            var userRoot = Path.GetFullPath(Path.Combine(_appRoot, "data", "auto_combat"));
            var expectedRel = Path.GetRelativePath(userRoot, Path.GetFullPath(savedPath)).Replace('\\', '/');

            if (!string.IsNullOrWhiteSpace(renameFromRelPath))
                _onPresetRenamed?.Invoke(_activeDomain, renameFromRelPath, expectedRel);

            Refresh();

            var match = Presets.FirstOrDefault(p =>
                string.Equals(p.RelativePath, expectedRel, StringComparison.OrdinalIgnoreCase) && p.IsUserCustom);
            if (match is not null)
                SelectedPreset = match;

            _onPresetsChanged?.Invoke();
            StatusMessage = "";
            var displayLabel = match?.DisplayName ?? Path.GetFileNameWithoutExtension(savedPath);
            _dialogs.ShowToast("HAA", $"已保存{PresetSchemaValidator.GetDomainLabelZh(_activeDomain)}：{displayLabel}", systemNotify: false);
        }
        catch (Exception ex)
        {
            _dialogs.ShowToast("保存失败", ex.Message, isError: true, systemNotify: false);
        }
    }

    private void DeleteSelectedPreset()
    {
        if (SelectedPreset is not { IsUserCustom: true } target) return;
        var label = PresetSchemaValidator.GetDomainLabelZh(_activeDomain);
        if (!_dialogs.Confirm($"删除{label}", $"确定删除「{target.DisplayName}」？"))
            return;

        if (TeamPresetDocument.DeleteUserPreset(_appRoot, target.FullPath))
        {
            Refresh();
            _onPresetsChanged?.Invoke();
            StatusMessage = "";
            _dialogs.ShowToast("HAA", $"已删除{label}：{target.DisplayName}", systemNotify: false);
        }
    }

    private void OpenShareDialog()
    {
        if (!ValidateActiveDomainBeforeSaveOrExport()) return;

        switch (_activeDomain)
        {
            case PresetDomainKind.Support:
                {
                    var doc = BuildSupportDocumentFromUi();
                    _dialogs.ShowDomainShareDialog(
                        PresetDomainKind.Support,
                        doc.Name,
                        PresetShareCodec.EncodeSupport(doc),
                        doc.ToJson(indented: true),
                        _supportFileName);
                    break;
                }
            case PresetDomainKind.Combat:
                {
                    var doc = BuildCombatDocumentFromUi();
                    _dialogs.ShowDomainShareDialog(
                        PresetDomainKind.Combat,
                        doc.Name,
                        PresetShareCodec.EncodeCombat(doc),
                        doc.ToJson(indented: true),
                        _combatFileName);
                    break;
                }
            default:
                {
                    var doc = BuildFormationDocumentFromUi();
                    _dialogs.ShowDomainShareDialog(
                        PresetDomainKind.Formation,
                        doc.Name,
                        PresetShareCodec.EncodeFormation(doc),
                        doc.ToJson(indented: true),
                        _formationFileName);
                    break;
                }
        }
    }

    private void OpenImportDialog()
    {
        var imported = _dialogs.ShowDomainImportDialog(_activeDomain);
        if (string.IsNullOrWhiteSpace(imported))
            return;

        if (!TryImportFromText(_activeDomain, imported, out var error))
        {
            _dialogs.Alert("导入校验失败", error, isError: true);
            return;
        }

        _dialogs.ShowToast("HAA", $"已导入{PresetSchemaValidator.GetDomainLabelZh(_activeDomain)}：{PresetName}", systemNotify: false);
    }

    /// <summary>
    /// Strictly validates and imports raw share code or JSON into the specified domain.
    /// Rejects invalid payloads with a clear Chinese error without mutating any current configuration.
    /// </summary>
    public bool TryImportFromText(PresetDomainKind domain, string rawText, out string error)
    {
        var validation = PresetShareCodec.ValidateImport(domain, rawText);
        if (!validation.IsValid)
        {
            error = validation.Error;
            StatusMessage = $"导入失败：{validation.Error}";
            return false;
        }

        switch (domain)
        {
            case PresetDomainKind.Formation:
                {
                    var doc = FormationPresetDocument.FromJsonStrict(validation.NormalizedJson);
                    var suggested = TeamPresetDocument.SanitizePresetFileName(string.IsNullOrWhiteSpace(doc.Name) ? "imported_formation" : doc.Name);
                    ClearSelectedPresetForDomain(PresetDomainKind.Formation);
                    LoadFormationDocument(doc, suggested);
                    break;
                }
            case PresetDomainKind.Support:
                {
                    var doc = SupportStrategyDocument.FromJsonStrict(validation.NormalizedJson);
                    var suggested = TeamPresetDocument.SanitizePresetFileName(string.IsNullOrWhiteSpace(doc.Name) ? "imported_support" : doc.Name);
                    ClearSelectedPresetForDomain(PresetDomainKind.Support);
                    LoadSupportDocument(doc, suggested);
                    break;
                }
            case PresetDomainKind.Combat:
                {
                    var doc = CombatStrategyDocument.FromJsonStrict(validation.NormalizedJson);
                    var suggested = TeamPresetDocument.SanitizePresetFileName(string.IsNullOrWhiteSpace(doc.Name) ? "imported_combat" : doc.Name);
                    ClearSelectedPresetForDomain(PresetDomainKind.Combat);
                    LoadCombatDocument(doc, suggested);
                    break;
                }
            default:
                error = "未知的配置模块类型";
                return false;
        }

        StatusMessage = "";
        error = "";
        return true;
    }

    private string BuildActiveDomainJson() => _activeDomain switch
    {
        PresetDomainKind.Support => BuildSupportDocumentFromUi().ToJson(indented: true),
        PresetDomainKind.Combat => BuildCombatDocumentFromUi().ToJson(indented: true),
        _ => BuildFormationDocumentFromUi().ToJson(indented: true)
    };

    private void CopyDiagnostics()
    {
        var json = BuildActiveDomainJson();
        var text = SelectedPreset is not null
            ? $"预设：{SelectedPreset.RelativePath}\n来源：{(SelectedPreset.IsUserCustom ? "用户自定义" : "内置")}\n路径：{SelectedPreset.FullPath}\n\n{json}"
            : $"预设：{GetCurrentDomainFileName()}（未保存）\n\n{json}";
        _dialogs.CopyToClipboard(text);
        _dialogs.ShowToast("HAA", "已复制 JSON 到剪贴板", systemNotify: false);
    }
}
