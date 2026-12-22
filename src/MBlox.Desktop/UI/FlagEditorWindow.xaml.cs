using System.Windows;
using MBlox.Core.FastFlags;

namespace MBlox.Desktop.UI;

public partial class FlagEditorWindow : Window
{
    private readonly FlagEditorModel _model;
    private bool _saving;

    internal FlagPlan? Selection { get; private set; }
    internal bool Restored { get; private set; }

    internal FlagEditorWindow(FlagEditorModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        Closing += (_, args) => args.Cancel = _saving;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_model.Ready) await _model.InitializeAsync();
        LoadFlags();
        _model.PropertyChanged += (_,args) => {
            if (args.PropertyName == nameof(FlagEditorModel.Selected) && _model.Selected != null) LoadFlags();
        };
    }

    private void UseCurrent(object sender, RoutedEventArgs e) => DialogResult = true;

    private void UseProfile(object sender, RoutedEventArgs e)
    {
        if (_model.Plan == null) return;
        Selection = _model.Plan;
        DialogResult = true;
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        _saving = true;
        try { await _model.SaveAsync(); }
        finally { _saving = false; }
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, Words.T("Вернуть настройки до применения профилей M|B? ") +
            Words.T("Если исходного файла не было, созданный M|B файл будет удалён."),
            Words.T("Восстановление FastFlags"), MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _saving = true;
        try { Restored = await _model.RestoreAsync(); }
        finally { _saving = false; }
        if (Restored) DialogResult = true;
    }
}
