using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using MBlox.Core.FastFlags;

namespace MBlox.Desktop.UI;

internal sealed partial class FlagControl : ObservableObject
{
    public string Key { get; }
    public string Title { get; }
    public int Category { get; }
    public bool Boolean => FlagProfile.Allowed[Key] == FlagType.Boolean;
    public Visibility BooleanVisibility => Boolean ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IntegerVisibility => Boolean ? Visibility.Collapsed : Visibility.Visible;
    public int Minimum { get; }
    public int Maximum { get; }
    private static readonly int[] Samples = [0,1,2,4,8];
    public int Number => Key == "FIntDebugForceMSAASamples" ? Samples[Math.Clamp(Value,0,4)] : Value;
    [ObservableProperty] private bool _included;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Number))] private int _value;
    public FlagControl(string key,JsonNode? current)
    {
        Key = key;
        Included = current != null;
        Enabled = Boolean && current?.GetValue<bool>() == true;
        int n = Boolean ? 0 : current?.GetValue<int>() ?? 0;
        var (category,title,max) = key switch
        {
            "DFFlagTextureQualityOverrideEnabled" => (0,"Переопределять качество текстур",0),
            "DFIntTextureQualityOverride" => (0,"Качество текстур от 0 до 3",3),
            "FIntDebugForceMSAASamples" => (0,"Сглаживание MSAA, число выборок",4),
            "FFlagDebugSkyGray" => (0,"Заменить небо серым фоном",0),
            "DFIntDebugFRMQualityLevelOverride" => (1,"Задать уровень качества рендера",21),
            "FIntFRMMaxGrassDistance" => (1,"Максимальная дальность травы",1000),
            "FIntFRMMinGrassDistance" => (1,"Минимальная дальность травы",1000),
            "FIntGrassMovementReducedMotionFactor" => (1,"Ослабить движение травы",100),
            "DFFlagDebugPauseVoxelizer" => (2,"Приостановить вокселизацию освещения",0),
            "FFlagDebugGraphicsPreferVulkan" => (2,"Предпочитать Vulkan",0),
            "FFlagDebugGraphicsPreferD3D11" => (2,"Предпочитать Direct3D 11",0),
            "FFlagDebugGraphicsPreferOpenGL" => (2,"Предпочитать OpenGL",0),
            "DFFlagDisableDPIScale" => (4,"Отключить масштабирование DPI",0),
            "FFlagHandleAltEnterFullscreenManually" => (4,"Управлять полным экраном через Alt + Enter",0),
            "DFIntCSGLevelOfDetailSwitchingDistance" => (1,"Дальность переключения детализации CSG",1000),
            "DFIntCSGLevelOfDetailSwitchingDistanceL12" => (1,"Дальность CSG между уровнями 1 и 2",1000),
            "DFIntCSGLevelOfDetailSwitchingDistanceL23" => (1,"Дальность CSG между уровнями 2 и 3",1000),
            "DFIntCSGLevelOfDetailSwitchingDistanceL34" => (1,"Дальность CSG между уровнями 3 и 4",1000),
            _ => throw new InvalidOperationException(key)
        };
        Title = Words.T(title);
        Category = category;
        Value = key == "FIntDebugForceMSAASamples" ? Array.IndexOf(Samples,n) : n;
        Minimum = Math.Min(0,Value);
        Maximum = Math.Max(max,Value);
    }
}

public partial class FlagEditorWindow
{
    private FlagControl[] _controls = [];
    private int _category;
    private void LoadFlags()
    {
        var json = JsonNode.Parse(_model.Json)!.AsObject();
        _controls = FlagProfile.Allowed.Keys.Order().Select(key=>new FlagControl(key,json[key])).ToArray();
        foreach (var row in _controls)
            row.PropertyChanged += (_,_) => {
                if (!_controls.Contains(row)) return;
                var values = new JsonObject();
                foreach (var control in _controls.Where(c=>c.Included))
                    values[control.Key] = control.Boolean ? JsonValue.Create(control.Enabled) : JsonValue.Create(control.Number);
                _model.Json = values.ToJsonString();
            };
        ShowCategory();
    }

    private void ShowCategory()
    {
        foreach(Button button in Categories.Children)
        {
            bool selected = (string)button.Tag == _category.ToString();
            button.Foreground = (Brush)FindResource(selected ? "Accent" : "Subtle");
            button.Background = selected ? new SolidColorBrush(Color.FromRgb(57,48,80)) : Brushes.Transparent;
        }
        Advice.Text = Words.T(_category switch {
            1 => "Эти параметры меняют нагрузку. Лимит FPS задаётся в Roblox.",
            3 => "В разрешённом списке Roblox нет сетевых флагов.",
            2 => "Выберите один графический API. Снимите отметку, чтобы не менять значение.",
            _ => "Отметка слева включает параметр в профиль. Справа задайте его значение."
        });
        Rows.ItemsSource = _controls.Where(x=>x.Category == _category).ToArray();
    }
    private void Category(object sender,RoutedEventArgs e)
    {
        _category = int.Parse((string)((Button)sender).Tag);
        ShowCategory();
    }
    private void Custom(object sender,RoutedEventArgs e)
    {
        _model.Selected = null;
        _model.Name = Words.T("Кастом");
        _model.Json = "{}";
        LoadFlags();
    }
    private void Preview(object sender,RoutedEventArgs e) =>
        Changes.Visibility = Changes.IsVisible ? Visibility.Collapsed : Visibility.Visible;
}