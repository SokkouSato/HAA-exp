using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views;

namespace Haa.Wpf.Tests;

public static class SettingsAccentRadioTests
{
    public static void Register(
        TestRunner runner,
        string repoRoot,
        Action<Action> runOnSta,
        Action ensureWpfResources,
        Action pumpDispatcher)
    {
        runner.Add("Accessibility.SettingsAccentPresets_UseRadioButtonWithOneWayIsCheckedAndGroupName", () =>
        {
            var settingsXamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "SettingsView.xaml");
            var doc = XDocument.Load(settingsXamlPath);
            XNamespace wpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

            var accentItemsControl = doc
                .Descendants(wpfNs + "ItemsControl")
                .FirstOrDefault(el => string.Equals(
                    (string?)el.Attribute("ItemsSource"),
                    "{Binding AccentColorPresets}",
                    StringComparison.Ordinal));
            Assert.NotNull(accentItemsControl, "Expected AccentColorPresets ItemsControl in SettingsView.xaml.");

            var dataTemplate = accentItemsControl!
                .Element(wpfNs + "ItemsControl.ItemTemplate")?
                .Element(wpfNs + "DataTemplate");
            Assert.NotNull(dataTemplate, "Expected DataTemplate inside AccentColorPresets ItemsControl.");

            var radioButton = dataTemplate!.Element(wpfNs + "RadioButton");
            Assert.NotNull(radioButton, "Accent preset DataTemplate root must be a RadioButton, not a Button.");
            Assert.True(dataTemplate.Element(wpfNs + "Button") is null,
                "Accent preset DataTemplate must not use Button.");

            Assert.Equal("AccentPresets", (string?)radioButton!.Attribute("GroupName"));
            Assert.Contains("SelectAccentPresetCommand", (string?)radioButton.Attribute("Command"));
            Assert.Equal("{Binding Hex}", (string?)radioButton.Attribute("CommandParameter"));
            Assert.Equal("{Binding Name}", (string?)radioButton.Attribute("AutomationProperties.Name"));
            Assert.Equal("{Binding Name}", (string?)radioButton.Attribute("ToolTip"));
            Assert.Equal("{StaticResource HaaFocusVisualStyle}", (string?)radioButton.Attribute("FocusVisualStyle"));

            var isCheckedMultiBinding = radioButton
                .Element(wpfNs + "RadioButton.IsChecked")?
                .Element(wpfNs + "MultiBinding");
            Assert.NotNull(isCheckedMultiBinding, "RadioButton.IsChecked must use a MultiBinding.");
            Assert.Equal("{StaticResource EqualsIgnoreCase}", (string?)isCheckedMultiBinding!.Attribute("Converter"));
            Assert.Equal("OneWay", (string?)isCheckedMultiBinding.Attribute("Mode"));

            var bindings = isCheckedMultiBinding.Elements(wpfNs + "Binding").ToList();
            Assert.Equal(2, bindings.Count);
            Assert.Equal("Hex", (string?)bindings[0].Attribute("Path"));
            Assert.Equal("DataContext.AccentColorInput", (string?)bindings[1].Attribute("Path"));
            Assert.Contains("AncestorType=ItemsControl", (string?)bindings[1].Attribute("RelativeSource"));

            var controlTemplate = radioButton
                .Element(wpfNs + "RadioButton.Template")?
                .Element(wpfNs + "ControlTemplate");
            Assert.NotNull(controlTemplate, "RadioButton.Template must define a ControlTemplate.");
            Assert.Equal("RadioButton", (string?)controlTemplate!.Attribute("TargetType"));

            var triggers = controlTemplate.Element(wpfNs + "ControlTemplate.Triggers");
            Assert.NotNull(triggers, "ControlTemplate.Triggers must be present.");
            Assert.True(
                triggers!.Elements(wpfNs + "Trigger").Any(t =>
                    string.Equals((string?)t.Attribute("Property"), "IsChecked", StringComparison.Ordinal) &&
                    string.Equals((string?)t.Attribute("Value"), "True", StringComparison.Ordinal)),
                "ControlTemplate.Triggers must style active state via Trigger Property=\"IsChecked\" Value=\"True\".");
            Assert.False(
                triggers.Elements(wpfNs + "DataTrigger").Any(),
                "ControlTemplate.Triggers should no longer rely on visual-only DataTrigger for selection.");
            Assert.False(
                controlTemplate.Descendants(wpfNs + "TextBlock").Any(),
                "Accent swatch ControlTemplate should render a compact color square without inline text.");
        });

