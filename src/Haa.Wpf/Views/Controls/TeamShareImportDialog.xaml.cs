using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Haa.Core.Formation;
using Haa.Wpf.Infrastructure;
using Microsoft.Win32;

namespace Haa.Wpf.Views.Controls;

public partial class TeamShareImportDialog : Window
{
    private readonly bool _isShareMode;
    private readonly PresetDomainKind? _domain;
    private readonly TeamPresetDocument? _sharePreset;
    private readonly string _shareJson;
    private readonly string _defaultFileName;

    public TeamPresetDocument? ImportedPreset { get; private set; }
    public string? ImportedDomainJson { get; private set; }

    private TeamShareImportDialog(
        bool isShareMode,
        PresetDomainKind? domain,
        TeamPresetDocument? sharePreset,
        string shareTitleName,
        string shareCode,
        string shareJson,
        string defaultFileName)
    {
        InitializeComponent();
        _isShareMode = isShareMode;
        _domain = domain;
        _sharePreset = sharePreset;
        _shareJson = shareJson;
        _defaultFileName = defaultFileName;

        var domainLabel = domain switch
        {
            PresetDomainKind.Formation => "自定义编队",
            PresetDomainKind.Support => "助战策略",
            PresetDomainKind.Combat => "自动战斗",
            _ => "配队"
        };

        if (isShareMode)
        {
            Title = $"分享{domainLabel}";
            HeaderText.Text = $"分享「{shareTitleName}」";
            PayloadBox.IsReadOnly = true;
            PayloadBox.Text = shareCode;
            SecondaryFileButton.Content = "导出 JSON";
            PrimaryActionButton.Content = "复制分享码";
            StatusText.Text = $"长度 {PayloadBox.Text.Length} 字符";
        }
        else
        {
            Title = $"导入{domainLabel}";
            HeaderText.Text = $"粘贴{domainLabel}分享码或 JSON";
            PayloadBox.IsReadOnly = false;
            SecondaryFileButton.Content = "导入 JSON 文件";
            PrimaryActionButton.Content = "导入";
            PrimaryActionButton.IsEnabled = false;
            StatusText.Text = "";
            PreviewBanner.Visibility = Visibility.Collapsed;

            try
            {
                if (Clipboard.ContainsText())
                {
                    var clip = Clipboard.GetText().Trim();
                    var expectedPrefix = domain.HasValue
                        ? PresetShareCodec.GetPrefix(domain.Value)
                        : TeamShareCodec.Prefix;
                    if (clip.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
                        clip.StartsWith("{", StringComparison.Ordinal))
                    {
                        PayloadBox.Text = clip;
                    }
                }
            }
            catch { }
        }
    }

    public static void ShowShare(TeamPresetDocument preset, string defaultFileName, Window? owner)
    {
        var win = new TeamShareImportDialog(
            isShareMode: true,
            domain: null,
            sharePreset: preset,
            shareTitleName: preset.Name,
            shareCode: TeamShareCodec.Encode(preset),
            shareJson: preset.ToJson(indented: true),
            defaultFileName: defaultFileName)
        {
            Owner = owner
        };
        win.ShowDialog();
    }

    public static TeamPresetDocument? ShowImport(Window? owner)
    {
        var win = new TeamShareImportDialog(
            isShareMode: false,
            domain: null,
            sharePreset: null,
            shareTitleName: "",
            shareCode: "",
            shareJson: "",
            defaultFileName: "")
        {
            Owner = owner
        };
        return win.ShowDialog() == true ? win.ImportedPreset : null;
    }

    public static void ShowDomainShare(
        PresetDomainKind domain,
        string presetName,
        string shareCode,
        string formattedJson,
        string defaultFileName,
        Window? owner)
    {
        var win = new TeamShareImportDialog(
            isShareMode: true,
            domain: domain,
            sharePreset: null,
            shareTitleName: presetName,
            shareCode: shareCode,
            shareJson: formattedJson,
            defaultFileName: defaultFileName)
        {
            Owner = owner
        };
        win.ShowDialog();
    }

