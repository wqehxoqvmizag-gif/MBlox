using System.IO;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Diagnostics;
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


    private readonly PortalViewModel _portal;
    private readonly ProfileLibrary _library;
    private int _page;
    private bool _busy;
    public object Model => _model;

    internal LaunchWindow(LaunchViewModel model, ProfileLibrary library, PortalViewModel portal,
        Func<FlagPlan?, FlagEditorModel> createEditor)
    {
        _model = model;
        _library = library;
        _portal = portal;
        _createEditor = createEditor;
        InitializeComponent();
        DataContext = portal;
        SetupHub();
        InitializeTools();
        Closing += (_, args) => args.Cancel = _busy;
        _portal.PropertyChanged += (_, _) => Render();
        Render();
    }

    private void Report(string message) => MessageBox.Show(this, Words.T(message), "M|B", MessageBoxButton.OK, MessageBoxImage.Information);

    private void TryFile(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or FlagException)
        {
            Report(ex.Message);
        }
    }

    private static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    private void Navigate(object sender, RoutedEventArgs e)
    {
        var index = int.Parse((string)((Button)sender).Tag);
        Matches.IsOpen = Manual.IsOpen = false;
        if (index == 4) { OpenFlags(sender, e); return; }
        ClearPanel();
        DisposeWardrobe();
        _showOutfit = false;
        _page = index;
        if (index >= 5 && SystemParameters.ClientAreaAnimation)
            PageScroll.BeginAnimation(OpacityProperty,new System.Windows.Media.Animation.DoubleAnimation(0,1,TimeSpan.FromMilliseconds(160)));
        _sessionData = null;
        PageScroll.ScrollToTop();
        _portal.ShowFavorites(index < 2);
        if (index == 6)
        {
            ModStatus.Text = "";
            RefreshTools();
            if (_model.RefreshCommand.CanExecute(null)) _model.RefreshCommand.Execute(null);
        }
        RefreshSession();
    }

    private void Render()
    {
        var p = _portal.Profile;
        foreach (Button button in NavBar.Children)
        {
            bool selected = (string)button.Tag == _page.ToString();
            button.Background = selected ? new SolidColorBrush(Color.FromRgb(51, 42, 80)) : Brushes.Transparent;
            button.Foreground = (Brush)FindResource(selected ? "Accent" : "Subtle");
        }
        BrowserHost.Visibility = Fallback.Visibility = Show(_page < 5);
        PageScroll.Visibility = Show(_page >= 5);
        SettingsTabs.Visibility = Show(_page == 5);
        ToolsPanel.Visibility = Show(_page == 6);
        if (_page == 6) RefreshFlags();
        SelectSettingsTab();
        Archive.ItemsSource = p.Cards.Where(x => !x.Favorite).ToArray();
        Publish();
        Wide.IsChecked = p.Density == 0;
        Normal.IsChecked = p.Density == 1;
        Compact.IsChecked = p.Density == 2;
        Corners.Value = p.Radius;
        Covers.IsChecked = p.Covers;
        Notes.IsChecked = p.Notes;
        Resources["Radius"] = new CornerRadius(p.Radius);
    }

    private void ApplyView(object sender, RoutedEventArgs e) => TryFile(() =>
        _portal.Save(_portal.Profile with { Density = Wide.IsChecked == true ? 0 : Compact.IsChecked == true ? 2 : 1,
            Radius = (int)Corners.Value, Covers = Covers.IsChecked == true, Notes = Notes.IsChecked == true }));

    private void CreateProfile(object sender, RoutedEventArgs e) => TryFile(() =>
    {
        if (string.IsNullOrWhiteSpace(NewName.Text)) { Report(Words.T("Введите имя профиля.")); return; }
        _portal.Add(PortalProfile.Empty(NewName.Text.Trim()));
        NewName.Clear();
        ClearLaunch();
    });

    private void ClearLaunch()
    {
        _model.Clear();
        _model.SelectProfile(null);
        ResetSession();
    }

    private void Import(object sender, RoutedEventArgs e) => TryFile(() =>
    {
        var picker = new OpenFileDialog { Filter = "MBlox JSON|*.json" };
        if (picker.ShowDialog(this) != true) return;
        _portal.Add(PortalProfile.Read(picker.FileName));
        ClearLaunch();
    });

    private void Export(object sender, RoutedEventArgs e) => TryFile(() =>
    {
        var picker = new SaveFileDialog { Filter = "MBlox JSON|*.json", FileName = "MBlox.json" };
        if (picker.ShowDialog(this) == true) _portal.Profile.Write(picker.FileName);
    });

    private static void Menu(object sender, IEnumerable<string> names, Action<int> choose)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (index, name) in names.Index())
        {
            var item = new MenuItem { Header = new TextBlock { Text = Words.T(name) } };
            item.Click += (_, _) => choose(index);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void ProfilesMenu(object sender, RoutedEventArgs e)
    {
        var entries = _portal.Profiles.Select((x, i) => (i == _portal.Index ? "✓  " : "") + x.Data.Name);
        var account = _sessionData?.Account;
        Menu(sender, entries.Append(account == null ? Words.T("Войти в Roblox…") : $"@{account} · Аватар")
            .Append(Words.T("Выйти и очистить сессию…")).Append(Words.T("Управление профилями…")), i =>
        {
            if (i == _portal.Profiles.Count)
            {
                if (account == null) AccountAction(false);
                else Navigate(NavBar.Children[2], e);
            }
            else if (i == _portal.Profiles.Count + 1) AccountAction(true);
            else if (i > _portal.Profiles.Count) { ProfilesTab.IsChecked = true; Navigate(SettingsButton, e); }
            else TryFile(() => { _portal.Switch(i); ClearLaunch(); });
        });
    }

    private void FlagsMenu(object sender, RoutedEventArgs e) => TryFile(() =>
    {
        var flags = _library.Load(out _);
        var defaults = Words.T("Пресет по умолчанию") + " · " + (_portal.Profile.GlobalFlags ?? Words.T("Без изменений"));
        Menu(sender, flags.Select(f => f.Name).Prepend(Words.T("Без изменений")).Append(defaults).Append(Words.T("Редактор FastFlags…")), i =>
        {
            if (i == 0) _model.SelectProfile(null);
            else if (i == flags.Count + 1) ShowGameFlags(null);
            else if (i > flags.Count) OpenFlags(sender, e);
            else Review(flags[i - 1].Name);
        });
    });

    private async void Review(string name)
    {
        await RunBusy(async () =>
        {
            var editor = _createEditor(null);
            await editor.InitializeAsync(name);
            if (editor.Selected?.Name != name) { Missing(name); return; }
            ShowEditor(editor);
        });
    }

    private void Missing(string name) => Report($"Профиль FastFlags «{name}» недоступен. Выберите другой профиль.");

    private void OpenFlags(object sender, RoutedEventArgs e) => ShowEditor(_createEditor(_model.SelectedPlan));

    private void ShowEditor(FlagEditorModel model)
    {
        var editor = new FlagEditorWindow(model) { Owner = this };
        if (editor.ShowDialog() == true) _model.SelectProfile(editor.Selection, editor.Restored);
        if (_page == 6) RefreshFlags();
        Search.Focus();
    }

    private void CreateCard(object sender, RoutedEventArgs e) => EditCard(null);
    private static Place Card(object sender) => (Place)((FrameworkElement)sender).DataContext;
    private void Edit(object sender, RoutedEventArgs e) => EditCard(Card(sender));

    private void EditCard(Place? original) => TryFile(() =>
    {
        var flags = _library.Load(out _).Select(f => f.Name).ToList();
        string? selected = _model.SelectedPlan?.Profile.Name;
        var draft = original ?? new Place("", _model.TargetText, flags.Contains(selected ?? "") ? selected : null,
            Favorite: true, Cover: _portal.Profile.Cards.Count % 4);
        var dialog = new PlaceDialog(draft, flags) { Owner = this, Title = original == null ? Words.T("Новая карточка") : Words.T("Изменить карточку") };
        if (dialog.ShowDialog() == true)
        {
            _portal.Replace(original, dialog.Value);
            if (!_games.Games.ContainsKey(dialog.Value.Id)) RefreshSession();
        }
    });

    private void Favorite(object sender, RoutedEventArgs e)
    {
        var card = Card(sender);
        TryFile(() => _portal.Replace(card, card with { Favorite = !card.Favorite }));
    }

    private void Remove(object sender, RoutedEventArgs e) => RemoveCard(Card(sender));

    private void RemoveCard(Place card)
    {
        if (MessageBox.Show(this, Words.T($"Удалить «{card.Name}»?"), "M|B", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            TryFile(() => _portal.Replace(card, null));
    }

    private void Protocol(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Report("Откройте приложения по умолчанию в параметрах Windows и найдите roblox."); }
    }

    private async Task RunBusy(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Shell.IsEnabled = false;
        try { await action(); }
        finally { _busy = false; Shell.IsEnabled = true; Search.Focus(); }
    }


    private async void Launch(object sender, RoutedEventArgs e) { Manual.IsOpen = false; await Start(null); }

    private Task Start(Place? card, bool publicServer = false) => RunBusy(async () =>
    {
        var visit = card ?? new Place(_model.TargetText.Split(':')[0].Trim(), _model.TargetText.Trim()) { FromRoblox = true };
        var pending = _model.SelectedPlan;
        var preset = _portal.Profile.FlagsFor(visit, pending?.Profile.Name);
        if (visit.Id.Length > 0 && preset != null && preset != pending?.Profile.Name)
        {
            var name = preset;
            var editor = _createEditor(null);
            await editor.InitializeAsync(name);
            if (editor.Selected?.Name != name) { Missing(name); return; }
            var plan = editor.Plan;
            if (plan == null) { Report(editor.Summary); return; }
            if (plan.Changes.Count > 0)
            {
                var diff = string.Join(Environment.NewLine, plan.Changes.Select(x => $"{x.Key}   {x.Before} → {x.After}"));
                if (MessageBox.Show(this, Words.T($"Применить «{name}» перед запуском?\n\n{diff}"), "FastFlags",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            }
            _model.SelectProfile(plan);
        }
        if (card != null) _model.TargetText = card.Target;
        if (visit.Name.Length > 80) visit = visit with { Name = visit.Name[..80] };
        try { await TrackLaunch(); }
        finally
        {
            if (!_model.Sent && _model.SelectedPlan != pending) _model.SelectProfile(pending);
        }
        if (_model.Sent) TryFile(() =>
        {
            _portal.Record(visit);
            if (_page < 2 && !_games.Games.ContainsKey(visit.Id) && !_observed) RefreshSession();
        });
        if (_model.Sent && _observed) _ = Dispatcher.InvokeAsync(() => AfterLaunch(visit, publicServer));
    });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TryFile(() =>
        {
            int skipped = _portal.Load();
            if (skipped > 0) Report($"Пропущено повреждённых профилей: {skipped}.");
        });
        InitializePortal();
        Splash();
        Search.Focus();
        if (_options.Probe) await _model.RefreshCommand.ExecuteAsync(null);
        else _model.SkipInitialCheck();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_wardrobe?.IsKeyboardFocusWithin == true) return;
        if (e.Key == Key.Enter && e.IsRepeat)
        {
            e.Handled = true;
            return;
        }
        if (_busy) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P)
        {
            e.Handled = true;
            if (!e.IsRepeat) OpenFlags(sender, e);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_lookup != null || _serverGame != null)
            {
                ClearPanel();
                Publish();
                e.Handled = true;
                return;
            }
            Matches.IsOpen = Manual.IsOpen = false;
            Search.Clear();
            _model.Clear();
            Search.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!_ready && _view?.CoreWebView2 == null) ResetSession(restoring: true);
            else RefreshSession();
            if (_model.RefreshCommand.CanExecute(null)) _model.RefreshCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && TargetInput.IsKeyboardFocused && Keyboard.Modifiers == ModifierKeys.None)
        {
            Launch(sender, e);
            e.Handled = true;
        }
    }

    private void PasteTarget(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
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
        if (_busy) return;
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

}
