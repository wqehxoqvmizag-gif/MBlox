using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using static MBlox.Desktop.UI.StepState;

namespace MBlox.Desktop.UI;

public enum StepState { Pending, Active, Complete, Problem }

internal sealed record LaunchPanel(
    string Heading, string Detail, StepState Target, StepState Player = Pending,
    StepState Launch = Pending, bool OfferInstall = false);

internal sealed partial class LaunchViewModel(LaunchService service) : ObservableObject
{
    private static readonly LaunchPanel Empty = new("Библиотека игр",
        "Ctrl+L — поиск по избранному и истории. Для ручного запуска выберите «Запуск по ID».", Active);

    private int _probeId;
    private PlayerInstallation? _player;
    public PlayerInstallation? Player => _player;

    [ObservableProperty] private string _targetText = "";
    [ObservableProperty] private string _hint = "Например, 920587237";
    [ObservableProperty] private bool _inputError;
    [ObservableProperty] private LaunchPanel _panel = Empty;
    [ObservableProperty] private string _profileLabel = "Без изменений";
    public FlagPlan? SelectedPlan { get; private set; }
    public bool Sent { get; private set; }

    public void SelectProfile(FlagPlan? plan, bool restored = false)
    {
        SelectedPlan = plan;
        ProfileLabel = plan == null ? "Без изменений" : $"{plan.Profile.Name} · {plan.Changes.Count}";
        DescribeTarget();
        if (restored) Panel = new("Исходные настройки восстановлены", "Для запуска используется текущий файл.", Active);
    }

    [ObservableProperty] private string _playerLabel = "Проверяем Roblox Player…";
    [ObservableProperty] private string? _playerTooltip;
    [ObservableProperty] private bool _playerReady;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _checking;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LaunchCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _launching;

    public void SkipInitialCheck() => PlayerLabel = "Проверка отключена · F5";

    private bool CanLaunch() => !Launching;
    private bool CanRefresh() => !Checking && !Launching;

    partial void OnTargetTextChanged(string value) => DescribeTarget();

    public void Clear()
    {
        TargetText = "";
        DescribeTarget();
    }

    private void DescribeTarget(bool submitted = false)
    {
        bool valid = LaunchTarget.TryParse(TargetText, out var target, out var error);
        InputError = !valid && (submitted || error != TargetError.Empty);
        Hint = error switch
        {
            TargetError.Empty => submitted ? "Введите PlaceId игры." : "Например, 920587237",
            TargetError.InvalidPlaceId => "PlaceId должен быть целым положительным числом без других символов.",
            TargetError.MissingJobId => "После двоеточия нужен JobId. Для обычного входа уберите двоеточие.",
            TargetError.InvalidJobId => "JobId должен иметь формат xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx.",
            TargetError.TooManyParts => "Разделите PlaceId и JobId одним двоеточием.",
            _ when target?.JobId != null => "Вход на конкретный сервер",
            _ => "Автоматический выбор сервера в Roblox"
        };

        if (InputError)
        {
            Panel = Empty with
            {
                Heading = "Проверьте цель",
                Target = Problem,
                Detail = "Поддерживаются PlaceId и PlaceId:JobId. Ссылка целиком не нужна."
            };
        }
        else if (_player is { Status: not PlayerStatus.Ready })
        {
            Panel = Unavailable(_player.Status, valid);
        }
        else if (!valid)
        {
            Panel = Empty;
        }
        else if (_player is null)
        {
            Panel = new("Проверяем Roblox Player…", "Можно нажать Enter для запуска.", Complete, Active);
        }
        else
        {
            Panel = new("Готово к запуску", target!.JobId is null
                ? $"Игра {target.PlaceId}. Нажмите Enter, чтобы открыть Roblox Player."
                : $"Игра {target.PlaceId}. Доступность указанного сервера проверит Roblox.",
                Complete, Complete, Active);
        }
    }

    private static LaunchPanel Unavailable(PlayerStatus status, bool valid)
    {
        var step = valid ? Complete : Pending;
        return status switch
        {
            PlayerStatus.NotInstalled => new("Roblox Player не найден",
                "Установите Player с сайта Roblox, затем нажмите F5.", step, Problem, OfferInstall: true),
            PlayerStatus.RegistrationMissing => new("Не удалось открыть ссылки Roblox",
                "Восстановите установку Player и повторите проверку клавишей F5.", step, Problem, OfferInstall: true),
            PlayerStatus.DifferentHandler => new("Выбрано другое приложение",
                "В параметрах Windows назначьте Roblox Player для ссылок roblox:// и нажмите F5.", step, Problem),
            _ => new("Не удалось проверить Roblox Player",
                "Проверьте доступ к установке и нажмите F5, чтобы повторить проверку.", step, Problem)
        };
    }

