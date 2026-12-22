using CommunityToolkit.Mvvm.ComponentModel;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using System.Collections.ObjectModel;

namespace MBlox.Desktop.UI;

internal sealed partial class FlagEditorModel(LaunchService service, FastFlagStore storage,
    ProfileLibrary library, FlagPlan? initial = null) : ObservableObject
{
    private SettingsSnapshot? _snapshot;
    private FlagProfile? _draft;
    private string? _fileError;
    public ObservableCollection<FlagProfile> Profiles { get; } = [];
    public string AllowedList { get; } = string.Join(Environment.NewLine,
        FlagProfile.Allowed.OrderBy(x => x.Key).Select(x => $"{x.Key}   ·   {(x.Value == FlagType.Boolean ? "bool" : "int")}"));

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _json = "";
    [ObservableProperty] private FlagProfile? _selected;
    [ObservableProperty] private FlagPlan? _plan;
    [ObservableProperty] private bool _canRestore;
    [ObservableProperty] private bool _canSave;
    [ObservableProperty] private bool _canSelect;
    [ObservableProperty] private bool _ready;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private string _summary = "Проверяем настройки Player…";
    [ObservableProperty] private string _destination = "ClientAppSettings.json";

    public async Task InitializeAsync(string? preferred = null)
    {
        // Profile files and the current Player snapshot are independent reads.
        var snapshot = ReadSnapshotAsync();
        try
        {
            var loaded = await Task.Run(() =>
            {
                var files = library.Load(out var errors);
                return (files, errors);
            });
            foreach (var item in loaded.files) Profiles.Add(item);
            if (loaded.errors.Count > 0) Notice = $"Пропущено повреждённых профилей: {loaded.errors.Count}.";
        }
        catch (Exception ex) when (FlagErrors.IsExpected(ex))
        {
            foreach (var item in FlagProfile.Presets) Profiles.Add(item);
            Notice = FlagErrors.Describe(ex);
        }

        try
        {
            _snapshot = await snapshot;
            Destination = _snapshot.Path;
            CanRestore = _snapshot.CanRestore;
        }
        catch (Exception ex) when (FlagErrors.IsExpected(ex))
        {
            _fileError = FlagErrors.Describe(ex) + " Можно запустить без изменений.";
        }

        Selected = Profiles.FirstOrDefault(p => p.Name == (preferred ?? initial?.Profile.Name)) ?? Profiles[1];
        if (initial != null)
        {
            Name = initial.Profile.Name;
            Json = initial.Profile.Json;
        }
        Ready = true;
        UpdatePreview();
    }

    private async Task<SettingsSnapshot> ReadSnapshotAsync()
    {
        var player = await service.CheckPlayerAsync().ConfigureAwait(false);
        return await Task.Run(() => storage.Open(player)).ConfigureAwait(false);
    }

    partial void OnSelectedChanged(FlagProfile? value)
    {
        if (value == null) return;
        Name = value.Name;
        Json = value.Json;
    }

    partial void OnNameChanged(string value) => UpdatePreview();
    partial void OnJsonChanged(string value) => UpdatePreview();

    private void UpdatePreview()
    {
        Plan = null;
        _draft = null;
        CanSelect = CanSave = false;
        if (!Ready) return;
        try
        {
            _draft = FlagProfile.Parse(Name, Json);
            CanSave = !Profiles.Any(p => string.Equals(p.Name, _draft.Name, StringComparison.OrdinalIgnoreCase));
            if (_snapshot == null)
            {
                Summary = _fileError!;
                return;
            }

            Plan = _snapshot.Preview(_draft);
            CanSelect = true;
            Summary = Plan.Changes.Count == 0 ? "Значения уже совпадают. Запись не требуется."
                : $"Изменений при следующем запуске: {Plan.Changes.Count}. Остальные настройки сохранятся.";
        }
        catch (FlagException ex)
        {
            Summary = ex.Message;
        }
    }

    public async Task SaveAsync()
    {
        if (!CanSave || _draft is not { } draft) return;
        Ready = false;
        try
        {
            await Task.Run(() => library.SaveCopy(draft));
            Profiles.Add(draft);
            Selected = draft;
            Notice = $"Профиль «{draft.Name}» сохранён.";
        }
        catch (Exception ex) when (FlagErrors.IsExpected(ex))
        {
            Notice = FlagErrors.Describe(ex);
        }
        finally
        {
            Ready = true;
            UpdatePreview();
        }
    }

    public async Task<bool> RestoreAsync()
    {
        if (!CanRestore || _snapshot == null) return false;
        Ready = false;
        try
        {
            var player = await service.CheckPlayerAsync();
            await Task.Run(() => storage.Restore(player, _snapshot));
            return true;
        }
        catch (Exception ex) when (FlagErrors.IsExpected(ex))
        {
            Notice = FlagErrors.Describe(ex);
            return false;
        }
        finally
        {
            Ready = true;
        }
    }
}