        runner.Add("Accessibility.SettingsAccentPresets_ExposeRadioButtonUiaSelectionState", () =>
        {
            runOnSta(() =>
            {
                ensureWpfResources();

                var vm = new FakeAccentSettingsViewModel("#f0a020");
                var view = new SettingsView { DataContext = vm };
                var host = new Window
                {
                    Content = view,
                    Width = 900,
                    Height = 700,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                    ShowInTaskbar = false,
                };

                static void CollectAccentRadios(DependencyObject parent, List<RadioButton> results)
                {
                    var count = VisualTreeHelper.GetChildrenCount(parent);
                    for (int i = 0; i < count; i++)
                    {
                        var child = VisualTreeHelper.GetChild(parent, i);
                        if (child is RadioButton rb && string.Equals(rb.GroupName, "AccentPresets", StringComparison.Ordinal))
                            results.Add(rb);
                        CollectAccentRadios(child, results);
                    }
                }

                try
                {
                    host.Show();
                    host.UpdateLayout();
                    pumpDispatcher();

                    var radios = new List<RadioButton>();
                    CollectAccentRadios(view, radios);
                    Assert.Equal(vm.AccentColorPresets.Count, radios.Count,
                        "Expected one AccentPresets RadioButton per preset.");

                    var rb0 = radios[0];
                    var rb1 = radios[1];
                    var rb2 = radios[2];

                    var multiBinding = BindingOperations.GetMultiBinding(rb0, ToggleButton.IsCheckedProperty);
                    Assert.NotNull(multiBinding, "IsChecked must be backed by a MultiBinding.");
                    Assert.Equal(BindingMode.OneWay, multiBinding!.Mode);

                    var peer0 = UIElementAutomationPeer.CreatePeerForElement(rb0);
                    var peer1 = UIElementAutomationPeer.CreatePeerForElement(rb1);
                    var peer2 = UIElementAutomationPeer.CreatePeerForElement(rb2);
                    Assert.NotNull(peer0);
                    Assert.NotNull(peer1);
                    Assert.NotNull(peer2);

                    Assert.Equal(AutomationControlType.RadioButton, peer0!.GetAutomationControlType());
                    Assert.Equal(vm.AccentColorPresets[0].Name, peer0.GetName());

                    var sel0 = peer0.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                    var sel1 = peer1!.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                    var sel2 = peer2!.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                    Assert.NotNull(sel0);
                    Assert.NotNull(sel1);
                    Assert.NotNull(sel2);

                    // Case-insensitive match selects preset 0 initially
                    Assert.True(rb0.IsChecked == true);
                    Assert.True(sel0!.IsSelected);
                    Assert.False(sel1!.IsSelected);
                    Assert.False(sel2!.IsSelected);

                    // Executing command for preset 1 updates programmatic selection cleanly
                    Assert.NotNull(rb1.Command);
                    rb1.Command!.Execute(rb1.CommandParameter);
                    pumpDispatcher();
                    Assert.Equal("#2563EB", vm.AccentColorInput);
                    Assert.False(sel0.IsSelected);
                    Assert.True(sel1.IsSelected);
                    Assert.False(sel2.IsSelected);

                    // Programmatic UIA Select() must not throw NotSupportedException from ConvertBack (Mode=OneWay)
                    sel0.Select();
                    pumpDispatcher();
                    Assert.True(sel0.IsSelected);
                    Assert.False(sel1.IsSelected);

                    // Custom non-preset hex leaves all preset chips unchecked
                    vm.AccentColorInput = "#123456";
                    pumpDispatcher();
                    Assert.False(sel0.IsSelected);
                    Assert.False(sel1.IsSelected);
                    Assert.False(sel2.IsSelected);
                }
                finally
                {
                    if (host.IsVisible)
                        host.Close();
                }
            });
        });
    }

    private sealed class FakeAccentSettingsViewModel : INotifyPropertyChanged
    {
        private string _accentColorInput;
        private bool _isUiAndLogExpanded = true;

        public FakeAccentSettingsViewModel(string initialHex)
        {
            _accentColorInput = initialHex;
            SelectAccentPresetCommand = new DelegateCommand(param =>
            {
                if (param is string hex && !string.IsNullOrWhiteSpace(hex))
                    AccentColorInput = hex;
            });
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool IsUiAndLogSectionVisible => true;

        public bool IsUiAndLogExpanded
        {
            get => _isUiAndLogExpanded;
            set
            {
                if (_isUiAndLogExpanded == value) return;
                _isUiAndLogExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsUiAndLogExpanded)));
            }
        }

        public IReadOnlyList<AccentColorPreset> AccentColorPresets { get; } =
        [
            new("琥珀橙", "#F0A020"),
            new("晴空蓝", "#2563EB"),
            new("翡翠绿", "#10B981"),
        ];

        public string AccentColorInput
        {
            get => _accentColorInput;
            set
            {
                if (string.Equals(_accentColorInput, value, StringComparison.Ordinal)) return;
                _accentColorInput = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentColorInput)));
            }
        }

        public ICommand SelectAccentPresetCommand { get; }
    }

    private sealed class DelegateCommand(Action<object?> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute(parameter);
    }
}