    public static string? ShowDomainImport(PresetDomainKind domain, Window? owner)
    {
        var win = new TeamShareImportDialog(
            isShareMode: false,
            domain: domain,
            sharePreset: null,
            shareTitleName: "",
            shareCode: "",
            shareJson: "",
            defaultFileName: "")
        {
            Owner = owner
        };
        return win.ShowDialog() == true ? win.ImportedDomainJson : null;
    }

    private void OnPayloadChanged(object sender, TextChangedEventArgs e)
    {
        if (_isShareMode) return;
        var raw = PayloadBox.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            ImportedPreset = null;
            ImportedDomainJson = null;
            PrimaryActionButton.IsEnabled = false;
            StatusText.Text = "";
            PreviewBanner.Visibility = Visibility.Collapsed;
            return;
        }

        PreviewBanner.Visibility = Visibility.Visible;

        if (_domain is PresetDomainKind domain)
        {
            var result = PresetShareCodec.ValidateImport(domain, raw);
            if (result.IsValid)
            {
                ImportedDomainJson = result.NormalizedJson;
                PrimaryActionButton.IsEnabled = true;
                LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Polite);
                StatusText.Text = result.Summary;
            }
            else
            {
                ImportedDomainJson = null;
                PrimaryActionButton.IsEnabled = false;
                LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Assertive);
                StatusText.Text = $"校验失败：{result.Error}";
            }
            return;
        }

        try
        {
            var doc = TeamShareCodec.Decode(raw);
            ImportedPreset = doc;
            PrimaryActionButton.IsEnabled = true;
            var charCount = doc.Slots.Count(s => s.HasCharacter);
            var supPos = doc.Slots.FirstOrDefault(s => s.IsSupport)?.Position ?? 4;
            LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Polite);
            StatusText.Text = $"「{doc.Name}」 / 角色 {charCount} / 助战 #{supPos} / 条件 {doc.SupportRule.Filters.Count}";
        }
        catch (Exception ex)
        {
            ImportedPreset = null;
            PrimaryActionButton.IsEnabled = false;
            LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Assertive);
            StatusText.Text = $"解析失败：{ex.Message}";
        }
    }

    private void OnSecondaryFileClick(object sender, RoutedEventArgs e)
    {
        if (_isShareMode)
        {
            var exportContent = _sharePreset is not null ? _sharePreset.ToJson(indented: true) : _shareJson;
            var dlg = new SaveFileDialog
            {
                Title = "导出 JSON 配置文件",
                Filter = "JSON 配置文件 (*.json)|*.json",
                FileName = TeamPresetDocument.SanitizePresetFileName(_defaultFileName),
            };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllText(dlg.FileName, exportContent);
                StatusText.Text = $"已导出至：{dlg.FileName}";
            }
        }
        else
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要导入的 JSON 配置文件",
                Filter = "JSON 配置文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var text = File.ReadAllText(dlg.FileName);
                    if (_domain is PresetDomainKind domain)
                    {
                        var check = PresetShareCodec.ValidateImport(domain, text);
                        if (!check.IsValid)
                        {
                            ImportedDomainJson = null;
                            PrimaryActionButton.IsEnabled = false;
                            PreviewBanner.Visibility = Visibility.Visible;
                            LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Assertive);
                            StatusText.Text = $"校验失败：{check.Error}";
                            return;
                        }
                        PayloadBox.Text = check.NormalizedJson;
                    }
                    else
                    {
                        var doc = TeamPresetDocument.FromJson(text, Path.GetFileNameWithoutExtension(dlg.FileName));
                        PayloadBox.Text = doc.ToJson(indented: true);
                    }
                }
                catch (Exception ex)
                {
                    PreviewBanner.Visibility = Visibility.Visible;
                    LiveRegionBehavior.SetSetting(StatusText, AutomationLiveSetting.Assertive);
                    StatusText.Text = $"读取文件失败：{ex.Message}";
                }
            }
        }
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_isShareMode)
        {
            try
            {
                Clipboard.SetText(PayloadBox.Text);
                StatusText.Text = "已复制分享码到剪贴板！";
            }
            catch
            {
                StatusText.Text = "剪贴板暂时被占用，请手动全选上方内容复制。";
            }
        }
        else if ((_domain.HasValue && !string.IsNullOrWhiteSpace(ImportedDomainJson)) || ImportedPreset is not null)
        {
            DialogResult = true;
        }
    }
}
