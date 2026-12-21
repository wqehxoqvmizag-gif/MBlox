using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow : Window
{
    private readonly LaunchViewModel _model;
    private readonly Func<FlagPlan?, FlagEditorModel> _createEditor;

    internal LaunchWindow(LaunchViewModel model, Func<FlagPlan?, FlagEditorModel> createEditor)
    {
        _model = model;
        _createEditor = createEditor;
        InitializeComponent();
        DataContext = model;
        Closing += (_, args) => args.Cancel = _model.Launching;
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            Frame.Padding = maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
            SizeIcon.Data = Geometry.Parse(maximized ? "M0,3 H8 V11 H0 Z M3,3 V0 H11 V8 H8" : "M0,0 H10 V10 H0 Z");
        };
    }

    private void OpenFlags(object sender, RoutedEventArgs e)
    {
        if (_model.Launching) return;
        var editor = new FlagEditorWindow(_createEditor(_model.SelectedPlan)) { Owner = this };
        if (editor.ShowDialog() == true)
            _model.SelectProfile(editor.Selection, editor.Restored);
        TargetInput.Focus();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TargetInput.Focus();
        await _model.RefreshCommand.ExecuteAsync(null);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.IsRepeat)
        {
            e.Handled = true;
            return;
        }
        if (_model.Launching) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
        {
            e.Handled = true;
            if (!e.IsRepeat) OpenFlags(sender, e);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        {
            TargetInput.Focus();
            TargetInput.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            _model.Clear();
            TargetInput.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_model.RefreshCommand.CanExecute(null)) _model.RefreshCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && TargetInput.IsKeyboardFocused && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_model.LaunchCommand.CanExecute(null)) _model.LaunchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void PasteTarget(object sender, RoutedEventArgs e)
    {
        if (_model.Launching) return;
        TargetInput.Focus();
        try
        {
            string text = Clipboard.GetText().Trim();
            if (text.Length == 0) _model.ShowClipboardError(empty: true);
            else ReplaceSelection(text, replaceAll: true);
        }
        catch (ExternalException)
        {
            _model.ShowClipboardError(empty: false);
        }
    }

    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        // Don't let a single-line TextBox silently discard the rest of a pasted URL or line.
        e.CancelCommand();
        if (_model.Launching) return;
        try
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
                ReplaceSelection(text.Trim(), replaceAll: false);
            else
                _model.ShowClipboardError(empty: true);
        }
        catch (ExternalException)
        {
            _model.ShowClipboardError(empty: false);
        }
    }

    private void ReplaceSelection(string text, bool replaceAll)
    {
        int remaining = replaceAll ? 0 : TargetInput.Text.Length - TargetInput.SelectionLength;
        if (text.Length > TargetInput.MaxLength - remaining || text.Contains('\n') || text.Contains('\r'))
        {
            _model.ShowPasteFormatError();
            return;
        }

        if (replaceAll) TargetInput.SelectAll();
        int start = TargetInput.SelectionStart;
        TargetInput.SelectedText = text;
        TargetInput.Select(start + text.Length, 0);
    }

    private void DownloadPlayer(object sender, RoutedEventArgs e)
    {
        if (WindowsPlayerLauncher.OpenDownloadPage() is DispatchResult.Failed or DispatchResult.NoAssociation)
            _model.ShowDownloadError();
    }

    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleSize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
