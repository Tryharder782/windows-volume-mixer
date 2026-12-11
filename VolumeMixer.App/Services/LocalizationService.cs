using System.ComponentModel;

namespace VolumeMixer.Services;

/// <summary>
/// Provides live RU/EN UI localization via WPF indexer bindings and static lookup helpers.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    private static readonly Dictionary<string, (string Ru, string En)> Strings = new(StringComparer.Ordinal)
    {
        // Header & Views
        ["HeaderMixerTitle"] = ("Микшер громкости", "Volume Mixer"),
        ["HeaderSyncTitle"] = ("Music Everywhere", "Music Everywhere"),
        ["HeaderSyncSub"] = ("Синхронизация ПК + Bluetooth", "PC + Bluetooth sync"),
        ["HeaderSettingsTitle"] = ("Настройки", "Settings"),
        ["HeaderSettingsSub"] = ("Горячие клавиши и система", "Hotkeys, language & system"),
        ["TooltipSyncBtn"] = ("Music Everywhere (две колонки сразу)", "Music Everywhere (dual speakers)"),
        ["TooltipBackToMixer"] = ("Назад к микшеру", "Back to mixer"),
        ["TooltipSettingsBtn"] = ("Настройки и бинды", "Settings & hotkeys"),
        ["TooltipCloseBtn"] = ("Скрыть (Esc)", "Hide (Esc)"),

        // Mixer View
        ["MasterVolume"] = ("Общий звук", "Master Volume"),
        ["BtnHeadset"] = ("🎧 Наушники", "🎧 Headset"),
        ["BtnSpeakers"] = ("🔊 Спикеры", "🔊 Speakers"),
        ["TooltipSwitchHeadset"] = ("Переключить выход и микрофон на наушники", "Switch output & mic to headset"),
        ["TooltipSwitchSpeakers"] = ("Переключить выход на спикеры и настольный микрофон", "Switch output to speakers & desktop mic"),
        ["SplitCollapsed"] = ("Раздельно ▾", "Split ▾"),
        ["SplitExpanded"] = ("Раздельно ▴", "Split ▴"),
        ["TooltipSplit"] = ("Переключить выход и микрофон по отдельности", "Switch output and microphone separately"),
        ["SectionOutput"] = ("ВЫХОД", "OUTPUT"),
        ["SectionMic"] = ("МИКРОФОН", "MICROPHONE"),
        ["SectionBrowserTabs"] = ("ВКЛАДКИ БРАУЗЕРА", "BROWSER TABS"),
        ["SectionApps"] = ("ПРИЛОЖЕНИЯ", "APPLICATIONS"),
        ["EmptyApps"] = ("Нет активных аудиосессий", "No active audio sessions"),
        ["TooltipMute"] = ("Вкл/Выкл звук", "Mute / Unmute"),
        ["TooltipMediaControls"] = ("Управление плеером", "Media controls"),
        ["TooltipPrev"] = ("Назад", "Previous"),
        ["TooltipNext"] = ("Вперёд", "Next"),
        ["SpeakersDefaultName"] = ("Динамики", "Speakers"),
        ["SystemSoundsName"] = ("Системные звуки", "System Sounds"),
        ["OptHeadset"] = ("🎧 Наушники", "🎧 Headset"),
        ["OptSpeakers"] = ("🔊 Спикеры", "🔊 Speakers"),
        ["OptHeadsetMic"] = ("🎧 Микрофон наушников", "🎧 Headset mic"),
        ["OptDesktopMic"] = ("🎙 Настольный микрофон", "🎙 Desktop mic"),

        // Sync View
        ["SyncStopped"] = ("Остановлено", "Stopped"),
        ["SyncIdleSubtitle"] = ("Нажмите Старт для одновременного вывода", "Press Start for dual-speaker output"),
        ["SyncStart"] = ("▶ Старт", "▶ Start"),
        ["SyncStop"] = ("■ Стоп", "■ Stop"),
        ["TooltipSyncRefresh"] = ("Обновить список аудиоустройств", "Refresh audio devices"),
        ["SyncPcHeader"] = ("🔊 КОЛОНКИ ПК", "🔊 PC SPEAKERS"),
        ["SyncBtHeader"] = ("🔵 BLUETOOTH-КОЛОНКА", "🔵 BLUETOOTH SPEAKER"),
        ["BadgeIdle"] = ("Ожидание", "Idle"),
        ["BadgeOffline"] = ("Отключена", "Offline"),
        ["BadgeStarting"] = ("Запуск...", "Starting..."),
        ["BadgeReconnecting"] = ("Переподкл...", "Reconn..."),
        ["BadgeError"] = ("Ошибка", "Error"),
        ["BadgeActive"] = ("Активно", "Active"),
        ["BadgeActiveDelay"] = ("Активно (+{0} мс)", "Active (+{0} ms)"),
        ["SyncReconnecting"] = ("Переподключение...", "Reconnecting..."),
        ["SyncRunningMirror"] = ("Работает • Direct Mirror", "Running • Direct Mirror"),
        ["SyncRunningSynced"] = ("Работает • Синхронно", "Running • Synced"),
        ["SyncTelemetryFmt"] = ("{0} кГц  •  ПК {1} мс  •  BT {2} мс  •  xruns {3}", "{0} kHz  •  PC {1} ms  •  BT {2} ms  •  xruns {3}"),
        ["DelayHeader"] = ("⏱ СИНХРОНИЗАЦИЯ ЗАДЕРЖКИ", "⏱ SYNC DELAY"),
        ["DelayPcWaits"] = ("ПК ждёт Bluetooth на {0} мс", "PC waits for Bluetooth by {0} ms"),
        ["DelayBtWaits"] = ("Bluetooth ждёт ПК на {0} мс", "Bluetooth waits for PC by {0} ms"),
        ["DelayZero"] = ("Нулевое смещение задержки", "Zero delay offset"),
        ["DelayMirror"] = ("Direct Mirror: без компенсации задержки шины", "Direct Mirror: no bus delay compensation"),
        ["MicCalibLabel"] = ("Микрофон для авто-замера", "Microphone for auto-calibration"),
        ["CalibrateBtn"] = ("🎙 Авто-замер задержки", "🎙 Auto-measure delay"),
        ["CalibrateCancel"] = ("✕ Отменить замер", "✕ Cancel calibration"),
        ["MetronomeBtn"] = ("🥁 Клик", "🥁 Click"),
        ["MetronomeTooltip"] = ("Тестовый клик каждые 500 мс на оба выхода", "Test click every 500 ms on both outputs"),
        ["CalibStarting"] = ("Запуск акустического замера...", "Starting acoustic calibration..."),
        ["CalibNeedSpeakers"] = ("Выберите активные колонки ПК и Bluetooth-колонку перед замером.", "Select active PC speakers and a Bluetooth speaker first."),
        ["CalibNeedDifferent"] = ("Колонки ПК и Bluetooth-колонка должны быть разными устройствами.", "PC speakers and Bluetooth speaker must be different devices."),
        ["CalibNeedMic"] = ("Выберите микрофон для авто-замера.", "Select a microphone for calibration."),
        ["CalibSuccessFmt"] = ("✓ {0} (установлено)", "✓ {0} (applied)"),
        ["CalibErrorFmt"] = ("Ошибка калибровки: {0}", "Calibration error: {0}"),
        ["RoutingHeader"] = ("МАРШРУТИЗАЦИЯ И ЗАЩИТА", "ROUTING & SAFETY"),
        ["VirtualBusLabel"] = ("Виртуальная аудиошина (Virtual Bus)", "Virtual Audio Bus"),
        ["BusActiveFmt"] = ("Активная шина: {0}", "Active bus: {0}"),
        ["BusMissing"] = ("Виртуальная шина не найдена. Используйте режим Direct Mirror или установите VB-Cable.", "Virtual bus not found. Use Direct Mirror mode or install VB-Cable."),
        ["AutoSwitchBus"] = ("Авто-переключение вывода на шину", "Auto-switch output to Virtual Bus"),
        ["DirectMirrorMode"] = ("Direct Mirror (без шины и задержки)", "Direct Mirror (no bus or delay)"),
        ["SafetyBuffer"] = ("Запасной буфер", "Safety buffer"),
        ["Ms15"] = ("15 мс", "15 ms"),
        ["Ms25"] = ("25 мс", "25 ms"),
        ["Ms40"] = ("40 мс", "40 ms"),
        ["Ms65"] = ("65 мс", "65 ms"),
        ["ResetAudioBtn"] = ("🔧 Сбросить звук на колонки ПК", "🔧 Reset audio to PC speakers"),
        ["ResetSuccessFmt"] = ("Синхронизация остановлена. Вывод сброшен на: «{0}».", "Sync stopped. Output restored to: \"{0}\"."),
        ["ResetFailed"] = ("Синхронизация остановлена, но не удалось автоматически переключить выход.", "Sync stopped, but failed to switch output automatically."),
        ["BtOfflineErrFmt"] = ("Колонка «{0}» сейчас отключена. Включите её по Bluetooth и повторите запуск.", "Speaker \"{0}\" is offline. Connect it via Bluetooth and try again."),
        ["SyncStartFail"] = ("Не удалось запустить синхронизацию.", "Failed to start audio sync."),
        ["SyncBalloonStarted"] = ("Музыка запущена на колонки ПК и Bluetooth", "Audio sync started on PC speakers and Bluetooth"),
        ["SyncBalloonStopped"] = ("Синхронизация остановлена", "Audio sync stopped"),
        ["HandsFreeWarnFmt"] = ("Выбран профиль «{0}» (Hands-Free AG). Для музыки выберите «Stereo».", "Profile \"{0}\" (Hands-Free AG) selected. Choose \"Stereo\" for music."),

        // Settings View
        ["HotkeysHeader"] = ("ГОРЯЧИЕ КЛАВИШИ", "HOTKEYS"),
        ["HotkeyToggleMixer"] = ("Вызов микшера", "Toggle mixer"),
        ["HotkeyMasterMute"] = ("Мут общего звука", "Master mute"),
        ["HotkeyActiveMute"] = ("Мут активного окна", "Active window mute"),
        ["HotkeyToggleSync"] = ("Старт / стоп ME", "Toggle ME sync"),
        ["TooltipClear"] = ("Очистить", "Clear"),
        ["NotSet"] = ("Не назначено", "Not set"),
        ["PressKeys"] = ("Нажмите клавиши...", "Press keys..."),
        ["BindHintDefault"] = ("Нажмите на кнопку и выберите комбинацию клавиш", "Click a button and press a key combination"),
        ["BindHintRecording"] = ("Нажмите комбинацию клавиш (Esc для отмены)", "Press a key combination (Esc to cancel)"),
        ["BindHintNeedModifier"] = ("Добавьте Ctrl, Alt или Shift (или выберите F1-F12)", "Add Ctrl, Alt or Shift (or choose F1-F12)"),
        ["BindHintConflict"] = ("Конфликт: комбинация занята другой программой", "Conflict: shortcut is already used by another app"),
        ["SystemHeader"] = ("СИСТЕМА И СТИЛЬ", "SYSTEM & STYLE"),
        ["LanguageLabel"] = ("Язык интерфейса", "Interface language"),
        ["BackdropLabel"] = ("Эффект прозрачности", "Backdrop effect"),
        ["StartupLabel"] = ("Автозапуск с Windows", "Run at Windows startup"),
        ["ProfilesHeader"] = ("ПРОФИЛИ АУДИОУСТРОЙСТВ", "AUDIO DEVICE PROFILES"),
        ["TooltipRefreshDevices"] = ("Обновить список устройств", "Refresh devices"),
        ["ProfileHeadsetOut"] = ("🎧 Выход (Наушники)", "🎧 Output (Headset)"),
        ["ProfileSpeakersOut"] = ("🔊 Выход (Спикеры)", "🔊 Output (Speakers)"),
        ["ProfileHeadsetMic"] = ("🎧 Вход (Микрофон наушников)", "🎧 Input (Headset mic)"),
        ["ProfileDesktopMic"] = ("🎙 Вход (Настольный микрофон)", "🎙 Input (Desktop mic)"),
        ["AutoSwitchHeadset"] = ("Авто-переключение при вкл. наушников", "Auto-switch on headset power"),
        ["ComboNone"] = ("— Не выбрано —", "— None —"),
        ["ComboOfflineUnknown"] = ("(Устройство не подключено)", "(Device offline)"),
        ["ComboOfflineNamedFmt"] = ("{0} (не подключено)", "{0} (offline)"),
        ["ExtensionHeader"] = ("РАСШИРЕНИЕ БРАУЗЕРА", "BROWSER EXTENSION"),
        ["ExtConnected"] = ("Подключено", "Connected"),
        ["ExtWaiting"] = ("Ожидание браузера", "Waiting for browser"),
        ["ExtWaitingShort"] = ("Ожидание", "Waiting"),
        ["ExtDesc"] = ("Для громкости отдельных вкладок установите папку VolumeMixer.Extension в режиме разработчика (chrome://extensions).", "For per-tab volume control, load VolumeMixer.Extension in developer mode (chrome://extensions)."),
        ["CopyExtPath"] = ("Копировать путь к расширению", "Copy extension path"),
        ["CopyExtCopied"] = ("Путь скопирован!", "Path copied!"),
        ["CopyExtMissing"] = ("Папка VolumeMixer.Extension не найдена", "VolumeMixer.Extension folder not found"),

        // Tray Menu
        ["TrayOpenMixer"] = ("Открыть микшер", "Open mixer"),
        ["TrayOpenSync"] = ("Синхронизация колонок (ME)", "Speaker sync (ME)"),
        ["TrayToggleSync"] = ("Старт / Стоп синхронизации", "Start / Stop sync"),
        ["TraySettings"] = ("Настройки и бинды", "Settings & hotkeys"),
        ["TrayExit"] = ("Выход", "Exit")
    };

    public string CurrentLanguage { get; private set; } = "ru";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;

    public string this[string key] => Get(key);

    public static bool IsEnglish => string.Equals(Instance.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public void SetLanguage(string? language)
    {
        string normalized = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        if (string.Equals(CurrentLanguage, normalized, StringComparison.Ordinal)) return;

        CurrentLanguage = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        LanguageChanged?.Invoke();
    }

    public static string Get(string key)
    {
        if (Strings.TryGetValue(key, out var pair))
        {
            return IsEnglish ? pair.En : pair.Ru;
        }
        return key;
    }

    public static string Format(string key, params object[] args)
    {
        string fmt = Get(key);
        return args.Length == 0 ? fmt : string.Format(fmt, args);
    }
}