    private void SetPlayer(PlayerInstallation player)
    {
        _player = player;
        PlayerReady = player.Status == PlayerStatus.Ready;
        PlayerLabel = player.Status switch
        {
            PlayerStatus.Ready when !string.IsNullOrWhiteSpace(player.Version) => $"Roblox Player  ·  {player.Version}",
            PlayerStatus.Ready => "Roblox Player установлен",
            PlayerStatus.NotInstalled => "Roblox Player не найден",
            PlayerStatus.RegistrationMissing => "Ссылки Roblox недоступны",
            PlayerStatus.DifferentHandler => "Другой обработчик Roblox",
            _ => "Ошибка проверки Player"
        };
        PlayerTooltip = player.Path ?? PlayerLabel;
        OnPropertyChanged(nameof(Player));
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        int request = ++_probeId;
        Checking = true;
        var player = await service.CheckPlayerAsync();
        if (request != _probeId) return; // A launch superseded this background probe.
        SetPlayer(player);
        Checking = false;
        DescribeTarget();
    }

    [RelayCommand(CanExecute = nameof(CanLaunch))]
    private async Task LaunchAsync()
    {
        Sent = false;
        if (!LaunchTarget.TryParse(TargetText, out _, out _))
        {
            DescribeTarget(submitted: true);
            return;
        }

        Launching = true;
        ++_probeId;
        Checking = false;
        try
        {
            var result = await service.LaunchAsync(TargetText, ShowStep, SelectedPlan);
            if (result.Player != null) SetPlayer(result.Player);
            switch (result.Outcome)
            {
                case LaunchOutcome.Sent:
                    Sent = true;
                    var applied = SelectedPlan;
                    SelectedPlan = null;
                    ProfileLabel = "Без изменений";
                    Panel = new("Запрос передан Windows",
                        applied is { Changes.Count: > 0 }
                            ? $"Записан профиль «{applied.Profile.Name}». Откат доступен в FastFlags после закрытия Player."
                            : "Подключение к игре можно проверить в окне Roblox Player.", Complete, Complete, Complete);
                    break;
                case LaunchOutcome.FlagsBlocked:
                case LaunchOutcome.RestoreBlocked:
                    Panel = new(result.Outcome == LaunchOutcome.FlagsBlocked
                        ? "Запуск остановлен в FastFlags" : "Не удалось откатить FastFlags после сбоя",
                        result.Message ?? "Откройте FastFlags заново.", Complete, Complete, Problem);
                    break;
                case LaunchOutcome.Duplicate:
                    Panel = new("Запрос уже отправлен",
                        "Подождите пару секунд перед повторным запуском.", Complete, Complete, Complete);
                    break;
                case LaunchOutcome.Busy:
                    Panel = new("Запуск уже выполняется", "Дождитесь завершения предыдущего запроса.", Complete, Complete, Active);
                    break;
                case LaunchOutcome.PlayerUnavailable:
                    Panel = Unavailable(result.Player!.Status, true);
                    break;
                case LaunchOutcome.InvalidTarget:
                    DescribeTarget(submitted: true);
                    break;
                case LaunchOutcome.Cancelled:
                    Panel = new("Запуск отменён", "Для повторного запуска нажмите Enter.", Complete, Complete, Pending);
                    break;
                case LaunchOutcome.Failed:
                    Panel = new("Windows не открыла Roblox Player",
                        "Обновите Player, проверьте приложение для ссылок roblox:// и повторите запуск.",
                        Complete, Complete, Problem, true);
                    break;
            }
        }
        finally
        {
            Launching = false;
        }
    }

    private void ShowStep(LaunchStep step)
    {
        Panel = step switch
        {
            LaunchStep.Validate => new("Проверяем цель…", "Проверка формата идентификаторов.", Active),
            LaunchStep.CheckPlayer => new("Проверяем Roblox Player…",
                "Ищем установленный клиент и проверяем настройки Windows.", Complete, Active),
            LaunchStep.ApplyFlags => new("Проверяем FastFlags…",
                "Сверяем файл с предпросмотром и сохраняем резервную копию перед записью.", Complete, Complete, Active),
            _ => new("Открываем Roblox Player…", "Передаём запрос Windows.", Complete, Complete, Active)
        };
    }

    public void ShowClipboardError(bool empty)
    {
        Panel = new(empty ? "В буфере обмена нет текста" : "Буфер обмена занят",
            "Скопируйте идентификатор игры и повторите вставку.", Problem);
    }

    public void ShowPasteFormatError() => Panel = new("Не удалось вставить цель",
        "Скопируйте одну строку с PlaceId или парой PlaceId:JobId.", Problem);

    public void ShowDownloadError() => Panel = new("Браузер не открылся",
        "Адрес официальной страницы загрузки — https://www.roblox.com/download", Pending, Problem);
}
